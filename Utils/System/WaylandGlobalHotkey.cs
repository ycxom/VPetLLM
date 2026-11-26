#if VPET_AVALONIA
using Avalonia.Threading;
using Tmds.DBus.Protocol;
using DBusMessage = Tmds.DBus.Protocol.Message;

namespace VPetLLM.Utils.System;

internal sealed class WaylandGlobalHotkey : IDisposable
{
    private const string Portal = "org.freedesktop.portal.Desktop";
    private const string Desktop = "/org/freedesktop/portal/desktop";
    private const string Shortcuts = "org.freedesktop.portal.GlobalShortcuts";
    private const string Request = "org.freedesktop.portal.Request";
    private const string Session = "org.freedesktop.portal.Session";
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);
    // The portal allows one BindShortcuts call per session. Submit all enabled actions in one call.
    private static readonly List<WaylandGlobalHotkey> Hotkeys = new();
    private static CancellationTokenSource? _sessionStop;
    private static Task _sessionTask = Task.CompletedTask;
    private readonly TaskCompletionSource<bool> _registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _id;
    private readonly string _description;
    private readonly string? _trigger;
    private readonly Action _notify;
    private volatile bool _disposed;
    private volatile bool _isRegistered;
    private volatile bool _requested = true;

    public static bool IsWayland => OperatingSystem.IsLinux() &&
        (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
         string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase));

    public bool IsRegistered => _isRegistered && !_disposed;
    public Task<bool> Registration => _registered.Task;

    public bool IsCurrent(uint modifiers, uint key) => _requested && !_disposed && _trigger == ToTrigger(modifiers, key);

    public WaylandGlobalHotkey(int id, string description, uint modifiers, uint key, Action notify)
    {
        Dispatcher.UIThread.VerifyAccess();
        // Distinguish explicit setting changes from desktop-side edits to a saved binding.
        _id = $"vpetllm_{id}_{modifiers:x}_{key:x}";
        _description = description;
        _trigger = ToTrigger(modifiers, key);
        _notify = notify;
        if (_trigger is null)
        {
            Logger.Log($"GlobalHotkey: unsupported Wayland shortcut key for {_id}");
            _requested = false;
            _registered.TrySetResult(false);
            return;
        }
        if (Hotkeys.Any(hotkey => hotkey._requested && hotkey._id == _id))
        {
            Logger.Log($"GlobalHotkey: Wayland shortcut {_id} is already requested");
            _requested = false;
            _registered.TrySetResult(false);
            return;
        }

        Hotkeys.Add(this);
        UpdateSession();
    }

    private static void UpdateSession()
    {
        var previous = _sessionStop;
        previous?.Cancel();
        var stop = new CancellationTokenSource();
        _sessionStop = stop;
        _sessionTask = UpdateSessionAsync(_sessionTask, previous, stop.Token);
    }

    private static async Task UpdateSessionAsync(Task previousTask, CancellationTokenSource? previous, CancellationToken token)
    {
        // Fold registrations made together and wait until the old portal session is closed before rebinding.
        await previousTask.ConfigureAwait(false);
        previous?.Dispose();
        try
        {
            await Task.Delay(150, token).ConfigureAwait(false);
            var hotkeys = await Dispatcher.UIThread.InvokeAsync(() => Hotkeys.Where(hotkey => hotkey._requested).ToArray());
            if (hotkeys.Length > 0 && !token.IsCancellationRequested)
                await RunAsync(hotkeys, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async Task RunAsync(WaylandGlobalHotkey[] hotkeys, CancellationToken token)
    {
        try
        {
            var address = DBusAddress.Session ?? throw new InvalidOperationException("Session bus unavailable");
            using var connection = new DBusConnection(address);
            await connection.ConnectAsync().AsTask().WaitAsync(CallTimeout, token).ConfigureAwait(false);
            string sender = connection.UniqueName!.TrimStart(':').Replace('.', '_');
            const string sessionToken = "vpetllm_shortcuts";
            string? sessionPath = null;
            try
            {
                var created = await RequestAsync(connection, sender, requestToken =>
                    CreateSession(connection, requestToken, sessionToken), token).ConfigureAwait(false);
                if (created.Code != 0 || !created.Results.TryGetValue("session_handle", out var handle))
                {
                    Logger.Log($"GlobalHotkey: Wayland portal did not create a session (response {created.Code})");
                    return;
                }

                sessionPath = handle.Type == VariantValueType.ObjectPath ? handle.GetObjectPathAsString() : handle.GetString();
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var closedObserver = await connection.AddMatchAsync(Signal(sessionPath, Session, "Closed"),
                    (_, _) => true, (Notification<bool> _) => closed.TrySetResult(), false,
                    ObserverFlags.EmitOnConnectionClosed | ObserverFlags.EmitOnReaderFailed, null)
                    .AsTask().WaitAsync(CallTimeout, token).ConfigureAwait(false);
                using var activatedObserver = await connection.AddMatchAsync(Signal(Desktop, Shortcuts, "Activated"),
                    ReadActivation, (Notification<(string Session, string Id)> notice) =>
                    {
                        if (!notice.HasValue || notice.Value.Session != sessionPath || token.IsCancellationRequested) return;
                        var hotkey = Array.Find(hotkeys, item => item._id == notice.Value.Id && item.IsRegistered);
                        if (hotkey is not null)
                            Dispatcher.UIThread.Post(() =>
                            {
                                if (!token.IsCancellationRequested && hotkey.IsRegistered) hotkey._notify();
                            });
                    }, false, ObserverFlags.None, null).AsTask().WaitAsync(CallTimeout, token).ConfigureAwait(false);

                using var bindStop = CancellationTokenSource.CreateLinkedTokenSource(token);
                var binding = RequestAsync(connection, sender, requestToken =>
                    BindShortcuts(connection, sessionPath, hotkeys, requestToken), bindStop.Token);
                if (await Task.WhenAny(binding, closed.Task).ConfigureAwait(false) == closed.Task)
                    bindStop.Cancel();
                var bound = await binding.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (closed.Task.IsCompleted) return;
                foreach (var hotkey in hotkeys)
                {
                    bool active = bound.Code == 0 && ContainsShortcut(bound.Results, hotkey._id);
                    hotkey._isRegistered = active;
                    hotkey._requested = active;
                    hotkey._registered.TrySetResult(hotkey.IsRegistered);
                    Logger.Log(active
                        ? $"GlobalHotkey: Wayland portal bound {hotkey._id}"
                        : $"GlobalHotkey: Wayland portal did not bind {hotkey._id} (response {bound.Code})");
                }
                if (!hotkeys.Any(hotkey => hotkey.IsRegistered)) return;

                await Task.WhenAny(closed.Task, Task.Delay(Timeout.InfiniteTimeSpan, token)).ConfigureAwait(false);
                if (closed.Task.IsCompleted)
                {
                    sessionPath = null;
                    Logger.Log("GlobalHotkey: Wayland portal ended the shortcuts session");
                }
            }
            finally
            {
                foreach (var hotkey in hotkeys) hotkey._isRegistered = false;
                if (sessionPath is not null)
                    await CloseAsync(connection, sessionPath, Session).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Logger.Log($"GlobalHotkey: Wayland portal registration ended: {ex.Message}");
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                foreach (var hotkey in hotkeys)
                {
                    hotkey._requested = false;
                    hotkey._registered.TrySetResult(false);
                }
            }
        }
    }

    private static async Task<(uint Code, Dictionary<string, VariantValue> Results)> RequestAsync(
        DBusConnection connection, string sender, Func<string, MessageBuffer> create, CancellationToken token)
    {
        string requestToken = NewToken();
        string path = $"{Desktop}/request/{sender}/{requestToken}";
        var response = new TaskCompletionSource<(uint, Dictionary<string, VariantValue>)>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The response may arrive before the method returns the request path.
        using var observer = await connection.AddMatchAsync(Signal(path, Request, "Response"), ReadResponse,
            (Notification<(uint, Dictionary<string, VariantValue>)> notice) =>
            {
                if (notice.HasValue) response.TrySetResult(notice.Value);
                else if (notice.Exception is { } error) response.TrySetException(error);
            }, false, ObserverFlags.EmitOnConnectionClosed | ObserverFlags.EmitOnReaderFailed, null)
            .AsTask().WaitAsync(CallTimeout, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        try
        {
            string actualPath = await connection.CallMethodAsync(create(requestToken),
                (message, _) => message.GetBodyReader().ReadObjectPathAsString())
                .WaitAsync(CallTimeout, token).ConfigureAwait(false);
            if (actualPath != path)
            {
                await CloseAsync(connection, actualPath, Request).ConfigureAwait(false);
                throw new InvalidOperationException("Unexpected Wayland portal request path");
            }
            return await response.Task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            await CloseAsync(connection, path, Request).ConfigureAwait(false);
            throw;
        }
    }

    private static string NewToken() => $"vpet_{Guid.NewGuid():N}";

    private static MatchRule Signal(string path, string iface, string member) => new()
    {
        Type = MessageType.Signal, Sender = Portal, Path = path, Interface = iface, Member = member
    };

    private static (uint, Dictionary<string, VariantValue>) ReadResponse(DBusMessage message, object? state)
    {
        var reader = message.GetBodyReader();
        return (reader.ReadUInt32(), reader.ReadDictionaryOfStringToVariantValue());
    }

    private static (string, string) ReadActivation(DBusMessage message, object? state)
    {
        var reader = message.GetBodyReader();
        return (reader.ReadObjectPathAsString(), reader.ReadString());
    }

    private static bool ContainsShortcut(Dictionary<string, VariantValue> results, string id)
    {
        if (!results.TryGetValue("shortcuts", out var shortcuts) || shortcuts.Type != VariantValueType.Array)
            return false;
        for (int i = 0; i < shortcuts.Count; i++)
        {
            var shortcut = shortcuts.GetItem(i);
            if (shortcut.Type != VariantValueType.Struct || shortcut.Count != 2 || shortcut.GetItem(0).GetString() != id)
                continue;

            // Some backends remember a declined action with an empty trigger description.
            var properties = shortcut.GetItem(1).GetDictionary<string, VariantValue>();
            return !properties.TryGetValue("trigger_description", out var trigger) ||
                !string.IsNullOrWhiteSpace(trigger.GetString());
        }
        return false;
    }

    private static MessageBuffer CreateSession(DBusConnection connection, string requestToken, string sessionToken)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Portal, Desktop, Shortcuts, "CreateSession", "a{sv}");
        writer.WriteDictionary(new Dictionary<string, VariantValue>
        {
            ["handle_token"] = requestToken,
            ["session_handle_token"] = sessionToken
        });
        return writer.CreateMessage();
    }

    private static MessageBuffer BindShortcuts(DBusConnection connection, string path,
        WaylandGlobalHotkey[] hotkeys, string requestToken)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Portal, Desktop, Shortcuts, "BindShortcuts", "oa(sa{sv})sa{sv}");
        writer.WriteObjectPath(path);
        var shortcuts = writer.WriteArrayStart(DBusType.Struct);
        foreach (var hotkey in hotkeys)
        {
            writer.WriteStructureStart();
            writer.WriteString(hotkey._id);
            writer.WriteDictionary(new Dictionary<string, VariantValue>
            {
                ["description"] = hotkey._description,
                ["preferred_trigger"] = hotkey._trigger!
            });
        }
        writer.WriteArrayEnd(shortcuts);
        writer.WriteString(string.Empty);
        writer.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = requestToken });
        return writer.CreateMessage();
    }

    private static async Task CloseAsync(DBusConnection connection, string path, string iface)
    {
        try
        {
            MessageBuffer close;
            using (var writer = connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(Portal, path, iface, "Close");
                close = writer.CreateMessage();
            }
            await connection.CallMethodAsync(close).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Log($"GlobalHotkey: could not close Wayland portal {iface}: {ex.Message}");
        }
    }

    internal static string? ToTrigger(uint modifiers, uint key)
    {
        string? name = key switch
        {
            >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5a => char.ToLowerInvariant((char)key).ToString(),
            >= 0x60 and <= 0x69 => $"KP_{key - 0x60}",
            >= 0x70 and <= 0x87 => $"F{key - 0x6f}",
            0x08 => "BackSpace", 0x09 => "Tab", 0x0c => "Clear", 0x0d => "Return",
            0x13 => "Pause", 0x14 => "Caps_Lock", 0x1b => "Escape", 0x20 => "space",
            0x21 => "Page_Up", 0x22 => "Page_Down", 0x23 => "End", 0x24 => "Home",
            0x25 => "Left", 0x26 => "Up", 0x27 => "Right", 0x28 => "Down",
            0x29 => "Select", 0x2a or 0x2c => "Print", 0x2b => "Execute", 0x2d => "Insert",
            0x2e => "Delete", 0x2f => "Help", 0x5b => "Super_L", 0x5c => "Super_R",
            0x5d => "Menu", 0x5f => "XF86Sleep", 0x6a => "KP_Multiply", 0x6b => "KP_Add",
            0x6c => "KP_Separator", 0x6d => "KP_Subtract", 0x6e => "KP_Decimal", 0x6f => "KP_Divide",
            0x90 => "Num_Lock", 0x91 => "Scroll_Lock", 0xa0 => "Shift_L", 0xa1 => "Shift_R",
            0xa2 => "Control_L", 0xa3 => "Control_R", 0xa4 => "Alt_L", 0xa5 => "Alt_R",
            0xa6 => "XF86Back", 0xa7 => "XF86Forward", 0xa8 => "XF86Refresh", 0xa9 => "XF86Stop",
            0xaa => "XF86Search", 0xab => "XF86Favorites", 0xac => "XF86HomePage",
            0xad => "XF86AudioMute", 0xae => "XF86AudioLowerVolume", 0xaf => "XF86AudioRaiseVolume",
            0xb0 => "XF86AudioNext", 0xb1 => "XF86AudioPrev", 0xb2 => "XF86AudioStop", 0xb3 => "XF86AudioPlay",
            0xb4 => "XF86Mail", 0xb5 => "XF86AudioMedia", 0xb6 => "XF86Launch0", 0xb7 => "XF86Launch1",
            0xba => "semicolon", 0xbb => "equal", 0xbc => "comma", 0xbd => "minus", 0xbe => "period",
            0xbf => "slash", 0xc0 => "grave", 0xdb => "bracketleft", 0xdc or 0xe2 => "backslash",
            0xdd => "bracketright", 0xde => "apostrophe",
            _ => null
        };
        if (name is null) return null;
        return ((modifiers & GlobalHotkey.MOD_CONTROL) != 0 ? "CTRL+" : "") +
            ((modifiers & GlobalHotkey.MOD_ALT) != 0 ? "ALT+" : "") +
            ((modifiers & GlobalHotkey.MOD_SHIFT) != 0 ? "SHIFT+" : "") +
            ((modifiers & GlobalHotkey.MOD_WIN) != 0 ? "LOGO+" : "") + name;
    }

    public void Dispose()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        _registered.TrySetResult(false);
        if (Hotkeys.Remove(this) && _requested)
            UpdateSession();
    }
}
#endif

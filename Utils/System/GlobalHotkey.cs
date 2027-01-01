using System.Runtime.InteropServices;
#if VPET_AVALONIA
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
#else
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
#endif

namespace VPetLLM.Utils.System
{
    public class GlobalHotkey : IDisposable
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private const int WM_HOTKEY = 0x0312;

        // 修饰键常量
        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_WIN = 0x0008;

        private IntPtr _windowHandle;
        private readonly int _hotkeyId;
#if VPET_AVALONIA
        private readonly Window _window;
        private IDisposable? _desktopRegistration;
#else
        private HwndSource? _source;
#endif
        private bool _isRegistered;

        public event EventHandler? HotkeyPressed;

        internal bool IsRegistered =>
#if VPET_AVALONIA
            _desktopRegistration is WaylandGlobalHotkey wayland ? wayland.IsRegistered :
#endif
            _isRegistered;

        internal static bool RequiresAsyncRegistration =>
#if VPET_AVALONIA
            WaylandGlobalHotkey.IsWayland;
#else
            false;
#endif

        internal bool IsPending =>
#if VPET_AVALONIA
            _desktopRegistration is WaylandGlobalHotkey wayland && !wayland.Registration.IsCompleted;
#else
            false;
#endif

        internal bool HasCurrentWaylandRegistration(uint modifiers, uint key) =>
#if VPET_AVALONIA
            _desktopRegistration is WaylandGlobalHotkey wayland && wayland.IsCurrent(modifiers, key);
#else
            false;
#endif

        internal Task<bool> RegisterAsync(uint modifiers, uint key, string description)
        {
#if VPET_AVALONIA
            if (RequiresAsyncRegistration)
            {
                Dispatcher.UIThread.VerifyAccess();
                Unregister();
                var wayland = new WaylandGlobalHotkey(_hotkeyId, description, modifiers, key,
                    () => HotkeyPressed?.Invoke(this, EventArgs.Empty));
                _desktopRegistration = wayland;
                _window.Closed += OnWaylandOwnerClosed;
                return wayland.Registration;
            }
#endif
            return Task.FromResult(Register(modifiers, key));
        }

        public GlobalHotkey(Window window, int hotkeyId)
        {
            _hotkeyId = hotkeyId;
#if VPET_AVALONIA
            _window = window;
#else
            _windowHandle = new WindowInteropHelper(window).Handle;
#endif
        }

#if !VPET_AVALONIA
        public GlobalHotkey(IntPtr windowHandle, int hotkeyId)
        {
            _windowHandle = windowHandle;
            _hotkeyId = hotkeyId;
        }
#endif

        public bool Register(uint modifiers, uint key)
        {
#if VPET_AVALONIA
            Dispatcher.UIThread.VerifyAccess();
#endif
            Unregister();
            try
            {
#if VPET_AVALONIA
                if (!OperatingSystem.IsWindows())
                {
                    Action notify = () => HotkeyPressed?.Invoke(this, EventArgs.Empty);
                    _desktopRegistration = OperatingSystem.IsMacOS()
                        ? MacGlobalHotkey.TryRegister(_hotkeyId, modifiers, key, notify)
                        : OperatingSystem.IsLinux() && X11GlobalHotkey.IsAvailable
                            ? X11GlobalHotkey.TryRegister(modifiers, key, notify)
                            : null;
                    _isRegistered = _desktopRegistration is not null;
                    Logger.Log(_isRegistered
                        ? $"GlobalHotkey: Registered hotkey with ID {_hotkeyId}"
                        : $"GlobalHotkey: Could not register hotkey with ID {_hotkeyId} on this desktop");
                    return _isRegistered;
                }
                _windowHandle = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
#else
                var source = HwndSource.FromHwnd(_windowHandle);
                if (source is null)
                {
                    Logger.Log("GlobalHotkey: Hotkey owner window is unavailable");
                    return false;
                }
#endif
                if (_windowHandle == IntPtr.Zero || key == 0)
                {
                    Logger.Log("GlobalHotkey: Hotkey owner window or virtual key is unavailable");
                    return false;
                }

                if (!RegisterHotKey(_windowHandle, _hotkeyId, modifiers, key))
                {
                    Logger.Log($"GlobalHotkey: Failed to register hotkey with ID {_hotkeyId} (Win32 {Marshal.GetLastWin32Error()})");
                    return false;
                }

                try
                {
#if VPET_AVALONIA
                    Win32Properties.AddWndProcHookCallback(_window, HwndHook);
#else
                    source.AddHook(HwndHook);
                    _source = source;
#endif
                }
                catch
                {
                    UnregisterHotKey(_windowHandle, _hotkeyId);
                    throw;
                }

                _isRegistered = true;
                Logger.Log($"GlobalHotkey: Registered hotkey with ID {_hotkeyId}");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Log($"GlobalHotkey: Error registering hotkey: {ex.Message}");
                return false;
            }
        }

        public void Unregister()
        {
#if VPET_AVALONIA
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Invoke(Unregister);
                return;
            }
#endif
#if VPET_AVALONIA
            if (_desktopRegistration is { } registration)
            {
                _desktopRegistration = null;
                _isRegistered = false;
                if (registration is WaylandGlobalHotkey)
                    _window.Closed -= OnWaylandOwnerClosed;
                registration.Dispose();
                return;
            }
#endif
            if (!_isRegistered)
                return;

            _isRegistered = false;
            try
            {
#if VPET_AVALONIA
                Win32Properties.RemoveWndProcHookCallback(_window, HwndHook);
#else
                _source?.RemoveHook(HwndHook);
                _source = null;
#endif
            }
            catch (Exception ex)
            {
                Logger.Log($"GlobalHotkey: Error removing hotkey callback: {ex.Message}");
            }
            finally
            {
                if (!UnregisterHotKey(_windowHandle, _hotkeyId))
                    Logger.Log($"GlobalHotkey: Failed to unregister hotkey with ID {_hotkeyId} (Win32 {Marshal.GetLastWin32Error()})");
            }
        }

#if VPET_AVALONIA
        private void OnWaylandOwnerClosed(object? sender, EventArgs e) => Unregister();

        private IntPtr HwndHook(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
#else
        private IntPtr HwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
#endif
        {
            if (_isRegistered && msg == WM_HOTKEY && wParam.ToInt32() == _hotkeyId)
            {
                Logger.Log($"GlobalHotkey: Hotkey {_hotkeyId} pressed");
                HotkeyPressed?.Invoke(this, EventArgs.Empty);
                handled = true;
            }

            return IntPtr.Zero;
        }

        public void Dispose()
        {
            Unregister();
        }

        public static uint ParseModifiers(string modifiersString)
        {
            uint modifiers = 0;
            var parts = (modifiersString ?? "").Split('+');

            foreach (var part in parts)
            {
                var trimmed = part.Trim().ToLowerInvariant();
                switch (trimmed)
                {
                    case "alt":
                        modifiers |= MOD_ALT;
                        break;
                    case "ctrl":
                    case "control":
                        modifiers |= MOD_CONTROL;
                        break;
                    case "shift":
                        modifiers |= MOD_SHIFT;
                        break;
                    case "win":
                    case "windows":
                        modifiers |= MOD_WIN;
                        break;
                }
            }

            return modifiers;
        }

        public static uint ParseKey(string keyString)
        {
            if (Enum.TryParse<Key>(keyString, true, out var key))
            {
#if VPET_AVALONIA
                return ToVirtualKey(key);
#else
                return (uint)KeyInterop.VirtualKeyFromKey(key);
#endif
            }

            Logger.Log($"GlobalHotkey: Failed to parse key '{keyString}'");
            return 0;
        }

#if VPET_AVALONIA
        private static uint ToVirtualKey(Key key) => key switch
        {
            >= Key.A and <= Key.Z => 0x41 + (uint)(key - Key.A),
            >= Key.D0 and <= Key.D9 => 0x30 + (uint)(key - Key.D0),
            >= Key.NumPad0 and <= Key.Divide => 0x60 + (uint)(key - Key.NumPad0),
            >= Key.F1 and <= Key.F24 => 0x70 + (uint)(key - Key.F1),
            >= Key.LeftShift and <= Key.RightAlt => 0xA0 + (uint)(key - Key.LeftShift),
            >= Key.BrowserBack and <= Key.LaunchApplication2 => 0xA6 + (uint)(key - Key.BrowserBack),
            Key.Cancel => 0x03,
            Key.Back => 0x08,
            Key.Tab => 0x09,
            Key.Clear => 0x0C,
            Key.Return => 0x0D,
            Key.Pause => 0x13,
            Key.Capital => 0x14,
            Key.Escape => 0x1B,
            Key.Space => 0x20,
            Key.Prior => 0x21,
            Key.Next => 0x22,
            Key.End => 0x23,
            Key.Home => 0x24,
            Key.Left => 0x25,
            Key.Up => 0x26,
            Key.Right => 0x27,
            Key.Down => 0x28,
            Key.Select => 0x29,
            Key.Print => 0x2A,
            Key.Execute => 0x2B,
            Key.Snapshot => 0x2C,
            Key.Insert => 0x2D,
            Key.Delete => 0x2E,
            Key.Help => 0x2F,
            Key.LWin => 0x5B,
            Key.RWin => 0x5C,
            Key.Apps => 0x5D,
            Key.Sleep => 0x5F,
            Key.NumLock => 0x90,
            Key.Scroll => 0x91,
            Key.Oem1 => 0xBA,
            Key.OemPlus => 0xBB,
            Key.OemComma => 0xBC,
            Key.OemMinus => 0xBD,
            Key.OemPeriod => 0xBE,
            Key.Oem2 => 0xBF,
            Key.Oem3 => 0xC0,
            Key.Oem4 => 0xDB,
            Key.Oem5 => 0xDC,
            Key.Oem6 => 0xDD,
            Key.Oem7 => 0xDE,
            Key.Oem8 => 0xDF,
            Key.Oem102 => 0xE2,
            _ => 0
        };
#endif
    }
}

#if VPET_AVALONIA
using Tmds.DBus.Protocol;
using DBusMessage = Tmds.DBus.Protocol.Message;

namespace VPetLLM.Services;

public static partial class ScreenCapture
{
    private const string PortalName = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private const string ScreenshotInterface = "org.freedesktop.portal.Screenshot";
    private const string RequestInterface = "org.freedesktop.portal.Request";

    public static async Task<byte[]?> CaptureDesktopPortalAsync(CancellationToken cancellationToken)
    {
        if (!RequiresDesktopPortal) return null;
        try
        {
            var address = DBusAddress.Session ?? throw new InvalidOperationException("Session bus unavailable");
            using var connection = new DBusConnection(address);
            await connection.ConnectAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);

            string token = $"vpet_{Guid.NewGuid():N}";
            string sender = connection.UniqueName!.TrimStart(':').Replace('.', '_');
            string requestPath = $"{PortalPath}/request/{sender}/{token}";
            var response = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var rule = new MatchRule
            {
                Type = MessageType.Signal,
                Sender = PortalName,
                Path = requestPath,
                Interface = RequestInterface,
                Member = "Response"
            };
            using var observer = await connection.AddMatchAsync(rule, ReadScreenshotResponse,
                (Notification<string?> notification) =>
                {
                    if (notification.HasValue) response.TrySetResult(notification.Value);
                    else if (notification.Exception is { } error) response.TrySetException(error);
                }, false, ObserverFlags.EmitOnConnectionClosed | ObserverFlags.EmitOnReaderFailed,
                null).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                var actualPath = await connection.CallMethodAsync(CreateScreenshotRequest(connection, token),
                    (message, _) => message.GetBodyReader().ReadObjectPathAsString())
                    .WaitAsync(cancellationToken).ConfigureAwait(false);
                if (actualPath != requestPath)
                {
                    await CloseScreenshotRequestAsync(connection, actualPath).ConfigureAwait(false);
                    Logger.Log("ScreenCapture: screenshot portal returned an unexpected request path");
                    return null;
                }

                var location = await response.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!Uri.TryCreate(location, UriKind.Absolute, out var imageUri) || !imageUri.IsFile) return null;
                var imageData = await File.ReadAllBytesAsync(imageUri.LocalPath, cancellationToken).ConfigureAwait(false);
                return Utils.Common.ImageDownscaler.ClampToMaxDimension(imageData);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await CloseScreenshotRequestAsync(connection, requestPath).ConfigureAwait(false);
                return null;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Log($"ScreenCapture: desktop screenshot portal failed: {ex.Message}");
            return null;
        }
    }

    private static string? ReadScreenshotResponse(DBusMessage message, object? state)
    {
        var reader = message.GetBodyReader();
        if (reader.ReadUInt32() != 0) return null;
        var results = reader.ReadDictionaryOfStringToVariantValue();
        return results.TryGetValue("uri", out var uri) ? uri.GetString() : null;
    }

    private static MessageBuffer CreateScreenshotRequest(DBusConnection connection, string token)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(PortalName, PortalPath, ScreenshotInterface, "Screenshot", "sa{sv}");
        // An empty parent identifier allows a portal dialog even when the pet has no focused window.
        writer.WriteString(string.Empty);
        var options = writer.WriteDictionaryStart();
        writer.WriteDictionaryEntryStart();
        writer.WriteString("handle_token");
        writer.WriteVariantString(token);
        writer.WriteDictionaryEntryStart();
        writer.WriteString("interactive");
        writer.WriteVariantBool(true);
        writer.WriteDictionaryEnd(options);
        return writer.CreateMessage();
    }

    private static async Task CloseScreenshotRequestAsync(DBusConnection connection, string path)
    {
        try
        {
            MessageBuffer close;
            using (var writer = connection.GetMessageWriter())
            {
                writer.WriteMethodCallHeader(PortalName, path, RequestInterface, "Close");
                close = writer.CreateMessage();
            }
            await connection.CallMethodAsync(close).WaitAsync(TimeSpan.FromMilliseconds(750)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Log($"ScreenCapture: could not close screenshot portal request: {ex.Message}");
        }
    }
}
#endif

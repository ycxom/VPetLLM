#if VPET_AVALONIA
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VPetLLM.Services;

namespace VPetLLM.UI.Windows;

public partial class winScreenshotCapture
{
    private static readonly Cursor CrossCursor = new(StandardCursorType.Cross);
    private static readonly Cursor AnnotationCursor = new(StandardCursorType.Cross);
    private readonly DispatcherTimer _hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private IPointer? _dragPointer;

    private double CanvasWidth => OverlayCanvas.Bounds.Width;
    private double CanvasHeight => OverlayCanvas.Bounds.Height;
    private static bool IsShown(Control control) => control.IsVisible;
    private static void SetVisible(Control control, bool value) => control.IsVisible = value;
    private static int PixelWidth(WriteableBitmap bitmap) => bitmap.PixelSize.Width;
    private static int PixelHeight(WriteableBitmap bitmap) => bitmap.PixelSize.Height;

    private void BindAvaloniaInput()
    {
        _hoverTimer.Tick += OnHoverAnimationTick;
        Opened += OnLoaded;
        Closed += (_, _) =>
        {
            StopHoverAnimation();
            FrozenScreen.Source = null;
            _frozen?.Dispose();
            _editable?.Dispose();
            _frozen = null;
            _editable = null;
            var magnifier = MagnifierImage.Source as Bitmap;
            MagnifierImage.Source = null;
            magnifier?.Dispose();
        };
        OverlayCanvas.SizeChanged += (_, _) => LayoutOverlay();
        PointerPressed += (sender, e) =>
        {
            switch (e.GetCurrentPoint(this).Properties.PointerUpdateKind)
            {
                case PointerUpdateKind.LeftButtonPressed:
                    _dragPointer = e.Pointer;
                    OnMouseLeftButtonDown(sender, e);
                    break;
                case PointerUpdateKind.RightButtonPressed:
                    OnMouseRightButtonDown(sender, e);
                    break;
            }
        };
        PointerReleased += (sender, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left)
                OnMouseLeftButtonUp(sender, e);
        };
        PointerMoved += OnMouseMove;
        PointerExited += (_, _) => SetVisible(Magnifier, false);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
    }

    private void CaptureMouse() => _dragPointer?.Capture(this);

    private void ReleaseMouseCapture()
    {
        _dragPointer?.Capture(null);
        _dragPointer = null;
    }

    private void SetWindowToVirtualDesktop()
    {
        if (_virtualBounds.Width <= 0 || _virtualBounds.Height <= 0)
        {
            if (Screens.Primary?.Bounds is not { } bounds) return;
            _virtualBounds = new System.Drawing.Rectangle(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }

        Position = new PixelPoint(_virtualBounds.Left, _virtualBounds.Top);
        var scaling = Screens.ScreenFromPoint(Position)?.Scaling ?? RenderScaling;
        Width = _virtualBounds.Width / scaling;
        Height = _virtualBounds.Height / scaling;
        Logger.Log($"winScreenshotCapture: 窗口范围 Left={Position.X}, Top={Position.Y}, Width={Width}, Height={Height}");
    }

    private bool IsWithinToolbar(Visual? source)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            if (ReferenceEquals(visual, Toolbar)) return true;
        }
        return false;
    }

    private static void FadeIn(Control element, double milliseconds = 140)
    {
        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            Easing = new CubicEaseOut(),
            Children =
            {
                new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 0.0) } },
                new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 1.0) } }
            }
        };
        _ = animation.RunAsync(element);
    }

    private static void ReadPixels(WriteableBitmap bitmap, PixelRect region, byte[] pixels, int stride)
    {
        using var framebuffer = bitmap.Lock();
        int offset = (region.Y * framebuffer.RowBytes) + (region.X * 4);
        for (int row = 0; row < region.Height; row++)
            Marshal.Copy(framebuffer.Address + offset + (row * framebuffer.RowBytes), pixels, row * stride, region.Width * 4);
    }

    private void WritePixels(WriteableBitmap bitmap, PixelRect region, byte[] pixels, int stride)
    {
        using (var framebuffer = bitmap.Lock())
        {
            int offset = (region.Y * framebuffer.RowBytes) + (region.X * 4);
            for (int row = 0; row < region.Height; row++)
                Marshal.Copy(pixels, row * stride, framebuffer.Address + offset + (row * framebuffer.RowBytes), region.Width * 4);
        }
        FrozenScreen.InvalidateVisual();
    }

    private void SetMagnifierImage(PixelRect region)
    {
        var previous = MagnifierImage.Source as Bitmap;
        MagnifierImage.Source = ScreenCapture.CropBitmap(CurrentImage!, region);
        previous?.Dispose();
    }

    private async void CopySelectionToClipboard()
    {
        if (_frozen is null || !HasUsableSelection()) return;
        try
        {
            var clipboard = Clipboard ?? throw new InvalidOperationException("Clipboard unavailable");
            var cropped = ScreenCapture.CropBitmap(CurrentImage!, GetSelectionRegion());
            if (OperatingSystem.IsWindows())
            {
                await SetBitmapClipboardAsync(clipboard, cropped);
                await clipboard.FlushAsync();
            }
            else
            {
                // X11 and Wayland do not dispose the previous transfer on every ownership change.
                var transfer = EncodeClipboardPng(cropped, OperatingSystem.IsMacOS() ? "public.png" : "image/png");
                await clipboard.SetDataAsync(transfer);
            }
            FlashToolbarMessage("已复制到剪贴板");
            Logger.Log("winScreenshotCapture: 选区已复制到剪贴板");
        }
        catch (Exception ex)
        {
            Logger.Log($"winScreenshotCapture: 复制到剪贴板失败: {ex.Message}");
            FlashToolbarMessage("复制失败");
        }
    }

    internal static async Task SetBitmapClipboardAsync(IClipboard clipboard, Bitmap cropped)
    {
        var transfer = new ScreenshotClipboardData(cropped);
        try
        {
            await clipboard.SetDataAsync(transfer);
        }
        catch
        {
            // A failed Win32 OleSetClipboard leaves the transfer with the caller or its released COM wrapper.
            transfer.Dispose();
            throw;
        }
    }

    internal static DataTransfer EncodeClipboardPng(Bitmap cropped, string nativeFormat)
    {
        using (cropped)
        using (var png = new MemoryStream())
        {
            cropped.Save(png, PngBitmapEncoderOptions.Default);
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.Create(DataFormat.CreateBytesPlatformFormat(nativeFormat), png.ToArray()));
            return transfer;
        }
    }

    // OLE can read the pixels after SetDataAsync returns and after the overlay closes.
    private sealed class ScreenshotClipboardData(Bitmap bitmap) : IDataTransfer, IAsyncDataTransfer
    {
        private Bitmap? _bitmap = bitmap;
        private readonly DataTransferItem _item = DataTransferItem.Create(DataFormat.Bitmap, bitmap);

        public IReadOnlyList<DataFormat> Formats => _item.Formats;
        IReadOnlyList<IDataTransferItem> IDataTransfer.Items => [_item];
        IReadOnlyList<IAsyncDataTransferItem> IAsyncDataTransfer.Items => [_item];

        public void Dispose() => Interlocked.Exchange(ref _bitmap, null)?.Dispose();
    }

    private async void SaveSelectionToFile()
    {
        if (_frozen is null || !HasUsableSelection()) return;
        bool wasTopmost = Topmost;
        Topmost = false;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                SuggestedFileName = $"Screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png",
                DefaultExtension = "png",
                FileTypeChoices = [FilePickerFileTypes.ImagePng],
                ShowOverwritePrompt = true
            });
            if (file is null || CurrentImage is not { } image) return;

            using (file)
            using (var cropped = ScreenCapture.CropBitmap(image, GetSelectionRegion()))
            using (var stream = await file.OpenWriteAsync())
            {
                if (stream.CanSeek) stream.SetLength(0);
                cropped.Save(stream);
                FlashToolbarMessage("已保存");
                Logger.Log($"winScreenshotCapture: 选区已保存到 {file.Path}");
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"winScreenshotCapture: 保存截图失败: {ex.Message}");
            FlashToolbarMessage("保存失败");
        }
        finally
        {
            if (IsVisible)
            {
                Topmost = wasTopmost;
                Activate();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X, Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);
}
#endif

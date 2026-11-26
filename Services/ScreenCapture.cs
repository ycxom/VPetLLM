using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
#if VPET_AVALONIA
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using Bitmap = System.Drawing.Bitmap;
using BitmapSource = Avalonia.Media.Imaging.WriteableBitmap;
using Int32Rect = Avalonia.PixelRect;
#else
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Int32Rect = System.Windows.Int32Rect;
#endif

namespace VPetLLM.Services
{
    /// <summary>
    /// 静默屏幕捕获。
    /// 与 winScreenshotCapture 的区别：不弹选区窗口、不需要用户操作，
    /// 供 AI 主动调用「看屏幕」时使用。
    /// </summary>
    public static partial class ScreenCapture
    {
        /// <summary>
        /// 捕获主屏幕（不含选区 UI）。失败返回 null。
        /// </summary>
        public static byte[]? CapturePrimaryScreen() => Capture(primaryOnly: true);

        /// <summary>
        /// 捕获整个虚拟桌面（所有显示器拼合）。失败返回 null。
        /// </summary>
        public static byte[]? CaptureAllScreens() => Capture(primaryOnly: false);

        private static byte[]? Capture(bool primaryOnly)
        {
            try
            {
#if VPET_AVALONIA
                if (!OperatingSystem.IsWindows())
                {
                    using var desktop = CaptureUnixDesktop(primaryOnly, requestPermission: false, out _);
                    return desktop is null ? null : CropToPng(desktop, new PixelRect(desktop.PixelSize));
                }
#endif
                var bounds = GetBounds(primaryOnly);
                if (bounds.Width <= 0 || bounds.Height <= 0)
                {
                    Logger.Log("ScreenCapture: 屏幕边界无效，放弃截屏");
                    return null;
                }

                using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, new System.Drawing.Size(bounds.Width, bounds.Height));
                }

                using var ms = new MemoryStream();
                bitmap.Save(ms, ImageFormat.Png);
                var imageData = ms.ToArray();

                Logger.Log($"ScreenCapture: 已捕获 {bounds.Width}x{bounds.Height}，{imageData.Length} 字节");

                // 与手动截图走同一条压缩策略，避免把整屏原图直接丢给视觉模型
                return Utils.Common.ImageDownscaler.ClampToMaxDimension(imageData);
            }
            catch (Exception ex)
            {
                Logger.Log($"ScreenCapture: 截屏失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 抓取整个虚拟桌面作为位图，供选区窗口当作冻结底图使用。
        /// 冻结底图有三个好处：选区期间画面不会变、放大镜可以逐像素采样、
        /// 裁剪时不必再 Hide 窗口重新抓屏（所见即所得）。
        /// </summary>
        /// <param name="bounds">虚拟桌面在物理像素下的边界，用于把画布坐标换算成屏幕坐标</param>
        public static BitmapSource? CaptureVirtualDesktopAsBitmap(out Rectangle bounds)
        {
            bounds = Rectangle.Empty;
            try
            {
#if VPET_AVALONIA
                if (!OperatingSystem.IsWindows())
                    return CaptureUnixDesktop(primaryOnly: false, requestPermission: true, out bounds);
#endif
                var area = GetBounds(primaryOnly: false);
                if (area.Width <= 0 || area.Height <= 0) return null;

                using var bitmap = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.CopyFromScreen(area.Left, area.Top, 0, 0, new System.Drawing.Size(area.Width, area.Height));
                }

#if VPET_AVALONIA
                var data = bitmap.LockBits(new Rectangle(0, 0, area.Width, area.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    var source = new BitmapSource(PixelFormats.Bgra8888, AlphaFormat.Opaque, data.Scan0,
                        new PixelSize(area.Width, area.Height), new Vector(96, 96), data.Stride);
                    bounds = area;
                    return source;
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }
#else
                var hBitmap = bitmap.GetHbitmap();
                try
                {
                    var source = Imaging.CreateBitmapSourceFromHBitmap(
                        hBitmap, IntPtr.Zero, System.Windows.Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze(); // 跨线程安全 + 后续裁剪不再复制
                    bounds = area;
                    return source;
                }
                finally
                {
                    // GetHbitmap 的句柄必须手动释放，否则每次截图泄漏一整屏 GDI 对象
                    DeleteObject(hBitmap);
                }
#endif
            }
            catch (Exception ex)
            {
                Logger.Log($"ScreenCapture: 抓取虚拟桌面失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 把 BitmapSource 的指定区域编码为 PNG 字节，并按统一策略压缩尺寸
        /// </summary>
        public static byte[]? CropToPng(BitmapSource source, Int32Rect region)
        {
            try
            {
                using var ms = new MemoryStream();
#if VPET_AVALONIA
                using var cropped = CropBitmap(source, region);
                cropped.Save(ms);
#else
                var cropped = new CroppedBitmap(source, region);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(cropped));

                encoder.Save(ms);
#endif
                return Utils.Common.ImageDownscaler.ClampToMaxDimension(ms.ToArray());
            }
            catch (Exception ex)
            {
                Logger.Log($"ScreenCapture: 裁剪截图失败: {ex.Message}");
                return null;
            }
        }

#if VPET_AVALONIA
        // Capture and edit buffers use BGRA32 so each row can be copied without color conversion.
        internal static BitmapSource CropBitmap(BitmapSource source, Int32Rect region)
        {
            var bitmap = new BitmapSource(new PixelSize(region.Width, region.Height), new Vector(96, 96),
                PixelFormats.Bgra8888, AlphaFormat.Opaque);
            try
            {
                using var input = source.Lock();
                using var output = bitmap.Lock();
                var row = new byte[region.Width * 4];
                for (int y = 0; y < region.Height; y++)
                {
                    Marshal.Copy(input.Address + ((region.Y + y) * input.RowBytes) + (region.X * 4), row, 0, row.Length);
                    Marshal.Copy(row, 0, output.Address + (y * output.RowBytes), row.Length);
                }
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }

        private static IReadOnlyList<Rectangle> GetScreens()
        {
            var screens = new List<Rectangle>();
            if (OperatingSystem.IsWindows())
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
                    (IntPtr monitor, IntPtr dc, ref MonitorRectangle bounds, IntPtr state) =>
                    {
                        screens.Add(Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
                        return true;
                    }, IntPtr.Zero);
            }
            return screens;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorRectangle
        {
            public int Left, Top, Right, Bottom;
        }

        [return: MarshalAs(UnmanagedType.Bool)]
        private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, ref MonitorRectangle bounds, IntPtr state);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorCallback callback, IntPtr state);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);
#else
        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(IntPtr hObject);
#endif

        private static Rectangle GetBounds(bool primaryOnly)
        {
#if VPET_AVALONIA
            if (primaryOnly)
            {
                return OperatingSystem.IsWindows()
                    ? new Rectangle(0, 0, GetSystemMetrics(0), GetSystemMetrics(1))
                    : Rectangle.Empty;
            }
            var screens = GetScreens();
#else
            var displays = System.Windows.Forms.Screen.AllScreens;
            if (primaryOnly)
            {
                var primary = System.Windows.Forms.Screen.PrimaryScreen ?? displays.FirstOrDefault();
                return primary?.Bounds ?? Rectangle.Empty;
            }
            var screens = displays.Select(screen => screen.Bounds);
#endif
            Rectangle bounds = Rectangle.Empty;
            foreach (var screen in screens)
            {
                bounds = bounds.IsEmpty ? screen : Rectangle.Union(bounds, screen);
            }
            return bounds;
        }

        /// <summary>
        /// 当前显示器数量（&gt;1 时 AI 才有必要指定 all）
        /// </summary>
        public static int ScreenCount
        {
            get
            {
#if VPET_AVALONIA
                try
                {
                    var count = OperatingSystem.IsWindows() ? GetScreens().Count : GetUnixDisplays().Count;
                    return Math.Max(1, count);
                }
#else
                try { return System.Windows.Forms.Screen.AllScreens.Length; }
#endif
                catch { return 1; }
            }
        }
    }
}
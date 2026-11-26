#if VPET_AVALONIA
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Bitmap = Avalonia.Media.Imaging.Bitmap;

namespace VPetLLM.Services;

public static partial class ScreenCapture
{
    public static bool RequiresDesktopPortal => OperatingSystem.IsLinux() &&
        (string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase) ||
         !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")));

    private static WriteableBitmap? CaptureUnixDesktop(bool primaryOnly, bool requestPermission, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        if (RequiresDesktopPortal)
        {
            Logger.Log("ScreenCapture: Wayland requires permission through the desktop screenshot portal");
            return null;
        }

        bool macOS = OperatingSystem.IsMacOS();
        if (macOS && !CGPreflightScreenCaptureAccess() &&
            (!requestPermission || !CGRequestScreenCaptureAccess()))
        {
            Logger.Log("ScreenCapture: macOS Screen Recording permission was not granted");
            return null;
        }

        var displays = GetUnixDisplays();
        if (displays.Count == 0) return null;

        var main = displays.FirstOrDefault(display => display.Primary);
        if (!main.Primary) main = displays[0];
        var requested = primaryOnly ? new[] { main } : displays;
        var area = requested.Select(display => display.Bounds).Aggregate(Rectangle.Union);
        var result = new WriteableBitmap(new PixelSize(area.Width, area.Height), new Vector(96, 96),
            PixelFormats.Bgra8888, AlphaFormat.Opaque);
        try
        {
            if (macOS)
            {
                foreach (var display in requested)
                    CaptureMacDisplay(result, area, display);
            }
            else
            {
                var target = $"{Environment.GetEnvironmentVariable("DISPLAY")}+{area.X},{area.Y}";
                using var stream = RunCaptureProcess("ffmpeg", "-nostdin", "-loglevel", "error",
                    "-f", "x11grab", "-draw_mouse", "0", "-video_size", $"{area.Width}x{area.Height}", "-i", target,
                    "-frames:v", "1", "-c:v", "png", "-f", "image2pipe", "pipe:1");
                using var image = new Bitmap(stream);
                using var pixels = result.Lock();
                image.CopyPixels(pixels);
            }

            bounds = area;
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static void CaptureMacDisplay(WriteableBitmap desktop, Rectangle area, UnixDisplay display)
    {
        var file = Path.Combine(Path.GetTempPath(), $"vpet-screenshot-{Guid.NewGuid():N}.png");
        try
        {
            using var output = RunCaptureProcess("/usr/sbin/screencapture", "-x", "-t", "png", "-D",
                display.Index.ToString(System.Globalization.CultureInfo.InvariantCulture), file);
            using var stream = File.OpenRead(file);
            // Quartz display origins are in screen points. Normalize Retina captures to the
            // corresponding display bounds before putting them on the shared desktop canvas.
            using var image = Bitmap.DecodeToWidth(stream, display.Bounds.Width, BitmapInterpolationMode.HighQuality);
            using var buffer = new WriteableBitmap(image.PixelSize, new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
            using var source = buffer.Lock();
            image.CopyPixels(source);
            using var target = desktop.Lock();
            int height = Math.Min(source.Size.Height, display.Bounds.Height);
            var row = new byte[display.Bounds.Width * 4];
            int offset = ((display.Bounds.Y - area.Y) * target.RowBytes) + ((display.Bounds.X - area.X) * 4);
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(source.Address + (y * source.RowBytes), row, 0, row.Length);
                Marshal.Copy(row, 0, target.Address + offset + (y * target.RowBytes), row.Length);
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static IReadOnlyList<UnixDisplay> GetUnixDisplays()
    {
        if (OperatingSystem.IsMacOS())
        {
            if (CGGetActiveDisplayList(0, null, out uint count) != 0 || count == 0) return [];
            var displays = new uint[count];
            if (CGGetActiveDisplayList(count, displays, out count) != 0) return [];
            uint primary = CGMainDisplayID();
            var result = new List<UnixDisplay>((int)count);
            for (int i = 0; i < count; i++)
            {
                var screen = CGDisplayBounds(displays[i]);
                var bounds = new Rectangle((int)screen.X, (int)screen.Y, (int)screen.Width, (int)screen.Height);
                if (!bounds.IsEmpty) result.Add(new UnixDisplay(i + 1, displays[i] == primary, bounds));
            }
            return result;
        }

        if (!OperatingSystem.IsLinux() || RequiresDesktopPortal || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            return [];

        using var output = RunCaptureProcess("xrandr", "--listactivemonitors");
        using var reader = new StreamReader(output);
        var monitors = new List<UnixDisplay>();
        foreach (Match match in Regex.Matches(reader.ReadToEnd(), @"(?m)^\s*\d+:\s+(?<flags>\S+)\s+(?<w>\d+)/\d+x(?<h>\d+)/\d+(?<x>[+-]\d+)(?<y>[+-]\d+)"))
        {
            int Number(string key) => int.Parse(match.Groups[key].Value, System.Globalization.CultureInfo.InvariantCulture);
            monitors.Add(new UnixDisplay(monitors.Count + 1, match.Groups["flags"].Value.Contains('*'),
                new Rectangle(Number("x"), Number("y"), Number("w"), Number("h"))));
        }
        return monitors;
    }

    private static MemoryStream RunCaptureProcess(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}");
        var output = new MemoryStream();
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(output);
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            if (!process.WaitForExit(8000))
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException($"{executable} did not finish capturing the desktop");
            }
            stdout.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{executable} failed: {stderr.GetAwaiter().GetResult().Trim()}");
            output.Position = 0;
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private readonly record struct UnixDisplay(int Index, bool Primary, Rectangle Bounds);

    [StructLayout(LayoutKind.Sequential)]
    private struct QuartzRect
    {
        public double X, Y, Width, Height;
    }

    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGPreflightScreenCaptureAccess();

    [DllImport(CoreGraphics)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGRequestScreenCaptureAccess();

    [DllImport(CoreGraphics)]
    private static extern int CGGetActiveDisplayList(uint maxDisplays, [Out] uint[]? displays, out uint count);

    [DllImport(CoreGraphics)]
    private static extern uint CGMainDisplayID();

    [DllImport(CoreGraphics)]
    private static extern QuartzRect CGDisplayBounds(uint display);
}
#endif

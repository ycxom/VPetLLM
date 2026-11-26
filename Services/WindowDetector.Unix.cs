#if VPET_AVALONIA
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace VPetLLM.Services;

public static partial class WindowDetector
{
    private const string Xcb = "libxcb.so.1";
    private const string Quartz = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private static List<DetectedWindow> EnumerateUnix(IntPtr ignoreHandle)
    {
        try
        {
            if (OperatingSystem.IsLinux() && !ScreenCapture.RequiresDesktopPortal)
                return EnumerateX11(ignoreHandle);
            if (OperatingSystem.IsMacOS()) return EnumerateQuartz(ignoreHandle);
        }
        catch (Exception ex)
        {
            Logger.Log($"WindowDetector: Unix desktop window enumeration failed: {ex.Message}");
        }
        return [];
    }

    private static List<DetectedWindow> EnumerateX11(IntPtr ignoreHandle)
    {
        IntPtr display = xcb_connect(IntPtr.Zero, out int screenNumber);
        if (display == IntPtr.Zero) return [];
        try
        {
            if (xcb_connection_has_error(display) != 0) return [];
            var screen = xcb_setup_roots_iterator(xcb_get_setup(display));
            while (screenNumber-- > 0 && screen.Remaining > 0) xcb_screen_next(ref screen);
            if (screen.Remaining <= 0) return [];
            uint root = unchecked((uint)Marshal.ReadInt32(screen.Data));
            var stack = ReadX11Property(display, root, "_NET_CLIENT_LIST_STACKING", "WINDOW");
            var result = new List<DetectedWindow>();
            var watch = Stopwatch.StartNew();
            // The EWMH property is ordered from bottom to top.
            for (int index = stack.Length - 1; index >= 0 && watch.ElapsedMilliseconds < EnumerateTimeoutMs; index--)
            {
                uint window = stack[index];
                var handle = (IntPtr)(long)window;
                if (handle == ignoreHandle || !TryGetX11Bounds(display, window, root, out var client)) continue;
                var frame = client;
                var extents = ReadX11Property(display, window, "_NET_FRAME_EXTENTS", "CARDINAL");
                if (extents.Length == 4)
                {
                    frame = Rectangle.FromLTRB(client.Left - (int)extents[0], client.Top - (int)extents[2],
                        client.Right + (int)extents[1], client.Bottom + (int)extents[3]);
                }
                var title = ReadX11WindowTitle(display, window);
                if (frame != client)
                    result.Add(new DetectedWindow { Handle = handle, Bounds = client, Title = title, IsClientArea = true });
                result.Add(new DetectedWindow { Handle = handle, Bounds = frame, Title = title });
            }
            return result;
        }
        finally
        {
            xcb_disconnect(display);
        }
    }

    private static uint[] ReadX11Property(IntPtr display, uint window, string name, string type)
    {
        uint property = InternX11Atom(display, name);
        uint requestedType = InternX11Atom(display, type);
        if (property == 0 || requestedType == 0) return [];
        IntPtr reply = xcb_get_property_reply(display,
            xcb_get_property(display, 0, window, property, requestedType, 0, 16384), IntPtr.Zero);
        if (reply == IntPtr.Zero) return [];
        try
        {
            if (Marshal.ReadByte(reply, 1) != 32 || unchecked((uint)Marshal.ReadInt32(reply, 8)) != requestedType) return [];
            var result = new uint[xcb_get_property_value_length(reply) / sizeof(uint)];
            IntPtr values = xcb_get_property_value(reply);
            for (int index = 0; index < result.Length; index++)
                result[index] = unchecked((uint)Marshal.ReadInt32(values, index * sizeof(uint)));
            return result;
        }
        finally { FreeXcbReply(reply); }
    }

    private static string ReadX11WindowTitle(IntPtr display, uint window)
    {
        uint property = InternX11Atom(display, "_NET_WM_NAME");
        uint type = InternX11Atom(display, "UTF8_STRING");
        if (property == 0 || type == 0) return "";
        IntPtr reply = xcb_get_property_reply(display,
            xcb_get_property(display, 0, window, property, type, 0, 1024), IntPtr.Zero);
        if (reply == IntPtr.Zero) return "";
        try
        {
            if (Marshal.ReadByte(reply, 1) != 8) return "";
            return Marshal.PtrToStringUTF8(xcb_get_property_value(reply), xcb_get_property_value_length(reply)) ?? "";
        }
        finally { FreeXcbReply(reply); }
    }

    private static uint InternX11Atom(IntPtr display, string name)
    {
        IntPtr reply = xcb_intern_atom_reply(display, xcb_intern_atom(display, 1, (ushort)name.Length, name), IntPtr.Zero);
        if (reply == IntPtr.Zero) return 0;
        try { return unchecked((uint)Marshal.ReadInt32(reply, 8)); }
        finally { FreeXcbReply(reply); }
    }

    private static bool TryGetX11Bounds(IntPtr display, uint window, uint root, out Rectangle bounds)
    {
        bounds = Rectangle.Empty;
        IntPtr attributes = xcb_get_window_attributes_reply(display, xcb_get_window_attributes(display, window), IntPtr.Zero);
        if (attributes == IntPtr.Zero) return false;
        try
        {
            const byte IsViewable = 2;
            // map_state is the third one-byte field following the backing pixel.
            if (Marshal.ReadByte(attributes, 26) != IsViewable) return false;
        }
        finally { FreeXcbReply(attributes); }

        IntPtr geometry = xcb_get_geometry_reply(display, xcb_get_geometry(display, window), IntPtr.Zero);
        if (geometry == IntPtr.Zero) return false;
        try
        {
            var width = unchecked((ushort)Marshal.ReadInt16(geometry, 16));
            var height = unchecked((ushort)Marshal.ReadInt16(geometry, 18));
            IntPtr position = xcb_translate_coordinates_reply(display,
                xcb_translate_coordinates(display, window, root, 0, 0), IntPtr.Zero);
            if (position == IntPtr.Zero) return false;
            try
            {
                bounds = new Rectangle(Marshal.ReadInt16(position, 12), Marshal.ReadInt16(position, 14), width, height);
                return width > 0 && height > 0;
            }
            finally { FreeXcbReply(position); }
        }
        finally { FreeXcbReply(geometry); }
    }

    private static List<DetectedWindow> EnumerateQuartz(IntPtr ignoreHandle)
    {
        const uint OnScreenOnly = 1;
        const uint ExcludeDesktopElements = 16;
        IntPtr windows = CGWindowListCopyWindowInfo(OnScreenOnly | ExcludeDesktopElements, 0);
        if (windows == IntPtr.Zero) return [];
        try
        {
            var result = new List<DetectedWindow>();
            var watch = Stopwatch.StartNew();
            int count = checked((int)CFArrayGetCount(windows));
            IntPtr layerKey = GetQuartzConstant("kCGWindowLayer");
            IntPtr numberKey = GetQuartzConstant("kCGWindowNumber");
            IntPtr boundsKey = GetQuartzConstant("kCGWindowBounds");
            IntPtr titleKey = GetQuartzConstant("kCGWindowName");
            IntPtr ownerKey = GetQuartzConstant("kCGWindowOwnerName");
            for (int index = 0; index < count && watch.ElapsedMilliseconds < EnumerateTimeoutMs; index++)
            {
                IntPtr window = CFArrayGetValueAtIndex(windows, index);
                if (ReadQuartzNumber(window, layerKey) != 0) continue;
                IntPtr handle = (IntPtr)ReadQuartzNumber(window, numberKey);
                IntPtr bounds = CFDictionaryGetValue(window, boundsKey);
                if (handle == ignoreHandle || bounds == IntPtr.Zero || !CGRectMakeWithDictionaryRepresentation(bounds, out var rect) ||
                    rect.Width <= 0 || rect.Height <= 0) continue;
                result.Add(new DetectedWindow
                {
                    Handle = handle,
                    Title = ReadQuartzString(window, titleKey) ?? ReadQuartzString(window, ownerKey) ?? "",
                    Bounds = new Rectangle((int)rect.X, (int)rect.Y, (int)rect.Width, (int)rect.Height)
                });
            }
            return result;
        }
        finally
        {
            CFRelease(windows);
        }
    }

    private static readonly Lazy<IntPtr> QuartzLibrary = new(() => NativeLibrary.Load(Quartz));

    private static IntPtr GetQuartzConstant(string name) =>
        Marshal.ReadIntPtr(NativeLibrary.GetExport(QuartzLibrary.Value, name));

    private static int ReadQuartzNumber(IntPtr window, IntPtr key)
    {
        const int SInt32Type = 3;
        IntPtr number = CFDictionaryGetValue(window, key);
        return number != IntPtr.Zero && CFNumberGetValue(number, SInt32Type, out int result) ? result : -1;
    }

    private static string? ReadQuartzString(IntPtr window, IntPtr key)
    {
        const uint Utf8 = 0x08000100;
        IntPtr value = CFDictionaryGetValue(window, key);
        if (value == IntPtr.Zero) return null;
        var buffer = new byte[4096];
        if (!CFStringGetCString(value, buffer, buffer.Length, Utf8)) return null;
        return System.Text.Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XcbScreenIterator
    {
        public IntPtr Data;
        public int Remaining;
        public int Index;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QuartzBounds
    {
        public double X, Y, Width, Height;
    }

    [DllImport(Xcb)]
    private static extern IntPtr xcb_connect(IntPtr displayName, out int screen);
    [DllImport(Xcb)]
    private static extern void xcb_disconnect(IntPtr connection);
    [DllImport(Xcb)]
    private static extern int xcb_connection_has_error(IntPtr connection);
    [DllImport(Xcb)]
    private static extern IntPtr xcb_get_setup(IntPtr connection);
    [DllImport(Xcb)]
    private static extern XcbScreenIterator xcb_setup_roots_iterator(IntPtr setup);
    [DllImport(Xcb)]
    private static extern void xcb_screen_next(ref XcbScreenIterator iterator);
    [DllImport(Xcb)]
    private static extern uint xcb_intern_atom(IntPtr connection, byte onlyIfExists, ushort length, string name);
    [DllImport(Xcb)]
    private static extern IntPtr xcb_intern_atom_reply(IntPtr connection, uint cookie, IntPtr error);
    [DllImport(Xcb)]
    private static extern uint xcb_get_property(IntPtr connection, byte delete, uint window, uint property, uint type, uint offset, uint count);
    [DllImport(Xcb)]
    private static extern IntPtr xcb_get_property_reply(IntPtr connection, uint cookie, IntPtr error);
    [DllImport(Xcb)]
    private static extern IntPtr xcb_get_property_value(IntPtr reply);
    [DllImport(Xcb)]
    private static extern int xcb_get_property_value_length(IntPtr reply);
    [DllImport(Xcb)]
    private static extern uint xcb_get_window_attributes(IntPtr connection, uint window);
    [DllImport(Xcb)]
    private static extern IntPtr xcb_get_window_attributes_reply(IntPtr connection, uint cookie, IntPtr error);
    [DllImport(Xcb)]
    private static extern uint xcb_get_geometry(IntPtr connection, uint window);
    [DllImport(Xcb)]
    private static extern IntPtr xcb_get_geometry_reply(IntPtr connection, uint cookie, IntPtr error);
    [DllImport(Xcb)]
    private static extern uint xcb_translate_coordinates(IntPtr connection, uint from, uint to, short x, short y);
    [DllImport(Xcb)]
    private static extern IntPtr xcb_translate_coordinates_reply(IntPtr connection, uint cookie, IntPtr error);
    [DllImport("libc", EntryPoint = "free")]
    private static extern void FreeXcbReply(IntPtr reply);
    [DllImport(Quartz)]
    private static extern IntPtr CGWindowListCopyWindowInfo(uint options, uint relativeToWindow);
    [DllImport(Quartz)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CGRectMakeWithDictionaryRepresentation(IntPtr dictionary, out QuartzBounds rect);
    [DllImport(CoreFoundation)]
    private static extern nint CFArrayGetCount(IntPtr array);
    [DllImport(CoreFoundation)]
    private static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, nint index);
    [DllImport(CoreFoundation)]
    private static extern IntPtr CFDictionaryGetValue(IntPtr dictionary, IntPtr key);
    [DllImport(CoreFoundation)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFNumberGetValue(IntPtr number, nint type, out int result);
    [DllImport(CoreFoundation)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFStringGetCString(IntPtr value, [Out] byte[] buffer, nint size, uint encoding);
    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr value);
}
#endif

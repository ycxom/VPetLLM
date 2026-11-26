#if VPET_AVALONIA
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace VPetLLM.Utils.System;

internal sealed class X11GlobalHotkey : IDisposable
{
    private const string X11 = "libX11.so.6";
    private const string Xcb = "libxcb.so.1";
    private const byte GrabModeAsync = 1;
    private const byte KeyPress = 2;
    private readonly nint _connection;
    private readonly DispatcherTimer _timer;

    public static bool IsAvailable => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) &&
        !string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase);

    private X11GlobalHotkey(nint connection, Action notify)
    {
        _connection = connection;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _timer.Tick += (_, _) =>
        {
            while (xcb_poll_for_event(_connection) is var ev && ev != 0)
            {
                byte type = (byte)(Marshal.ReadByte(ev) & 0x7f);
                free(ev);
                if (type == KeyPress)
                {
                    notify();
                    return;
                }
            }
        };
        _timer.Start();
    }

    public static X11GlobalHotkey? TryRegister(uint modifiers, uint virtualKey, Action notify)
    {
        uint keysym = ToKeysym(virtualKey);
        if (keysym == 0)
            return null;

        nint display = XOpenDisplay(0);
        if (display == 0)
            return null;

        byte keycode;
        uint root;
        int altMask;
        int superMask;
        int lockMask;
        try
        {
            keycode = XKeysymToKeycode(display, keysym);
            root = (uint)XDefaultRootWindow(display);
            altMask = FindModifier(display, 0xffe9, 0xffea);
            superMask = FindModifier(display, 0xffeb, 0xffec);
            lockMask = 2 | FindModifier(display, 0xff7f, 0xff14);
        }
        finally
        {
            XCloseDisplay(display);
        }

        if (keycode == 0 || root == 0 ||
            ((modifiers & GlobalHotkey.MOD_ALT) != 0 && altMask == 0) ||
            ((modifiers & GlobalHotkey.MOD_WIN) != 0 && superMask == 0))
            return null;

        int mask = (int)(modifiers & GlobalHotkey.MOD_SHIFT) >> 2 |
            (int)(modifiers & GlobalHotkey.MOD_CONTROL) << 1;
        if ((modifiers & GlobalHotkey.MOD_ALT) != 0)
            mask |= altMask;
        if ((modifiers & GlobalHotkey.MOD_WIN) != 0)
            mask |= superMask;
        lockMask &= ~mask;

        nint connection = xcb_connect(0, out _);
        if (connection == 0)
            return null;

        try
        {
            if (xcb_connection_has_error(connection) != 0)
                return null;

            // Check every passive grab so a conflicting combination never reports success.
            for (int locks = lockMask; ; locks = (locks - 1) & lockMask)
            {
                uint cookie = xcb_grab_key_checked(connection, 0, root, (ushort)(mask | locks),
                    keycode, GrabModeAsync, GrabModeAsync);
                nint error = xcb_request_check(connection, cookie);
                if (error != 0)
                {
                    free(error);
                    return null;
                }
                if (locks == 0)
                    break;
            }

            var registration = new X11GlobalHotkey(connection, notify);
            connection = 0;
            return registration;
        }
        finally
        {
            if (connection != 0)
                xcb_disconnect(connection);
        }
    }

    private static int FindModifier(nint display, uint firstKeysym, uint secondKeysym)
    {
        byte first = XKeysymToKeycode(display, firstKeysym);
        byte second = XKeysymToKeycode(display, secondKeysym);
        nint mapping = XGetModifierMapping(display);
        if (mapping == 0)
            return 0;

        try
        {
            var map = Marshal.PtrToStructure<ModifierMap>(mapping);
            int mask = 0;
            for (int modifier = 0; modifier < 8; modifier++)
            {
                for (int slot = 0; slot < map.MaxKeysPerModifier; slot++)
                {
                    byte keycode = Marshal.ReadByte(map.Keycodes, modifier * map.MaxKeysPerModifier + slot);
                    if (keycode != 0 && (keycode == first || keycode == second))
                        mask |= 1 << modifier;
                }
            }
            return mask;
        }
        finally
        {
            XFreeModifiermap(mapping);
        }
    }

    private static uint ToKeysym(uint key) => key switch
    {
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5a => key,
        >= 0x60 and <= 0x69 => 0xffb0 + key - 0x60,
        >= 0x6a and <= 0x6f => 0xffaa + key - 0x6a,
        >= 0x70 and <= 0x87 => 0xffbe + key - 0x70,
        0x08 => 0xff08, 0x09 => 0xff09, 0x0c => 0xff0b, 0x0d => 0xff0d,
        0x13 => 0xff13, 0x14 => 0xffe5, 0x1b => 0xff1b, 0x20 => 0x20,
        0x21 => 0xff55, 0x22 => 0xff56, 0x23 => 0xff57, 0x24 => 0xff50,
        >= 0x25 and <= 0x28 => 0xff51 + key - 0x25,
        0x29 => 0xff60, 0x2a or 0x2c => 0xff61, 0x2b => 0xff62, 0x2d => 0xff63,
        0x2e => 0xffff, 0x2f => 0xff6a, 0x5b => 0xffeb, 0x5c => 0xffec,
        0x5d => 0xff67, 0x5f => 0x1008ff2f, 0x90 => 0xff7f, 0x91 => 0xff14,
        0xa0 => 0xffe1, 0xa1 => 0xffe2, 0xa2 => 0xffe3, 0xa3 => 0xffe4,
        0xa4 => 0xffe9, 0xa5 => 0xffea,
        0xa6 => 0x1008ff26, 0xa7 => 0x1008ff27, 0xa8 => 0x1008ff29,
        0xad => 0x1008ff12, 0xae => 0x1008ff11, 0xaf => 0x1008ff13,
        0xb0 => 0x1008ff17, 0xb1 => 0x1008ff16, 0xb2 => 0x1008ff15, 0xb3 => 0x1008ff14,
        0xba => ';', 0xbb => '=', 0xbc => ',', 0xbd => '-', 0xbe => '.',
        0xbf => '/', 0xc0 => '`', 0xdb => '[', 0xdc or 0xe2 => '\\', 0xdd => ']', 0xde => '\'',
        _ => 0
    };

    public void Dispose()
    {
        _timer.Stop();
        xcb_disconnect(_connection); // Closing the owning X client releases all passive grabs.
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ModifierMap
    {
        public int MaxKeysPerModifier;
        public nint Keycodes;
    }

    [DllImport(X11)] private static extern nint XOpenDisplay(nint displayName);
    [DllImport(X11)] private static extern int XCloseDisplay(nint display);
    [DllImport(X11)] private static extern nuint XDefaultRootWindow(nint display);
    [DllImport(X11)] private static extern byte XKeysymToKeycode(nint display, nuint keysym);
    [DllImport(X11)] private static extern nint XGetModifierMapping(nint display);
    [DllImport(X11)] private static extern int XFreeModifiermap(nint modifierMap);
    [DllImport(Xcb)] private static extern nint xcb_connect(nint displayName, out int screenNumber);
    [DllImport(Xcb)] private static extern int xcb_connection_has_error(nint connection);
    [DllImport(Xcb)] private static extern void xcb_disconnect(nint connection);
    [DllImport(Xcb)] private static extern uint xcb_grab_key_checked(nint connection, byte ownerEvents, uint window,
        ushort modifiers, byte keycode, byte pointerMode, byte keyboardMode);
    [DllImport(Xcb)] private static extern nint xcb_request_check(nint connection, uint cookie);
    [DllImport(Xcb)] private static extern nint xcb_poll_for_event(nint connection);
    [DllImport("libc")] private static extern void free(nint pointer);
}
#endif

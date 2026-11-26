#if VPET_AVALONIA
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace VPetLLM.Utils.System;

internal sealed class MacGlobalHotkey : IDisposable
{
    private const string HIToolbox = "/System/Library/Frameworks/Carbon.framework/Frameworks/HIToolbox.framework/HIToolbox";
    private const uint KeyboardEventClass = 0x6b657962; // 'keyb'
    private const uint HotkeyPressedKind = 5;
    private const uint DirectObjectParameter = 0x2d2d2d2d; // '----'
    private const uint HotkeyIdType = 0x686b6964; // 'hkid'
    private const uint Signature = 0x56504c4d; // 'VPLM'
    private const int EventNotHandled = -9874;
    private const uint Exclusive = 1;
    private readonly HotkeyEventHandler _handler;
    private readonly Action _notify;
    private readonly HotkeyId _id;
    private nint _handlerReference;
    private nint _hotkeyReference;

    private MacGlobalHotkey(int id, Action notify)
    {
        _id = new HotkeyId { Signature = Signature, Id = (uint)id };
        _notify = notify;
        _handler = HandleEvent;
    }

    public static MacGlobalHotkey? TryRegister(int id, uint modifiers, uint virtualKey, Action notify)
    {
        int keycode = ToHardwareKey(virtualKey);
        if (keycode < 0)
            return null;

        uint nativeModifiers = 0;
        if ((modifiers & GlobalHotkey.MOD_WIN) != 0) nativeModifiers |= 1u << 8;
        if ((modifiers & GlobalHotkey.MOD_SHIFT) != 0) nativeModifiers |= 1u << 9;
        if ((modifiers & GlobalHotkey.MOD_ALT) != 0) nativeModifiers |= 1u << 11;
        if ((modifiers & GlobalHotkey.MOD_CONTROL) != 0) nativeModifiers |= 1u << 12;

        nint target = GetApplicationEventTarget();
        if (target == 0)
            return null;

        var registration = new MacGlobalHotkey(id, notify);
        var eventType = new EventType { Class = KeyboardEventClass, Kind = HotkeyPressedKind };
        int status = InstallEventHandler(target, registration._handler, 1, in eventType, 0,
            out registration._handlerReference);
        if (status == 0)
        {
            status = RegisterEventHotKey((uint)keycode, nativeModifiers, registration._id, target,
                Exclusive, out registration._hotkeyReference);
            if (status == 0 && registration._hotkeyReference != 0)
                return registration;
        }

        registration.Dispose();
        Logger.Log($"GlobalHotkey: macOS shortcut registration failed (OSStatus {status})");
        return null;
    }

    private int HandleEvent(nint handler, nint evt, nint userData)
    {
        if (GetEventParameter(evt, DirectObjectParameter, HotkeyIdType, 0, 8, 0, out var id) != 0 ||
            id.Signature != _id.Signature || id.Id != _id.Id)
            return EventNotHandled;

        Dispatcher.UIThread.Post(() =>
        {
            if (_hotkeyReference != 0)
                _notify();
        });
        return 0;
    }

    public void Dispose()
    {
        if (_hotkeyReference != 0)
        {
            UnregisterEventHotKey(_hotkeyReference);
            _hotkeyReference = 0;
        }
        if (_handlerReference != 0)
        {
            RemoveEventHandler(_handlerReference);
            _handlerReference = 0;
        }
    }

    // Carbon registers hardware key positions. These are the standard ANSI virtual key positions.
    private static int ToHardwareKey(uint key) => key switch
    {
        0x08 => 0x33, 0x09 => 0x30, 0x0d => 0x24, 0x14 => 0x39, 0x1b => 0x35, 0x20 => 0x31,
        0x21 => 0x74, 0x22 => 0x79, 0x23 => 0x77, 0x24 => 0x73, 0x25 => 0x7b,
        0x26 => 0x7e, 0x27 => 0x7c, 0x28 => 0x7d, 0x2d or 0x2f => 0x72, 0x2e => 0x75,
        0x30 => 0x1d, 0x31 => 0x12, 0x32 => 0x13, 0x33 => 0x14, 0x34 => 0x15,
        0x35 => 0x17, 0x36 => 0x16, 0x37 => 0x1a, 0x38 => 0x1c, 0x39 => 0x19,
        0x41 => 0x00, 0x42 => 0x0b, 0x43 => 0x08, 0x44 => 0x02, 0x45 => 0x0e,
        0x46 => 0x03, 0x47 => 0x05, 0x48 => 0x04, 0x49 => 0x22, 0x4a => 0x26,
        0x4b => 0x28, 0x4c => 0x25, 0x4d => 0x2e, 0x4e => 0x2d, 0x4f => 0x1f,
        0x50 => 0x23, 0x51 => 0x0c, 0x52 => 0x0f, 0x53 => 0x01, 0x54 => 0x11,
        0x55 => 0x20, 0x56 => 0x09, 0x57 => 0x0d, 0x58 => 0x07, 0x59 => 0x10, 0x5a => 0x06,
        0x60 => 0x52, 0x61 => 0x53, 0x62 => 0x54, 0x63 => 0x55, 0x64 => 0x56,
        0x65 => 0x57, 0x66 => 0x58, 0x67 => 0x59, 0x68 => 0x5b, 0x69 => 0x5c,
        0x6a => 0x43, 0x6b => 0x45, 0x6d => 0x4e, 0x6e => 0x41, 0x6f => 0x4b,
        0x70 => 0x7a, 0x71 => 0x78, 0x72 => 0x63, 0x73 => 0x76, 0x74 => 0x60,
        0x75 => 0x61, 0x76 => 0x62, 0x77 => 0x64, 0x78 => 0x65, 0x79 => 0x6d,
        0x7a => 0x67, 0x7b => 0x6f, 0x7c => 0x69, 0x7d => 0x6b, 0x7e => 0x71,
        0x7f => 0x6a, 0x80 => 0x40, 0x81 => 0x4f, 0x82 => 0x50, 0x83 => 0x5a,
        0xba => 0x29, 0xbb => 0x18, 0xbc => 0x2b, 0xbd => 0x1b, 0xbe => 0x2f,
        0xbf => 0x2c, 0xc0 => 0x32, 0xdb => 0x21, 0xdc => 0x2a, 0xdd => 0x1e,
        0xde => 0x27, 0xe2 => 0x0a,
        _ => -1
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct EventType { public uint Class; public uint Kind; }

    [StructLayout(LayoutKind.Sequential)]
    private struct HotkeyId { public uint Signature; public uint Id; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int HotkeyEventHandler(nint handler, nint evt, nint userData);

    [DllImport(HIToolbox)] private static extern nint GetApplicationEventTarget();
    [DllImport(HIToolbox)] private static extern int InstallEventHandler(nint target, HotkeyEventHandler handler,
        uint count, in EventType type, nint userData, out nint handlerReference);
    [DllImport(HIToolbox)] private static extern int RemoveEventHandler(nint handlerReference);
    [DllImport(HIToolbox)] private static extern int RegisterEventHotKey(uint key, uint modifiers, HotkeyId id,
        nint target, uint options, out nint hotkeyReference);
    [DllImport(HIToolbox)] private static extern int UnregisterEventHotKey(nint hotkeyReference);
    [DllImport(HIToolbox)] private static extern int GetEventParameter(nint evt, uint name, uint desiredType,
        nint actualType, uint bufferSize, nint actualSize, out HotkeyId data);
}
#endif

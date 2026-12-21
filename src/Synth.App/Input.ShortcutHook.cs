using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Synth.Core;

namespace Synth.Input;

internal enum Gesture
{
    Tap,
    Hold,
    Release,
    Cancel,
    Interruption,
    ScreenshotFinish
}

internal enum DockNavKey
{
    Digit1, Digit2, Digit3, Digit4, Digit5, Digit6, Digit7, Digit8, Digit9,
    Up, Down, Left, Right, TabNext, TabPrev, Confirm, Cancel
}

internal sealed class ShortcutHook : IDisposable
{
    private readonly Control _dispatch;
    private readonly Action<Gesture, nint> _signal;
    private readonly Action<DockNavKey> _dockNav;
    private readonly Callback _callback;
    private readonly System.Windows.Forms.Timer _threshold = new() { Interval = ShortcutCatalog.DefaultHoldThresholdMs };

    private nint _hook;
    private nint _target;
    private int _pending;
    private bool _held;
    private bool _altGrDown;
    private bool _screenshotListening;
    private bool _screenshotEnterDown;
    private int _holdThresholdMs = ShortcutCatalog.DefaultHoldThresholdMs;

    public Trigger Key { get; set; } = Trigger.RightShift;
    public bool EnableSingleKey { get; set; }
    public int CancelVirtualKey { get; set; } = 0x1B; // Esc
    public bool Enabled { get; set; } = true;
    public bool VoiceRecordingActive { get; set; }
    public bool ModeDockListening { get; set; }

    public int HoldThresholdMs
    {
        get => _holdThresholdMs;
        set
        {
            _holdThresholdMs = Math.Clamp(value, ShortcutCatalog.MinHoldThresholdMs, ShortcutCatalog.MaxHoldThresholdMs);
            _threshold.Interval = _holdThresholdMs;
        }
    }

    public bool ScreenshotListening
    {
        get => _screenshotListening;
        set
        {
            if (_screenshotListening == value) return;
            _screenshotListening = value;
            _screenshotEnterDown = false;
            Clear();
        }
    }

    public ShortcutHook(
        Control control,
        Trigger key,
        Action<Gesture, nint> handler,
        Action<DockNavKey> dockNav)
    {
        _dispatch = control;
        _signal = handler;
        _dockNav = dockNav;
        Key = key;
        _callback = Receive;
        _threshold.Tick += (_, _) =>
        {
            _threshold.Stop();
            if (_pending != 0 && Down(_pending) && Enabled && EnableSingleKey)
            {
                _held = true;
                Post(Gesture.Hold);
            }
        };
        Install();
    }

    public void Install()
    {
        Clear();
        if (_hook != 0) UnhookWindowsHookEx(_hook);
        _hook = SetWindowsHookExW(13, _callback, GetModuleHandleW(null), 0);
        if (_hook == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private void Post(Gesture gesture)
    {
        var window = _target;
        if (_dispatch.IsDisposed) return;
        _dispatch.BeginInvoke(() =>
        {
            if (Enabled) _signal(gesture, window);
        });
    }

    private void PostDockNav(DockNavKey navKey)
    {
        if (_dispatch.IsDisposed) return;
        _dispatch.BeginInvoke(() =>
        {
            if (Enabled && ModeDockListening) _dockNav(navKey);
        });
    }

    private void Clear()
    {
        _pending = 0;
        _held = false;
        _threshold.Stop();
    }

    private nint Receive(int code, nint message, nint data)
    {
        if (code < 0) return CallNextHookEx(0, code, message, data);

        int flags = Marshal.ReadInt32(data, 8);
        bool injected = (flags & 0x10) != 0;
        if (injected) return CallNextHookEx(0, code, message, data);

        int key = Marshal.ReadInt32(data);
        int scan = Marshal.ReadInt32(data, 4);
        bool down = message == 0x100 || message == 0x104;

        // Track AltGr (Right Alt, often preceded by synthetic LCtrl with scanCode 0x21D / flags LLKHF_EXTENDED)
        if (key == 0xA5)
        {
            _altGrDown = down;
        }
        bool isAltGrCombo = _altGrDown && (key == 0xA2 || Down(0xA2));
        if (isAltGrCombo && key != 0xA5 && key != 0xA2 && scan != 0x21D)
        {
            // User is typing an international AltGr character; never interpret as a shortcut or interruption.
            return CallNextHookEx(0, code, message, data);
        }

        // Handle keyboard navigation when the Mode Dock is actively open for keyboard selection.
        if (ModeDockListening && down && !Down(0x11) && !Down(0x12) && !Down(0x5B) && !Down(0x5C))
        {
            DockNavKey? nav = key switch
            {
                0x31 or 0x61 => DockNavKey.Digit1,
                0x32 or 0x62 => DockNavKey.Digit2,
                0x33 or 0x63 => DockNavKey.Digit3,
                0x34 or 0x64 => DockNavKey.Digit4,
                0x35 or 0x65 => DockNavKey.Digit5,
                0x36 or 0x66 => DockNavKey.Digit6,
                0x37 or 0x67 => DockNavKey.Digit7,
                0x38 or 0x68 => DockNavKey.Digit8,
                0x39 or 0x69 => DockNavKey.Digit9,
                0x26 => DockNavKey.Up,
                0x28 => DockNavKey.Down,
                0x25 => DockNavKey.Left,
                0x27 => DockNavKey.Right,
                0x09 => Down(0x10) ? DockNavKey.TabPrev : DockNavKey.TabNext,
                0x0D => DockNavKey.Confirm,
                0x1B => DockNavKey.Cancel,
                _ => null
            };
            if (nav is DockNavKey dockKey)
            {
                PostDockNav(dockKey);
                return 1;
            }
        }

        // Screenshot voice recording: Enter confirms, Cancel/Esc cancels. Standalone Left Shift is removed.
        if (_screenshotListening)
        {
            if (down && key == CancelVirtualKey)
            {
                Post(Gesture.Cancel);
                return CallNextHookEx(0, code, message, data);
            }
            if (key == 0x0D) // Enter
            {
                if (!down) _screenshotEnterDown = false;
                else if (!_screenshotEnterDown && !Down(0x10) && !Down(0x11) && !Down(0x12) && !Down(0x5B) && !Down(0x5C))
                {
                    _screenshotEnterDown = true;
                    Post(Gesture.ScreenshotFinish);
                }
            }
            return CallNextHookEx(0, code, message, data);
        }

        if (!Enabled) return CallNextHookEx(0, code, message, data);

        // Global cancel key (Esc by default)
        if (down && key == CancelVirtualKey && !Down(0x11) && !Down(0x12) && !Down(0x5B) && !Down(0x5C))
        {
            if (!_held) Clear();
            Post(Gesture.Cancel);
            return CallNextHookEx(0, code, message, data);
        }

        // Optional single-key dictation (disabled by default in Standard/Minimal presets)
        if (!EnableSingleKey) return CallNextHookEx(0, code, message, data);

        // Suppress autorepeat for the pending single key
        if (down && _pending == key)
            return CallNextHookEx(0, code, message, data);

        if (down && _pending != 0 && _pending != key)
        {
            // Another key pressed while holding the single key: allow normal typing/shortcuts.
            if (_held) Post(Gesture.Interruption);
            Clear();
        }
        else if (down && _pending == 0 && key == (int)Key)
        {
            bool otherMod = Down(0x5B) || Down(0x5C) || Down(0x11);
            bool conflictAlt = key is not (0xA4 or 0xA5) && Down(0x12);
            bool conflictShift = key is not (0xA0 or 0xA1) && Down(0x10);
            if (!otherMod && !conflictAlt && !conflictShift)
            {
                _target = GetForegroundWindow();
                _pending = key;
                _threshold.Stop();
                _threshold.Start();
            }
        }
        else if (!down && _pending == key)
        {
            Post(_held ? Gesture.Release : Gesture.Tap);
            Clear();
        }

        return CallNextHookEx(0, code, message, data);
    }

    public void Dispose()
    {
        Enabled = false;
        ModeDockListening = false;
        if (_hook != 0)
        {
            UnhookWindowsHookEx(_hook);
            _hook = 0;
        }
        _threshold.Dispose();
    }

    public static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private delegate nint Callback(int code, nint message, nint data);

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("kernel32.dll")] private static extern nint GetModuleHandleW(string? module);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int type, Callback callback, nint module, int thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
}

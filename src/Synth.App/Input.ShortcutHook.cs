using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Synth.Core;

namespace Synth.Input;

internal enum Gesture { Tap, Hold, Release, Cancel, Voice, Interruption, ModeDock, ScreenshotFinish }

internal sealed class ShortcutHook : IDisposable
{
    readonly Control dispatch;
    readonly Action<Gesture, nint> signal;
    readonly Callback callback;
    readonly System.Windows.Forms.Timer threshold = new() { Interval = 300 };
    nint hook, target;
    int pending;
    bool held;
    bool screenshotListening, screenshotShiftDown;
    Gesture? chord;
    public Trigger Key { get; set; }
    public ModeDockShortcut DockKey { get; set; } = ModeDockShortcut.RightCtrlRightShift;
    public bool Enabled { get; set; } = true;
    public bool InVoice { get; set; }
    public bool ScreenshotListening
    {
        get => screenshotListening;
        set
        {
            if (screenshotListening == value) return;
            screenshotListening = value;
            screenshotShiftDown = false;
            Clear();
        }
    }

    public ShortcutHook(Control control, Trigger key, Action<Gesture, nint> handler)
    {
        dispatch = control;
        signal = handler;
        Key = key;
        callback = Receive;
        threshold.Tick += (_, _) =>
        {
            threshold.Stop();
            if (pending != 0 && Down(pending) && Enabled)
            {
                held = true;
                Post(chord ?? Gesture.Hold);
            }
        };
        Install();
    }

    public void Install()
    {
        Clear();
        if (hook != 0) UnhookWindowsHookEx(hook);
        hook = SetWindowsHookExW(13, callback, GetModuleHandleW(null), 0);
        if (hook == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    void Post(Gesture gesture)
    {
        var window = target;
        dispatch.BeginInvoke(() => { if (Enabled) signal(gesture, window); });
    }

    void Clear()
    {
        pending = 0;
        held = false;
        chord = null;
        threshold.Stop();
    }

    nint Receive(int code, nint message, nint data)
    {
        if (code >= 0 && Enabled && (Marshal.ReadInt32(data, 8) & 0x10) == 0)
        {
            int key = Marshal.ReadInt32(data);
            bool down = message == 0x100 || message == 0x104;
            if (ScreenshotListening)
            {
                if (down && key == 0x1B) Post(Gesture.Cancel);
                if (key == 0xA0)
                {
                    if (!down) screenshotShiftDown = false;
                    else if (!screenshotShiftDown && !Down(0x11) && !Down(0x12) && !Down(0x5B) && !Down(0x5C))
                    {
                        screenshotShiftDown = true;
                        Post(Gesture.ScreenshotFinish);
                    }
                }
                return CallNextHookEx(0, code, message, data);
            }
            if (down && key == 0x1B)
            {
                // Gemini ignores Esc. Keep tracking key-up for a held recording.
                if (!held) Clear();
                Post(Gesture.Cancel);
            }
            else if (down && (key == 0xA3 || DockKey == ModeDockShortcut.AnyCtrlShift && key == 0xA2) &&
                     (pending == 0xA1 || DockKey == ModeDockShortcut.AnyCtrlShift && pending == 0xA0) && !held &&
                     (DockKey == ModeDockShortcut.AnyCtrlShift || !Down(0xA2)))
            {
                // Shift arrived first, before it became a held dictation.
                threshold.Stop();
                chord = Gesture.ModeDock;
            }
            else if (down && pending != 0 && pending != key)
            {
                // Let normal Shift/Alt combinations pass through, including slow typing.
                if (held && chord == null) Post(Gesture.Interruption);
                Clear();
            }
            else if (down && pending == 0)
            {
                bool ctrl = Down(0x11);
                bool dock = DockKey == ModeDockShortcut.AnyCtrlShift
                    ? (key == 0xA0 || key == 0xA1) && ctrl
                    : key == 0xA1 && Down(0xA3) && !Down(0xA2);
                bool voice = key == 0xA1 && !dock && (ctrl || InVoice);
                bool other = Down(0x5B) || Down(0x5C) || Down(0x12) || Down(0x10);
                if ((!other || dock && !Down(0x12) && !Down(0x5B) && !Down(0x5C)) &&
                    (dock || voice || (key == (int)Key && !ctrl) || DockKey == ModeDockShortcut.AnyCtrlShift && key == 0xA0 && !ctrl))
                {
                    target = GetForegroundWindow();
                    pending = key;
                    chord = dock ? Gesture.ModeDock : voice ? Gesture.Voice : null;
                    // Wait for release so Ctrl+Shift+another key cancels the dock shortcut.
                    if (!dock && (key == (int)Key || voice)) threshold.Start();
                }
            }
            else if (!down && pending == key)
            {
                if (chord is Gesture action) { if (!held) Post(action); }
                else if (key == (int)Key) Post(held ? Gesture.Release : Gesture.Tap);
                Clear();
            }
        }
        return CallNextHookEx(0, code, message, data);
    }

    public void Dispose()
    {
        Enabled = false;
        if (hook != 0) UnhookWindowsHookEx(hook);
        threshold.Dispose();
    }

    public static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;
    delegate nint Callback(int code, nint message, nint data);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("kernel32.dll")] static extern nint GetModuleHandleW(string? module);
    [DllImport("user32.dll", SetLastError = true)]
    static extern nint SetWindowsHookExW(int type, Callback callback, nint module, int thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
}


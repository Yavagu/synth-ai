using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Synth.Capture;

/// <summary>Registers a single global chord on the owning WPF dispatcher.</summary>
public sealed class HoldHotkey : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint Alt = 1, Control = 2, Shift = 4, Windows = 8, NoRepeat = 0x4000;
    private readonly HwndSource _source;
    private readonly DispatcherTimer _releaseTimer;
    private int _id;
    private Chord _chord;
    private bool _held;
    private bool _disposed;

    private readonly record struct Chord(uint Modifiers, int VirtualKey);

    public event Action? Pressed;
    public event Action? Released;

    public HoldHotkey()
    {
        // A message-only window survives main window hide, minimize and recreation.
        _source = new HwndSource(new HwndSourceParameters("Synth.Hotkey")
        {
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
            WindowStyle = 0,
            Width = 0,
            Height = 0
        });
        _source.AddHook(WindowMessage);
        // Windows has no WM_HOTKEY equivalent for release. Check only the registered
        // keys and only while the user is holding the shortcut.
        _releaseTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _releaseTimer.Tick += CheckRelease;
    }

    public void Register(string gesture)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _source.Dispatcher.VerifyAccess();
        var next = Parse(gesture);
        if (_id != 0 && next == _chord) return;

        // Reserve first. A conflict must leave the previous shortcut working.
        int nextId = _id == 1 ? 2 : 1;
        if (!RegisterHotKey(_source.Handle, nextId, next.Modifiers | NoRepeat, (uint)next.VirtualKey))
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            throw new InvalidOperationException(
                $"Windows couldnâ€™t register {gesture}. It may be reserved or already in use. Try a different shortcut.", error);
        }

        if (_id != 0 && !UnregisterHotKey(_source.Handle, _id))
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            UnregisterHotKey(_source.Handle, nextId);
            throw new InvalidOperationException("Windows couldnâ€™t release the previous shortcut.", error);
        }
        _id = nextId;
        _chord = next;
        EndHold();
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmHotkey || _disposed || _id == 0 || wParam != _id)
            return IntPtr.Zero;

        handled = true;
        long keys = lParam.ToInt64();
        if (_held || ((keys >> 16) & 0xffff) != _chord.VirtualKey || (keys & 0xf) != _chord.Modifiers)
            return IntPtr.Zero;

        _held = true;
        _releaseTimer.Start();
        Pressed?.Invoke();
        return IntPtr.Zero;
    }

    private static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    private void CheckRelease(object? sender, EventArgs e)
    {
        uint mods = _chord.Modifiers;
        if (!Down(_chord.VirtualKey)
            || ((mods & Control) != 0 && !Down(0x11))
            || ((mods & Shift) != 0 && !Down(0x10))
            || ((mods & Alt) != 0 && !Down(0x12))
            || ((mods & Windows) != 0 && !Down(0x5B) && !Down(0x5C)))
            EndHold();
    }

    private void EndHold()
    {
        if (!_held) return;
        _held = false;
        _releaseTimer.Stop();
        Released?.Invoke();
    }

    private static Chord Parse(string gesture)
    {
        const string help = "Enter one key with optional modifiers, for example Ctrl+Shift+Space.";
        if (string.IsNullOrWhiteSpace(gesture)) throw new ArgumentException(help);
        uint modifiers = 0;
        int vk = 0;
        foreach (string part in gesture.Split('+', StringSplitOptions.TrimEntries))
        {
            string name = part.ToUpperInvariant();
            uint modifier = name switch
            {
                "CTRL" or "CONTROL" => Control,
                "SHIFT" => Shift,
                "ALT" => Alt,
                "WIN" or "WINDOWS" or "META" => Windows,
                _ => 0u
            };
            if (modifier != 0)
            {
                if ((modifiers & modifier) != 0) throw new ArgumentException(help);
                modifiers |= modifier;
                continue;
            }

            if (vk != 0 || part.Length == 0) throw new ArgumentException(help);
            if (part.Length == 1 && char.IsAsciiDigit(part[0]))
            {
                vk = part[0];
                continue;
            }
            name = name switch
            {
                "SPACEBAR" => "SPACE",
                "ESC" => "ESCAPE",
                "DEL" => "DELETE",
                "INS" => "INSERT",
                "BACKSPACE" => "BACK",
                "PGUP" => "PAGEUP",
                "PGDN" => "PAGEDOWN",
                "PLUS" => "OEMPLUS",
                "MINUS" or "-" => "OEMMINUS",
                "COMMA" or "," => "OEMCOMMA",
                "PERIOD" or "." => "OEMPERIOD",
                _ => name
            };
            if (!char.IsAsciiLetter(name[0]) || name.Contains(',')
                || !Enum.TryParse(name, true, out Key key) || !Enum.IsDefined(key))
                throw new ArgumentException(help);
            vk = KeyInterop.VirtualKeyFromKey(key);
            if (vk is 0 or 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5))
                throw new ArgumentException(help);
        }
        if (vk == 0) throw new ArgumentException(help);
        return new Chord(modifiers, vk);
    }

    public void Unregister()
    {
        if (_disposed || _id == 0) return;
        _source.Dispatcher.VerifyAccess();
        UnregisterHotKey(_source.Handle, _id);
        _id = 0;
        _held = false;
        _releaseTimer.Stop();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _source.Dispatcher.VerifyAccess();
        _disposed = true;
        _held = false;
        _releaseTimer.Stop();
        _releaseTimer.Tick -= CheckRelease;
        if (_id != 0) UnregisterHotKey(_source.Handle, _id);
        _source.RemoveHook(WindowMessage);
        _source.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}


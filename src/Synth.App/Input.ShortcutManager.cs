using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Threading;
using Synth.Core;

namespace Synth.Input;

internal readonly record struct ShortcutEvent(
    ShortcutAction Action,
    nint ForegroundWindow,
    bool IsRepeat = false,
    bool IncludeImage = false);

/// <summary>
/// Centralized global shortcut registration, tap/hold gesture detection, AltGr awareness,
/// conflict reporting, and global pause control.
/// </summary>
internal sealed class ShortcutManager : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint NoRepeat = 0x4000;

    private readonly HwndSource _source;
    private readonly DispatcherTimer _releaseTimer;
    private readonly ShortcutHook _hook;
    private readonly Dictionary<int, (ShortcutAction Action, ParsedShortcut Chord)> _registeredById = [];
    private readonly Dictionary<ShortcutAction, int> _idByAction = [];

    private int _nextId = 1;
    private ShortcutAction? _activeAction;
    private ParsedShortcut? _activeChord;
    private long _pressedAtMs;
    private bool _holdPromoted;
    private bool _paused;
    private bool _disposed;
    private int _holdThresholdMs = ShortcutCatalog.DefaultHoldThresholdMs;

    public event Action<ShortcutEvent>? ChordPressed;
    public event Action<ShortcutAction>? ChordHoldPromoted;
    public event Action<ShortcutAction, bool>? ChordReleased; // bool finished (true = hold release, false = tap)
    public event Action<Gesture, nint>? HookGesture;
    public event Action<DockNavKey>? DockNavigationKey;

    public bool IsPaused => _paused;
    public int RegisteredCount => _registeredById.Count;

    public bool Enabled
    {
        get => _hook.Enabled;
        set => _hook.Enabled = value && !_paused;
    }

    public bool ScreenshotListening
    {
        get => _hook.ScreenshotListening;
        set => _hook.ScreenshotListening = value;
    }

    public bool ModeDockListening
    {
        get => _hook.ModeDockListening;
        set => _hook.ModeDockListening = value;
    }

    public bool VoiceRecordingActive
    {
        get => _hook.VoiceRecordingActive;
        set => _hook.VoiceRecordingActive = value;
    }

    public ShortcutManager(Control dispatch)
    {
        _source = new HwndSource(new HwndSourceParameters("Synth.Shortcuts")
        {
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
            WindowStyle = 0,
            Width = 0,
            Height = 0
        });
        _source.AddHook(WindowMessage);

        _releaseTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _releaseTimer.Tick += CheckActiveChord;

        _hook = new ShortcutHook(
            dispatch,
            Trigger.RightShift,
            (g, hwnd) => HookGesture?.Invoke(g, hwnd),
            nav => DockNavigationKey?.Invoke(nav));
    }

    public List<string> ApplyPreferences(Preferences prefs, bool paused)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _source.Dispatcher.VerifyAccess();

        _paused = paused;
        _holdThresholdMs = Math.Clamp(prefs.HoldThresholdMs, ShortcutCatalog.MinHoldThresholdMs, ShortcutCatalog.MaxHoldThresholdMs);
        _hook.HoldThresholdMs = _holdThresholdMs;
        _hook.Key = prefs.VoicelineKey;
        _hook.EnableSingleKey = prefs.EnableSingleKeyDictation;
        _hook.CancelVirtualKey = ShortcutCatalog.TryParse(prefs.CancelHotkey, out var cancelParsed, out _)
            ? cancelParsed.VirtualKey
            : 0x1B;
        _hook.Enabled = !paused;

        UnregisterAllChords();
        EndActiveHold();

        if (paused) return [];

        var errors = new List<string>();
        var usedChords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var def in ShortcutCatalog.Definitions)
        {
            if (!def.GlobalChord) continue;
            string raw = ShortcutCatalog.GetBinding(prefs, def.Action);
            if (string.IsNullOrWhiteSpace(raw)) continue;

            if (!ShortcutCatalog.TryParse(raw, out var parsed, out var parseError))
            {
                errors.Add($"{def.Label}: {parseError}");
                continue;
            }

            if (!usedChords.Add(parsed.Canonical))
            {
                errors.Add($"{def.Label}: {parsed.Canonical} conflicts with another Synth shortcut.");
                continue;
            }

            int id = _nextId++;
            if (!RegisterHotKey(_source.Handle, id, parsed.Modifiers | NoRepeat, (uint)parsed.VirtualKey))
            {
                var winError = new Win32Exception(Marshal.GetLastWin32Error());
                errors.Add($"{def.Label} ({parsed.Canonical}): already in use or reserved by Windows ({winError.Message}).");
                continue;
            }

            _registeredById[id] = (def.Action, parsed);
            _idByAction[def.Action] = id;
        }

        return errors;
    }

    public bool IsActionRegistered(ShortcutAction action) => _idByAction.ContainsKey(action);

    public void UnregisterAllChords()
    {
        if (_disposed) return;
        foreach (int id in _registeredById.Keys)
            UnregisterHotKey(_source.Handle, id);
        _registeredById.Clear();
        _idByAction.Clear();
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmHotkey || _disposed || _paused)
            return IntPtr.Zero;

        int id = wParam.ToInt32();
        if (!_registeredById.TryGetValue(id, out var entry))
            return IntPtr.Zero;

        handled = true;

        // Capture foreground window synchronously before any UI appears.
        nint foreground = GetForegroundWindow();
        long keys = lParam.ToInt64();
        int vk = (int)((keys >> 16) & 0xFFFF);
        uint mods = (uint)(keys & 0xF);
        if (vk != entry.Chord.VirtualKey || mods != entry.Chord.Modifiers)
            return IntPtr.Zero;

        // Ignore overlapping presses of the same chord while already tracking its physical hold.
        if (_activeAction == entry.Action)
            return IntPtr.Zero;

        bool isVoiceAction = entry.Action is ShortcutAction.Dictate
            or ShortcutAction.AskNoScreenshot
            or ShortcutAction.AskWithScreenshot;

        bool includeImage = entry.Action == ShortcutAction.AskWithScreenshot;

        if (isVoiceAction)
        {
            _activeAction = entry.Action;
            _activeChord = entry.Chord;
            _pressedAtMs = Environment.TickCount64;
            _holdPromoted = false;
            _releaseTimer.Start();
        }

        ChordPressed?.Invoke(new ShortcutEvent(entry.Action, foreground, IsRepeat: false, IncludeImage: includeImage));
        return IntPtr.Zero;
    }

    private void CheckActiveChord(object? sender, EventArgs e)
    {
        if (_activeChord is not { } chord || _activeAction is not { } action)
        {
            EndActiveHold();
            return;
        }

        long elapsed = Environment.TickCount64 - _pressedAtMs;
        bool stillDown = IsChordPhysicallyDown(chord);

        if (!stillDown)
        {
            bool wasHold = _holdPromoted || elapsed >= _holdThresholdMs;
            _activeAction = null;
            _activeChord = null;
            _holdPromoted = false;
            _releaseTimer.Stop();
            ChordReleased?.Invoke(action, wasHold);
            return;
        }

        if (!_holdPromoted && elapsed >= _holdThresholdMs)
        {
            _holdPromoted = true;
            ChordHoldPromoted?.Invoke(action);
        }
    }

    private static bool IsChordPhysicallyDown(ParsedShortcut chord)
    {
        if (!ShortcutHook.Down(chord.VirtualKey)) return false;
        uint mods = chord.Modifiers;
        if ((mods & ParsedShortcut.Control) != 0 && !ShortcutHook.Down(0x11)) return false;
        if ((mods & ParsedShortcut.Shift) != 0 && !ShortcutHook.Down(0x10)) return false;
        if ((mods & ParsedShortcut.Alt) != 0 && !ShortcutHook.Down(0x12)) return false;
        if ((mods & ParsedShortcut.Windows) != 0 && !ShortcutHook.Down(0x5B) && !ShortcutHook.Down(0x5C)) return false;
        return true;
    }

    private void EndActiveHold()
    {
        _activeAction = null;
        _activeChord = null;
        _holdPromoted = false;
        _releaseTimer.Stop();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _source.Dispatcher.VerifyAccess();
        _disposed = true;
        EndActiveHold();
        _releaseTimer.Tick -= CheckActiveChord;
        foreach (int id in _registeredById.Keys)
            UnregisterHotKey(_source.Handle, id);
        _registeredById.Clear();
        _idByAction.Clear();
        _hook.Dispose();
        _source.RemoveHook(WindowMessage);
        _source.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}

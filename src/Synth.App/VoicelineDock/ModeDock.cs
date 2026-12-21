using System.Drawing;
using System.Windows.Forms;
using Synth.Core;
using Synth.Input;

namespace Synth.VoicelineDock;

internal sealed class ModeDock : Form
{
    readonly Func<Preferences> preferences;
    Preferences prefs => preferences();
    readonly Action<int> activate;
    readonly Action dismiss;
    readonly ToolTip tooltip = new() { ShowAlways = true };
    DockSurface? surface;
    ModeRow[] rows = [];
    bool expertise, canSwitch;
    int hover = None, pressed = None;
    int focusedIndex = None;
    const int None = -1, Back = -2, CloseDock = -3;
    public bool IsKeyboardActive { get; private set; }
    float ScaleFactor => DeviceDpi / 96f;
    int Pixels(int logical) => (int)Math.Round(logical * ScaleFactor);

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x80 | 0x80000; // NOACTIVATE | TOOLWINDOW | LAYERED
            return cp;
        }
    }

    public ModeDock(Func<Preferences> getPreferences, Action<int> switchMode, Action hide)
    {
        preferences = getPreferences;
        activate = switchMode;
        dismiss = hide;
        Text = "Voiceline AI Pipe";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        DpiChanged += (_, _) => Reposition();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0021) // WM_MOUSEACTIVATE
        {
            m.Result = 3; // MA_NOACTIVATE, keep the target text field focused.
            return;
        }
        base.WndProc(ref m);
        if (m.Msg is 0x007E or 0x001A) Reposition(); // Display or work area changed.
    }

    void Reposition()
    {
        if (Visible && !IsDisposed)
            BeginInvoke(() => { if (Visible && !IsDisposed) LayoutDock(); });
    }

    public void Display(bool show, bool enabled)
    {
        if (!show)
        {
            expertise = false;
            IsKeyboardActive = false;
            focusedIndex = None;
            if (Visible) Hide();
            return;
        }
        canSwitch = enabled;
        _ = Handle;
        LayoutDock();
        if (!Visible) Show();
    }

    public void BeginKeyboardNavigation()
    {
        if (!Visible || rows.Length == 0) return;
        IsKeyboardActive = true;
        int active = Array.FindIndex(rows, r => r.Active);
        focusedIndex = active >= 0 ? active : 0;
        Draw();
    }

    public void EndKeyboardNavigation()
    {
        if (!IsKeyboardActive) return;
        IsKeyboardActive = false;
        focusedIndex = None;
        if (Visible && !IsDisposed) Draw();
    }

    /// <summary>Handles Esc for one-layer dismissal: Expertise → main list → close dock.</summary>
    public bool HandleEscapeLayer()
    {
        if (!Visible) return false;
        if (expertise)
        {
            expertise = false;
            LayoutDock();
            if (IsKeyboardActive && rows.Length > 0)
            {
                focusedIndex = Math.Clamp(focusedIndex, 0, rows.Length - 1);
                Draw();
            }
            return true;
        }
        IsKeyboardActive = false;
        focusedIndex = None;
        dismiss();
        return true;
    }

    public bool HandleNavigationKey(DockNavKey navKey)
    {
        if (!Visible || rows.Length == 0) return false;

        int digit = navKey switch
        {
            DockNavKey.Digit1 => 0,
            DockNavKey.Digit2 => 1,
            DockNavKey.Digit3 => 2,
            DockNavKey.Digit4 => 3,
            DockNavKey.Digit5 => 4,
            DockNavKey.Digit6 => 5,
            DockNavKey.Digit7 => 6,
            DockNavKey.Digit8 => 7,
            DockNavKey.Digit9 => 8,
            _ => -1
        };
        if (digit >= 0)
        {
            if (digit < rows.Length) SelectRow(digit);
            return true;
        }

        switch (navKey)
        {
            case DockNavKey.Up or DockNavKey.Left or DockNavKey.TabPrev:
                focusedIndex = focusedIndex < 0 ? rows.Length - 1 : (focusedIndex - 1 + rows.Length) % rows.Length;
                Draw();
                return true;
            case DockNavKey.Down or DockNavKey.Right or DockNavKey.TabNext:
                focusedIndex = focusedIndex < 0 ? 0 : (focusedIndex + 1) % rows.Length;
                Draw();
                return true;
            case DockNavKey.Confirm:
                if (focusedIndex >= 0 && focusedIndex < rows.Length)
                    SelectRow(focusedIndex);
                return true;
            case DockNavKey.Cancel:
                return HandleEscapeLayer();
            default:
                return false;
        }
    }

    private void SelectRow(int index)
    {
        if (!Clickable(index)) return;
        if (rows[index].Mode == null)
        {
            expertise = true;
            LayoutDock();
            focusedIndex = rows.Length > 0 ? 0 : None;
            Draw();
            return;
        }
        expertise = false;
        IsKeyboardActive = false;
        focusedIndex = None;
        activate(rows[index].Mode!.Value);
    }

    void LayoutDock()
    {
        int mode = prefs.PipeMode;
        bool expertActive = mode >= 0 && mode != Preferences.Hinglish;
        rows = expertise
            ? prefs.SlotOrder().Skip(1).Select(i =>
                new ModeRow(prefs.SlotName(i), "", i, mode == i)).ToArray()
            : [
                new("Normal mode", "Direct dictation", Preferences.Off, mode == Preferences.Off),
                new("Hinglish mode", Preferences.Hinglish < prefs.Slots.Length ? prefs.SlotName(Preferences.Hinglish) : "Preset unavailable",
                    Preferences.Hinglish < prefs.Slots.Length ? Preferences.Hinglish : null, mode == Preferences.Hinglish),
                new("Expertise mode", expertActive ? prefs.SlotName(mode) : "More presets", null, expertActive)
            ];
        AccessibleName = expertise ? "AI Pipe, Expertise" : "AI Pipe, Dictation modes";
        var layout = new ModeLayout(expertise, rows.Length);
        var size = new Size(Pixels(layout.Width), Pixels(layout.Height));
        ClientSize = size;
        if (surface?.Size != size)
        {
            surface?.Dispose();
            surface = new DockSurface(size);
        }
        var area = (Visible ? Screen.FromControl(this) : Screen.FromPoint(Cursor.Position)).WorkingArea;
        Location = new Point(Math.Max(area.Left, area.Right - Width - Pixels(4)),
            area.Top + Math.Max(0, (area.Height - Height) / 2));
        pressed = None;
        SetHover(HitTest(PointToClient(Cursor.Position)));
        Draw();
    }

    void Draw()
    {
        var layout = new ModeLayout(expertise, rows.Length);
        int highlight = hover != None ? hover : (IsKeyboardActive ? focusedIndex : None);
        surface!.Present(Handle, Location, bitmap => ModeArtwork.Draw(bitmap, ScaleFactor, layout,
            rows, canSwitch, highlight, hover == Back, hover == CloseDock, IsKeyboardActive ? focusedIndex : None));
    }

    int HitTest(Point point)
    {
        var p = new PointF(point.X / ScaleFactor, point.Y / ScaleFactor);
        var layout = new ModeLayout(expertise, rows.Length);
        if (layout.Close.Contains(p)) return CloseDock;
        if (expertise && layout.Back.Contains(p)) return Back;
        for (int i = 0; i < rows.Length; i++)
            if (layout.Row(i).Contains(p)) return i;
        return None;
    }

    bool Clickable(int hit) => hit is Back or CloseDock ||
        hit >= 0 && (rows[hit].Mode == null || canSwitch && !rows[hit].Active);

    void SetHover(int hit)
    {
        hover = hit;
        Cursor = Clickable(hit) ? Cursors.Hand : Cursors.Default;
        tooltip.SetToolTip(this, hit switch
        {
            CloseDock => "Hide mode dock",
            Back => "Back to modes",
            >= 0 when !canSwitch && rows[hit].Mode != null => "Finish the current task to switch modes",
            >= 0 when expertise => rows[hit].Title,
            >= 0 => rows[hit].Subtitle,
            _ => null
        });
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = HitTest(e.Location);
        if (hover == hit) return;
        SetHover(hit);
        Draw();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        SetHover(None);
        Draw();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) pressed = HitTest(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        int hit = HitTest(e.Location);
        int start = pressed;
        pressed = None;
        if (hit != start || !Clickable(hit)) return;
        if (hit == CloseDock) { dismiss(); return; }
        if (hit == Back || rows[hit].Mode == null)
        {
            expertise = hit != Back;
            LayoutDock();
            return;
        }
        expertise = false;
        activate(rows[hit].Mode!.Value);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            tooltip.Dispose();
            surface?.Dispose();
        }
        base.Dispose(disposing);
    }
}

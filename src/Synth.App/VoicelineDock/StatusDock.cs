using System.Drawing;
using System.Windows.Forms;
using Synth.Core;

namespace Synth.VoicelineDock;

internal sealed class StatusDock : Form
{
    readonly Func<Preferences> preferences;
    Preferences prefs => preferences();
    readonly Action<int, int> save;
    readonly Action details, paste;
    readonly ToolTip tooltip = new() { ShowAlways = true, InitialDelay = 350 };
    readonly System.Windows.Forms.Timer completion = new() { Interval = 1600 };
    DockSurface? surface;
    Stage stage;
    string label = "", hint = "";
    string? failure;
    bool retry, pressedRetry, moved, session;
    Point origin, initial;
    public bool HasError => failure != null;
    bool ShouldShow => prefs.AlwaysShowDock || HasError || stage is Stage.Recording or Stage.Voice or Stage.Complete
        || (session && stage is Stage.Loading or Stage.Transcribing or Stage.Processing or Stage.Pasting);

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

    public StatusDock(Func<Preferences> getPreferences, Action<int, int> persist, Action showError, Action retryPaste)
    {
        preferences = getPreferences;
        save = persist;
        details = showError;
        paste = retryPaste;
        Text = "Voiceline";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        completion.Tick += (_, _) => Display(Stage.Idle, "Ready", null, false);
        DpiChanged += (_, _) => BeginInvoke(() =>
        {
            if (IsDisposed || surface == null) return;
            Fit();
            Place(Location);
            Draw();
        });
    }

    void Fit()
    {
        ClientSize = new Size(Pixels(DockArtwork.Width), Pixels(DockArtwork.Height));
        surface?.Dispose();
        surface = new DockSurface(ClientSize);
    }

    void Place(Point location)
    {
        var area = Screen.FromRectangle(new Rectangle(location, Size)).WorkingArea;
        Location = new Point(Math.Clamp(location.X, area.Left, Math.Max(area.Left, area.Right - Width)),
            Math.Clamp(location.Y, area.Top, Math.Max(area.Top, area.Bottom - Height)));
    }

    public void Display(Stage next, string description, string? error, bool canRetry, bool inSession = false)
    {
        completion.Stop();
        stage = next;
        failure = error;
        retry = canRetry;
        session = inSession;
        label = description;
        hint = retry ? "Select a text field, then click to paste. Right-click for Last error."
            : HasError ? description + "\nClick for details."
            : "Drag to move  ·  Right-click for settings";
        AccessibleName = $"Voiceline, {prefs.VoicelineService}, {label}";
        Cursor = HasError ? Cursors.Hand : Cursors.SizeAll;
        if (next == Stage.Complete) completion.Start();
        RefreshVisibility();
    }

    public void RefreshVisibility()
    {
        if (!ShouldShow)
        {
            if (Visible) Hide();
            return;
        }
        if (surface == null)
        {
            _ = Handle;
            Fit();
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Place(prefs.DockX is int x && prefs.DockY is int y
                ? new Point(x, y)
                : new Point(area.Left + (area.Width - Width) / 2, area.Bottom - Height - Pixels(14)));
        }
        tooltip.SetToolTip(this, $"{prefs.VoicelineService} · {label}\n{hint}");
        Draw();
        if (!Visible) Show();
    }

    void Draw()
    {
        string mode = prefs.PipeMode switch
        {
            Preferences.Off => "Dictation",
            Preferences.Conversation => "Conversation",
            >= 0 when prefs.PipeMode < prefs.Slots.Length => prefs.SlotName(prefs.PipeMode),
            _ => "AI Pipe"
        };
        string title = retry ? "Couldn’t paste" : HasError ? "Voiceline needs attention" : label;
        string detail = retry ? "Select a text field, then click to retry"
            : HasError ? "Click for details"
            : $"{mode} · {prefs.VoicelineService}";
        surface!.Present(Handle, Location, bitmap =>
            DockArtwork.DrawStatus(bitmap, ScaleFactor, title, detail, stage is Stage.Recording or Stage.Voice, HasError));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        origin = Cursor.Position;
        initial = Location;
        moved = false;
        pressedRetry = retry;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!Capture || e.Button != MouseButtons.Left) return;
        Point delta = Cursor.Position - (Size)origin;
        moved |= Math.Abs(delta.X) + Math.Abs(delta.Y) > Pixels(3);
        if (moved) Place(initial + (Size)delta);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        Capture = false;
        if (moved) save(Left, Top);
        else if (retry && pressedRetry) paste();
        else if (HasError) details();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            completion.Dispose();
            tooltip.Dispose();
            surface?.Dispose();
            surface = null;
        }
        base.Dispose(disposing);
    }

}

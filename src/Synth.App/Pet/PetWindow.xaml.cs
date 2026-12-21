using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Synth.UI;
using Screen = System.Windows.Forms.Screen;
using PixelPoint = System.Drawing.Point;

namespace Synth.Pet;

public partial class PetWindow : Window
{
    public event Action? CopyRequested;
    public event Action? ReplayRequested;
    public event Action? PauseRequested;
    public event Action? StopReadingRequested;
    public event Action? ExpandRequested;
    public event Action? DismissRequested;

    private readonly DispatcherTimer _autoHide = new();
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(35) };
    private readonly DispatcherTimer _micLevel = new() { Interval = TimeSpan.FromMilliseconds(65) };
    private Func<double>? _readMicLevel;
    private nint _handle;
    private PetState _state;
    private bool _enabled = true, _leaving, _pinned, _follow = true, _hideFromCapture, _affinityApplied;
    private double _scale = 1;
    private Point _dragAnchor;
    private int _transition;
    private MarkdownReveal? _reveal;
    private string _currentText = "";
    private string _pendingMarkdown = "";
    private string _revealText = "";
    private int _revealedNonWs;

    public PetWindow()
    {
        InitializeComponent();
        _autoHide.Tick += (_, _) => Dismiss();
        _typing.Tick += TypingTick;
        _micLevel.Tick += (_, _) =>
        {
            double level = Math.Sqrt(Math.Clamp(_readMicLevel?.Invoke() ?? 0, 0, 1));
            BarOne.ScaleY = .22 + .55 * level;
            BarTwo.ScaleY = .25 + .75 * level;
            BarThree.ScaleY = .20 + .45 * level;
        };
        IsVisibleChanged += (_, _) => UpdateMicTimer();
        Closed += (_, _) =>
        {
            _autoHide.Stop();
            _typing.Stop();
            _micLevel.Stop();
        };
    }

    internal void SetMicrophoneMeter(Func<double>? readLevel)
    {
        _readMicLevel = readLevel;
        UpdateMicTimer();
    }

    private void UpdateMicTimer() =>
        _micLevel.IsEnabled = IsVisible && _state == PetState.Listening && _readMicLevel != null &&
            SystemParameters.ClientAreaAnimation;

    public void Configure(double scale, bool enabled, bool hideFromCapture = false)
    {
        bool resized = !scale.Equals(_scale);
        _enabled = enabled;
        _hideFromCapture = hideFromCapture;
        _scale = double.IsFinite(scale) ? Math.Clamp(scale, .7, 1.5) : 1;
        ApplyCaptureAffinity();
        if (!enabled) Dismiss();
        else if (resized && IsVisible) PlaceNearForeground();
    }

    public void Present(PetState state, string text, bool canReplay = false, bool canPause = false)
    {
        if (!_enabled) return;
        bool entering = !IsVisible || _leaving;
        PetState previousState = _state;
        bool newPhase = entering || state != _state;
        _state = state;
        _autoHide.Stop();
        if (newPhase)
        {
            Rabbit.State = state;
            UpdateStatus();
            CopyButton.Visibility = state is PetState.Responding or PetState.Speaking or PetState.Done
                ? Visibility.Visible : Visibility.Collapsed;
        }
        ReplayButton.Visibility = canReplay ? Visibility.Visible : Visibility.Collapsed;
        PauseButton.Visibility = state == PetState.Speaking && canPause ? Visibility.Visible : Visibility.Collapsed;
        StopReadingButton.Visibility = state == PetState.Speaking ? Visibility.Visible : Visibility.Collapsed;

        bool isMarkdownPhase = state is PetState.Speaking or PetState.Done
            || (state == PetState.Responding && !string.IsNullOrWhiteSpace(text));
        Answer.MinHeight = isMarkdownPhase ? 104 : 0;

        if (!isMarkdownPhase)
        {
            StopTyping();
            ClearReveal();
            MarkdownHost.Visibility = Visibility.Collapsed;
            Body.Visibility = Visibility.Visible;
            if (state == PetState.Responding)
            {
                if (entering || previousState != PetState.Thinking || string.IsNullOrWhiteSpace(Body.Text))
                    Body.Text = "Getting your answer ready…";
            }
            else
            {
                Body.Text = !string.IsNullOrWhiteSpace(text) ? text : state switch
                {
                    PetState.Loading => "Preparing the microphone…",
                    PetState.Listening => "Release the shortcut to ask.",
                    PetState.Transcribing => "Turning speech into text…",
                    PetState.Thinking => "Working on your question…",
                    _ => "Ready when you are."
                };
            }
            _currentText = Body.Text;
            _follow = true;
            Answer.ScrollToTop();
        }
        else
        {
            _currentText = text;
            _pendingMarkdown = text;
            Body.Visibility = Visibility.Collapsed;
            MarkdownHost.Visibility = Visibility.Visible;

            if (state == PetState.Speaking)
            {
                StopTyping();
                _revealedNonWs = 0;
                _follow = true;
                Answer.ScrollToTop();
                SetReveal(text);
                if (!SystemParameters.ClientAreaAnimation)
                {
                    _reveal!.RevealAll();
                    _revealedNonWs = _reveal.TotalNonWs;
                }
            }
            else if (state == PetState.Responding)
            {
                if (entering || newPhase)
                {
                    _revealedNonWs = 0;
                    _follow = true;
                    Answer.ScrollToTop();
                    ClearReveal();
                }
                if (!SystemParameters.ClientAreaAnimation)
                {
                    StopTyping();
                    SetReveal(text);
                    _reveal!.RevealAll();
                    _revealedNonWs = _reveal.TotalNonWs;
                }
                else
                {
                    if (_reveal == null || _reveal.IsComplete)
                    {
                        SetReveal(text);
                        _reveal!.RevealToNonWs(_revealedNonWs);
                    }
                    if (!_typing.IsEnabled) _typing.Start();
                }
            }
            else
            {
                bool animateFinish = SystemParameters.ClientAreaAnimation
                    && !entering
                    && previousState is PetState.Responding or PetState.Thinking
                    && !string.IsNullOrWhiteSpace(text);
                if (animateFinish)
                {
                    if (previousState == PetState.Thinking || _revealedNonWs == 0)
                    {
                        _revealedNonWs = 0;
                        _follow = true;
                        Answer.ScrollToTop();
                    }
                    SetReveal(text);
                    _reveal!.RevealToNonWs(_revealedNonWs);
                    if (!_reveal.IsComplete)
                    {
                        if (!_typing.IsEnabled) _typing.Start();
                    }
                    else
                    {
                        StopTyping();
                    }
                }
                else
                {
                    StopTyping();
                    if (_reveal == null || _revealText != text) SetReveal(text);
                    _reveal!.RevealAll();
                    _revealedNonWs = _reveal.TotalNonWs;
                }
            }
        }

        if (entering)
        {
            new WindowInteropHelper(this).EnsureHandle();
            PlaceNearForeground();
            HopIn();
            if (!IsVisible) Show();
        }
        else if (newPhase && state == PetState.Listening && !_pinned)
            PlaceNearForeground();

        ScheduleHide();
    }

    public void AdvanceSpeech(int spokenNonWs, int totalNonWs)
    {
        if (!_enabled || !IsVisible || _leaving || _state != PetState.Speaking || _reveal == null) return;
        if (!SystemParameters.ClientAreaAnimation) return;
        int target = totalNonWs <= 0 || spokenNonWs >= totalNonWs
            ? _reveal.TotalNonWs
            : _reveal.TotalNonWs == totalNonWs
                ? spokenNonWs
                : (int)Math.Round((double)spokenNonWs * _reveal.TotalNonWs / totalNonWs);
        if (target <= _revealedNonWs) return;
        _revealedNonWs = target;
        _reveal.RevealToNonWs(target);
    }

    private void SetReveal(string markdown)
    {
        _revealText = markdown;
        _reveal = MarkdownView.CreateCloudReveal(markdown);
        MarkdownHost.Child = _reveal.View;
    }

    private void ClearReveal()
    {
        _reveal = null;
        _revealText = "";
        _pendingMarkdown = "";
        MarkdownHost.Child = null;
    }

    private void StopTyping() => _typing.Stop();

    private void TypingTick(object? sender, EventArgs e)
    {
        if (!IsVisible || _leaving || _state is not (PetState.Responding or PetState.Done))
        {
            StopTyping();
            return;
        }
        if (_reveal == null || (_reveal.IsComplete && _revealText != _pendingMarkdown))
        {
            SetReveal(_pendingMarkdown);
            _reveal!.RevealToNonWs(_revealedNonWs);
        }
        int remaining = _reveal.RemainingSteps;
        if (remaining > 0)
        {
            int batch = remaining <= 12 ? 1 : remaining <= 35 ? 2 : Math.Max(2, remaining / 12);
            _reveal.RevealNextSteps(batch);
            _revealedNonWs = _reveal.RevealedNonWs;
        }
        if (_reveal.IsComplete && _revealText == _pendingMarkdown && _state == PetState.Done)
        {
            StopTyping();
            ScheduleHide();
        }
    }

    private void AnswerScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource != Answer) return;
        if (e.ExtentHeightChange == 0 && e.VerticalChange != 0)
            _follow = Answer.ScrollableHeight - Answer.VerticalOffset < 12;
        if (_follow && e.ExtentHeightChange != 0)
            Answer.ScrollToEnd();
    }

    private void UpdateStatus()
    {
        StatusText.Text = _state switch
        {
            PetState.Loading => "Getting ready",
            PetState.Listening => "Listening",
            PetState.Transcribing => "Transcribing",
            PetState.Thinking => "Thinking",
            PetState.Responding => "Replying",
            PetState.Speaking => "Reading aloud",
            PetState.Done => "Answer",
            PetState.Error => "Needs attention",
            _ => "Synth"
        };
        bool error = _state == PetState.Error;
        StatusChip.Background = error ? new SolidColorBrush(Color.FromRgb(65, 40, 37)) : Brushes.Transparent;
        StatusText.Foreground = new SolidColorBrush(error ? Color.FromRgb(255, 171, 176) : Color.FromRgb(241, 173, 121));
        bool active = _state is PetState.Listening or PetState.Speaking;
        Meter.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        StopMeter();
        BarOne.ScaleY = .45;
        BarTwo.ScaleY = .95;
        BarThree.ScaleY = .65;
    }

    private void StopMeter()
    {
        BarOne.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        BarTwo.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        BarThree.BeginAnimation(ScaleTransform.ScaleYProperty, null);
    }

    private void ScheduleHide()
    {
        _autoHide.Stop();
        if (!IsVisible || _leaving || _pinned || IsMouseOver || IsMouseCaptured || _typing.IsEnabled ||
            _state is not (PetState.Done or PetState.Error)) return;
        _autoHide.Interval = TimeSpan.FromSeconds(_state == PetState.Error
            ? 13 : Math.Clamp(8 + _currentText.Length / 45, 8, 24));
        _autoHide.Start();
    }

    private void HopIn()
    {
        ++_transition;
        _leaving = false;
        Cloud.BeginAnimation(OpacityProperty, null);
        Puff.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        Puff.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        Squash.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        Hop.BeginAnimation(TranslateTransform.YProperty, SystemParameters.ClientAreaAnimation
            ? Motion.Frames((0, 5), (110, 0))
            : null);
    }

    public void SetImageStatus(bool? includeImage)
    {
        if (includeImage is not bool hasImage)
        {
            ImageBadge.Visibility = Visibility.Collapsed;
            return;
        }
        ImageBadge.Visibility = Visibility.Visible;
        if (hasImage)
        {
            ImageBadge.Background = new SolidColorBrush(Color.FromRgb(51, 41, 35));
            ImageBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(105, 82, 67));
            ImageBadgeIcon.Text = "\uEB9F";
            ImageBadgeIcon.Foreground = new SolidColorBrush(Color.FromRgb(241, 173, 121));
            ImageBadgeText.Text = "Image attached";
            ImageBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(241, 173, 121));
        }
        else
        {
            ImageBadge.Background = new SolidColorBrush(Color.FromRgb(42, 46, 49));
            ImageBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(79, 84, 88));
            ImageBadgeIcon.Text = "\uE720";
            ImageBadgeIcon.Foreground = new SolidColorBrush(Color.FromRgb(208, 200, 192));
            ImageBadgeText.Text = "Voice only";
            ImageBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(208, 200, 192));
        }
    }

    public void Dismiss()
    {
        _autoHide.Stop();
        StopTyping();
        ImageBadge.Visibility = Visibility.Collapsed;
        if (!IsVisible || _leaving) return;
        _leaving = true;
        int transition = ++_transition;
        SetPinned(false);
        if (IsMouseCaptured) ReleaseMouseCapture();
        StopMeter();

        void Finish()
        {
            if (transition != _transition || !IsVisible) return;
            Hide();
            Body.Text = "";
            ClearReveal();
            MarkdownHost.Visibility = Visibility.Collapsed;
            Body.Visibility = Visibility.Visible;
            _currentText = "";
            _revealedNonWs = 0;
            _leaving = false;
        }

        if (!SystemParameters.ClientAreaAnimation)
        {
            Finish();
            return;
        }
        Cloud.BeginAnimation(OpacityProperty, Motion.Frames((0, Cloud.Opacity), (130, 0)));
        Puff.BeginAnimation(ScaleTransform.ScaleYProperty, Motion.Frames((0, Puff.ScaleY), (150, .77)));
        Squash.BeginAnimation(ScaleTransform.ScaleYProperty, Motion.Frames((0, 1), (88, .87), (167, 1.05), (355, 1)));
        var departure = Motion.Frames((0, Hop.Y), (84, 0), (168, -13), (356, 169));
        departure.Completed += (_, _) => Finish();
        Hop.BeginAnimation(TranslateTransform.YProperty, departure);
    }

    private void SetPinned(bool pinned)
    {
        _pinned = pinned;
        PinButton.Content = pinned ? "\uE77A" : "\uE718";
        PinButton.ToolTip = pinned ? "Unpin" : "Keep visible";
        PinButton.Background = pinned ? new SolidColorBrush(Color.FromRgb(81, 58, 45)) : Brushes.Transparent;
        ScheduleHide();
    }

    private void Pin(object sender, RoutedEventArgs e) => SetPinned(!_pinned);
    private void Copy(object sender, RoutedEventArgs e) => CopyRequested?.Invoke();
    private void Replay(object sender, RoutedEventArgs e) => ReplayRequested?.Invoke();
    private void Pause(object sender, RoutedEventArgs e) => PauseRequested?.Invoke();
    private void StopReading(object sender, RoutedEventArgs e) => StopReadingRequested?.Invoke();
    private void Expand(object sender, RoutedEventArgs e) => ExpandRequested?.Invoke();
    private void DismissClick(object sender, RoutedEventArgs e)
    {
        Dismiss();
        DismissRequested?.Invoke();
    }
    private void PointerEntered(object sender, MouseEventArgs e) => _autoHide.Stop();
    private void PointerLeft(object sender, MouseEventArgs e) => ScheduleHide();

    // Work areas and cursor coordinates are physical pixels under PerMonitorV2.
    // Avoid DragMove's modal move loop, which could activate the pet during a hold.
    private void PlaceNearForeground()
    {
        nint target = GetForegroundWindow();
        var area = Screen.FromHandle(target).WorkingArea;
        double dpi = GetDpiForMonitor(MonitorFromWindow(target, 2), 0, out uint dx, out _) == 0
            ? dx / 96d : VisualTreeHelper.GetDpi(this).DpiScaleX;
        double scale = Math.Min(_scale, Math.Min(area.Width / (454 * dpi), area.Height / (412 * dpi)));
        Width = 454 * scale;
        Height = 412 * scale;
        int width = (int)Math.Round(Width * dpi), height = (int)Math.Round(Height * dpi);
        SetWindowPos(_handle, 0, area.Left + (area.Width - width) / 2, area.Bottom - height, width, height, NoActivate);
    }

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        if (_leaving) return;
        _dragAnchor = e.GetPosition(this);
        if (CaptureMouse()) _autoHide.Stop();
    }

    private void StopDrag(object sender, MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        ScheduleHide();
    }

    private void Drag(object sender, MouseEventArgs e)
    {
        if (!IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed || !GetCursorPos(out var cursor)) return;
        var area = Screen.FromPoint(cursor).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        int x = cursor.X - (int)Math.Round(_dragAnchor.X * dpi.DpiScaleX);
        int y = cursor.Y - (int)Math.Round(_dragAnchor.Y * dpi.DpiScaleY);
        int width = (int)Math.Round(Width * dpi.DpiScaleX);
        int height = (int)Math.Round(Height * dpi.DpiScaleY);
        x = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - width));
        y = Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - height));
        SetWindowPos(_handle, 0, x, y, 0, 0, NoActivate | 0x0001 /* SWP_NOSIZE */);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        const int exStyle = -20;
        const long toolWindow = 0x80, noActivate = 0x08000000, appWindow = 0x40000;
        long flags = GetWindowLongPtrW(_handle, exStyle).ToInt64();
        SetWindowLongPtrW(_handle, exStyle, (nint)((flags | toolWindow | noActivate) & ~appWindow));
        HwndSource.FromHwnd(_handle)?.AddHook(PreventActivation);
        ApplyCaptureAffinity();
    }

    private void ApplyCaptureAffinity()
    {
        if (_handle == 0) return;
        if (_hideFromCapture)
        {
            // Separate from the assistant's own HWND-only capture path.
            if (!SetWindowDisplayAffinity(_handle, 0x11 /* WDA_EXCLUDEFROMCAPTURE */))
                SetWindowDisplayAffinity(_handle, 1 /* WDA_MONITOR */);
            _affinityApplied = true;
        }
        else if (_affinityApplied)
        {
            SetWindowDisplayAffinity(_handle, 0 /* WDA_NONE */);
            _affinityApplied = false;
        }
    }

    private static nint PreventActivation(nint hwnd, int message, nint wp, nint lp, ref bool handled)
    {
        if (message != 0x21 /* WM_MOUSEACTIVATE */) return 0;
        handled = true;
        return 3; // MA_NOACTIVATE still delivers button presses.
    }

    private const uint NoActivate = 0x0010 | 0x0004; // SWP_NOACTIVATE | SWP_NOZORDER
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtrW(nint window, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtrW(nint window, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PixelPoint point);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int kind, out uint x, out uint y);
}


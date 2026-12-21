using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Synth.Audio;
using Synth.Browser;
using Synth.Capture;
using Synth.Input;
using Synth.Pet;
using Synth.Services;
using Synth.VoicelineDock;
using Forms = System.Windows.Forms;

namespace Synth.UI;

public partial class MainWindow : ShellWindow, IDisposable
{
    private readonly OmniRoute _route = new();
    private readonly HistoryStore _history = new();
    private readonly RecordingStateMachine _recording = new();
    private readonly LocalWhisper _whisper = new();
    private readonly SpeechOutput _speech = new();
    private readonly PetWindow _pet = new();
    private readonly BrowserSession _browser = new();
    private readonly Forms.Control _shortcutDispatch = new();
    private readonly ShortcutManager _shortcuts;
    private readonly StatusDock _voiceDock;
    private readonly ModeDock _modeDock;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly Forms.NotifyIcon _tray = new();
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Forms.ToolStripMenuItem _stopMenu = new("Stop");
    private readonly Forms.ToolStripMenuItem _pauseMenu = new("Pause shortcuts") { CheckOnClick = true };
    private readonly Forms.ToolStripMenuItem _captureMenu = new("Capture screenshot");
    private readonly Forms.ToolStripMenuItem _updateMenu = new("Update Synth") { Visible = false };
    private Preferences _prefs = new();
    private SettingsWindow? _settings;
    private bool _quitting;
    private bool _collapsed;
    private bool _compactHistory, _compactHistoryOpen;
    private bool _disposed;
    private string[] _models = [];
    private int _queryId;
    private bool _registered;
    private bool _snipping;

    public MainWindow()
    {
        InitializeComponent();
        _ = _shortcutDispatch.Handle;
        _shortcuts = new ShortcutManager(_shortcutDispatch);
        _shortcuts.ChordPressed += OnShortcutEvent;
        _shortcuts.ChordHoldPromoted += OnShortcutHoldPromoted;
        _shortcuts.ChordReleased += OnShortcutReleased;
        _shortcuts.HookGesture += (gesture, target) => Dispatcher.BeginInvoke(() => OnVoiceGesture(gesture, target));
        _shortcuts.DockNavigationKey += nav => Dispatcher.BeginInvoke(() => OnDockNavigationKey(nav));
        _voiceDock = new StatusDock(() => _prefs, SaveDockPosition, ShowVoiceError, RetryVoicePaste)
        { ContextMenuStrip = _menu };
        _modeDock = new ModeDock(() => _prefs, ActivateVoiceMode, HideVoiceModeDock)
        { ContextMenuStrip = _menu };
        StateChanged += (_, _) =>
        {
            bool full = WindowState == WindowState.Maximized;
            Maximize.Content = full ? "\uE923" : "\uE922";
            Layout.Margin = new Thickness(full ? 7 : 0);
            Mascot.Visibility = WindowState == WindowState.Minimized ? Visibility.Collapsed : Visibility.Visible;
        };
        _noticeTimer.Tick += (_, _) => HideNotice();
        _pet.CopyRequested += () => _ = CopyAsync(_petAnswer, true);
        _pet.ReplayRequested += () => Read(_petAnswer, true);
        _pet.PauseRequested += () => _ = ToggleBrowserSpeechAsync();
        _pet.StopReadingRequested += () => StopSpeech();
        _pet.ExpandRequested += () =>
        {
            Restore();
            OnJumpLatest(this, new RoutedEventArgs());
        };
        _pet.DismissRequested += () =>
        {
            if (_usingHotkey || _showDictationPet) _job?.Cancel();
            if (_petSpeaking) StopSpeech(leaveAnswer: false);
        };

        _menu.Items.Add("Open Synth", null, (_, _) => Restore());
        _menu.Items.Add("New chat", null, (_, _) => { Restore(); if (CanNavigate) NewChat(); });
        _menu.Items.Add("Settings", null, (_, _) => Settings());
        _menu.Items.Add("Voiceline modes in Settings", null, (_, _) => Settings(voiceline: true));
        _menu.Items.Add("Account setup", null, (_, _) => ShowSetup());
        _captureMenu.Click += (_, _) => _ = CaptureScreenshotAsync();
        _menu.Items.Add(_captureMenu);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(_stopMenu);
        _stopMenu.Click += (_, _) => Cancel();
        _menu.Items.Add(_pauseMenu);
        _pauseMenu.Click += (_, _) => ToggleShortcut();
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(_updateMenu);
        _updateMenu.Click += async (_, _) => await InstallUpdateAsync();
        _menu.Items.Add("Restart Synth", null, (_, _) => Restart());
        _menu.Items.Add("Quit Synth", null, (_, _) => Quit());

        _tray.ContextMenuStrip = _menu;
        _tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Restore(); };
        _tray.BalloonTipClicked += (_, _) => Restore();
        _tray.Text = "Synth";
        _tray.Visible = true;
    }

    internal async void Start(bool login, bool debug = false, bool setup = false)
    {
        string? error = null;
        try { _prefs = Preferences.Load(); }
        catch { error = "Couldn't read settings. Review the defaults before saving."; }
        _pauseMenu.Checked = _prefs.ShortcutsPaused;
        SetVoiceStage(Stage.Idle, "Ready");
        RefreshVoiceModeDock();
        var regErrors = _shortcuts.ApplyPreferences(_prefs, _pauseMenu.Checked);
        _registered = !_pauseMenu.Checked && _shortcuts.RegisteredCount > 0;
        if (regErrors.Count > 0) error = (error == null ? "" : error + "\n") + string.Join("\n", regErrors);
        ApplyView();
        UpdateControls();
        if (setup || !_prefs.Configured || !Directory.Exists(Path.Combine(Preferences.Home, "Chrome", "Default")))
        {
            Restore();
            ShowSetup();
        }
        else if (!login || !_prefs.StartHidden || error != null) Restore();
        if (error != null) Notify(error, true);
        _ = UpdateLoopAsync();
        try
        {
            await _history.InitializeAsync();
            await RefreshHistoryAsync();
        }
        catch { Notify("Local history is unavailable. Check your Windows account and storage.", true); }
    }

    internal int HandleCommand(string command)
    {
        switch (command.Trim().ToLowerInvariant())
        {
            case "show":
                Restore();
                return 0;
            case "setup":
                ShowSetup();
                return 0;
            case "stop":
                Cancel();
                return 0;
            case "toggle":
                if (_job != null || _speaking) Cancel();
                else Restore();
                return 0;
            case "start":
                Restore();
                return 0;
            case "":
                return 2;
            default:
                return 2;
        }
    }

    internal void Restore()
    {
        if (_quitting) return;
        if (_settings != null) { _settings.Activate(); return; }
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (_job == null) Draft.Focus();
    }

    private void Quit()
    {
        _quitting = true;
        Application.Current.Shutdown();
    }

    private void Restart()
    {
        try
        {
            var path = Environment.ProcessPath
                ?? throw new InvalidOperationException("Could not locate the Synth executable.");
            var start = new ProcessStartInfo(path) { UseShellExecute = true };
            start.ArgumentList.Add("--restart-from");
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            using var next = Process.Start(start)
                ?? throw new InvalidOperationException("Could not launch Synth.");
            Quit();
        }
        catch (Exception ex) { Notify("Could not restart Synth: " + ex.Message, true); }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_quitting) return;
        e.Cancel = true;
        if (_prefs.CloseToTray) Hide();
        else Dispatcher.InvokeAsync(Quit);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _quitting = _disposed = true;
        _setupCts?.Cancel();
        _lifetime.Cancel();
        _noticeTimer.Stop();
        Cancel();
        _recorder?.Dispose();
        _shortcuts.Dispose();
        _voiceDock.Dispose();
        _modeDock.Dispose();
        DisposeVoiceSounds();
        _shortcutDispatch.Dispose();
        _browser.Dispose();
        _speech.Dispose();
        _whisper.Dispose();
        _route.Dispose();
        _updates.Dispose();
        _tray.Visible = false;
        _tray.Icon?.Dispose();
        _tray.Dispose();
        _menu.Dispose();
        _lifetime.Dispose();
    }

    private Brush Paint(string key) => (Brush)FindResource(key);
    private Style Look(string key) => (Style)FindResource(key);
    private static Visibility ShowIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void Notify(string text, bool error = false)
    {
        if (_quitting) return;
        NoticeText.Text = text;
        NoticeText.Foreground = Paint(error ? "Danger" : "Ink");
        Notice.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Interval = TimeSpan.FromSeconds(error ? 10 : 3);
        _noticeTimer.Start();
        if (error && (!IsVisible || WindowState == WindowState.Minimized) && !_pet.IsVisible)
            _tray.ShowBalloonTip(5000, "Synth", text, Forms.ToolTipIcon.Warning);
    }

    private static string Describe(Exception error) => error switch
    {
        HttpRequestException => "Can't reach OmniRoute. Check the URL, network and gateway in Settings.",
        OperationCanceledException => "The request timed out. Check the connection and try again.",
        JsonException => "Unexpected response from OmniRoute. Check the API base URL and model ID.",
        UnauthorizedAccessException => "Windows denied access. Check your file and device permissions.",
        _ => error.Message
    };

    private void HideNotice()
    {
        _noticeTimer.Stop();
        Notice.Visibility = Visibility.Collapsed;
    }

    private void ApplyView()
    {
        ModelName.Text = _prefs.Mode switch
        {
            SynthMode.ChatGPT => "ChatGPT",
            SynthMode.Gemini => "Gemini",
            _ => $"OmniRoute · {_prefs.Model}"
        };
        ModelName.ToolTip = ModelName.Text;
        SetupButton.Visibility = ShowIf(!HasModel);
        Sound.Content = _prefs.ReadAloud ? "\uE767" : "\uE74F";
        Sound.Foreground = Paint(_prefs.ReadAloud ? "Accent" : "Subtle");
        Sound.ToolTip = _prefs.ReadAloud ? "Turn off read aloud" : "Turn on read aloud";
        _pet.Configure(_prefs.PetScale, _prefs.PetEnabled, _prefs.HidePetFromCapture);
        ShortcutList.Children.Clear();
        AddShortcutRow("Dictate into focused app", _prefs.DictateHotkey);
        AddShortcutRow("Ask AI (voice only)", _prefs.AskHotkey);
        AddShortcutRow("Ask AI + active window", _prefs.AskWithScreenshotHotkey);
        if (!string.IsNullOrWhiteSpace(_prefs.ModeDockHotkey))
            AddShortcutRow("Toggle mode dock", _prefs.ModeDockHotkey);
        CaptureShortcutLabel.Text = ShortcutCatalog.FormatKeycaps(_prefs.ScreenshotHotkey);
        _captureMenu.Text = string.IsNullOrWhiteSpace(_prefs.ScreenshotHotkey)
            ? "Capture screenshot"
            : $"Capture screenshot ({_prefs.ScreenshotHotkey})";
        ShortcutHint.Visibility = ShowIf(_registered && !_pauseMenu.Checked);
        HistoryHint.Text = _prefs.SaveHistory ? "No conversations yet" : "History is off";
        string trayHint = _pauseMenu.Checked || !_registered
            ? "Synth · Shortcuts paused"
            : $"Synth · {_prefs.AskHotkey} / {_prefs.DictateHotkey}";
        _tray.Text = trayHint[..Math.Min(63, trayHint.Length)];
    }

    private void AddShortcutRow(string label, string gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture)) return;
        var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
        var caps = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        foreach (var key in gesture.Split('+', StringSplitOptions.TrimEntries))
        {
            caps.Children.Add(new Border
            {
                Background = Paint("Panel"), BorderBrush = Paint("Line"), CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1, 1, 1, 2), Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(2, 0, 2, 0), Child = new TextBlock
                {
                    Text = key, FontSize = 11.5, FontFamily = new FontFamily("Consolas")
                }
            });
        }
        DockPanel.SetDock(caps, Dock.Right);
        row.Children.Add(caps);
        row.Children.Add(new TextBlock
        {
            Text = label, Foreground = Paint("Ink"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        });
        ShortcutList.Children.Add(row);
    }

    private bool HasModel => File.Exists(string.IsNullOrWhiteSpace(_prefs.ModelFile) ? LocalWhisper.DefaultModelPath : _prefs.ModelFile);

    private void ToggleShortcut()
    {
        bool paused = _pauseMenu.Checked;
        try
        {
            var next = _prefs with { ShortcutsPaused = paused };
            next.Save();
            _prefs = next;
        }
        catch { }

        if (paused)
        {
            _shortcuts.ApplyPreferences(_prefs, paused: true);
            if (_usingHotkey) Cancel();
            _registered = false;
        }
        else
        {
            var errors = _shortcuts.ApplyPreferences(_prefs, paused: false);
            _registered = _shortcuts.RegisteredCount > 0;
            if (errors.Count > 0) Notify(string.Join("\n", errors), true);
        }
        ApplyView();
    }

    private void ApplySettings(Preferences updated)
    {
        var conflicts = ShortcutCatalog.FindConflicts(updated).Where(c => !c.IsWarning).ToList();
        if (conflicts.Count > 0)
            throw new ArgumentException(string.Join(" ", conflicts.Select(c => c.Message)));

        var previous = _prefs;
        _pauseMenu.Checked = updated.ShortcutsPaused;
        var regErrors = _shortcuts.ApplyPreferences(updated, updated.ShortcutsPaused);
        if (regErrors.Count > 0 && !updated.ShortcutsPaused)
        {
            _shortcuts.ApplyPreferences(previous, previous.ShortcutsPaused);
            _pauseMenu.Checked = previous.ShortcutsPaused;
            throw new InvalidOperationException(string.Join("\n", regErrors));
        }

        _registered = !updated.ShortcutsPaused && _shortcuts.RegisteredCount > 0;
        try
        {
            if (updated.RunOnLogin || previous.RunOnLogin) updated.ApplyLogin();
            updated.Save();
        }
        catch
        {
            _shortcuts.ApplyPreferences(previous, previous.ShortcutsPaused);
            _pauseMenu.Checked = previous.ShortcutsPaused;
            if (updated.RunOnLogin || previous.RunOnLogin) previous.ApplyLogin();
            throw;
        }
        _prefs = updated;
        if (updated.AutoInstallUpdates && !previous.AutoInstallUpdates) _ = CheckUpdatesAsync(false);
        _voicePipeRevision++;
        SetVoiceStage(Stage.Idle, "Ready");
        RefreshVoiceModeDock();
        _models = [];
        _queryId++;
        ApplyView();
        HideNotice();
    }

    private void Settings(bool voice = false, bool voiceline = false)
    {
        ModelPopup.IsOpen = false;
        Restore();
        if (_settings != null) return;
        if (!CanNavigate) { Notify("Finish or stop the current request before opening settings."); return; }
        StopSpeech();
        bool geminiSetup = false, accountSetup = false;
        try
        {
            _settings = new SettingsWindow(_prefs, ApplySettings, voice, CheckUpdatesFromSettingsAsync,
                InstallUpdateAsync, () => _availableUpdate != null) { Owner = this };
            if (voiceline) _settings.OpenVoiceline();
            _settings.ShowDialog();
            geminiSetup = _settings.GeminiSetupRequested;
            accountSetup = _settings.AccountSetupRequested;
        }
        catch (Exception error) { Notify(Describe(error), true); }
        finally { _settings = null; ApplyView(); RefreshVoiceModeDock(); }
        if (geminiSetup) BeginGeminiSetup();
        else if (accountSetup) ShowSetup();
    }

    private void OnSettings(object sender, RoutedEventArgs e) => Settings();
    private void OnVoiceSetup(object sender, RoutedEventArgs e) => Settings(true);
    private void OnClose(object sender, RoutedEventArgs e) => Close();
    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnNotice(object sender, RoutedEventArgs e) => HideNotice();
    private void OnToggleSidebar(object sender, RoutedEventArgs e)
    {
        if (_compactHistory) _compactHistoryOpen = !_compactHistoryOpen;
        else _collapsed = !_collapsed;
        UpdateHistoryLayout();
        if (_compactHistoryOpen) NewButton.Focus();
    }

    private void OnLayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Sidebar == null || HistoryToggle == null) return;
        bool compact = e.NewSize.Width < 720;
        if (_compactHistory != compact) _compactHistoryOpen = false;
        _compactHistory = compact;
        ModelName.MaxWidth = Math.Clamp(e.NewSize.Width - 326, 92, 242);
        UpdateHistoryLayout();
    }

    private void UpdateHistoryLayout()
    {
        bool show = _compactHistory ? _compactHistoryOpen : !_collapsed;
        Grid.SetColumnSpan(Sidebar, _compactHistory ? 2 : 1);
        Panel.SetZIndex(Sidebar, _compactHistory ? 1 : 0);
        Sidebar.HorizontalAlignment = _compactHistory ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        Sidebar.Margin = _compactHistory ? new Thickness(0, 52, 0, 0) : new Thickness(0);
        Sidebar.Visibility = ShowIf(show);
        CompactNew.Visibility = CompactSettings.Visibility = ShowIf(_compactHistory || _collapsed);
        HistoryToggle.Foreground = Paint(show ? "Accent" : "Subtle");
        System.Windows.Automation.AutomationProperties.SetName(HistoryToggle, show ? "Hide history" : "Show history");
    }

    private void CloseCompactHistory()
    {
        if (!_compactHistoryOpen) return;
        _compactHistoryOpen = false;
        UpdateHistoryLayout();
    }

    private async void OnCapture(object sender, RoutedEventArgs e) => await CaptureScreenshotAsync();

    private void OnSound(object sender, RoutedEventArgs e)
    {
        try
        {
            var next = _prefs with { ReadAloud = !_prefs.ReadAloud };
            next.Save();
            _prefs = next;
            if (!next.ReadAloud) StopSpeech();
            ApplyView();
        }
        catch (Exception ex) { Notify(Describe(ex), true); }
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (ModelPopup.IsOpen) ModelPopup.IsOpen = false;
            else if (_compactHistoryOpen) { CloseCompactHistory(); HistoryToggle.Focus(); }
            else if (_modeDock.IsKeyboardActive && _modeDock.HandleEscapeLayer()) { _shortcuts.ModeDockListening = _modeDock.IsKeyboardActive; }
            else if (_job != null || _voiceBusy || _speaking) Cancel();
            else if (Notice.Visibility == Visibility.Visible) HideNotice();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.N && CanNavigate) { NewChat(); e.Handled = true; }
            else if (e.Key == Key.OemComma) { Settings(); e.Handled = true; }
        }
    }

    private async void OnModels(object sender, RoutedEventArgs e)
    {
        if (_prefs.Mode != SynthMode.OmniRoute) { Settings(); return; }
        ModelPopup.IsOpen = true;
        ModelQuery.Text = "";
        ModelQuery.Focus();
        ModelHint.Text = "Getting models from OmniRouteâ€¦";
        FillModels();
        int id = ++_queryId;
        try
        {
            var models = await _route.ModelsAsync(_prefs, _lifetime.Token);
            if (id != _queryId || _quitting) return;
            _models = models;
            ModelHint.Text = "Choose a vision model or enter its ID and press Enter.";
            FillModels();
        }
        catch (Exception)
        {
            if (!_quitting && id == _queryId) ModelHint.Text = "Can't list models. Enter a model ID and press Enter.";
        }
    }

    private void OnModelQuery(object sender, TextChangedEventArgs e) => FillModels();

    private void FillModels()
    {
        ModelRows.Children.Clear();
        foreach (var id in _models.Prepend(_prefs.Model).Distinct()
                     .Where(id => id.Contains(ModelQuery.Text.Trim(), StringComparison.OrdinalIgnoreCase)).Take(60))
        {
            var button = new Button
            {
                Style = Look("Ghost"), Foreground = Paint(_prefs.Model == id ? "Accent" : "Ink"),
                Content = new TextBlock { Text = id, TextTrimming = TextTrimming.CharacterEllipsis },
                HorizontalContentAlignment = HorizontalAlignment.Left, ToolTip = id
            };
            button.Click += (_, _) => SelectModel(id);
            ModelRows.Children.Add(button);
        }
    }

    private void OnModelKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SelectModel(ModelQuery.Text.Trim());
        if (e.Key == Key.Escape) ModelPopup.IsOpen = false;
    }

    private void SelectModel(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !CanNavigate) return;
        try
        {
            var p = _prefs with { Model = id };
            p.Save();
            _prefs = p;
            ModelPopup.IsOpen = false;
            ApplyView();
        }
        catch (Exception ex) { Notify(Describe(ex), true); }
    }
}


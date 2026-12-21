using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Synth.Audio;
using Synth.Services;
using Microsoft.Win32;

namespace Synth.UI;

public partial class SettingsWindow : ShellWindow
{
    private readonly Preferences _current;
    private readonly Action<Preferences> _apply;
    private readonly SpeechOutput _preview = new();
    private readonly Func<Task<string>> _checkUpdates;
    private readonly Func<Task> _installUpdate;
    private readonly Func<bool> _hasUpdate;
    private CancellationTokenSource? _download;
    private bool _playing, _forget, _loadingShortcuts;
    internal bool GeminiSetupRequested { get; private set; }
    internal bool AccountSetupRequested { get; private set; }
    private string _path;

    internal SettingsWindow(Preferences current, Action<Preferences> apply, bool voiceSetup,
        Func<Task<string>> checkUpdates, Func<Task> installUpdate, Func<bool> hasUpdate)
    {
        _current = current;
        _apply = apply;
        _checkUpdates = checkUpdates;
        _installUpdate = installUpdate;
        _hasUpdate = hasUpdate;
        _path = current.ModelFile;
        InitializeComponent();
        EndpointBox.Text = current.Endpoint;
        ModelBox.Text = current.Model;
        PromptBox.Text = current.Prompt;
        ModeBox.ItemsSource = new[] { "OmniRoute", "ChatGPT (web)", "Gemini (web)" };
        ModeBox.SelectedIndex = (int)current.Mode;
        TranscriptionBox.ItemsSource = new[] { "Auto (selected mode)", "ChatGPT (web)", "Gemini (web)", "Local Whisper" };
        TranscriptionBox.SelectedIndex = (int)current.Transcription;
        WhisperFallbackBox.IsChecked = current.WhisperFallback;
        TemporaryChatBox.IsChecked = current.ChatGptTemporaryChat;
        PromptInWebBox.IsChecked = current.IncludePromptInWeb;
        _loadingShortcuts = true;
        ShortcutPresetBox.ItemsSource = new[] { "Standard", "Minimal", "Classic" };
        ShortcutPresetBox.SelectedIndex = (int)current.ShortcutPreset;
        PauseShortcutsBox.IsChecked = current.ShortcutsPaused;
        DictateKeyBox.Text = current.DictateHotkey;
        AskKeyBox.Text = current.AskHotkey;
        HotkeyBox.Text = current.AskWithScreenshotHotkey;
        ScreenshotKeyBox.Text = current.ScreenshotHotkey;
        ModeDockKeyBox.Text = current.ModeDockHotkey;
        CancelKeyBox.Text = current.CancelHotkey;
        HoldThresholdSlider.Value = current.HoldThresholdMs;
        SingleKeyDictationBox.IsChecked = current.EnableSingleKeyDictation;
        _loadingShortcuts = false;
        QualitySlider.Value = current.Quality;
        PetSize.Value = current.PetScale;
        ShowPet.IsChecked = current.PetEnabled;
        HidePetFromCaptureBox.IsChecked = current.HidePetFromCapture;
        ReadAloudBox.IsChecked = current.ReadAloud;
        AutoCopyBox.IsChecked = current.AutoCopy;
        HistoryBox.IsChecked = current.SaveHistory;
        ImagesBox.IsChecked = current.SaveImages;
        LoginBox.IsChecked = current.RunOnLogin;
        HiddenBox.IsChecked = current.StartHidden;
        TrayBox.IsChecked = current.CloseToTray;
        AutoUpdateBox.IsChecked = current.AutoInstallUpdates;
        AutoUpdateBox.IsEnabled = Updates.Installed;
        UpdateVersion.Text = $"Synth {Updates.Current}" + (Updates.Installed ? "" : " · Portable");
        InstallUpdateButton.Content = Updates.Installed ? "Update and restart" : "Open release page";
        InstallUpdateButton.Visibility = _hasUpdate() ? Visibility.Visible : Visibility.Collapsed;
        LanguageBox.ItemsSource = new[] { "Auto", "English", "Hindi", "Hinglish" };
        LanguageBox.SelectedItem = current.Language;
        Populate(DeviceBox, "Windows default", MicrophoneRecorder.GetDevices, current.Microphone);
        Populate(VoiceBox, "Automatic", SpeechOutput.GetVoices, current.Voice);
        VoicelineServiceBox.ItemsSource = new[] { "ChatGPT", "Gemini" };
        VoicelineServiceBox.SelectedIndex = (int)current.VoicelineService;
        VoicelineKeyBox.ItemsSource = new[] { "Right Shift", "Left Shift", "Right Alt", "Left Alt" };
        VoicelineKeyBox.SelectedIndex = current.VoicelineKey switch
        {
            Synth.Core.Trigger.LeftShift => 1,
            Synth.Core.Trigger.RightAlt => 2,
            Synth.Core.Trigger.LeftAlt => 3,
            _ => 0
        };
        UpdateShortcutValidation();
        PipeModeBox.Items.Add("Off");
        PipeModeBox.Items.Add("Conversation");
        foreach (var index in current.SlotOrder()) PipeModeBox.Items.Add(current.SlotName(index));
        PipeModeBox.SelectedIndex = current.PipeMode switch
        {
            Preferences.Conversation => 1,
            >= 0 => Array.IndexOf(current.SlotOrder().ToArray(), current.PipeMode) + 2,
            _ => 0
        };
        VoicelineSoundBox.IsChecked = current.Sound;
        ShowBrowserBox.IsChecked = current.ShowBrowser;
        AlwaysDockBox.IsChecked = current.AlwaysShowDock;
        ShowDockBox.IsChecked = current.ShowModeDock;
        Nav.SelectedIndex = voiceSetup ? 1 : 0;
        ShowModel();
        StateChanged += (_, _) => Maximize.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        Closed += (_, _) => { _download?.Cancel(); _preview.Dispose(); KeyBox.Clear(); };
    }

    private static void Populate(ComboBox box, string label, Func<string[]> get, string selected)
    {
        string[] options;
        try { options = get(); }
        catch { options = []; }
        box.ItemsSource = options.Append(selected).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Prepend(label);
        box.SelectedItem = string.IsNullOrEmpty(selected) ? label : selected;
    }

    private static string Selected(ComboBox box) => box.SelectedIndex > 0 ? (string)box.SelectedItem : "";

    internal void OpenVoiceline() => Nav.SelectedIndex = 2;

    private void SelectSection(object sender, SelectionChangedEventArgs e)
    {
        if (Pages == null || Nav.SelectedIndex < 0) return;
        if (Nav.SelectedIndex >= Pages.Children.Count) return;
        Heading.Text = ((ListBoxItem)Nav.SelectedItem).Content.ToString();
        for (int i = 0; i < Pages.Children.Count; i++)
            Pages.Children[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
    }

    private void ToggleSize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Cancel(object sender, RoutedEventArgs e) => Close();
    private void OnSetupAccounts(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Open account setup? Unsaved settings changes will be discarded.",
            "Account setup", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
        AccountSetupRequested = true;
        Close();
    }

    private void OnSetupGemini(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Open Gemini setup? Unsaved settings changes will be discarded.",
            "Set up Gemini", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
        GeminiSetupRequested = true;
        Close();
    }

    private async void CheckForUpdates(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        UpdateStatus.Text = "Checking GitHub for updates…";
        try
        {
            UpdateStatus.Text = await _checkUpdates();
            InstallUpdateButton.Visibility = _hasUpdate() ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { UpdateStatus.Text = "Couldn't check for updates: " + ex.Message; }
        finally { CheckUpdateButton.IsEnabled = true; }
    }

    private async void InstallUpdate(object sender, RoutedEventArgs e)
    {
        InstallUpdateButton.IsEnabled = false;
        try { await _installUpdate(); }
        finally { InstallUpdateButton.IsEnabled = true; }
    }
    private void ResetPrompt(object sender, RoutedEventArgs e) => PromptBox.Text = new Preferences().Prompt;
    private void Error(string message)
    {
        Problem.Text = message;
        Problem.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool SameEndpoint()
    {
        try { return OmniRoute.Root(EndpointBox.Text) == OmniRoute.Root(_current.Endpoint); }
        catch (ArgumentException) { return false; }
    }

    private void UpdateKeyHint(object sender, RoutedEventArgs e)
    {
        if (KeyInfo == null) return;
        bool saved = !_forget && !string.IsNullOrEmpty(_current.ProtectedApiKey);
        bool reuse = saved && SameEndpoint();
        KeyHint.Text = KeyBox.Password.Length != 0 ? "" : reuse ? "Saved  â€¢â€¢â€¢â€¢â€¢â€¢â€¢â€¢" : "Optional for a local keyless route";
        KeyInfo.Text = saved && !reuse
            ? "Changing servers clears the saved key. Enter a key for this server if needed."
            : "Protected by Windows for your user account.";
    }

    private void RemoveKey(object sender, RoutedEventArgs e)
    {
        _forget = true;
        KeyBox.Clear();
        UpdateKeyHint(sender, e);
    }

    private void ShowModel()
    {
        var path = string.IsNullOrWhiteSpace(_path) ? LocalWhisper.DefaultModelPath : _path;
        bool exists = File.Exists(path);
        WhisperStatus.Text = exists ? "Installed" : "Setup needed";
        WhisperStatus.Foreground = (Brush)FindResource(exists ? "Accent" : "Subtle");
        WhisperPath.Text = exists ? path : "Multilingual base model from Hugging Face Â· 148 MB";
        WhisperPath.ToolTip = path;
        bool available = File.Exists(LocalWhisper.DefaultModelPath);
        GetWhisper.Content = available && _path.Length > 0 ? "Use base model" : available ? "Download again" : "Download base";
    }

    private void BrowseModel(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Select a trusted Whisper GGML model", Filter = "Whisper models|*.bin" };
        if (dialog.ShowDialog(this) != true) return;
        _path = dialog.FileName;
        ShowModel();
        Error("");
    }

    private async void DownloadModel(object sender, RoutedEventArgs e)
    {
        if (_download != null) { _download.Cancel(); return; }
        Error("");
        if (_path.Length > 0 && File.Exists(LocalWhisper.DefaultModelPath))
        {
            _path = "";
            ShowModel();
            return;
        }
        using var cts = new CancellationTokenSource();
        _download = cts;
        ChooseFile.IsEnabled = SaveButton.IsEnabled = false;
        DownloadBar.Value = 0;
        DownloadBar.Visibility = Visibility.Visible;
        GetWhisper.Content = "Cancel download";
        try
        {
            await LocalWhisper.DownloadAsync(new Progress<double>(x =>
            {
                if (_download != cts) return;
                DownloadBar.Value = x;
                WhisperStatus.Text = $"{x:0}%";
            }), cts.Token);
            _path = "";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Error(ex.Message); }
        finally
        {
            _download = null;
            DownloadBar.Visibility = Visibility.Collapsed;
            ChooseFile.IsEnabled = SaveButton.IsEnabled = true;
            ShowModel();
        }
    }

    private async void PlayVoice(object sender, RoutedEventArgs e)
    {
        if (_playing) { _preview.Stop(); return; }
        _playing = true;
        PreviewVoice.Content = "Stop";
        Error("");
        try
        {
            var sample = LanguageBox.SelectedItem as string is "Hindi" or "Hinglish"
                ? "à¤¨à¤®à¤¸à¥à¤¤à¥‡, à¤®à¥ˆà¤‚ à¤¬à¤¨à¥€ à¤¹à¥‚à¤à¥¤" : "Hi, I'm Bunny. I'm ready when you are.";
            await _preview.SpeakAsync(sample, Selected(VoiceBox), CancellationToken.None);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Error(ex.Message); }
        finally { _playing = false; PreviewVoice.Content = "Preview"; }
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        try
        {
            var url = OmniRoute.Root(EndpointBox.Text).AbsoluteUri.TrimEnd('/');
            if (string.IsNullOrWhiteSpace(ModelBox.Text)) throw new ArgumentException("Enter a vision model ID under Connection.");
            var secret = KeyBox.Password.Trim();
            var updated = _current with
            {
                Endpoint = url,
                ProtectedApiKey = secret.Length == 0 && !_forget && SameEndpoint()
                    ? _current.ProtectedApiKey : Preferences.ProtectSecret(secret),
                Model = ModelBox.Text.Trim(), Prompt = PromptBox.Text.Trim(),
                Mode = (SynthMode)Math.Clamp(ModeBox.SelectedIndex, 0, 2),
                Transcription = (TranscriptionSource)Math.Clamp(TranscriptionBox.SelectedIndex, 0, 3),
                WhisperFallback = WhisperFallbackBox.IsChecked == true,
                ChatGptTemporaryChat = TemporaryChatBox.IsChecked == true,
                IncludePromptInWeb = PromptInWebBox.IsChecked == true,
                Hotkey = string.IsNullOrWhiteSpace(HotkeyBox.Text) ? ShortcutCatalog.DefaultAskWithScreenshot : HotkeyBox.Text.Trim(),
                ShortcutSchemaVersion = Preferences.CurrentShortcutSchemaVersion,
                ShortcutPreset = (ShortcutPreset)Math.Clamp(ShortcutPresetBox.SelectedIndex, 0, 2),
                DictateHotkey = DictateKeyBox.Text.Trim(),
                AskHotkey = AskKeyBox.Text.Trim(),
                AskWithScreenshotHotkey = HotkeyBox.Text.Trim(),
                ScreenshotHotkey = ScreenshotKeyBox.Text.Trim(),
                ModeDockHotkey = ModeDockKeyBox.Text.Trim(),
                CancelHotkey = string.IsNullOrWhiteSpace(CancelKeyBox.Text) ? ShortcutCatalog.DefaultCancel : CancelKeyBox.Text.Trim(),
                HoldThresholdMs = (int)HoldThresholdSlider.Value,
                EnableSingleKeyDictation = SingleKeyDictationBox.IsChecked == true,
                ShortcutsPaused = PauseShortcutsBox.IsChecked == true,
                Quality = (int)QualitySlider.Value,
                Language = LanguageBox.SelectedItem as string ?? "Auto", Microphone = Selected(DeviceBox),
                Voice = Selected(VoiceBox), ModelFile = _path, ReadAloud = ReadAloudBox.IsChecked == true,
                AutoCopy = AutoCopyBox.IsChecked == true, SaveHistory = HistoryBox.IsChecked == true,
                SaveImages = ImagesBox.IsChecked == true && HistoryBox.IsChecked == true,
                PetScale = PetSize.Value, PetEnabled = ShowPet.IsChecked == true,
                HidePetFromCapture = HidePetFromCaptureBox.IsChecked == true,
                RunOnLogin = LoginBox.IsChecked == true, StartHidden = HiddenBox.IsChecked == true,
                CloseToTray = TrayBox.IsChecked == true,
                AutoInstallUpdates = AutoUpdateBox.IsChecked == true,
                VoicelineService = (Provider)Math.Clamp(VoicelineServiceBox.SelectedIndex, 0, 1),
                VoicelineKey = ParseTrigger(VoicelineKeyBox.SelectedItem as string ?? "Right Shift"),
                PipeMode = PipeModeBox.SelectedIndex switch
                {
                    1 => Preferences.Conversation,
                    >= 2 when PipeModeBox.SelectedIndex - 2 < _current.SlotOrder().Count() =>
                        _current.SlotOrder().ElementAt(PipeModeBox.SelectedIndex - 2),
                    _ => Preferences.Off
                },
                Sound = VoicelineSoundBox.IsChecked == true,
                ShowBrowser = ShowBrowserBox.IsChecked == true,
                AlwaysShowDock = AlwaysDockBox.IsChecked == true,
                ShowModeDock = ShowDockBox.IsChecked == true
            };
            _apply(updated);
            DialogResult = true;
        }
        catch (Exception ex) { Error(ex.Message); }
    }

    private void OnPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingShortcuts || ShortcutPresetBox.SelectedIndex < 0) return;
        var preset = (ShortcutPreset)Math.Clamp(ShortcutPresetBox.SelectedIndex, 0, 2);
        ApplyShortcutDraft(ShortcutCatalog.ApplyPreset(_current, preset));
    }

    private void ResetShortcuts(object sender, RoutedEventArgs e)
    {
        _loadingShortcuts = true;
        ShortcutPresetBox.SelectedIndex = (int)ShortcutPreset.Standard;
        _loadingShortcuts = false;
        ApplyShortcutDraft(ShortcutCatalog.ApplyPreset(_current, ShortcutPreset.Standard));
    }

    private void ApplyShortcutDraft(Preferences p)
    {
        _loadingShortcuts = true;
        DictateKeyBox.Text = p.DictateHotkey;
        AskKeyBox.Text = p.AskHotkey;
        HotkeyBox.Text = p.AskWithScreenshotHotkey;
        ScreenshotKeyBox.Text = p.ScreenshotHotkey;
        ModeDockKeyBox.Text = p.ModeDockHotkey;
        CancelKeyBox.Text = p.CancelHotkey;
        HoldThresholdSlider.Value = p.HoldThresholdMs;
        SingleKeyDictationBox.IsChecked = p.EnableSingleKeyDictation;
        _loadingShortcuts = false;
        UpdateShortcutValidation();
    }

    private void ClearShortcut(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name }) return;
        if (name == "CancelKeyBox") CancelKeyBox.Text = ShortcutCatalog.DefaultCancel;
        else if (FindName(name) is TextBox box) box.Text = "";
        UpdateShortcutValidation();
    }

    private void CaptureShortcutKey(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;
        if (e.Key is Key.Tab) return; // Keep Tab working for accessibility navigation.
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            e.Handled = true;
            return;
        }
        var mods = Keyboard.Modifiers;
        var parts = new List<string>(4);
        if ((mods & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((mods & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((mods & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((mods & ModifierKeys.Windows) != 0) parts.Add("Win");
        string keyName = key switch
        {
            Key.Escape => "Esc",
            Key.Return => "Enter",
            Key.Back => "Backspace",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemMinus => "-",
            Key.OemPlus => "+",
            Key.OemQuestion => "/",
            Key.OemSemicolon => ";",
            Key.OemTilde => "`",
            Key.OemOpenBrackets => "[",
            Key.OemCloseBrackets => "]",
            Key.OemPipe => "\\",
            Key.OemQuotes => "'",
            >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
            _ => key.ToString()
        };
        parts.Add(keyName);
        string combo = string.Join('+', parts);
        if (ShortcutCatalog.TryParse(combo, out var parsed, out _))
        {
            box.Text = parsed.Canonical;
            e.Handled = true;
        }
    }

    private void OnShortcutTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loadingShortcuts) UpdateShortcutValidation();
    }

    private Preferences BuildShortcutDraft() => _current with
    {
        DictateHotkey = DictateKeyBox.Text.Trim(),
        AskHotkey = AskKeyBox.Text.Trim(),
        AskWithScreenshotHotkey = HotkeyBox.Text.Trim(),
        ScreenshotHotkey = ScreenshotKeyBox.Text.Trim(),
        ModeDockHotkey = ModeDockKeyBox.Text.Trim(),
        CancelHotkey = string.IsNullOrWhiteSpace(CancelKeyBox.Text) ? ShortcutCatalog.DefaultCancel : CancelKeyBox.Text.Trim()
    };

    private void UpdateShortcutValidation()
    {
        if (ShortcutConflictText == null) return;
        var draft = BuildShortcutDraft();
        var conflicts = ShortcutCatalog.FindConflicts(draft);
        var errors = conflicts.Where(c => !c.IsWarning).ToList();
        var warnings = conflicts.Where(c => c.IsWarning).Select(c => c.Message).ToList();

        var altGrKeys = ShortcutCatalog.Definitions
            .Where(d => d.GlobalChord)
            .Select(d => ShortcutCatalog.GetBinding(draft, d.Action))
            .Where(ShortcutCatalog.MayConflictWithAltGr)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (altGrKeys.Count > 0)
            warnings.Add($"Note: {string.Join(", ", altGrKeys)} may overlap with AltGr on some international keyboard layouts.");

        if (errors.Count > 0)
        {
            ShortcutConflictText.Text = string.Join(" ", errors.Select(e => e.Message));
            ShortcutConflictText.Foreground = (Brush)FindResource("Danger");
            ShortcutConflictText.Visibility = Visibility.Visible;
        }
        else if (warnings.Count > 0)
        {
            ShortcutConflictText.Text = string.Join(" ", warnings);
            ShortcutConflictText.Foreground = (Brush)FindResource("Accent");
            ShortcutConflictText.Visibility = Visibility.Visible;
        }
        else
        {
            ShortcutConflictText.Visibility = Visibility.Collapsed;
        }
    }

    private static Synth.Core.Trigger ParseTrigger(string value) =>
        value.Replace(" ", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant() switch
        {
            "leftshift" => Synth.Core.Trigger.LeftShift,
            "rightalt" => Synth.Core.Trigger.RightAlt,
            "leftalt" => Synth.Core.Trigger.LeftAlt,
            _ => Synth.Core.Trigger.RightShift
        };
}


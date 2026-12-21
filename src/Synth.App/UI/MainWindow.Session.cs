using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Synth.Audio;
using Synth.Capture;
using Synth.Pet;
using Synth.Services;
using Microsoft.Win32;

namespace Synth.UI;

public partial class MainWindow
{
    private enum InputKind { AskNoScreenshot, AskWithScreenshot, Screenshot, Dictate, Compose }

    private CancellationTokenSource? _job;
    private TaskCompletionSource? _release;
    private MicrophoneRecorder? _recorder;
    private PetState _phase = PetState.Idle;
    private bool _usingHotkey;
    private bool _screenshotSession;
    private bool _showDictationPet;
    private bool _navigating;
    private bool _speaking, _petSpeaking;
    private int _speechId;
    private byte[]? _attachment;
    private string _petAnswer = "";
    private bool CanNavigate => _job == null && !_navigating && !_voiceBusy && !_setupActive && !_setupClosing;

    private async Task CaptureScreenshotAsync()
    {
        if (_quitting || _snipping) return;
        if (!CanNavigate || _settings != null || _voiceRecording)
        {
            Notify("Finish the current task before taking a screenshot.", true);
            return;
        }
        _snipping = true;
        try
        {
            string? appId = null;
            if (_prefs.Mode == SynthMode.ChatGPT)
            {
                try { appId = WindowCapture.ForegroundAppId(); }
                catch (InvalidOperationException) { appId = "[desktop]"; }
            }
            var image = await ScreenshotOverlay.CaptureAsync(_prefs.Quality, _lifetime.Token);
            if (image == null || _quitting) return;
            if (!CanNavigate || _settings != null || _voiceRecording)
            {
                Notify("Screenshot copied, but Synth is busy. Paste it into the chat when ready.", true);
                return;
            }
            SetAttachment(image);
            await RunAsync(InputKind.Screenshot, image, appId);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_quitting) Notify("Screenshot: " + Describe(ex), true); }
        finally { _snipping = false; }
    }

    private void SetPhase(PetState phase, string content = "")
    {
        _phase = phase;
        if (_usingHotkey || _showDictationPet)
        {
            _pet.SetImageStatus(_usingHotkey ? _recording.IncludeImage || _screenshotSession : false);
            _pet.Present(phase, content);
        }
        if (phase == PetState.Listening && _recorder is { } recorder)
            _pet.SetMicrophoneMeter(() => recorder.Level);
        else
            _pet.SetMicrophoneMeter(null);
        UpdateControls();
    }

    private void ScreenshotMicrophoneReady()
    {
        if (!_screenshotSession) return;
        _shortcuts.ScreenshotListening = true;
        UpdateControls();
    }

    private string AssistantName => _prefs.Mode switch
    {
        SynthMode.ChatGPT => "ChatGPT",
        SynthMode.Gemini => "Gemini",
        _ => "OmniRoute"
    };

    private string ListeningHint()
    {
        if (_screenshotSession)
            return $"Enter to ask · Esc to cancel\nSelection will be sent to {AssistantName}.";
        if (_usingHotkey)
        {
            string key = _recording.IncludeImage ? _prefs.AskWithScreenshotHotkey : _prefs.AskHotkey;
            string context = _recording.IncludeImage ? "with active window" : "voice only";
            string action = _recording.TriggerMode == RecordingTriggerMode.PushToTalk
                ? "Release to ask"
                : $"Press {key} again or release to ask";
            return $"{action} ({context}) · Esc to cancel";
        }
        return "Select ✓ in the composer when finished.";
    }

    private void UpdateControls()
    {
        bool busy = _job != null;
        bool dictating = _phase == PetState.Listening && !_usingHotkey;
        NewButton.IsEnabled = CompactNew.IsEnabled = ModelButton.IsEnabled = ClearButton.IsEnabled =
            HistoryRows.IsEnabled = MoreHistory.IsEnabled = Older.IsEnabled = Attach.IsEnabled = CanNavigate;
        CaptureButton.IsEnabled = CanNavigate && !_voiceRecording;
        Draft.IsReadOnly = busy || _navigating;
        _stopMenu.Enabled = busy || _speaking;
        Mic.IsEnabled = CanNavigate || dictating;
        Mic.Content = dictating ? "\uE73E" : "\uE720";
        Mic.Foreground = Paint(dictating ? "Accent" : "Subtle");
        Mic.ToolTip = dictating ? "Finish dictation" : "Dictate into the composer";
        Send.IsEnabled = !_navigating;
        Send.Content = busy || _speaking ? "\uE71A" : "\uE74A";
        Send.ToolTip = busy || _speaking ? "Stop (Esc)" : "Send (Enter)";
        string status = _phase switch
        {
            PetState.Loading => "Preparing microphone…",
            PetState.Listening => _screenshotSession ? "Listening · Enter to ask" :
                _usingHotkey ? (_recording.IncludeImage ? "Listening · With window image" : "Listening · Voice only")
                : "Listening · Select ✓ to finish",
            PetState.Transcribing => "Transcribing…",
            PetState.Thinking => $"Waiting for {AssistantName}…",
            PetState.Responding => "Replying…",
            _ => _speaking ? "Reading aloud" : ""
        };
        if (Status.Text != status)
        {
            Status.Text = status;
            if (System.Windows.Automation.Peers.AutomationPeer.ListenerExists(
                System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged))
                System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(Status)
                    ?.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
        }
        Mascot.State = _speaking ? PetState.Speaking : _phase;
        WelcomeHeading.Text = _phase switch
        {
            PetState.Loading => "Getting ready…",
            PetState.Listening => "Listening",
            PetState.Transcribing => "Transcribing…",
            _ => "What are we looking at?"
        };
        RefreshVoiceModeDock();
    }

    private async Task RunAsync(InputKind kind, byte[]? screenshot = null, string? screenshotAppId = null, nint targetHwnd = 0)
    {
        if (!CanNavigate || _quitting || _settings != null)
        {
            _recording.Reset();
            return;
        }
        if (kind == InputKind.Compose && string.IsNullOrWhiteSpace(Draft.Text) && _attachment == null) return;
        if (kind != InputKind.Compose &&
            (_prefs.Mode == SynthMode.OmniRoute || _prefs.Transcription == TranscriptionSource.LocalWhisper) &&
            !HasModel)
        {
            _recording.Reset();
            if (kind == InputKind.Dictate) Settings(voice: true);
            else
            {
                const string message = "Open Synth → Settings → Voice & audio to download Whisper or choose a local model.";
                _pet.Present(PetState.Error, message);
                Notify(message, true);
            }
            return;
        }
        if (_prefs.Mode != SynthMode.OmniRoute)
        {
            await RunWebAsync(kind, screenshot, screenshotAppId, targetHwnd);
            return;
        }

        StopSpeech();
        HideNotice();
        using var job = new CancellationTokenSource();
        _job = job;
        var token = job.Token;
        bool includeImage = kind is InputKind.AskWithScreenshot or InputKind.Screenshot;
        _screenshotSession = kind == InputKind.Screenshot;
        _usingHotkey = kind is InputKind.AskNoScreenshot or InputKind.AskWithScreenshot or InputKind.Screenshot;
        _shortcuts.VoiceRecordingActive = kind != InputKind.Compose;
        string question = Draft.Text.Trim();
        byte[]? image = kind == InputKind.Compose ? _attachment : (includeImage ? screenshot : null);
        var prefs = _prefs;
        bool streaming = false;
        ChatBlock? block = null;
        float[]? audio = null;
        try
        {
            if (kind != InputKind.Compose)
            {
                // Only capture the original foreground HWND when explicitly requested (AskWithScreenshot).
                Task<byte[]>? capture = kind == InputKind.AskWithScreenshot
                    ? WindowCapture.CaptureAsync(prefs.Quality, token, targetHwnd)
                    : null;
                _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _recorder = new MicrophoneRecorder();
                SetPhase(PetState.Loading, kind == InputKind.Screenshot
                    ? "Selection captured. Preparing microphone…"
                    : includeImage ? "Capturing active window. Preparing microphone…" : "Preparing microphone…");
                _recorder.Start(prefs.Microphone);
                if (_usingHotkey) _petAnswer = "";
                _recording.TryMarkListening();
                SetPhase(PetState.Listening, ListeningHint());
                ScreenshotMicrophoneReady();
                try
                {
                    await _release.Task.WaitAsync(TimeSpan.FromSeconds(175), token);
                }
                catch (TimeoutException)
                {
                    throw new InvalidOperationException("Recording stopped after 175 seconds. Try a shorter question.");
                }
                _release = null;
                _shortcuts.ScreenshotListening = false;
                _recording.TryMarkTranscribing();
                var stopping = _recorder.StopAsync();
                SetPhase(PetState.Transcribing);
                audio = await stopping;
                token.ThrowIfCancellationRequested();
                if (capture != null && includeImage) image = await capture;
                question = await _whisper.TranscribeAsync(audio, prefs.ModelFile, prefs.Language, token);
                token.ThrowIfCancellationRequested();
                Array.Clear(audio);
                audio = null;
                if (!_usingHotkey)
                {
                    Draft.SelectedText = (Draft.SelectionStart > 0 && !char.IsWhiteSpace(Draft.Text[Draft.SelectionStart - 1]) ? " " : "") + question;
                    Draft.CaretIndex = Draft.SelectionStart + Draft.SelectionLength;
                    Draft.Focus();
                    return;
                }
                NewChat(keepDraft: true);
            }
            else
            {
                if (question.Length == 0) question = "Describe this image.";
                Draft.Clear();
                SetAttachment(null);
                _pet.Dismiss();
            }

            _recording.TryMarkProcessing();
            SetPhase(PetState.Thinking, $"Waiting for {AssistantName}…");
            block = AddQuestion(question, includeImage || kind == InputKind.Compose ? image : null, prefs.Model);
            streaming = true;
            var progress = new Progress<string>(text =>
            {
                if (!streaming || token.IsCancellationRequested || _job != job) return;
                if (_phase != PetState.Responding)
                {
                    _phase = PetState.Responding;
                    UpdateControls();
                }
                block.Stream(text);
                if (!_usingHotkey) return;
                _petAnswer = text;
                _pet.Present(PetState.Responding, _prefs.ReadAloud ? "" : text);
            });
            var answer = await _route.AskAsync(prefs, [.. _context], question, includeImage || kind == InputKind.Compose ? image : null, progress, token);
            streaming = false;
            token.ThrowIfCancellationRequested();
            var turn = new Turn(question, answer, prefs.Model, prefs.Endpoint, DateTimeOffset.Now);
            Complete(block, turn);
            block = null;
            if (kind == InputKind.Screenshot && ReferenceEquals(_attachment, image)) SetAttachment(null);
            _context.Add(turn);
            if (_context.Count > 8) _context.RemoveAt(0);
            if (_usingHotkey) _petAnswer = answer;
            if (prefs.AutoCopy) await CopyAsync(answer, false);
            if (_usingHotkey && !token.IsCancellationRequested && !_prefs.ReadAloud)
                _pet.Present(PetState.Done, answer, true);
            if (_prefs.ReadAloud && !token.IsCancellationRequested) Read(answer, _usingHotkey);
            if (prefs.SaveHistory)
            {
                try
                {
                    await _history.AppendAsync(_chatId, turn, prefs.SaveImages ? image : null);
                    await RefreshHistoryAsync();
                }
                catch { Notify("The answer is available here, but local history couldn't be updated.", true); }
            }
        }
        catch (Exception ex)
        {
            streaming = false;
            bool cancelled = token.IsCancellationRequested;
            if (cancelled && kind == InputKind.Screenshot && ReferenceEquals(_attachment, screenshot))
                SetAttachment(null);
            if (cancelled)
                image = null;
            var message = cancelled ? "Stopped" : Describe(ex);
            if (block != null)
            {
                block.Interrupt(message);
                if (kind == InputKind.Compose)
                {
                    Draft.Text = question;
                    Draft.CaretIndex = Draft.Text.Length;
                    SetAttachment(image);
                }
            }
            if (_usingHotkey)
            {
                if (cancelled) _pet.Dismiss();
                else _pet.Present(PetState.Error, message);
            }
            if (!cancelled) Notify(message, true);
        }
        finally
        {
            job.Cancel();
            _recorder?.Dispose();
            _recorder = null;
            _pet.SetMicrophoneMeter(null);
            if (audio != null) Array.Clear(audio);
            _release = null;
            _shortcuts.ScreenshotListening = false;
            _shortcuts.VoiceRecordingActive = false;
            _recording.Reset();
            _job = null;
            _usingHotkey = false;
            _screenshotSession = false;
            _phase = PetState.Idle;
            if (!_quitting) UpdateControls();
        }
    }

    private void Cancel()
    {
        _recording.Cancel();
        _job?.Cancel();
        _voiceCts?.Cancel();
        if (!_quitting && _usingHotkey) _pet.Dismiss();
        StopSpeech();
    }

    private void StopSpeech(bool leaveAnswer = true)
    {
        if (!_speaking) return;
        ++_speechId;
        _speech.Stop();
        if (_browserSpeaking && _browser.Connected)
            _ = StopBrowserSpeechAsync();
        _browserSpeaking = false;
        if (leaveAnswer && !_quitting && _petSpeaking && _pet.IsVisible && _job?.IsCancellationRequested != true)
            _pet.Present(PetState.Done, _petAnswer, true);
        _petSpeaking = _speaking = false;
        if (!_quitting) UpdateControls();
    }

    private async void Read(string text, bool inPet)
    {
        if (string.IsNullOrWhiteSpace(text) || _quitting || _phase is PetState.Listening or PetState.Transcribing) return;
        StopSpeech();
        int id = ++_speechId;
        _speaking = true;
        _petSpeaking = inPet;
        if (inPet) _pet.Present(PetState.Speaking, text);
        UpdateControls();
        IProgress<SpeechProgress>? speechProgress = inPet
            ? new Progress<SpeechProgress>(p =>
            {
                if (id == _speechId && !_quitting)
                    _pet.AdvanceSpeech(p.SpokenNonWs, p.TotalNonWs);
            })
            : null;
        try { await _speech.SpeakAsync(text, _prefs.Voice, speechProgress, _lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (id == _speechId) Notify(Describe(ex), true); }
        finally
        {
            if (id == _speechId && !_quitting)
            {
                _petSpeaking = _speaking = false;
                if (inPet) _pet.Present(PetState.Done, text, true);
                UpdateControls();
            }
        }
    }

    private async Task CopyAsync(string value, bool feedback)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        for (int i = 0; i < 4 && !_quitting; i++)
        {
            try
            {
                Clipboard.SetText(value);
                if (feedback) Notify("Copied to clipboard");
                return;
            }
            catch (ExternalException) { await Task.Delay(60); }
        }
        Notify("The clipboard is busy. Use Copy to try again.", true);
    }

    private void OnSend(object sender, RoutedEventArgs e)
    {
        if (_job != null || _speaking) Cancel();
        else _ = RunAsync(InputKind.Compose);
    }

    private void OnMic(object sender, RoutedEventArgs e)
    {
        if (_release != null && !_usingHotkey) _release.TrySetResult();
        else _ = RunAsync(InputKind.Dictate);
    }

    private void OnDraftKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        _ = RunAsync(InputKind.Compose);
    }

    private void OnDraftChanged(object sender, TextChangedEventArgs e)
    {
        if (DraftHint != null) DraftHint.Visibility = ShowIf(Draft.Text.Length == 0);
    }

    private void SetAttachment(byte[]? data)
    {
        _attachment = data;
        DraftImage.Source = data == null ? null : Thumbnail(data, 180);
        AttachmentRow.Visibility = ShowIf(data != null);
    }

    private void OnRemoveAttachment(object sender, RoutedEventArgs e) => SetAttachment(null);

    private async void OnAttach(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Attach an image", Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff"
        };
        _navigating = true;
        UpdateControls();
        try
        {
            if (picker.ShowDialog(this) == true)
                SetAttachment(await WindowCapture.LoadImageAsync(picker.FileName, _prefs.Quality, _lifetime.Token));
        }
        catch (Exception ex) { Notify(Describe(ex), true); }
        finally { _navigating = false; UpdateControls(); Draft.Focus(); }
    }
}


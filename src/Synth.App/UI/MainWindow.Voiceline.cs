using System.Media;
using System.Windows;
using Synth.Browser;
using Synth.Input;
using Synth.Pet;
using Synth.VoicelineDock;

namespace Synth.UI;

public partial class MainWindow
{
    private CancellationTokenSource? _voiceCts;
    private TaskCompletionSource<bool>? _voiceFinish;
    private bool _voiceRecording, _voiceBusy, _voiceHold;
    private Stage _voiceStage;
    private Paste.Target _voiceTarget;
    private string? _voiceFailure, _pendingVoicePaste;
    private long _voicePasteExpires;
    private int _voicePipeRevision;
    private readonly Dictionary<string, SoundPlayer> _voiceSounds = [];

    private void OnShortcutEvent(ShortcutEvent ev)
    {
        if (_quitting || _settings != null || _pauseMenu.Checked) return;

        switch (ev.Action)
        {
            case ShortcutAction.ToggleModeDock:
                ToggleVoiceModeDock(openWithKeyboard: true);
                return;

            case ShortcutAction.ScreenshotSelect:
                if (_voiceBusy || _job != null || _snipping) return;
                _ = CaptureScreenshotAsync();
                return;

            case ShortcutAction.Dictate:
                if (_voiceBusy)
                {
                    if (!_voiceHold)
                    {
                        if (_voiceStage == Stage.Loading) _voiceCts?.Cancel();
                        else if (_voiceStage == Stage.Recording) _voiceFinish?.TrySetResult(true);
                    }
                    return;
                }
                if (!CanNavigate || _snipping) return;
                _voiceHold = false;
                _recording.TryBegin(ShortcutAction.Dictate, includeImage: false, RecordingTriggerMode.TapToggle, Environment.TickCount64);
                _voiceTarget = Paste.Target.Capture(ev.ForegroundWindow);
                _ = DictateVoicelineAsync(_voiceTarget);
                return;

            case ShortcutAction.AskNoScreenshot:
            case ShortcutAction.AskWithScreenshot:
                if (_job != null && _usingHotkey && !_screenshotSession)
                {
                    if (_recording.ActiveAction == ev.Action && _recording.IsHandsFree)
                        _release?.TrySetResult();
                    return;
                }
                if (!CanNavigate || _snipping) return;
                var kind = ev.IncludeImage ? InputKind.AskWithScreenshot : InputKind.AskNoScreenshot;
                _recording.TryBegin(ev.Action, ev.IncludeImage, RecordingTriggerMode.TapToggle, Environment.TickCount64);
                _ = RunAsync(kind, targetHwnd: ev.ForegroundWindow);
                return;
        }
    }

    private void OnShortcutHoldPromoted(ShortcutAction action)
    {
        if (action == ShortcutAction.Dictate && _voiceBusy)
        {
            _voiceHold = true;
            _recording.PromoteToHold();
            if (_voiceStage == Stage.Recording)
                SetVoiceStage(Stage.Recording, "Listening · release to finish");
            return;
        }

        if (action is ShortcutAction.AskNoScreenshot or ShortcutAction.AskWithScreenshot && _usingHotkey && !_screenshotSession)
        {
            _recording.PromoteToHold();
            if (_phase == PetState.Listening)
                _pet.Present(PetState.Listening, ListeningHint());
            UpdateControls();
        }
    }

    private void OnShortcutReleased(ShortcutAction action, bool wasHold)
    {
        if (action == ShortcutAction.Dictate && _voiceBusy)
        {
            if (wasHold)
            {
                if (_voiceStage == Stage.Loading) _voiceCts?.Cancel();
                else if (_voiceStage == Stage.Recording) _voiceFinish?.TrySetResult(true);
            }
            else
            {
                _voiceHold = false;
                _recording.ClassifyRelease(0, _prefs.HoldThresholdMs);
                if (_voiceStage == Stage.Recording)
                    SetVoiceStage(Stage.Recording, $"Listening · press {_prefs.DictateHotkey} to finish");
            }
            return;
        }

        if (action is ShortcutAction.AskNoScreenshot or ShortcutAction.AskWithScreenshot && _usingHotkey && !_screenshotSession)
        {
            if (wasHold)
            {
                _release?.TrySetResult();
            }
            else
            {
                _recording.ClassifyRelease(0, _prefs.HoldThresholdMs);
                if (_phase == PetState.Listening)
                    _pet.Present(PetState.Listening, ListeningHint());
                UpdateControls();
            }
        }
    }

    private void OnDockNavigationKey(DockNavKey navKey)
    {
        if (_quitting || !_modeDock.Visible)
        {
            _shortcuts.ModeDockListening = false;
            return;
        }
        bool handled = _modeDock.HandleNavigationKey(navKey);
        if (handled && (!_modeDock.Visible || !_modeDock.IsKeyboardActive))
            _shortcuts.ModeDockListening = false;
    }

    private void OnVoiceGesture(Gesture gesture, nint target)
    {
        if (_quitting || _settings != null) return;
        if (gesture == Gesture.ScreenshotFinish)
        {
            if (_screenshotSession && _release != null)
            {
                _shortcuts.ScreenshotListening = false;
                _release.TrySetResult();
            }
            return;
        }
        if (gesture == Gesture.Cancel)
        {
            // One-layer Esc dismissal: Mode Dock -> active interaction/recording -> nothing.
            if (_modeDock.IsKeyboardActive && _modeDock.HandleEscapeLayer())
            {
                _shortcuts.ModeDockListening = _modeDock.IsKeyboardActive;
                return;
            }
            if (_screenshotSession || _voiceBusy || _job != null || _speaking)
            {
                Cancel();
                return;
            }
            return;
        }
        if (_screenshotSession) return;
        if (_voiceBusy)
        {
            bool cancel = gesture == Gesture.Interruption && _voiceHold;
            bool finish = _voiceHold && gesture == Gesture.Release ||
                          !_voiceHold && gesture is Gesture.Tap or Gesture.Hold;
            if (!cancel && !finish) return;
            if (cancel || _voiceStage == Stage.Loading) _voiceCts?.Cancel();
            else if (_voiceStage == Stage.Recording) _voiceFinish?.TrySetResult(true);
            return;
        }
        if (gesture is not (Gesture.Tap or Gesture.Hold)) return;
        if (!CanNavigate || _snipping) return;
        _voiceHold = gesture == Gesture.Hold;
        _recording.TryBegin(ShortcutAction.Dictate, includeImage: false,
            _voiceHold ? RecordingTriggerMode.PushToTalk : RecordingTriggerMode.TapToggle, Environment.TickCount64);
        _voiceTarget = Paste.Target.Capture(target);
        _ = DictateVoicelineAsync(_voiceTarget);
    }

    private void SetVoiceStage(Stage stage, string label, string? failure = null, bool retry = false)
    {
        _voiceStage = stage;
        _voiceDock.Display(stage, label, failure, retry, _voiceRecording);
        RefreshVoiceModeDock();
    }

    private void RefreshVoiceModeDock()
    {
        if (_quitting || _modeDock.IsDisposed) return;
        bool show = _prefs.ShowModeDock && !_setupActive && !_setupClosing;
        _modeDock.Display(show, !_voiceBusy && _job == null && _settings == null);
        if (!show) _shortcuts.ModeDockListening = false;
    }

    private void HideVoiceModeDock()
    {
        _shortcuts.ModeDockListening = false;
        if (!_prefs.ShowModeDock) return;
        ToggleVoiceModeDock(openWithKeyboard: false);
    }

    private void ToggleVoiceModeDock(bool openWithKeyboard = false)
    {
        try
        {
            var next = _prefs with { ShowModeDock = !_prefs.ShowModeDock };
            next.Save();
            _prefs = next;
            RefreshVoiceModeDock();
            if (next.ShowModeDock && openWithKeyboard)
            {
                _modeDock.BeginKeyboardNavigation();
                _shortcuts.ModeDockListening = true;
            }
            else
            {
                _modeDock.EndKeyboardNavigation();
                _shortcuts.ModeDockListening = false;
            }
        }
        catch (Exception ex) { Notify("Could not change the mode dock: " + ex.Message, true); }
    }

    private void ActivateVoiceMode(int mode)
    {
        if (_voiceBusy || _job != null || mode < Preferences.Conversation || mode >= _prefs.Slots.Length) return;
        try
        {
            var next = _prefs with { PipeMode = mode };
            next.Save();
            _prefs = next;
            _voicePipeRevision++;
            RefreshVoiceModeDock();
        }
        catch (Exception ex) { Notify("Could not change the dictation mode: " + ex.Message, true); }
    }

    private void SaveDockPosition(int x, int y)
    {
        try
        {
            var next = _prefs with { DockX = x, DockY = y };
            next.Save();
            _prefs = next;
        }
        catch (Exception ex) { Notify("Could not save dock position: " + ex.Message, true); }
    }

    private void ShowVoiceError()
    {
        if (string.IsNullOrWhiteSpace(_voiceFailure)) return;
        MessageBox.Show(_voiceFailure, "Synth · Voiceline", MessageBoxButton.OK, MessageBoxImage.Warning);
        if (_pendingVoicePaste == null && !_voiceBusy)
        {
            _voiceFailure = null;
            SetVoiceStage(Stage.Idle, "Ready");
        }
    }

    private void VoiceCue(string name)
    {
        if (!_prefs.Sound) return;
        try
        {
            if (!_voiceSounds.TryGetValue(name, out var sound))
                _voiceSounds[name] = sound = new SoundPlayer(Preferences.Asset("sound_" + name + ".wav"));
            sound.Play();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    }

    private void DisposeVoiceSounds()
    {
        foreach (var sound in _voiceSounds.Values) sound.Dispose();
        _voiceSounds.Clear();
    }

    private async Task DictateVoicelineAsync(Paste.Target target)
    {
        if (_voiceBusy || _job != null || _quitting) return;
        _voiceBusy = _voiceRecording = true;
        _voiceFailure = _pendingVoicePaste = null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _voiceCts = cts;
        _voiceFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = cts.Token;
        bool microphoneMayBeLive = false, cueActive = false, pasted = false;
        try
        {
            var prefs = _prefs;
            SetVoiceStage(Stage.Loading, "Opening browser…");
            UpdateControls();
            await _browser.Open(prefs.ShowBrowser ? View.Visible : View.Hidden, prefs.VoicelineService, ct);
            var readiness = await _browser.Send("ready", ct, 20, clearDraft: true, channel: "dictation");
            if (readiness.Microphone == "denied")
                throw new InvalidOperationException(
                    $"Chrome blocked the microphone for {prefs.VoicelineService}. Open Services & accounts in Synth Settings to check it.");
            SetVoiceStage(Stage.Loading, "Starting microphone…");
            microphoneMayBeLive = true;
            await _browser.Send("start", ct, 13, channel: "dictation");
            ct.ThrowIfCancellationRequested();
            SetVoiceStage(Stage.Recording, _voiceHold ? "Listening · release to finish" : "Listening · press again to finish");
            VoiceCue("start");
            cueActive = true;
            await _voiceFinish.Task.WaitAsync(TimeSpan.FromSeconds(175), ct);
            VoiceCue("stop");
            cueActive = false;
            SetVoiceStage(Stage.Transcribing, "Transcribing…");
            var reply = await _browser.Send("stop", ct, 30, channel: "dictation");
            microphoneMayBeLive = false;
            if (reply.CloseSession) await _browser.Close();
            var text = reply.Text?.Trim();
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("No speech was received.");

            if (prefs.PipeMode != Preferences.Off)
            {
                string instructions = prefs.PipeMode >= 0 && prefs.PipeMode < prefs.Slots.Length
                    ? prefs.Slots[prefs.PipeMode].Prompt.Trim() : "";
                SetVoiceStage(Stage.Processing, "Applying AI Pipe…");
                if (prefs.VoicelineService == Provider.ChatGPT)
                {
                    if (!_browser.Connected)
                    {
                        await _browser.Open(prefs.ShowBrowser ? View.Visible : View.Hidden, prefs.VoicelineService, ct);
                        await _browser.Send("ready", ct, 20, clearDraft: true, channel: "dictation");
                    }
                    var pipe = new PipeSettings(prefs.PipeMode, _voicePipeRevision, instructions);
                    var prepared = await _browser.Send("preparePipe", ct, 22, aiPipe: pipe, channel: "dictation");
                    if (prepared.FreshChat) throw new InvalidOperationException("Could not prepare the selected AI Pipe mode.");
                    text = (await _browser.Send("ask", ct, 100, text, aiPipe: pipe, channel: "dictation")).Text?.Trim();
                }
                else
                {
                    var prompt = instructions.Length == 0 ? text :
                        "Apply the following instructions to the dictated text. Return only the result.\n\n" +
                        instructions + "\n\nDictated text:\n" + text;
                    text = await AskVoicelineGeminiAsync(prompt, ct);
                }
                if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("The browser returned an empty response.");
            }

            SetVoiceStage(Stage.Pasting, "Pasting…");
            bool dispatched = false;
            try
            {
                await Paste.Into(_shortcutDispatch.Handle, target, _browser.BrowserProcessId,
                    text, () => dispatched = true, ct);
                pasted = true;
            }
            catch when (!dispatched && !ct.IsCancellationRequested)
            {
                _pendingVoicePaste = text;
                _voicePasteExpires = Environment.TickCount64 + 120_000;
                throw;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _voiceFailure = "Voiceline: " + ex.Message;
            if (_pendingVoicePaste != null) _voiceFailure += " Select a text field and click the dock to retry within two minutes.";
            if (!_quitting) Notify(_voiceFailure, true);
        }
        finally
        {
            if (cueActive) VoiceCue("stop");
            if (microphoneMayBeLive)
            {
                try { await _browser.Close(); }
                catch { }
            }
            _voiceRecording = _voiceBusy = false;
            _voiceFinish = null;
            _voiceCts = null;
            _shortcuts.VoiceRecordingActive = false;
            _recording.Reset();
            if (!_quitting)
            {
                SetVoiceStage(pasted ? Stage.Complete : Stage.Idle, pasted ? "Paste sent" : "Ready",
                    _voiceFailure, _pendingVoicePaste != null);
                UpdateControls();
            }
        }
    }

    private async void RetryVoicePaste()
    {
        if (_voiceBusy || _job != null || _pendingVoicePaste is not { } text) return;
        if (Environment.TickCount64 >= _voicePasteExpires)
        {
            _pendingVoicePaste = null;
            _voiceFailure = "The paste retry expired. Please dictate again.";
            SetVoiceStage(Stage.Idle, "Paste expired", _voiceFailure);
            return;
        }
        _voiceBusy = true;
        var target = Paste.Target.Current;
        bool dispatched = false, pasted = false;
        try
        {
            SetVoiceStage(Stage.Pasting, "Pasting…");
            await Paste.Into(_shortcutDispatch.Handle, target, _browser.BrowserProcessId,
                text, () => dispatched = true, _lifetime.Token);
            _pendingVoicePaste = _voiceFailure = null;
            pasted = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (dispatched) _pendingVoicePaste = null;
            _voiceFailure = "Voiceline: " + ex.Message;
            Notify(_voiceFailure, true);
        }
        finally
        {
            _voiceBusy = false;
            if (!_quitting)
            {
                SetVoiceStage(pasted ? Stage.Complete : Stage.Idle, pasted ? "Paste sent" : "Ready",
                    _voiceFailure, _pendingVoicePaste != null);
                UpdateControls();
            }
        }
    }

    private async Task<string> AskVoicelineGeminiAsync(string prompt, CancellationToken ct)
    {
        await _browser.Open(_prefs.ShowBrowser ? View.Visible : View.Hidden, Provider.Gemini, ct);
        await _browser.Send("ready", ct, 20, clearDraft: true, channel: "voice-pipe");
        await _browser.Send("synthAskStart", ct, 25, prompt: prompt, channel: "voice-pipe");
        for (int i = 0; i < 240; i++)
        {
            var reply = await _browser.Send("synthAskPoll", ct, 8, channel: "voice-pipe");
            if (reply.Done && !string.IsNullOrWhiteSpace(reply.Text)) return reply.Text.Trim();
            await Task.Delay(500, ct);
        }
        throw new TimeoutException("Gemini did not finish processing the dictation.");
    }
}

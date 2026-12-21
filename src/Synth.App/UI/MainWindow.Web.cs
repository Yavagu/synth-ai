using Synth.Browser;
using Synth.Capture;
using Synth.Pet;
using Synth.Audio;
using Synth.Services;

namespace Synth.UI;

public partial class MainWindow
{
    private bool _browserSpeaking;
    private string _browserSpeechChannel = "synth";

    private async Task StopBrowserSpeechAsync()
    {
        try { await _browser.Send("readAloud", CancellationToken.None, 5, channel: _browserSpeechChannel, command: "stop"); }
        catch { }
    }

    private async Task RunWebAsync(InputKind kind, byte[]? screenshot, string? screenshotAppId, nint targetHwnd = 0)
    {
        StopSpeech();
        HideNotice();
        using var job = new CancellationTokenSource();
        _job = job;
        var token = job.Token;
        bool includeImage = kind is InputKind.AskWithScreenshot or InputKind.Screenshot;
        _screenshotSession = kind == InputKind.Screenshot;
        _usingHotkey = kind is InputKind.AskNoScreenshot or InputKind.AskWithScreenshot or InputKind.Screenshot;
        _showDictationPet = kind == InputKind.Dictate;
        _shortcuts.VoiceRecordingActive = kind != InputKind.Compose;
        var prefs = _prefs;
        ChatBlock? block = null;
        try
        {
            string? appId = null;
            if (prefs.Mode == SynthMode.ChatGPT)
            {
                if (kind == InputKind.AskNoScreenshot)
                {
                    try { appId = WindowCapture.ForegroundAppId(targetHwnd); }
                    catch (InvalidOperationException) { appId = null; }
                }
                else if (kind == InputKind.AskWithScreenshot)
                {
                    appId = WindowCapture.ForegroundAppId(targetHwnd);
                }
                else if (kind == InputKind.Screenshot)
                {
                    appId = screenshotAppId;
                }
            }
            // If no app window is focused (e.g. desktop), use a temporary chat for voice-only queries.
            bool forceTemp = kind == InputKind.AskNoScreenshot && appId == null;
            AppChat? appChat = appId == null ? null : AppChatStore.Get(appId);
            if (kind == InputKind.Compose && prefs.Mode == SynthMode.ChatGPT &&
                AppChatStore.ForLocalChat(_chatId) is { } selected)
            {
                appId = selected.App;
                appChat = selected.Chat;
            }
            string channel = _usingHotkey || appId != null ? "synth" : "compose";
            byte[]? image = kind == InputKind.Compose ? _attachment : (includeImage ? screenshot : null);
            string question = Draft.Text.Trim();

            if (kind != InputKind.Compose)
            {
                Task<byte[]>? capture = kind == InputKind.AskWithScreenshot
                    ? WindowCapture.CaptureAsync(prefs.Quality, token, targetHwnd)
                    : null;
                SetPhase(PetState.Loading, kind == InputKind.Screenshot
                    ? "Selection captured. Preparing microphone…"
                    : includeImage ? "Capturing active window. Preparing microphone…" : "Preparing microphone…");
                _recording.TryMarkListening();
                question = await BrowserTranscribeAsync(prefs, token, appId, appChat?.Url, forceTemp);
                if (capture != null && includeImage) image = await capture;
                if (!_usingHotkey)
                {
                    Draft.SelectedText = (Draft.SelectionStart > 0 &&
                        !char.IsWhiteSpace(Draft.Text[Draft.SelectionStart - 1]) ? " " : "") + question;
                    Draft.CaretIndex = Draft.SelectionStart + Draft.SelectionLength;
                    Draft.Focus();
                    if (_showDictationPet) _pet.Dismiss();
                    return;
                }
                if (appChat != null) await ShowAppChatAsync(appChat.LocalChatId, prefs.SaveHistory);
                else NewChat(keepDraft: true);
            }
            else
            {
                if (question.Length == 0) question = "Describe this image.";
                Draft.Clear();
                SetAttachment(null);
                _pet.Dismiss();
                if (appChat != null) await ShowAppChatAsync(appChat.LocalChatId, prefs.SaveHistory);
            }

            _recording.TryMarkProcessing();
            SetPhase(PetState.Thinking, $"Waiting for {AssistantName}…");
            byte[]? sentImage = includeImage || kind == InputKind.Compose ? image : null;
            block = AddQuestion(question, sentImage, AssistantName);
            var answer = await AskBrowserAsync(question, sentImage, prefs, token, channel, appId, appChat, forceTemp);
            token.ThrowIfCancellationRequested();
            var turn = new Turn(question, answer, prefs.Mode.ToString(), prefs.Mode.ToString(),
                DateTimeOffset.Now);
            Complete(block, turn);
            block = null;
            if (kind == InputKind.Screenshot && ReferenceEquals(_attachment, image)) SetAttachment(null);
            _context.Add(turn);
            if (_context.Count > 8) _context.RemoveAt(0);
            if (_usingHotkey) _petAnswer = answer;
            if (prefs.ReadAloud) _ = ReadBrowserAsync(answer, _usingHotkey, token, channel);
            else if (_usingHotkey) _pet.Present(PetState.Done, answer, true);
            if (prefs.AutoCopy) await CopyAsync(answer, false);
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
            var cancelled = token.IsCancellationRequested;
            if (cancelled && kind == InputKind.Screenshot && ReferenceEquals(_attachment, screenshot))
                SetAttachment(null);
            var message = cancelled ? "Stopped" : Describe(ex);
            block?.Interrupt(message);
            if (!cancelled && kind == InputKind.Screenshot && screenshot != null)
            {
                SetAttachment(screenshot);
                if (block != null && string.IsNullOrWhiteSpace(Draft.Text)) Draft.Text = block.Question;
                message += " Open chat to use the captured image.";
            }
            if (!cancelled && kind == InputKind.Compose && block != null)
            {
                Draft.Text = block.Question;
                Draft.CaretIndex = Draft.Text.Length;
                SetAttachment(block.Image);
            }
            if (_usingHotkey || _showDictationPet)
            {
                if (cancelled) _pet.Dismiss();
                else _pet.Present(PetState.Error, message);
            }
            if (!cancelled) Notify(message, true);
        }
        finally
        {
            _shortcuts.ScreenshotListening = false;
            _shortcuts.VoiceRecordingActive = false;
            _recording.Reset();
            _pet.SetMicrophoneMeter(null);
            _job = null;
            _usingHotkey = false;
            _screenshotSession = false;
            _showDictationPet = false;
            _phase = PetState.Idle;
            if (!_quitting) UpdateControls();
        }
    }

    private Provider BrowserProvider(Preferences prefs) =>
        prefs.Mode == SynthMode.Gemini ? Provider.Gemini : Provider.ChatGPT;

    private async Task<string> BrowserTranscribeAsync(Preferences prefs, CancellationToken ct,
        string? appId, string? appChat, bool forceTemporaryChat = false)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _release = release;
        if (prefs.Transcription == TranscriptionSource.LocalWhisper)
        {
            if (!HasModel)
            {
                _release = null;
                throw new InvalidOperationException("Download a Whisper model in Synth settings first.");
            }
            using var recorder = new MicrophoneRecorder();
            bool cueActive = false;
            try
            {
                recorder.Start(prefs.Microphone);
                _recorder = recorder;
                SetPhase(PetState.Listening, ListeningHint());
                ScreenshotMicrophoneReady();
                VoiceCue("start");
                cueActive = true;
                await release.Task.WaitAsync(TimeSpan.FromSeconds(175), ct);
                VoiceCue("stop");
                cueActive = false;
                SetPhase(PetState.Transcribing);
                var audio = await recorder.StopAsync();
                return await _whisper.TranscribeAsync(audio, prefs.ModelFile, prefs.Language, ct);
            }
            finally
            {
                if (cueActive) VoiceCue("stop");
                _release = null;
                _recorder = null;
            }
        }

        var service = prefs.Transcription == TranscriptionSource.Gemini
            ? Provider.Gemini : prefs.Transcription == TranscriptionSource.ChatGPT
                ? Provider.ChatGPT : BrowserProvider(prefs);
        var shared = _usingHotkey && service == BrowserProvider(prefs);
        var channel = shared ? "synth" : "dictation";
        bool microphoneMayBeLive = false, browserCueActive = false;
        try
        {
            await _browser.Open(prefs.ShowBrowser ? View.Visible : View.Hidden, service, ct,
                temporaryChat: shared && appId != null ? false : shared ? (forceTemporaryChat || prefs.ChatGptTemporaryChat) : true);
            var readiness = await _browser.Send("ready", ct, 20, clearDraft: true, channel: channel);
            if (readiness.Microphone == "denied")
                throw new InvalidOperationException(
                    $"Chrome blocked the microphone for {service}. Open Services & accounts in Synth Settings to check it.");
            if (shared && appId != null)
                await _browser.Send("prepareAppChat", ct, 25, channel: channel, chatUrl: appChat);
            if (_usingHotkey && !_screenshotSession && release.Task.IsCompleted)
                throw new InvalidOperationException("Released before the microphone was ready. Hold the shortcut until the start sound.");
            microphoneMayBeLive = true;
            await _browser.Send("start", ct, 13, channel: channel);
            if (_usingHotkey && !_screenshotSession && release.Task.IsCompleted)
                throw new InvalidOperationException("Released before the microphone was ready. Hold the shortcut until the start sound.");
            ct.ThrowIfCancellationRequested();
            SetPhase(PetState.Listening, ListeningHint());
            ScreenshotMicrophoneReady();
            VoiceCue("start");
            browserCueActive = true;
            await release.Task.WaitAsync(TimeSpan.FromSeconds(175), ct);
            _shortcuts.ScreenshotListening = false;
            VoiceCue("stop");
            browserCueActive = false;
            SetPhase(PetState.Transcribing);
            var reply = await _browser.Send("stop", ct, 30, channel: channel);
            microphoneMayBeLive = false;
            if (reply.CloseSession) await _browser.Close();
            if (!string.IsNullOrWhiteSpace(reply.Text)) return reply.Text.Trim();
            throw new InvalidOperationException("The browser returned an empty transcript.");
        }
        catch when (prefs.WhisperFallback && HasModel && !ct.IsCancellationRequested &&
                    !(_usingHotkey && !_screenshotSession && release.Task.IsCompleted))
        {
            if (browserCueActive) { VoiceCue("stop"); browserCueActive = false; }
            _shortcuts.ScreenshotListening = false;
            if (microphoneMayBeLive)
            {
                await _browser.Close();
                microphoneMayBeLive = false;
            }
            bool repeat = release.Task.IsCompleted;
            if (repeat) _release = release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Notify(repeat ? "Browser dictation failed. Please dictate again using local Whisper."
                : "Browser dictation was unavailable; using local Whisper.", true);
            using var recorder = new MicrophoneRecorder();
            recorder.Start(prefs.Microphone);
            _recorder = recorder;
            SetPhase(PetState.Listening, ListeningHint());
            ScreenshotMicrophoneReady();
            VoiceCue("start");
            bool cueActive = true;
            try
            {
                await release.Task.WaitAsync(TimeSpan.FromSeconds(175), ct);
                VoiceCue("stop");
                cueActive = false;
                SetPhase(PetState.Transcribing);
                var audio = await recorder.StopAsync();
                return await _whisper.TranscribeAsync(audio, prefs.ModelFile, prefs.Language, ct);
            }
            finally { if (cueActive) VoiceCue("stop"); }
        }
        finally
        {
            if (browserCueActive) VoiceCue("stop");
            if (microphoneMayBeLive)
            {
                try { await _browser.Close(); }
                catch { }
            }
            _shortcuts.ScreenshotListening = false;
            _release = null;
            _recorder = null;
        }
    }

    private async Task<string> AskBrowserAsync(string question, byte[]? image, Preferences prefs,
        CancellationToken ct, string channel, string? appId, AppChat? appChat, bool forceTemporaryChat = false)
    {
        var service = BrowserProvider(prefs);
        bool temporaryChat = appId == null && (forceTemporaryChat || prefs.ChatGptTemporaryChat);
        await _browser.Open(prefs.ShowBrowser ? View.Visible : View.Hidden, service, ct,
            temporaryChat: temporaryChat);
        await _browser.Send("ready", ct, 20, clearDraft: true, channel: channel,
            temporaryChat: temporaryChat);
        if (appId != null)
            await _browser.Send("prepareAppChat", ct, 25, channel: channel, chatUrl: appChat?.Url);
        const string concise = "Answer the user's request directly and concisely. Give only what is needed, unless more detail is requested.";
        var instructions = (prefs.IncludePromptInWeb && !string.IsNullOrWhiteSpace(prefs.Prompt)
            ? concise + "\n" + prefs.Prompt.Trim()
            : concise) + "\n" + Preferences.LanguagePrompt;
        var browserPrompt = instructions + "\n\nUser request:\n" + question;
        await _browser.Send("synthAskStart", ct, 25, prompt: browserPrompt, channel: channel,
            imageBase64: image == null ? null : Convert.ToBase64String(image),
            temporaryChat: temporaryChat);

        bool tracked = appId == null, trackFailed = false;
        async Task TrackAsync()
        {
            if (tracked || trackFailed || appId == null || appChat == null) return;
            try
            {
                var url = appChat.Url;
                if (url == null)
                    url = (await _browser.Send("getAppChatUrl", ct, 5, channel: channel)).Url;
                if (url == null) return;
                AppChatStore.Save(appId, appChat with { Url = url, MessageCount = appChat.MessageCount + 1 });
                tracked = true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                trackFailed = true;
                Notify("The app chat could not be saved: " + ex.Message, true);
            }
        }
        // Count a submitted prompt even if response generation later fails.
        await TrackAsync();
        for (int i = 0; i < 360; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!tracked && i % 5 == 0) await TrackAsync();
            var reply = await _browser.Send("synthAskPoll", ct, 8, channel: channel);
            if (reply.Done && !string.IsNullOrWhiteSpace(reply.Text))
            {
                if (!tracked && !trackFailed)
                    Notify("Answer received, but ChatGPT did not provide a chat link to save.", true);
                return reply.Text.Trim();
            }
            await Task.Delay(200, ct);
        }
        await _browser.Send("synthAskStop", CancellationToken.None, 5, channel: channel);
        throw new TimeoutException("The browser assistant did not finish responding.");
    }

    private async Task ReadBrowserAsync(string text, bool inPet, CancellationToken ct, string channel)
    {
        if (_quitting || !_prefs.ReadAloud) return;
        int id = ++_speechId;
        _speaking = true;
        _browserSpeaking = true;
        _browserSpeechChannel = channel;
        _petSpeaking = inPet;
        if (inPet) _pet.Present(PetState.Speaking, text, canPause: true);
        UpdateControls();
        try
        {
            await _browser.Send("readAloud", ct, 12, channel: channel, command: "play");
            // Browser speech has no word-boundary metadata. Estimate word timing
            // while playback is active; Windows speech retains its precise cues.
            var words = System.Text.RegularExpressions.Regex.Matches(text, @"\S+")
                .Select(m => m.Value.Count(c => !char.IsWhiteSpace(c))).ToArray();
            int total = words.Sum(), revealed = 0, index = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var last = clock.Elapsed;
            double playingSeconds = 0;
            bool started = false;
            while (id == _speechId && !ct.IsCancellationRequested && !_quitting)
            {
                await Task.Delay(200, ct);
                if (id != _speechId) break;
                var state = await _browser.Send("readAloud", ct, 5, channel: channel);
                var now = clock.Elapsed;
                if (state.VoiceState == "playing")
                {
                    started = true;
                    playingSeconds += (now - last).TotalSeconds;
                }
                last = now;
                int target = Math.Min(words.Length, (int)(playingSeconds * 2.5) + 1);
                while (index < target) revealed += words[index++];
                if (inPet && state.VoiceState == "playing") _pet.AdvanceSpeech(revealed, total);
                if (state.VoiceState is "stopped" or null && (started || now.TotalSeconds >= 5)) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (id == _speechId && !_quitting) Notify(ex.Message, true); }
        finally
        {
            if (id == _speechId)
            {
                _browserSpeaking = false;
                _speaking = false;
                _petSpeaking = false;
                if (inPet && !_quitting) _pet.Present(PetState.Done, text, true);
                if (!_quitting) UpdateControls();
            }
        }
    }

    private async Task ToggleBrowserSpeechAsync()
    {
        if (_prefs.Mode == SynthMode.OmniRoute)
        {
            StopSpeech();
            return;
        }
        if (!_speaking || !_browser.Connected) return;
        try
        {
            var state = await _browser.Send("readAloud", CancellationToken.None, 5,
                channel: _browserSpeechChannel);
            var command = state.VoiceState == "playing" ? "pause" : "resume";
            await _browser.Send("readAloud", CancellationToken.None, 8, channel: _browserSpeechChannel,
                command: command);
        }
        catch (Exception ex) { Notify(ex.Message, true); }
    }
}

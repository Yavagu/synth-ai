using System.Windows;
using System.Windows.Media;
using Synth.Browser;

namespace Synth.UI;

public partial class MainWindow
{
    private enum SetupStep { Welcome, Extension, ChatGPT, GeminiChoice, Gemini }

    private SetupStep _setupStep;
    private CancellationTokenSource? _setupCts;
    private bool _setupActive, _setupClosing, _setupBusy, _setupBrowserOwned, _setupMicDone, _setupGeminiOnly;

    private void OnAccountSetup(object sender, RoutedEventArgs e) => ShowSetup();

    private void ShowSetup(bool geminiOnly = false)
    {
        if (_quitting || _setupActive || _setupClosing) return;
        if (_job != null || _voiceBusy || _snipping || _settings != null)
        {
            Notify("Finish the current task before opening account setup.", true);
            return;
        }
        Restore();
        StopSpeech();
        _setupCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _setupActive = true;
        _setupGeminiOnly = geminiOnly;
        _setupBusy = _setupBrowserOwned = false;
        _voiceHook.Enabled = false;
        Layout.IsEnabled = false;
        SetupOverlay.Visibility = Visibility.Visible;
        SetSetupStep(SetupStep.Welcome);
        UpdateControls();
        SetupNext.Focus();
    }

    private void SetSetupStep(SetupStep step)
    {
        _setupStep = step;
        SetupStatus.Text = "";
        SetupPathRow.Visibility = step == SetupStep.Extension ? Visibility.Visible : Visibility.Collapsed;
        SetupOpenService.Visibility = step is SetupStep.ChatGPT or SetupStep.Gemini ? Visibility.Visible : Visibility.Collapsed;
        SetupServiceActions.Visibility = step is SetupStep.ChatGPT or SetupStep.Gemini ? Visibility.Visible : Visibility.Collapsed;
        bool offerGemini = !_setupGeminiOnly && step is (SetupStep.GeminiChoice or SetupStep.Gemini);
        SetupUseChatGpt.Visibility = ShowIf(offerGemini);
        SetupSkipGemini.Visibility = ShowIf(offerGemini);
        SetupGuide.Visibility = ShowIf(step is SetupStep.Extension or SetupStep.ChatGPT or SetupStep.Gemini);
        _setupMicDone = false;
        switch (step)
        {
            case SetupStep.Welcome:
                SetupEyebrow.Text = "Browser setup";
                SetupHeading.Text = "Connect your browser accounts";
                SetupDescription.Text = "Synth will open its dedicated Chrome window. Connect the extension, then sign in to ChatGPT and allow microphone access in Chrome. " +
                    "Gemini is optional and can be set up later in Settings.";
                SetupNext.Content = "Start setup";
                break;
            case SetupStep.Extension:
                SetupEyebrow.Text = "1 of 3 · Extension";
                SetupHeading.Text = "Connect Synth to Chrome";
                SetupDescription.Text = "Synth will open its dedicated Chrome window and try to install the bundled extension. " +
                    "If it can’t, turn on Developer mode in Chrome, choose Load unpacked, and select the folder below.";
                SetupPath.Text = BrowserSession.ExtensionPath;
                SetupGuide.ShowExtension(BrowserSession.ExtensionPath);
                SetupNext.Content = "Check extension";
                break;
            case SetupStep.ChatGPT:
                SetupEyebrow.Text = "2 of 3 · ChatGPT";
                SetupHeading.Text = "Connect ChatGPT";
                SetupDescription.Text = "First sign in in Chrome. Then choose Give permission and select " +
                    "“Allow while visiting the site.” Synth will stop the test recording automatically. " +
                    "Chrome may ask again after the visit ends.";
                SetupLoginLabel.Text = "1. Sign in to ChatGPT";
                SetupGuide.ShowMicrophone("ChatGPT");
                SetupNext.Content = "Check and continue";
                break;
            case SetupStep.GeminiChoice:
                SetupEyebrow.Text = "3 of 3 · Optional";
                SetupHeading.Text = "Add Gemini?";
                SetupDescription.Text = "ChatGPT is connected. Adding Gemini opens a new Chrome window and may end ChatGPT’s current microphone permission. " +
                    "You can skip this step and add Gemini later in Settings.";
                SetupNext.Content = "Set up Gemini";
                break;
            case SetupStep.Gemini:
                SetupEyebrow.Text = _setupGeminiOnly ? "Browser setup" : "3 of 3 · Optional";
                SetupHeading.Text = "Connect Gemini";
                SetupDescription.Text = "First sign in in Chrome. Then choose Give permission and select " +
                    "“Allow while visiting the site.” Synth will stop the test recording automatically. " +
                    "ChatGPT's visit-scoped permission may need to be granted again when you return to it.";
                SetupLoginLabel.Text = "1. Sign in to Gemini";
                SetupGuide.ShowMicrophone("Gemini");
                SetupNext.Content = "Finish setup";
                break;
        }
    }

    private void SetSetupBusy(bool busy)
    {
        _setupBusy = busy;
        SetupNext.IsEnabled = !busy;
        SetupOpenService.IsEnabled = !busy;
        SetupLogin.IsEnabled = !busy;
        SetupMic.IsEnabled = !busy;
        SetupSkipGemini.IsEnabled = !busy;
        SetupUseChatGpt.IsEnabled = !busy;
        // The user can always cancel a slow connection check.
        SetupLater.IsEnabled = true;
    }

    private async void OnSetupNext(object sender, RoutedEventArgs e)
    {
        if (!_setupActive || _setupBusy || _setupCts == null) return;
        var ct = _setupCts.Token;
        SetSetupBusy(true);
        try
        {
            switch (_setupStep)
            {
                case SetupStep.Welcome:
                    SetupStatus.Text = "Opening the dedicated Chrome window…";
                    _setupBrowserOwned = true;
                    await _browser.Open(View.Setup, Provider.ChatGPT, ct);
                    var extensionsOpened = await SetupNavigation.OpenExtensionsAsync(_browser.BrowserProcessId, ct);
                    ct.ThrowIfCancellationRequested();
                    string? fallback = null;
                    if (!extensionsOpened) fallback =
                        "Chrome could not open Extensions automatically. In the dedicated Chrome window, enter chrome://extensions in the address bar.";
                    else
                    {
                        SetupStatus.Text = "Opening Chrome's extension folder picker…";
                        bool pickerOpened = await SetupNavigation.PromptForExtensionAsync(_browser.BrowserProcessId, ct);
                        if (pickerOpened)
                        {
                            SetupStatus.Text = "Selecting the Synth extension folder…";
                            bool selected = await SetupNavigation.SelectExtensionFolderAsync(
                                _browser.BrowserProcessId, BrowserSession.ExtensionPath, ct);
                            if (selected)
                            {
                                SetupStatus.Text = "Checking the extension connection…";
                                try
                                {
                                    await _browser.ConnectSetupAsync(ct);
                                }
                                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                                catch (Exception ex)
                                {
                                    fallback = "The extension could not be confirmed yet. Check it in Chrome, then try again. " + ex.Message;
                                }
                                if (fallback == null)
                                {
                                    await SwitchSetupServiceAsync(Provider.ChatGPT, ct);
                                    SetSetupStep(SetupStep.ChatGPT);
                                    break;
                                }
                            }
                            else fallback = "Select the extension folder shown below in Chrome, then check the connection.";
                        }
                        else fallback = "In Chrome, turn on Developer mode and choose Load unpacked, then select the folder below.";
                    }
                    SetSetupStep(SetupStep.Extension);
                    SetupStatus.Text = fallback ?? "Check the extension in Chrome, then try again.";
                    break;
                case SetupStep.Extension:
                    SetupStatus.Text = "Checking the extension connection…";
                    await _browser.ConnectSetupAsync(ct);
                    await SwitchSetupServiceAsync(Provider.ChatGPT, ct);
                    ct.ThrowIfCancellationRequested();
                    SetSetupStep(SetupStep.ChatGPT);
                    break;
                case SetupStep.GeminiChoice:
                    await SwitchSetupServiceAsync(Provider.Gemini, ct);
                    ct.ThrowIfCancellationRequested();
                    SetSetupStep(SetupStep.Gemini);
                    break;
                case SetupStep.ChatGPT:
                case SetupStep.Gemini:
                    if (!_setupMicDone)
                    {
                        SetupStatus.Text = "Sign in, then use Give permission to check the microphone before continuing.";
                        break;
                    }
                    var service = _setupStep == SetupStep.ChatGPT ? Provider.ChatGPT : Provider.Gemini;
                    SetupStatus.Text = $"Checking {service}…";
                    var reply = await _browser.Send("ready", ct, 20, channel: "setup",
                        serviceOverride: service);
                    if (reply.Microphone is "denied" or "prompt")
                    {
                        SetupStatus.Text = reply.Microphone == "denied"
                            ? "The microphone is blocked. Allow it in Chrome's site controls, then try again."
                            : "Chrome is still waiting for microphone permission. Use the site's microphone button and choose Allow.";
                        break;
                    }
                    if (_setupStep == SetupStep.ChatGPT)
                    {
                        SetSetupStep(SetupStep.GeminiChoice);
                    }
                    else
                    {
                        await FinishSetupAsync();
                    }
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_setupActive && !ct.IsCancellationRequested) SetupStatus.Text = ex.Message;
        }
        finally
        {
            if (_setupActive && !ct.IsCancellationRequested) SetSetupBusy(false);
        }
    }

    private async Task OpenSetupServiceAsync(Provider service, CancellationToken ct)
    {
        try { await _browser.Send("setupOpen", ct, 10, channel: "setup", serviceOverride: service); }
        catch (InvalidOperationException ex) when (ex.Message == "Action unavailable.")
        {
            throw new InvalidOperationException("Chrome is using an older Synth extension. Reload it on the Extensions page, then reopen account setup.", ex);
        }
    }

    private async void BeginGeminiSetup()
    {
        ShowSetup(geminiOnly: true);
        if (!_setupActive || !_setupGeminiOnly || _setupCts == null) return;
        var ct = _setupCts.Token;
        SetSetupBusy(true);
        _setupBrowserOwned = true;
        try
        {
            await SwitchSetupServiceAsync(Provider.Gemini, ct);
            ct.ThrowIfCancellationRequested();
            SetSetupStep(SetupStep.Gemini);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (_setupActive) SetupStatus.Text = ex.Message; }
        finally { if (_setupActive && !ct.IsCancellationRequested) SetSetupBusy(false); }
    }

    private async void OnSkipGemini(object sender, RoutedEventArgs e)
    {
        if (!_setupActive || _setupBusy || _setupGeminiOnly ||
            _setupStep is not (SetupStep.GeminiChoice or SetupStep.Gemini)) return;
        SetSetupBusy(true);
        try { await FinishSetupAsync(skippedGemini: true); }
        catch (Exception ex) { if (_setupActive) SetupStatus.Text = ex.Message; }
        finally { if (_setupActive) SetSetupBusy(false); }
    }

    private async Task FinishSetupAsync(bool skippedGemini = false)
    {
        var next = _prefs with
        {
            Configured = true,
            ShowBrowser = true,
            Mode = !_setupGeminiOnly && SetupUseChatGpt.IsChecked == true ? SynthMode.ChatGPT : _prefs.Mode
        };
        if (skippedGemini && _setupStep == SetupStep.Gemini)
            await _browser.Close();
        else
            _browser.KeepSetupSession();
        next.Save();
        _prefs = next;
        _setupBrowserOwned = false;
        await CloseSetupAsync();
        if (!_quitting)
        {
            ApplyView();
            Notify(skippedGemini ? "Setup complete. Set up Gemini later in Settings." : "Setup complete. Synth is ready.");
        }
    }

    private async Task SwitchSetupServiceAsync(Provider service, CancellationToken ct)
    {
        SetupStatus.Text = $"Opening {service} in a new Chrome window…";
        try
        {
            // Open closes our previous dedicated browser before launching this service.
            // The private profile remains in place, preserving extension and sign-ins.
            await _browser.Open(View.Setup, service, ct, setupExtensions: false);
            ct.ThrowIfCancellationRequested();
            await _browser.ConnectSetupAsync(ct, 20);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            try { await _browser.Close(); } catch { }
            if (_setupActive)
            {
                _setupGeminiOnly = false;
                SetSetupStep(SetupStep.Welcome);
            }
            throw new InvalidOperationException(
                $"Could not open the new {service} window. Start setup again. {ex.Message}", ex);
        }
    }

    private async void OnSetupOpenService(object sender, RoutedEventArgs e)
    {
        if (!_setupActive || _setupBusy || _setupCts == null) return;
        var ct = _setupCts.Token;
        SetSetupBusy(true);
        try
        {
            await OpenSetupServiceAsync(_setupStep == SetupStep.ChatGPT ? Provider.ChatGPT : Provider.Gemini, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (_setupActive) SetupStatus.Text = ex.Message; }
        finally { if (_setupActive && !ct.IsCancellationRequested) SetSetupBusy(false); }
    }

    private async void OnSetupLogin(object sender, RoutedEventArgs e)
    {
        if (!_setupActive || _setupBusy || _setupCts == null) return;
        var ct = _setupCts.Token;
        SetSetupBusy(true);
        try
        {
            var service = _setupStep == SetupStep.ChatGPT ? Provider.ChatGPT : Provider.Gemini;
            var reply = await _browser.Send("setupLogin", ct, 10, channel: "setup", serviceOverride: service);
            SetupStatus.Text = reply.Text ?? "Complete sign-in in Chrome, then return here.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (_setupActive) SetupStatus.Text = "Open the service tab and sign in there: " + ex.Message; }
        finally { if (_setupActive && !ct.IsCancellationRequested) SetSetupBusy(false); }
    }

    private async void OnSetupMic(object sender, RoutedEventArgs e)
    {
        if (!_setupActive || _setupBusy || _setupCts == null) return;
        var ct = _setupCts.Token;
        SetSetupBusy(true);
        bool attempted = false;
        try
        {
            var service = _setupStep == SetupStep.ChatGPT ? Provider.ChatGPT : Provider.Gemini;
            SetupStatus.Text = "In Chrome, choose “Allow while visiting the site.” Synth will stop the test automatically.";
            attempted = true;
            var reply = await _browser.Send("setupMic", ct, 65, channel: "setup", serviceOverride: service);
            if (reply.CloseSession)
            {
                await ResetSetupAfterMicAsync(reply.Text ?? "The microphone test could not be safely stopped.");
                return;
            }
            _setupMicDone = reply.Microphone == "granted";
            SetupStatus.Text = _setupMicDone
                ? "Microphone access is ready; the test recording has stopped. Return here and continue."
                : reply.Text ?? "Microphone access was not granted. Check Chrome's site controls and try again.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_setupActive && attempted) await ResetSetupAfterMicAsync("The microphone check was interrupted: " + ex.Message);
            else if (_setupActive) SetupStatus.Text = ex.Message;
        }
        finally { if (_setupActive && !ct.IsCancellationRequested) SetSetupBusy(false); }
    }

    private async Task ResetSetupAfterMicAsync(string reason)
    {
        // Close the dedicated browser if the test might still be recording.
        try { await _browser.Close(); }
        catch { }
        _setupBrowserOwned = false;
        if (!_setupActive) return;
        SetSetupStep(SetupStep.Welcome);
        SetupStatus.Text = reason + " The setup browser was closed for safety. Start setup again.";
    }

    private void OnSetupCopy(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(BrowserSession.ExtensionPath);
            SetupStatus.Text = "Extension folder path copied.";
        }
        catch (Exception ex) { SetupStatus.Text = "Couldn't copy the path: " + ex.Message; }
    }

    private async void OnSetupLater(object sender, RoutedEventArgs e) => await CloseSetupAsync();

    private async Task CloseSetupAsync()
    {
        if (!_setupActive || _setupClosing) return;
        _setupClosing = true;
        _setupActive = false;
        var cts = _setupCts;
        _setupCts = null;
        cts?.Cancel();
        try
        {
            if (_setupBrowserOwned) await _browser.Close();
        }
        catch (Exception ex) { if (!_quitting) Notify("Could not close the setup browser: " + ex.Message, true); }
        finally
        {
            cts?.Dispose();
            _setupBrowserOwned = false;
            _setupClosing = false;
            if (!_quitting)
            {
                SetupOverlay.Visibility = Visibility.Collapsed;
                Layout.IsEnabled = true;
                _voiceHook.Enabled = true;
                RefreshVoiceModeDock();
                UpdateControls();
            }
        }
    }
}

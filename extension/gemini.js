const editor = () => first('.ql-editor[role="textbox"], .ql-editor, rich-textarea [contenteditable="true"], [data-test-id="prompt-input"][contenteditable="true"], [data-testid="prompt-input"][contenteditable="true"], [data-lexical-editor="true"][contenteditable="true"], [contenteditable="true"][role="textbox"]');
const stopMic = () => first('button[aria-label*="stop listening" i], button[aria-label*="stop recording" i], button[aria-label*="stop dictation" i], button[aria-label*="stop dictating" i], button[aria-label*="stop microphone" i], button[aria-label*="turn off microphone" i]');
// Prefer actual buttons. The similarly named custom element is only a container,
// and clicking it does not reliably activate Gemini's microphone.
const mic = () => stopMic() || first('speech-dictation-mic-button button, button.speech_dictation_mic_button, .speech_dictation_mic_button button, button[aria-label*="microphone" i], button[aria-label*="start listening" i], button[aria-label*="dictat" i], button[aria-label*="voice input" i], button[aria-label*="voice typing" i], button[title*="microphone" i], button[title*="dictat" i], button[data-test-id*="dictation" i], button[data-testid*="dictation" i]');
const sendBtn = () => first('button.send-button, button[aria-label*="Send message" i], button[aria-label*="Send" i]:not([aria-label*="Stop" i])');
const stopGen = () => first('button.stop-button, button[aria-label*="Stop response" i], button[aria-label*="Stop generating" i], button[aria-label*="Stop" i]:not([aria-label*="listening" i]):not([aria-label*="recording" i]):not([aria-label*="dictation" i]):not([aria-label*="microphone" i])');
const modelResponses = () => [...document.querySelectorAll('model-response, .response-container, [data-test-id="model-response"]')].filter(visible);

let activeSynthAsk = null;
// A completed transcription can remain in Gemini's controlled editor even
// when its delete command is rejected. Only bypass cleanup for text that this
// page just transcribed, never for an unrelated or subsequently edited draft.
let pendingTranscript = null;
const isPendingTranscript = () => !!pendingTranscript && read(editor()) === pendingTranscript;
let pausedAudioElement = null;
let softPaused = false;

function listening() {
  const b = mic();
  return !!(b && (stopMic() || b.matches(".mic-on, .listening, .recording") ||
    b.querySelector(".mic-on, .listening, .recording") || b.getAttribute("aria-pressed") === "true"));
}

function extractGeminiMarkdown(responseNode) {
  if (!responseNode) return "";
  const body = responseNode.querySelector('message-content .markdown, .model-response-text .markdown, message-content, .model-response-text') || responseNode;
  const snapshot = body.cloneNode(true);
  // In Gemini's current layout the answer precedes the action bar; page UI
  // such as its disclaimer can appear as sibling text after that bar.
  if (body === responseNode && responseNode.matches?.('[data-test-id="model-response"]')) {
    const toolbar = snapshot.querySelector('[data-testid="chat-response-action-bar"]');
    if (toolbar?.parentElement === snapshot) {
      while (toolbar.nextSibling) toolbar.nextSibling.remove();
    }
  }
  snapshot.querySelectorAll('[hidden], [aria-hidden="true"], .sr-only, button, [role="button"], [role="toolbar"], [data-testid="chat-response-action-bar"], tts-control, .response-container-footer, svg')
    .forEach(el => el.remove());
  const md = domToMarkdown(snapshot);
  return md || read(snapshot);
}

function findGeminiTtsButtons(responseNode) {
  const scope = responseNode || modelResponses().at(-1) || document;
  const buttons = [...scope.querySelectorAll('tts-control button, button[aria-label*="Listen" i], button[aria-label*="Pause" i], button[aria-label*="Resume" i], button[aria-label*="Stop" i], button[data-test-id*="tts" i]')].filter(visible);
  const listenBtn = buttons.find(b => /listen|read aloud|play|resume/i.test((b.ariaLabel || b.getAttribute("mattooltip") || b.innerText || "").trim()) ||
    b.querySelector('mat-icon[fonticon="volume_up"], mat-icon[fonticon="play_arrow"]'));
  const pauseBtn = buttons.find(b => /pause/i.test((b.ariaLabel || b.getAttribute("mattooltip") || b.innerText || "").trim()) ||
    b.querySelector('mat-icon[fonticon="pause"]'));
  const stopBtn = buttons.find(b => /stop/i.test((b.ariaLabel || b.getAttribute("mattooltip") || b.innerText || "").trim()) ||
    b.querySelector('mat-icon[fonticon="stop"]'));
  return { listenBtn, pauseBtn, stopBtn };
}

async function findGeminiListen(responseNode, aborted) {
  const direct = findGeminiTtsButtons(responseNode).listenBtn;
  if (direct) return direct;
  const more = responseNode?.querySelector('button[data-testid="response-more-button"]');
  check(enabled(more), "Gemini response options were not found.");
  check(!aborted?.(), "Superseded.");
  if (more.getAttribute("aria-expanded") !== "true") more.click();
  return until(() => {
    const item = first('[role="menuitem"][data-test-id="tts-button"]');
    return enabled(item) ? item : null;
  }, 3000, "Gemini Listen menu item was not found.", aborted);
}

function getGeminiReadAloudState(responseNode) {
  const { pauseBtn, stopBtn, listenBtn } = findGeminiTtsButtons(responseNode);
  if (pauseBtn) return { voiceState: "playing", canPause: true };
  const audios = [...document.querySelectorAll("audio")];
  if (audios.some(a => !a.paused && !a.ended)) return { voiceState: "playing", canPause: true };
  if (pausedAudioElement && pausedAudioElement.paused && !pausedAudioElement.ended)
    return { voiceState: "paused", canPause: true };
  if (softPaused) return { voiceState: "paused", canPause: true };
  if (listenBtn && /resume/i.test((listenBtn.ariaLabel || listenBtn.getAttribute("mattooltip") || "").trim()))
    return { voiceState: "paused", canPause: true };
  if (stopBtn) return { voiceState: "playing", canPause: true };
  return { voiceState: "stopped", canPause: false };
}

serve("Gemini", {
  editor,
  setupLogin() {
    const login = first('a[href*="accounts.google.com/"], a[href*="ServiceLogin"], button[aria-label*="sign in" i]') ||
      [...document.querySelectorAll("a, button")].find(b =>
        visible(b) && /^(sign in|log in)$/i.test((b.ariaLabel || b.innerText || "").trim()));
    if (!login) return { text: "No sign-in button was found. You may already be signed in; check the Gemini tab." };
    login.click();
    return { text: "Complete sign-in in the Gemini tab." };
  },
  async setupMic(_, __, aborted) {
    // Gemini may finish rendering its composer after the setup tab opens.
    await until(() => editor() && enabled(mic()), 8000,
      "Gemini's dictation button was not found. Sign in and wait for the message box, then try again.", aborted);
    return setupMicrophone(mic, listening, () => {
      const stop = mic();
      if (!enabled(stop) || !listening()) return false;
      stop.click();
      return true;
    }, editor, aborted);
  },
  async ready(_, request, aborted) {
    const field = check(editor(), "Gemini message box missing. Check sign-in or page loading.");
    if (request?.clearDraft && read(field) && !isPendingTranscript()) await clear(field, aborted, editor);
    if (request?.clearDraft) {
      await until(() => mic(), 2500,
        "Gemini microphone button missing. Check website language and account access.", aborted);
    } else {
      check(mic(), "Gemini microphone button missing. Check website language and account access.");
    }
  },
  async start(_, __, aborted) {
    if (listening() && enabled(mic())) {
      mic().click();
      await until(() => !listening(), 3000, "Could not reset Gemini microphone.", aborted);
    }
    await until(() => editor() && !listening() && enabled(mic()),
      4000, "Gemini microphone unavailable.", aborted);
    if (read(editor())) {
      await clear(editor(), aborted);
      await until(() => editor() && !listening() && enabled(mic()),
        2000, "Gemini microphone unavailable.", aborted);
    }
    check(!aborted?.(), "Superseded.");
    mic().click();
    await until(() => listening() || read(editor()), 8500, "Gemini did not enter listening mode.", aborted);
  },
  async stop(_, request, aborted) {
    if (listening()) mic().click();
    const text = await stable(() => !listening() ? read(editor()) : "", 25000, 850, aborted);
    // In the shared Synth flow writeForSend will replace this same transcript.
    // Avoid a redundant edit and its settling delay, but retain cleanup for
    // standalone dictation and never bypass checks for a different draft.
    if (request?.channel !== "synth") {
      try {
        await clear(editor(), aborted, editor);
      } catch (error) {
        if (aborted?.() || !(error instanceof ServiceError)) throw error;
      }
    }
    check(!aborted?.(), "Superseded.");
    pendingTranscript = text;
    return { text };
  },
  async synthAskStart(prompt, request, aborted) {
    check(prompt && editor(), "Gemini composer is unavailable.");
    if (enabled(stopGen())) {
      stopGen().click();
      await until(() => !stopGen(), 3000, "Could not stop previous Gemini response.", aborted);
    }
    if (read(editor()) && !isPendingTranscript()) await clear(editor(), aborted, editor);
    if (request?.imageBase64) {
      await attachImage(
        editor,
        () => document.querySelector('input[type="file"]:not([disabled])'),
        () => first('img.preview-image, .image-preview, [data-test-id*="image"], .file-preview, button[aria-label^="Remove image" i], button[aria-label*="Remove screenshot" i]'),
        request.imageBase64,
        aborted
      );
    }
    const sendButton = await writeForSend(editor, () => stopGen() ? null : sendBtn(), prompt, aborted);
    pendingTranscript = null;
    await until(() => !first('mat-progress-bar, .uploading, [role="progressbar"]') && enabled(sendBtn()),
      15000, "Image upload did not finish in Gemini.", aborted);
    const priorCount = modelResponses().length;
    check(!aborted?.(), "Superseded.");
    activeSynthAsk = {
      priorCount,
      lastText: "",
      lastChanged: performance.now(),
      completedResponse: null
    };
    sendButton.click();
    return { started: true };
  },
  synthAskPoll() {
    if (!activeSynthAsk) return { done: true, text: "" };
    const responses = modelResponses();
    if (responses.length <= activeSynthAsk.priorCount) return { done: false, text: "" };
    const latest = responses.at(-1);
    const text = extractGeminiMarkdown(latest);
    if (text !== activeSynthAsk.lastText) {
      activeSynthAsk.lastText = text;
      activeSynthAsk.lastChanged = performance.now();
    }
    const currentLayout = latest.matches?.('[data-test-id="model-response"]');
    const awaitingActions = currentLayout &&
      !visible(latest.querySelector('[data-testid="chat-response-action-bar"]'));
    const streaming = !!(awaitingActions || stopGen() ||
      latest.querySelector('.loading, .response-streaming, mat-progress-bar, [aria-busy="true"]'));
    // The current layout exposes its action bar only after generation. Keep
    // a short stability check there; older layouts retain the longer guard.
    const settle = currentLayout ? 350 : 900;
    if (!streaming && text && performance.now() - activeSynthAsk.lastChanged >= settle) {
      activeSynthAsk.completedResponse = latest;
      return { done: true, text };
    }
    return { done: false, text };
  },
  async synthAskStop() {
    if (enabled(stopGen())) stopGen().click();
    activeSynthAsk = null;
    return { stopped: true };
  },
  async readAloud(_, request, aborted) {
    const command = request?.command || "state";
    const target = activeSynthAsk?.completedResponse?.isConnected
      ? activeSynthAsk.completedResponse
      : modelResponses().at(-1);

    if (command === "state") return getGeminiReadAloudState(target);

    if (command === "stop") {
      softPaused = false;
      pausedAudioElement = null;
      const { stopBtn, pauseBtn } = findGeminiTtsButtons(target);
      if (stopBtn) stopBtn.click();
      else if (pauseBtn) pauseBtn.click();
      for (const a of document.querySelectorAll("audio")) { a.pause(); a.currentTime = 0; }
      return { voiceState: "stopped" };
    }

    if (command === "pause") {
      const { pauseBtn, stopBtn } = findGeminiTtsButtons(target);
      if (pauseBtn) {
        pauseBtn.click();
        softPaused = false;
        return { voiceState: "paused" };
      }
      const playingAudio = [...document.querySelectorAll("audio")].find(a => !a.paused && !a.ended);
      if (playingAudio) {
        playingAudio.pause();
        pausedAudioElement = playingAudio;
        softPaused = false;
        return { voiceState: "paused" };
      }
      if (stopBtn) stopBtn.click();
      softPaused = true;
      return { voiceState: "paused" };
    }

    if (command === "resume") {
      const { listenBtn } = findGeminiTtsButtons(target);
      if (pausedAudioElement && pausedAudioElement.paused && !pausedAudioElement.ended) {
        await pausedAudioElement.play().catch(() => {});
        pausedAudioElement = null;
        softPaused = false;
        return { voiceState: "playing" };
      }
      if (listenBtn) {
        listenBtn.click();
        softPaused = false;
        await until(() => getGeminiReadAloudState(target).voiceState === "playing", 4000,
          "Gemini Listen did not resume.", aborted).catch(() => {});
        return getGeminiReadAloudState(target);
      }
      return getGeminiReadAloudState(target);
    }

    if (command === "replay" || command === "play") {
      softPaused = false;
      pausedAudioElement = null;
      const current = getGeminiReadAloudState(target);
      if (current.voiceState !== "stopped") {
        const { stopBtn, pauseBtn } = findGeminiTtsButtons(target);
        if (stopBtn) stopBtn.click();
        else if (pauseBtn) pauseBtn.click();
        for (const a of document.querySelectorAll("audio")) { a.pause(); a.currentTime = 0; }
        await sleep(250);
      }
      check(target, "No Gemini response is available to read aloud.");
      const listenBtn = await findGeminiListen(target, aborted);
      check(!aborted?.(), "Superseded.");
      listenBtn.click();
      // The current menu-based player may not expose playback controls to the
      // page. Return immediately; the background script can track tab audio.
      return getGeminiReadAloudState(target);
    }

    return getGeminiReadAloudState(target);
  }
});

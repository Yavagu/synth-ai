// One native channel, multi-channel tab bindings (dictation, synth, voice) per browser launch.
let port, failures = 0;
const channels = new Map(); // key: `${channel}:${service}` -> { id, service }
const origins = { ChatGPT: "https://chatgpt.com", Gemini: "https://gemini.google.com" };
const temporaryChat = origins.ChatGPT + "/?temporary-chat=true";
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

function channelKey(request) {
  const channel = request.channel || "dictation";
  return `${channel}:${request.service}`;
}

function defaultUrl(channel, service, temporary) {
  if (service === "Gemini") return origins.Gemini + "/app";
  if (channel === "dictation") return temporaryChat;
  if (channel === "synth" || channel === "compose") return temporary ? temporaryChat : origins.ChatGPT + "/";
  return origins.ChatGPT + "/";
}

// Only operates on the dedicated browser's own desktop. Never switch Windows desktops.
async function activate(tab, hidden) {
  const win = await chrome.windows.get(tab.windowId);
  if (win.state === "minimized") await chrome.windows.update(win.id, { state: "normal" });
  if (!tab.active) await chrome.tabs.update(tab.id, { active: true });
  if (hidden && !win.focused) await chrome.windows.update(win.id, { focused: true }).catch(() => {});
}

function claimedTabIds(exceptKey) {
  const ids = new Set();
  for (const [k, v] of channels.entries()) {
    if (k !== exceptKey && v?.id != null) ids.add(v.id);
  }
  return ids;
}

async function findOrCreateTab(channel, service, hidden, temporary, key) {
  const origin = origins[service];
  const existing = channels.get(key);
  if (existing) {
    const tab = await chrome.tabs.get(existing.id).catch(() => null);
    if (tab?.url && new URL(tab.url).origin === origin) return tab;
    channels.delete(key);
  }

  const tabs = await chrome.tabs.query({ url: origin + "/*" });
  const claimed = claimedTabIds(key);
  const unclaimed = tabs.filter(t => !claimed.has(t.id));
  const preferred = unclaimed.find(t => t.active) || unclaimed[0];
  if (preferred) return preferred;

  // Create a dedicated tab in the existing Chrome window so channels never collide.
  const allTabs = await chrome.tabs.query({});
  const windowId = allTabs[0]?.windowId;
  const url = defaultUrl(channel, service, temporary);
  return await chrome.tabs.create({ windowId, url, active: true });
}

async function bind(channel, service, hidden, request) {
  const origin = origins[service];
  if (!origin) throw Error("Unsupported service.");
  const key = `${channel}:${service}`;
  let reason = "No service tab found. Check sign-in or network access.";
  // Return the page's actual error before the desktop's 20-second ready timeout,
  // including when individual attempts spend time waiting for page controls.
  const deadline = Date.now() + 12000;
  for (let i = 0; i < 60; ++i) {
    const tab = await findOrCreateTab(channel, service, hidden, !!request?.temporaryChat, key).catch(() => null);
    if (tab) {
      try {
        if (!i || !tab.active) await activate(tab, hidden);
        const ready = await chrome.tabs.sendMessage(tab.id, {
          action: "ready",
          service,
          clearDraft: !!request?.clearDraft
        }, { frameId: 0 });
        if (ready?.ok) {
          channels.set(key, { id: tab.id, service });
          return ready;
        }
        reason = ready?.error || "No reply from the website controls.";
      } catch {
        reason = "Page script unavailable. Check extension site access.";
      }
    }
    if (Date.now() >= deadline) break;
    await sleep(250);
  }
  return { ok: false, error: reason };
}

async function resetSynthTab(request) {
  const service = request.service;
  const key = `synth:${service}`;
  const url = defaultUrl("synth", service, !!request.temporaryChat);
  const existing = channels.get(key);
  let tab = existing ? await chrome.tabs.get(existing.id).catch(() => null) : null;
  if (!tab) {
    tab = await findOrCreateTab("synth", service, request.hidden, !!request.temporaryChat, key);
  } else {
    await chrome.tabs.update(tab.id, { url, active: true });
  }
  channels.set(key, { id: tab.id, service });
  for (let i = 0; i < 60; ++i) {
    await sleep(250);
    try {
      await activate(tab, request.hidden);
      const ready = await chrome.tabs.sendMessage(tab.id, { action: "ready", service, clearDraft: true }, { frameId: 0 });
      if (ready?.ok) return ready;
    } catch {}
  }
  return { ok: false, error: `Could not open a fresh ${service} chat.` };
}

// The newer Gemini Listen menu may play audio without exposing an audio element
// or playback button. Only consult the dedicated tab's audible flag during a
// Synth-initiated playback; preserve explicit pause and site playback states.
async function geminiSpeechState(entry, request, reply) {
  if (!reply?.ok) return reply;
  const command = request.command || "state";
  if (command === "stop") {
    entry.geminiSpeech = null;
    return reply;
  }
  if (command === "play" || command === "replay") {
    entry.geminiSpeech = { startedAt: Date.now(), heard: false, sitePlayback: false };
  } else if (command === "resume" && reply.voiceState === "playing") {
    entry.geminiSpeech = { startedAt: Date.now(), heard: true, sitePlayback: false };
  }
  const speech = entry.geminiSpeech;
  if (!speech || reply.voiceState === "paused") return reply;
  if (reply.voiceState === "playing") {
    speech.heard = true;
    speech.sitePlayback = true;
    return reply;
  }
  // If the site exposed a player, prefer its precise stopped state over
  // Chrome's audible indicator, which can linger briefly after audio ends.
  if (speech.sitePlayback) {
    entry.geminiSpeech = null;
    return { ...reply, voiceState: "stopped" };
  }
  const current = await chrome.tabs.get(entry.id).catch(() => null);
  if (current?.audible) {
    speech.heard = true;
    return { ...reply, voiceState: "playing" };
  }
  if (speech.heard || Date.now() - speech.startedAt >= 8000) {
    entry.geminiSpeech = null;
    return { ...reply, voiceState: "stopped" };
  }
  return { ...reply, voiceState: "starting" };
}

async function prepareAppChat(tab, request) {
  const url = request.chatUrl || "https://chatgpt.com/";
  if (url !== "https://chatgpt.com/" && !/^https:\/\/chatgpt\.com\/c\/[a-zA-Z0-9-]{1,128}$/.test(url))
    return { ok: false, error: "Invalid saved ChatGPT conversation link." };
  const current = new URL(tab.url);
  const desired = new URL(url);
  if (current.origin !== desired.origin || current.pathname !== desired.pathname || current.searchParams.has("temporary-chat")) {
    await chrome.tabs.update(tab.id, { url, active: true });
  }
  for (let i = 0; i < 80; ++i) {
    await sleep(250);
    const currentTab = await chrome.tabs.get(tab.id).catch(() => null);
    if (!currentTab?.url) continue;
    const loaded = new URL(currentTab.url);
    if (loaded.origin !== desired.origin || loaded.pathname !== desired.pathname || loaded.searchParams.has("temporary-chat")) continue;
    try {
      const ready = await chrome.tabs.sendMessage(tab.id,
        { action: "ready", service: "ChatGPT", clearDraft: true }, { frameId: 0 });
      if (ready?.ok) return ready;
    } catch {}
  }
  return { ok: false, error: "Could not open the saved ChatGPT conversation. Check that it still exists and you are signed in." };
}

async function dispatch(request) {
  const channel = request.channel || "dictation";
  const key = channelKey(request);
  if (request.action === "setupOpen" || request.action === "setupLogin" || request.action === "setupMic") {
    const origin = origins[request.service];
    if (!origin) return { ok: false, error: "Unsupported service." };
    const tabs = await chrome.tabs.query({ url: origin + "/*" });
    let tab = tabs.find(t => t.active) || tabs[0];
    if (!tab) {
      const allTabs = await chrome.tabs.query({});
      tab = await chrome.tabs.create({ windowId: allTabs[0]?.windowId,
        url: defaultUrl("setup", request.service, false), active: true });
    }
    await activate(tab, false);
    await chrome.windows.update(tab.windowId, { focused: true });
    if (request.action !== "setupOpen")
      return chrome.tabs.sendMessage(tab.id, request, { frameId: 0 });
    return { ok: true };
  }
  if (request.action === "ready") return bind(channel, request.service, request.hidden, request);
  if (request.action === "newSynthChat") return resetSynthTab(request);

  let entry = channels.get(key);
  if (!entry || entry.service !== request.service) {
    const bound = await bind(channel, request.service, request.hidden, request);
    if (!bound?.ok) return bound;
    entry = channels.get(key);
  }
  if (!entry) return { ok: false, error: "Service tab lost. Try Reset." };

  const tab = await chrome.tabs.get(entry.id).catch(() => null);
  if (!tab?.url || new URL(tab.url).origin !== origins[request.service]) {
    channels.delete(key);
    return { ok: false, error: "The service has navigated away. Open Account Setup." };
  }
  if (request.action === "prepareAppChat") {
    if (request.service !== "ChatGPT") return { ok: false, error: "App chats require ChatGPT." };
    return prepareAppChat(tab, request);
  }
  if (request.action === "getAppChatUrl") {
    const url = new URL(tab.url);
    const valid = url.origin === origins.ChatGPT && /^\/c\/[a-zA-Z0-9-]{1,128}$/.test(url.pathname) && !url.searchParams.has("temporary-chat");
    return { ok: true, url: valid ? url.origin + url.pathname : null };
  }
  if (request.action === "preparePipe") return preparePipe(tab, request, key);
  if (request.action === "start" || request.action === "synthAskStart" ||
      request.action === "voiceStart" ||
      (request.action === "readAloud" && (request.command === "play" || request.command === "replay" || request.command === "resume"))) {
    await activate(tab, request.hidden);
  }
  const reply = await chrome.tabs.sendMessage(entry.id, request, { frameId: 0 });
  return request.action === "readAloud" && request.service === "Gemini"
    ? geminiSpeechState(entry, request, reply) : reply;
}

async function preparePipe(tab, request, key) {
  const send = tabId => chrome.tabs.sendMessage(tabId, request, { frameId: 0 });
  const previous = channels.get(key);
  const ready = await send(tab.id).catch(() => null);
  if (ready && !ready.freshChat) return ready;
  const fresh = await chrome.tabs.create({ windowId: tab.windowId, url: temporaryChat, active: true }).catch(() => null);
  if (fresh) {
    try {
      const reply = await waitForTemporaryChat(() => send(fresh.id), previous, key, 24);
      if (reply && channels.get(key) === previous) {
        channels.set(key, { id: fresh.id, service: previous.service });
        await chrome.tabs.remove(tab.id).catch(() => {});
        return reply;
      }
    } finally {
      if (channels.get(key)?.id !== fresh.id) await chrome.tabs.remove(fresh.id).catch(() => {});
    }
  }

  if (channels.get(key) === previous) {
    const oldPage = await chrome.tabs.sendMessage(tab.id, { action: "pipeDocument" }, { frameId: 0 }).catch(() => null);
    if (tab.url === temporaryChat) await chrome.tabs.reload(tab.id);
    else await chrome.tabs.update(tab.id, { url: temporaryChat, active: true });
    const reply = await waitForTemporaryChat(() => chrome.tabs.sendMessage(tab.id,
      { ...request, previousDocument: oldPage?.documentKey }, { frameId: 0 }), previous, key, 40);
    if (reply) return reply;
  }
  return { ok: false, error: "Could not open a fresh ChatGPT Temporary Chat in either tab." };
}

async function waitForTemporaryChat(send, previous, key, attempts) {
  for (let i = 0; i < attempts && channels.get(key) === previous; i++) {
    const reply = await send().catch(() => null);
    if (reply?.ok && reply.newChat && !reply.freshChat && channels.get(key) === previous) return reply;
    await sleep(250);
  }
  return null;
}

function connect() {
  if (port) return;
  const current = chrome.runtime.connectNative("com.synth.bridge");
  port = current;
  current.onMessage.addListener(async request => {
    failures = 0;
    let result;
    try { result = await dispatch(request); }
    catch {
      result = {
        ok: false,
        error: request.action === "ready"
          ? "Page unavailable. Check sign-in and English website controls in Account Setup."
          : "Website unavailable. Check Account Setup or Reset."
      };
    }
    if (port === current)
      current.postMessage({ ...result, id: request.id });
  });
  current.onDisconnect.addListener(() => {
    void chrome.runtime.lastError;
    port = undefined;
    channels.clear();
    // Chrome and the desktop pipe can take longer to start on a cold launch.
    // Keep retries bounded, but allow enough time for a slow native helper.
    if (++failures <= 12) setTimeout(connect, 1000 * Math.min(failures, 5));
  });
}
chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);
connect();

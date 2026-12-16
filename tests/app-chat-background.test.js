const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const tabs = new Map([[1, { id: 1, windowId: 1, active: true, url: "https://chatgpt.com/" }]]);
let navigations = 0;
let lastMessage;
const chrome = {
  tabs: {
    get: async id => ({ ...tabs.get(id) }),
    query: async () => [...tabs.values()],
    update: async (id, change) => {
      const tab = tabs.get(id);
      if (change.url) { navigations++; tab.url = change.url; }
      return { ...tab, ...change };
    },
    sendMessage: async (_, message) => { lastMessage = message; return { ok: true }; },
  },
  windows: { get: async () => ({ focused: true, state: "normal" }), update: async () => ({}) },
  runtime: {
    onStartup: { addListener() {} },
    onInstalled: { addListener() {} },
    connectNative: () => ({ onMessage: { addListener() {} }, onDisconnect: { addListener() {} } }),
  }
};
const context = vm.createContext({ chrome, URL, setTimeout: fn => fn() });
const source = fs.readFileSync(path.join(__dirname, "../extension/background.js"), "utf8");
vm.runInContext(source, context);
const run = code => vm.runInContext(code, context);

(async () => {
  let opened = await run(`dispatch({action:"setupOpen",service:"ChatGPT",channel:"setup"})`);
  assert.equal(opened.ok, true, "setup should open a service without requiring page readiness");
  await run(`dispatch({action:"setupLogin",service:"ChatGPT",channel:"setup"})`);
  assert.equal(lastMessage.action, "setupLogin", "sign-in must reach the selected site's content script");
  await run(`dispatch({action:"setupMic",service:"ChatGPT",channel:"setup"})`);
  assert.equal(lastMessage.action, "setupMic", "microphone setup must reach the selected site's content script");
  opened = await run(`dispatch({action:"setupOpen",service:"Unsupported",channel:"setup"})`);
  assert.equal(opened.ok, false, "setup must reject unsupported services");
  const chat = "https://chatgpt.com/c/abc-123";
  let reply = await run(`prepareAppChat({id:1,url:"https://chatgpt.com/"}, {chatUrl:"${chat}"})`);
  assert.equal(reply.ok, true);
  assert.equal(tabs.get(1).url, chat);
  assert.equal(navigations, 1);
  reply = await run(`prepareAppChat({id:1,url:"${chat}"}, {chatUrl:"${chat}"})`);
  assert.equal(reply.ok, true);
  assert.equal(navigations, 1, "the current conversation should not reload");
  reply = await run(`prepareAppChat({id:1,url:"${chat}"}, {chatUrl:"https://evil.example/c/abc"})`);
  assert.equal(reply.ok, false);
  run(`channels.set("synth:ChatGPT", {id:1,service:"ChatGPT"})`);
  reply = await run(`dispatch({action:"getAppChatUrl",service:"ChatGPT",channel:"synth"})`);
  assert.equal(reply.url, chat);
  tabs.get(1).url = chat + "?temporary-chat=true";
  reply = await run(`dispatch({action:"getAppChatUrl",service:"ChatGPT",channel:"synth"})`);
  assert.equal(reply.url, null, "temporary chats must not be saved");
  reply = await run(`prepareAppChat({id:1,url:"${chat}"}, {})`);
  assert.equal(reply.ok, true);
  assert.equal(tabs.get(1).url, "https://chatgpt.com/");
  console.log("App chat navigation tests passed.");
})().catch(error => { console.error(error); process.exitCode = 1; });

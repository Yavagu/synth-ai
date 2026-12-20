const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

let audible = false, now = 100;
const chrome = {
  tabs: { get: async () => ({ audible }) },
  runtime: {
    onStartup: { addListener() {} },
    onInstalled: { addListener() {} },
    connectNative: () => ({ onMessage: { addListener() {} }, onDisconnect: { addListener() {} } })
  }
};
class FakeDate extends Date { static now() { return now; } }
const source = fs.readFileSync(path.join(__dirname, "../extension/background.js"), "utf8");
const context = vm.createContext({ chrome, URL, Date: FakeDate, setTimeout });
vm.runInContext(source + "\nglobalThis.checkSpeech = geminiSpeechState;", context);
const state = (entry, command, voiceState = "stopped") =>
  context.checkSpeech(entry, { command }, { ok: true, voiceState });

(async () => {
  const entry = { id: 1 };
  assert.equal((await state(entry, "play")).voiceState, "starting");
  audible = true;
  assert.equal((await state(entry, "state")).voiceState, "playing");
  audible = false;
  assert.equal((await state(entry, "state")).voiceState, "stopped");
  audible = true;
  assert.equal((await state(entry, "state")).voiceState, "stopped",
    "ignore unrelated audio when Synth has no active playback");

  audible = false;
  assert.equal((await state(entry, "play")).voiceState, "starting");
  assert.equal((await state(entry, "state", "playing")).voiceState, "playing");
  audible = true;
  assert.equal((await state(entry, "state")).voiceState, "stopped",
    "prefer a site's direct stop state over a lingering tab indicator");

  audible = false;
  await state(entry, "play");
  now += 8000;
  assert.equal((await state(entry, "state")).voiceState, "stopped",
    "do not leave failed playback in the starting state indefinitely");
  await state(entry, "play");
  assert.equal((await state(entry, "pause", "paused")).voiceState, "paused");
  assert.equal((await state(entry, "state", "paused")).voiceState, "paused");
  assert.equal((await state(entry, "stop")).voiceState, "stopped");
  console.log("Gemini speech state tests passed.");
})().catch(error => { console.error(error); process.exitCode = 1; });

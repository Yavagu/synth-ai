const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "../extension/gemini.js"), "utf8");
let controls, returnedButton, selectorUsed, waited, stopped;
const button = {
  click() { stopped = true; },
  matches() { return false; },
  querySelector() { return null; },
  getAttribute() { return "false"; }
};
let recording = false;
button.getAttribute = name => name === "aria-pressed" && recording ? "true" : "false";
const context = vm.createContext({
  first(selector) {
    if (selector.includes(".ql-editor")) return {};
    if (selector.includes("stop listening")) return null;
    selectorUsed = selector;
    return returnedButton;
  },
  serve(service, actions) { assert.equal(service, "Gemini"); controls = actions; },
  enabled(node) { return !!node; },
  async until(predicate) {
    waited = true;
    if (!predicate()) throw Error("Gemini's dictation button was not found.");
    return true;
  },
  async setupMicrophone(find, listening, stop, findEditor) {
    assert.equal(find(), button);
    assert.ok(findEditor());
    recording = true;
    assert.equal(listening(), true);
    assert.equal(stop(), true);
    return { microphone: "granted" };
  }
});
vm.runInContext(source, context);

(async () => {
  returnedButton = button;
  const result = await controls.setupMic(null, null, () => false);
  assert.equal(result.microphone, "granted");
  assert.equal(waited, true, "wait for Gemini's composer to render");
  assert.equal(stopped, true, "stop the test recording");
  assert.match(selectorUsed, /speech-dictation-mic-button button/);
  assert.match(selectorUsed, /aria-label\*="dictat"/);
  assert.doesNotMatch(selectorUsed, /(?:^|,)\s*\.speech_dictation_mic_button\s*(?:,|$)/,
    "do not click the microphone container instead of its button");

  returnedButton = null;
  stopped = false;
  await assert.rejects(() => controls.setupMic(null, null, () => false), /dictation button/);
  assert.equal(stopped, false, "never click when a microphone is absent");
  console.log("Gemini setup control tests passed.");
})().catch(error => { console.error(error); process.exitCode = 1; });

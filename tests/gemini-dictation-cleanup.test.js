const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const composer = fs.readFileSync(path.join(__dirname, "../extension/composer.js"), "utf8");
const gemini = fs.readFileSync(path.join(__dirname, "../extension/gemini.js"), "utf8");

class ServiceError extends Error {}
let actions, cleanupError, cleanupCalled = false, cleanupCount = 0, aborted = false, sent = false;
const field = { innerText: "hello from Gemini" };
const mic = { matches: () => false, querySelector: () => null, getAttribute: () => "false" };
const context = vm.createContext({
  ServiceError,
  first: selector => selector.includes(".ql-editor") ? field :
    selector.includes("speech-dictation-mic-button") ? mic : null,
  serve: (_, value) => { actions = value; },
  stable: async getText => getText(),
  read: node => node?.innerText || "",
  check: (value, reason) => { if (!value) throw new ServiceError(reason); return value; },
  enabled: node => !!node,
  visible: node => !!node,
  until: async predicate => predicate(),
  document: { querySelectorAll: () => [] },
  performance: { now: () => 0 },
  writeForSend: async (findEditor, findSend, text) => {
    assert.equal(findEditor(), field);
    assert.equal(text, "final prompt");
    return { click() { sent = true; } };
  },
  clear: async (node, isAborted, findEditor) => {
    cleanupCalled = true;
    cleanupCount++;
    assert.equal(node, field);
    assert.equal(findEditor(), field);
    if (cleanupError) throw cleanupError;
  }
});
vm.runInContext(gemini, context);

(async () => {
  cleanupError = new ServiceError("Could not clear the existing draft.");
  const result = await actions.stop(null, null, () => aborted);
  assert.equal(result.text, "hello from Gemini");
  assert.ok(cleanupCalled);
  await actions.ready(null, { clearDraft: true }, () => false);
  assert.equal(cleanupCount, 1, "do not clear the same failed transcription again");
  await actions.synthAskStart("final prompt", {}, () => false);
  assert.equal(cleanupCount, 1, "replace Synth's transcript instead of clearing it first");
  assert.ok(sent, "send after writing the final prompt");

  field.innerText = "a different draft";
  await assert.rejects(actions.ready(null, { clearDraft: true }, () => false), /Could not clear/,
    "do not bypass cleanup for unrelated text");
  field.innerText = "hello from Gemini";

  aborted = true;
  await assert.rejects(actions.stop(null, null, () => aborted), /Could not clear/);
  aborted = false;
  cleanupError = new Error("unexpected failure");
  await assert.rejects(actions.stop(null, null, () => aborted), /unexpected failure/);

  cleanupError = null;
  const beforeShared = cleanupCount;
  const shared = await actions.stop(null, { channel: "synth" }, () => false);
  assert.equal(shared.text, "hello from Gemini");
  assert.equal(cleanupCount, beforeShared, "shared Synth flow avoids redundant cleanup");
  await actions.ready(null, { clearDraft: true }, () => false);
  assert.equal(cleanupCount, beforeShared, "the saved transcript is left for prompt replacement");
  await assert.rejects(actions.stop(null, { channel: "synth" }, () => true), /Superseded/,
    "cancellation still prevents a shared transcript from being returned");

  const readContext = vm.createContext({});
  vm.runInContext(composer + "\nglobalThis.readForTest = read;", readContext);
  assert.equal(readContext.readForTest({
    matches: selector => selector === ".ql-editor.ql-blank",
    innerText: "Enter a prompt here"
  }), "");
  assert.equal(readContext.readForTest({
    matches: () => false,
    innerText: "actual dictated text"
  }), "actual dictated text");
  console.log("Gemini dictation cleanup tests passed.");
})().catch(error => { console.error(error); process.exitCode = 1; });

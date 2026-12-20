const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "../extension/gemini.js"), "utf8");
let actions, responsePresent = false, actionsPresent = false, now = 0, removalSelector = "";
const field = {};
let removedTrailing = false;
const trailing = { remove() { removedTrailing = true; toolbar.nextSibling = null; } };
const toolbar = { nextSibling: trailing };
const snapshot = {
  querySelector: () => toolbar,
  querySelectorAll(selector) {
    removalSelector = selector;
    return { forEach() {} };
  }
};
toolbar.parentElement = snapshot;
const response = {
  matches: selector => selector === '[data-test-id="model-response"]',
  querySelector(selector) {
    if (selector.includes("chat-response-action-bar")) return actionsPresent ? {} : null;
    return null;
  },
  cloneNode: () => snapshot
};
const context = vm.createContext({
  document: {
    querySelectorAll(selector) {
      assert.match(selector, /\[data-test-id="model-response"\]/);
      return responsePresent ? [response] : [];
    }
  },
  first: selector => selector.includes(".ql-editor") ? field : null,
  serve: (_, value) => { actions = value; },
  visible: node => !!node,
  enabled: node => !!node,
  read: () => "",
  check: (value, reason) => { if (!value) throw Error(reason); return value; },
  writeForSend: async () => ({ click() {} }),
  until: async () => true,
  domToMarkdown: () => "The answer.",
  performance: { now: () => now }
});
vm.runInContext(source, context);

(async () => {
  await actions.synthAskStart("question", {}, () => false);
  responsePresent = true;
  assert.equal(actions.synthAskPoll().done, false);
  now = 400;
  assert.equal(actions.synthAskPoll().done, false, "do not complete before Gemini exposes response actions");
  actionsPresent = true;
  const result = actions.synthAskPoll();
  assert.equal(result.done, true);
  assert.equal(result.text, "The answer.");
  assert.equal(removedTrailing, true, "exclude page text following the answer toolbar");
  assert.match(removalSelector, /\[role="toolbar"\]/);
  console.log("Gemini response detection tests passed.");
})().catch(error => { console.error(error); process.exitCode = 1; });

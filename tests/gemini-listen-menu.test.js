const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "../extension/gemini.js"), "utf8");
let actions, menuOpen = false, played = false;
const more = {
  getAttribute: name => name === "aria-expanded" && menuOpen ? "true" : "false",
  click() { menuOpen = true; }
};
const item = { click() { played = true; menuOpen = false; } };
const response = {
  querySelector: selector => selector.includes("response-more-button") ? more : null,
  querySelectorAll: () => []
};
const context = vm.createContext({
  document: { querySelectorAll: selector => selector.includes("model-response") ? [response] : [] },
  first: selector => selector.includes("tts-button") && menuOpen ? item : null,
  serve: (_, value) => { actions = value; },
  visible: node => !!node,
  enabled: node => !!node,
  check: (value, reason) => { if (!value) throw Error(reason); return value; },
  until: async predicate => {
    const value = predicate();
    if (!value) throw Error("not ready");
    return value;
  }
});
vm.runInContext(source, context);

(async () => {
  await actions.readAloud(null, { command: "play" }, () => false);
  assert.ok(played, "open the selected response menu and click Listen");
  assert.equal(menuOpen, false);

  played = false;
  await assert.rejects(actions.readAloud(null, { command: "play" }, () => true), /Superseded/);
  assert.equal(played, false, "do not start audio after cancellation");
  console.log("Gemini Listen menu tests passed.");
})().catch(error => { console.error(error); process.exitCode = 1; });

const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "../extension/composer.js"), "utf8");
let internalSelectionReady = false, inserted = false;
const field = {
  innerText: "previous transcription",
  isConnected: true,
  focus() {},
  contains: node => node === field
};
const send = {
  disabled: false,
  getClientRects: () => [1],
  getAttribute: () => null
};
const selection = {
  anchorNode: null,
  focusNode: null,
  removeAllRanges() { this.anchorNode = this.focusNode = null; },
  addRange() {
    this.anchorNode = this.focusNode = field;
    // Simulate a controlled editor updating its internal selection on the
    // next browser task rather than immediately after addRange.
    setTimeout(() => { internalSelectionReady = true; }, 0);
  }
};
const context = vm.createContext({
  setTimeout,
  performance,
  HTMLTextAreaElement: class HTMLTextAreaElement {},
  getComputedStyle: () => ({ visibility: "visible" }),
  getSelection: () => selection,
  document: {
    createRange: () => ({ selectNodeContents() {} }),
    execCommand(command, _, text) {
      assert.equal(command, "insertText");
      field.innerText = internalSelectionReady ? text : field.innerText + text;
      inserted = true;
    }
  }
});
vm.runInContext(source + "\nglobalThis.writeForTest = writeForSend;", context);

(async () => {
  const result = await context.writeForTest(() => field, () => send, "final prompt", () => false);
  assert.ok(inserted);
  assert.equal(field.innerText, "final prompt");
  assert.equal(result, send);
  console.log("Composer replacement tests passed.");
})().catch(error => { console.error(error); process.exitCode = 1; });

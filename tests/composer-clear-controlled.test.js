const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "../extension/composer.js"), "utf8");
let field, internalSelectionReady, rejectEdits, replacedChildren, edits, aborted;
const selection = {
  anchorNode: null,
  focusNode: null,
  removeAllRanges() { this.anchorNode = this.focusNode = null; },
  addRange() {
    this.anchorNode = this.focusNode = field;
    internalSelectionReady = false;
    setTimeout(() => { internalSelectionReady = true; }, 0);
  }
};
const makeField = text => ({
  innerText: text,
  isConnected: true,
  focus() {},
  contains: node => node === field,
  matches: selector => selector.includes(':not(.ql-editor)'),
  replaceChildren() { replacedChildren = true; }
});
const document = {
  createRange: () => ({ selectNodeContents() {} }),
  execCommand(command) {
    if (command === "selectAll") {
      selection.addRange();
      return;
    }
    edits++;
    if (internalSelectionReady && !rejectEdits) field.innerText = "";
  }
};
const context = vm.createContext({
  document,
  getSelection: () => selection,
  HTMLTextAreaElement: class HTMLTextAreaElement {},
  setTimeout,
  performance
});
vm.runInContext(source + "\nglobalThis.clearForTest = clear;", context);

(async () => {
  field = makeField("an existing draft");
  internalSelectionReady = false;
  rejectEdits = replacedChildren = aborted = false;
  edits = 0;
  await context.clearForTest(field, () => aborted, () => field);
  assert.equal(field.innerText, "");
  assert.equal(edits, 1, "wait for the editor selection before deleting");
  assert.equal(replacedChildren, false);

  field = makeField("keep this draft");
  rejectEdits = true;
  replacedChildren = false;
  await assert.rejects(context.clearForTest(field, () => false, () => field),
    /Could not clear the existing draft/);
  assert.equal(field.innerText, "keep this draft");
  assert.equal(replacedChildren, false, "do not corrupt a controlled editor after failed edits");

  field = makeField("cancelled draft");
  rejectEdits = false;
  edits = 0;
  aborted = false;
  setTimeout(() => { aborted = true; }, 0);
  await assert.rejects(context.clearForTest(field, () => aborted, () => field), /Superseded/);
  assert.equal(edits, 0, "do not modify the draft after cancellation");
  assert.equal(field.innerText, "cancelled draft");
  console.log("Controlled composer clearing tests passed.");
})().catch(error => { console.error(error); process.exitCode = 1; });

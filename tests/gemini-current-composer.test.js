const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "../extension/gemini.js"), "utf8");
const field = { kind: "textbox" };
const fileInput = { kind: "file" };
const preview = { kind: "preview" };
let actions, selectedEditor, attached = false, clicked = false;
const context = vm.createContext({
  first(selector) {
    if (selector.includes(".ql-editor")) {
      selectedEditor = selector;
      return selector.includes('[contenteditable="true"][role="textbox"]') ? field : null;
    }
    if (selector.includes("Remove image")) return preview;
    return null;
  },
  document: {
    querySelector(selector) {
      return selector === 'input[type="file"]:not([disabled])' ? fileInput : null;
    },
    querySelectorAll: () => []
  },
  serve: (_, value) => { actions = value; },
  check: (value, reason) => { if (!value) throw Error(reason); return value; },
  enabled: node => !!node,
  visible: node => !!node,
  read: () => "",
  attachImage: async (findEditor, findFile, findPreview, image) => {
    assert.equal(findEditor(), field);
    assert.equal(findFile(), fileInput);
    assert.equal(findPreview(), preview);
    assert.equal(image, "image-data");
    attached = true;
  },
  writeForSend: async () => ({ click: () => { clicked = true; } }),
  until: async () => true,
  performance: { now: () => 0 }
});
vm.runInContext(source, context);

(async () => {
  assert.equal(actions.editor(), field);
  assert.match(selectedEditor, /\[contenteditable="true"\]\[role="textbox"\]/);
  await actions.synthAskStart("question", { imageBase64: "image-data" }, () => false);
  assert.ok(attached, "attach the image before sending");
  assert.ok(clicked, "click send after the attachment is ready");
  console.log("Gemini current composer tests passed.");
})().catch(error => { console.error(error); process.exitCode = 1; });

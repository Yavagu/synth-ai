// Shared helpers run in the content script's isolated world, only in the main frame.
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
const visible = node => !!node?.getClientRects().length && getComputedStyle(node).visibility !== "hidden";
const enabled = node => visible(node) && !node.disabled && node.getAttribute("aria-disabled") !== "true";
const first = selector => [...document.querySelectorAll(selector)].find(visible);
// Quill can render placeholder content inside an empty editor. Its ql-blank
// class represents the editor's actual empty state, not a message draft.
const read = editor => editor?.matches?.(".ql-editor.ql-blank") ? "" :
  (editor?.value ?? editor?.innerText ?? "").replace(/\r\n?/g, "\n")
    .replace(/[\u200B\uFEFF]/g, "").trim();
class ServiceError extends Error {}
function check(value, reason) {
  if (!value) throw new ServiceError(reason);
  return value;
}

async function until(predicate, timeout, message, aborted) {
  const end = performance.now() + timeout;
  do {
    check(!aborted?.(), "Superseded.");
    const value = predicate();
    if (value) return value;
    await sleep(100);
    check(!aborted?.(), "Superseded.");
  } while (performance.now() < end);
  throw new ServiceError(message);
}

async function stable(getText, timeout, settle, aborted, complete) {
  let last = "", changed = performance.now();
  return until(() => {
    const next = getText();
    if (last !== next) {
      last = next;
      changed = performance.now();
    }
    return next && (complete?.() || performance.now() - changed >= settle) ? next : null;
  }, timeout, "No completed text was received from the service.", aborted);
}

async function clear(editor, aborted, findEditor) {
  const current = () => findEditor?.() || editor;
  if (!read(current())) return;
  check(!aborted?.(), "Superseded.");
  let field = current();
  field.focus({ preventScroll: true });
  if (field instanceof HTMLTextAreaElement) {
    Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value").set.call(field, "");
    field.dispatchEvent(new Event("input", { bubbles: true }));
    field.dispatchEvent(new Event("change", { bubbles: true }));
    await sleep(150);
    check(!aborted?.(), "Superseded.");
  } else {
    // Let controlled editors observe the selection before issuing an edit.
    // Reacquire the field between attempts because the site may replace it.
    const editSelection = async (selectAll, command) => {
      const target = current();
      target.focus({ preventScroll: true });
      const selection = getSelection();
      if (selectAll) {
        document.execCommand("selectAll", false);
      } else {
        const range = document.createRange();
        range.selectNodeContents(target);
        selection.removeAllRanges();
        selection.addRange(range);
      }
      await sleep(75);
      check(!aborted?.(), "Superseded.");
      if (target === current() && target.isConnected !== false && selection.anchorNode &&
          selection.focusNode && target.contains(selection.anchorNode) && target.contains(selection.focusNode)) {
        document.execCommand(command, false, command === "insertText" ? "" : undefined);
      }
      await sleep(150);
      check(!aborted?.(), "Superseded.");
    };
    await editSelection(false, "delete");
    if (read(current())) await editSelection(true, "delete");
    if (read(current())) await editSelection(false, "insertText");
    field = current();
    if (read(field) && !field.matches?.('[contenteditable="true"][role="textbox"]:not(.ql-editor)')) {
      // Preserve the legacy fallback for older editors. Do not directly
      // destroy children of a controlled textbox: that can desynchronise its
      // internal state and leave the editor unusable.
      field.replaceChildren();
      field.dispatchEvent(new InputEvent("input", { bubbles: true, inputType: "deleteContentBackward" }));
      field.dispatchEvent(new Event("change", { bubbles: true }));
      await sleep(150);
      check(!aborted?.(), "Superseded.");
    }
  }
  // The site may replace the editor while processing input; check the current
  // composer instead of a detached node that still contains the old text.
  check(current().isConnected !== false && !read(current()), "Could not clear the existing draft.");
}

async function writeForSend(findEditor, findSend, text, aborted) {
  const normalize = value => value.replace(/[\u200B\uFEFF]/g, "").trim().replace(/\s+/g, " ");
  const expected = normalize(text);
  const failure = "The service did not accept the prompt in its message box.";
  for (const usePaste of [false, true, false]) {
    const field = await until(findEditor, 3000, "Composer missing.", aborted);
    check(!aborted?.(), "Superseded.");
    field.focus({ preventScroll: true });
    if (!field.isConnected) continue;
    if (field instanceof HTMLTextAreaElement) {
      Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value").set.call(field, text);
      field.dispatchEvent(new Event("input", { bubbles: true }));
    } else {
      const range = document.createRange();
      range.selectNodeContents(field);
      const selection = getSelection();
      selection.removeAllRanges();
      selection.addRange(range);
      // Controlled rich-text editors can keep an internal cursor until the
      // browser delivers selectionchange. Yield before inserting so the site
      // sees the replacement selection rather than appending to the draft.
      await sleep(75);
      check(!aborted?.(), "Superseded.");
      if (!field.isConnected || !selection.anchorNode || !selection.focusNode ||
          !field.contains(selection.anchorNode) || !field.contains(selection.focusNode))
        continue;
      if (usePaste) {
        const clipboardData = new DataTransfer();
        clipboardData.setData("text/plain", text);
        field.dispatchEvent(new ClipboardEvent("paste", { clipboardData, bubbles: true, cancelable: true }));
      } else {
        document.execCommand("insertText", false, text);
      }
    }
    try {
      return await until(() => {
        if (normalize(read(findEditor())) !== expected) return null;
        const send = findSend();
        return enabled(send) ? send : null;
      }, 1200, failure, aborted);
    } catch (error) {
      if (aborted?.() || !(error instanceof ServiceError)) throw error;
    }
  }
  throw new ServiceError(failure);
}

function base64ToFile(base64, filename = "screenshot.jpg", mime = "image/jpeg") {
  const binary = atob(base64);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
  return new File([bytes], filename, { type: mime });
}

async function attachImage(findEditor, findFileInput, findPreview, base64Jpeg, aborted) {
  if (!base64Jpeg) return;
  const file = base64ToFile(base64Jpeg);
  const makeTransfer = () => {
    const dt = new DataTransfer();
    dt.items.add(file);
    return dt;
  };

  const tryFileInput = () => {
    const input = findFileInput?.();
    if (!input) return false;
    input.files = makeTransfer().files;
    input.dispatchEvent(new Event("input", { bubbles: true }));
    input.dispatchEvent(new Event("change", { bubbles: true }));
    return true;
  };

  const tryPaste = () => {
    const field = findEditor();
    if (!field) return false;
    field.focus({ preventScroll: true });
    const dt = makeTransfer();
    field.dispatchEvent(new ClipboardEvent("paste", { clipboardData: dt, bubbles: true, cancelable: true }));
    return true;
  };

  let attached = false;
  if (tryFileInput()) {
    attached = await until(() => findPreview(), 2000, "", aborted).catch(() => null);
  }
  if (!attached && tryPaste()) {
    attached = await until(() => findPreview(), 3000, "", aborted).catch(() => null);
  }
  if (!attached) {
    throw new ServiceError("Could not attach the screenshot to the web composer.");
  }
}

function domToMarkdown(root) {
  if (!root) return "";
  const inline = node => {
    if (node.nodeType === Node.TEXT_NODE) return node.nodeValue || "";
    if (node.nodeType !== Node.ELEMENT_NODE) return "";
    const tag = node.tagName.toLowerCase();
    if (tag === "br") return "\n";
    if (tag === "code" && !node.closest("pre")) {
      const text = node.textContent || "";
      return text.includes("`") ? "`` " + text + " ``" : "`" + text + "`";
    }
    const inner = [...node.childNodes].map(inline).join("");
    if (tag === "strong" || tag === "b") return inner.trim() ? `**${inner}**` : inner;
    if (tag === "em" || tag === "i") return inner.trim() ? `*${inner}*` : inner;
    if (tag === "del" || tag === "s") return inner.trim() ? `~~${inner}~~` : inner;
    if (tag === "a") {
      const href = node.getAttribute("href");
      return href && /^https?:\/\//i.test(href) ? `[${inner || href}](${href})` : inner;
    }
    return inner;
  };

  const block = (node, listDepth = 0) => {
    if (node.nodeType === Node.TEXT_NODE) return (node.nodeValue || "").trim();
    if (node.nodeType !== Node.ELEMENT_NODE) return "";
    const tag = node.tagName.toLowerCase();
    if (tag === "hr") return "---";
    if (/^h[1-6]$/.test(tag)) {
      const level = Number(tag[1]);
      return `${"#".repeat(level)} ${inline(node).trim()}`;
    }
    if (tag === "pre") {
      const code = node.querySelector("code") || node;
      const cls = code.className || "";
      const langMatch = cls.match(/language-([\w+-]+)/i);
      const lang = langMatch ? langMatch[1] : "";
      const text = (code.textContent || "").replace(/\r\n?/g, "\n").replace(/\n+$/, "");
      return "```" + lang + "\n" + text + "\n```";
    }
    if (tag === "blockquote") {
      const inner = [...node.childNodes].map(c => block(c, listDepth)).filter(Boolean).join("\n\n");
      return inner.split("\n").map(l => "> " + l).join("\n");
    }
    if (tag === "ul" || tag === "ol") {
      const ordered = tag === "ol";
      let idx = Number(node.getAttribute("start") || 1);
      const lines = [];
      for (const li of node.children) {
        if (li.tagName.toLowerCase() !== "li") continue;
        const prefix = "  ".repeat(listDepth) + (ordered ? `${idx++}. ` : "- ");
        const parts = [];
        const nested = [];
        for (const child of li.childNodes) {
          const ctag = child.nodeType === Node.ELEMENT_NODE ? child.tagName.toLowerCase() : "";
          if (ctag === "ul" || ctag === "ol") nested.push(block(child, listDepth + 1));
          else parts.push(ctag === "p" ? inline(child) : inline(child));
        }
        lines.push(prefix + parts.join("").trim());
        if (nested.length) lines.push(nested.join("\n"));
      }
      return lines.join("\n");
    }
    if (tag === "table") {
      const rows = [...node.querySelectorAll("tr")].map(tr =>
        [...tr.children].map(td => inline(td).replace(/\s+/g, " ").trim().replace(/\|/g, "\\|")));
      if (!rows.length) return "";
      const cols = Math.max(...rows.map(r => r.length));
      const pad = r => [...r, ...Array(Math.max(0, cols - r.length)).fill("")];
      const head = "| " + pad(rows[0]).join(" | ") + " |";
      const sep = "| " + Array(cols).fill("---").join(" | ") + " |";
      const body = rows.slice(1).map(r => "| " + pad(r).join(" | ") + " |");
      return [head, sep, ...body].join("\n");
    }
    if (tag === "p") return inline(node).trim();
    const children = [...node.childNodes];
    const hasBlocks = children.some(c => c.nodeType === Node.ELEMENT_NODE &&
      /^(p|div|pre|ul|ol|blockquote|table|h[1-6]|hr|section|article)$/i.test(c.tagName));
    if (!hasBlocks) return inline(node).trim();
    return children.map(c => block(c, listDepth)).filter(Boolean).join("\n\n");
  };

  return block(root).replace(/\n{3,}/g, "\n\n").trim();
}

async function pageState() {
  let microphone = "unknown";
  try { microphone = (await navigator.permissions.query({ name: "microphone" })).state; } catch {}
  return {
    visible: document.visibilityState === "visible",
    focused: document.hasFocus(),
    microphone
  };
}

// The user must approve Chrome's own prompt. If a clicked microphone cannot
// be positively stopped, ask the desktop app to close the dedicated browser.
async function setupMicrophone(findButton, isRecording, stopRecording, findEditor, aborted) {
  const initial = await pageState();
  if (isRecording())
    return { microphone: "unknown", text: "Stop the existing recording before checking microphone permission." };
  if (initial.microphone === "denied")
    return { microphone: "denied", text: "Microphone access is blocked. Change it in Chrome's site controls." };
  if (read(findEditor()))
    return { microphone: "unknown", text: "Clear the existing message draft before testing the microphone." };
  const button = findButton();
  if (!button || !enabled(button))
    return { microphone: "unknown", text: "The site's dictation button is unavailable. Sign in and try again." };
  check(!aborted?.(), "Superseded.");
  try {
    button.click();
    let permission = initial.microphone;
    const deadline = performance.now() + 45000;
    while (performance.now() < deadline && !aborted?.()) {
      permission = (await pageState()).microphone;
      if (permission === "denied")
        return { microphone: "denied", closeSession: true, text: "Microphone access was not allowed." };
      if (permission === "granted" || isRecording()) {
        const active = await until(() => isRecording(), 5000, "Recording controls did not appear.", aborted)
          .catch(() => false);
        if (!active || !stopRecording())
          return { microphone: permission, closeSession: true, text: "Could not confirm the test recording stopped." };
        const stopped = await until(() => !isRecording(), 5000, "Recording did not stop.", aborted)
          .catch(() => false);
        if (!stopped)
          return { microphone: permission, closeSession: true, text: "Could not confirm the test recording stopped." };
        return { microphone: "granted" };
      }
      await sleep(100);
    }
    return { microphone: permission, closeSession: true,
      text: "Microphone permission was not completed. Try again and choose Allow while visiting the site." };
  } catch {
    return { closeSession: true, text: "Could not safely finish the microphone test." };
  }
}

function serve(service, actions) {
  let recording = false;
  let generation = 0;
  chrome.runtime.onMessage.addListener((request, sender, respond) => {
    if (sender.id !== chrome.runtime.id || (request.service && request.service !== service)) return;
    const { action, prompt } = request;
    const preempt = action === "start" || action === "ready" || action === "cancel" ||
      action === "voiceStart" || action === "synthAskStart" || action === "synthAskStop";
    const token = preempt ? ++generation : generation;
    const aborted = () => token !== generation;
    (async () => {
      check(action !== "editor" && Object.hasOwn(actions, action), "Action unavailable.");
      if (action === "start") recording = false;
      if (action === "ready" || action === "start") {
        actions.editor()?.focus({ preventScroll: true });
      }
      if (action === "start") {
        const field = actions.editor();
        if (field && read(field)) await clear(field, aborted, actions.editor);
        check(!aborted(), "Superseded.");
        const state = await pageState();
        check(!aborted(), "Superseded.");
        check(state.microphone !== "denied", "Microphone blocked. Allow it in Account Setup.");
        check(state.microphone !== "prompt", "Allow the microphone permanently in Account Setup.");
      }
      if (action === "stop" || action === "cancel")
        check(recording, "Recording session was lost.");
      const result = await actions[action](prompt, request, aborted);
      check(!aborted(), "Superseded.");
      if (action === "ready") return { ok: true, ...await pageState() };
      if (action === "start") recording = true;
      if (action === "stop" || action === "cancel") recording = false;
      return { ok: true, ...result };
    })().then(respond, error => respond({
      ok: false,
      error: error instanceof ServiceError ? error.message : "The service controls changed. Try Reset."
    }));
    return true;
  });
}

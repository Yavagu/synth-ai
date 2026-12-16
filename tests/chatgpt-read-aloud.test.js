const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "../extension/chatgpt.js"), "utf8");
const start = source.indexOf("async function clickTurnReadAloud(");
const end = source.indexOf('\nserve("ChatGPT"', start);
assert.ok(start >= 0 && end > start);

async function run({ delayed = false, pressed = false } = {}) {
  let scrolled = false, clicked = 0, lookups = 0;
  const btn = {
    getAttribute: name => name === "aria-pressed" ? String(pressed) : null,
    click: () => { clicked++; }
  };
  const turn = {
    isConnected: true,
    scrollIntoView: () => { scrolled = true; },
    querySelector: () => null
  };
  const context = vm.createContext({
    check(value, message) { if (!value) throw Error(message); return value; },
    revealTurnActions() {},
    findTurnReadAloudButton() { return ++lookups > (delayed ? 1 : 0) ? btn : null; },
    async until(fn) { return fn(); },
    conversationTurns() { return [{ turn }]; },
    sleep: async () => {},
  });
  vm.runInContext(source.slice(start, end), context);
  await context.clickTurnReadAloud(turn, () => false);
  assert.equal(scrolled, true);
  assert.equal(clicked, pressed ? 0 : 1);
}

(async () => {
  await run();
  await run({ delayed: true });
  await run({ pressed: true });
  console.log("ChatGPT read-aloud action tests passed.");
})().catch(error => { console.error(error); process.exitCode = 1; });

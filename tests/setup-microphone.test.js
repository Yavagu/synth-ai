const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "../extension/composer.js"), "utf8");
const start = source.indexOf("async function setupMicrophone(");
const end = source.indexOf("\nfunction serve(", start);
assert.ok(start >= 0 && end > start);

async function scenario({ permission = "prompt", grant = true, canStop = true, recording = false } = {}) {
  let clock = 0, clicks = 0, stops = 0, active = recording;
  const context = vm.createContext({
    pageState: async () => ({ microphone: permission }),
    read: () => "",
    enabled: () => true,
    check(value, message) { if (!value) throw Error(message); },
    performance: { now: () => clock },
    sleep: async ms => { clock += ms; },
    until: async predicate => predicate() || false,
  });
  vm.runInContext(source.slice(start, end), context);
  const result = await context.setupMicrophone(
    () => ({ click() { clicks++; if (grant) { permission = "granted"; active = true; } } }),
    () => active,
    () => { stops++; if (!canStop) return false; active = false; return true; },
    () => ({}),
    () => false
  );
  return { result, clicks, stops, active };
}

(async () => {
  const normal = await scenario();
  assert.equal(normal.result.microphone, "granted");
  assert.equal(normal.clicks, 1);
  assert.equal(normal.stops, 1);
  assert.equal(normal.active, false, "recording must be stopped after permission is granted");

  const existingGrant = await scenario({ permission: "granted" });
  assert.equal(existingGrant.clicks, 1, "an existing grant still gets a real test");
  assert.equal(existingGrant.active, false);

  const denied = await scenario({ permission: "denied" });
  assert.equal(denied.clicks, 0, "a denied permission must not start recording");
  assert.equal(denied.result.microphone, "denied");

  const timeout = await scenario({ grant: false });
  assert.equal(timeout.result.closeSession, true, "an unresolved prompt must close the browser for safety");

  const cannotStop = await scenario({ canStop: false });
  assert.equal(cannotStop.result.closeSession, true, "an unconfirmed stop must close the browser");

  const existing = await scenario({ permission: "granted", recording: true });
  assert.equal(existing.clicks, 0, "an existing recording must not be modified");
  assert.match(existing.result.text, /existing recording/);
  console.log("Setup microphone safety tests passed.");
})().catch(error => { console.error(error); process.exitCode = 1; });

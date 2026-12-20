const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

const root = path.join(__dirname, "..");
const preferences = fs.readFileSync(path.join(root, "src/Synth.Core/Preferences.cs"), "utf8");
const setup = fs.readFileSync(path.join(root, "src/Synth.App/UI/MainWindow.Setup.cs"), "utf8");

assert.match(preferences, /public bool ShowBrowser\s*\{\s*get;\s*init;\s*\}\s*(?:=\s*false\s*;)?/,
  "The browser must be hidden by default.");
const start = setup.indexOf("private async Task FinishSetupAsync(");
const end = setup.indexOf("private async Task SwitchSetupServiceAsync(", start);
assert.ok(start >= 0 && end > start, "Could not find setup completion.");
const finish = setup.slice(start, end);
assert.match(finish, /var next = _prefs with\s*\{/,
  "Setup must preserve previously saved preferences.");
assert.doesNotMatch(finish, /\bShowBrowser\s*=/,
  "Setup must not override the user's browser visibility preference.");
console.log("Setup browser default tests passed.");

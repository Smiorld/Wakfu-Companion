import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import vm from "node:vm";

const html = await readFile(new URL("../../public/index.html", import.meta.url), "utf8");
const source = await readFile(new URL("../../public/assets/js/modules/localCompanion.js", import.meta.url), "utf8");
assert.match(html, /https:\/\/github\.com\/Smiorld\/Wakfu-Companion-Helper\/releases\/latest/);

async function start(url, available) {
  const elements = new Map();
  const requests = [];
  const document = { querySelector: () => null, getElementById(id) {
    if (!elements.has(id)) elements.set(id, { hidden: true, addEventListener() {}, classList: { add() {} } });
    return elements.get(id);
  } };
  vm.runInNewContext(`${source}\nstartLocalCompanion();`, {
    document, location: new URL(url), AbortSignal, sessionStorage: { getItem: () => null },
    async fetch(endpoint, options) {
      requests.push(endpoint);
      assert.equal(options.headers["X-Wakfu-Probe"], "1");
      assert.equal(options.credentials, "omit");
      return { ok: available, json: async () => ({ protocol: 1, version: "1.0.0" }) };
    },
  });
  await new Promise(setImmediate);
  return { elements, requests };
}

for (const site of ["https://smiorld.github.io/Wakfu-Companion/", "https://t2chips.flashhub.net/Wakfu-Companion/"]) {
  const found = await start(site, true);
  assert.deepEqual(found.requests, ["http://127.0.0.1:18432/local-api/availability"]);
  assert.equal(found.elements.get("local-companion-connect").hidden, false);
  assert.equal(found.elements.get("helper-release-link").hidden, true);
  const missing = await start(site, false);
  assert.equal(missing.elements.get("local-companion-connect").hidden, true);
  assert.equal(missing.elements.get("helper-release-link").hidden, false);
  assert.equal(missing.elements.get("helper-probe-retry").hidden, false);
}
assert.deepEqual((await start("file:///D:/Wakfu/index.html", true)).requests, []);

const key = "A".repeat(64);
const values = new Map();
const sessionStorage = { getItem: name => values.get(name), setItem: (name, value) => values.set(name, value) };
let location = new URL(`https://t2chips.flashhub.net/Wakfu-Companion/#wakfu-helper=${key}`);
async function readStatus() {
  return vm.runInNewContext(`${source}\nisLocalCompanion ? fetchLocalCompanion("status") : null`, {
    document: { querySelector: () => null }, location, sessionStorage, AbortSignal,
    history: { replaceState: (_state, _unused, path) => { location = new URL(path, location); } },
    fetch(url, options) {
      assert.equal(url, "http://127.0.0.1:18432/local-api/status");
      assert.equal(options.headers["X-Wakfu-Session"], key);
      return { ok: true };
    },
  });
}
assert.ok((await readStatus()).ok);
assert.equal(location.hash, "");
assert.ok((await readStatus()).ok);

console.log("Hosted detection, release link, local-file fallback and pairing after refresh passed.");

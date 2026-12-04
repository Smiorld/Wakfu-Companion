import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import vm from "node:vm";

const base = process.argv[2] || "http://127.0.0.1:18432";
const html = await (await fetch(base)).text();
const sites = JSON.parse(html.match(/const sites = (\[[^\n]+\]);/)[1]);
assert.equal(sites.length, 2);
assert.notEqual(sites[0].session, sites[1].session);

for (const site of sites) {
  const origin = new URL(site.url).origin;
  const headers = { Origin: origin, "X-Wakfu-Session": site.session };
  const url = `${base}/local-api/status`;
  const preflight = await fetch(url, { method: "OPTIONS", headers: {
    Origin: origin, "Access-Control-Request-Method": "GET", "Access-Control-Request-Headers": "x-wakfu-session",
  } });
  assert.equal(preflight.status, 204);
  assert.equal(preflight.headers.get("access-control-allow-origin"), origin);
  assert.equal((await fetch(url, { headers })).status, 200);
  assert.equal((await fetch(url, { headers, method: "POST" })).status, 403);
  for (const denied of [{ Origin: origin }, { ...headers, Origin: "https://example.com" },
    { ...headers, "X-Wakfu-Session": sites.find(other => other !== site).session }]) {
    assert.equal((await fetch(url, { headers: denied })).status, 403);
  }
}

async function launch(mode, availability) {
  const source = (await (await fetch(`${base}/launch/${mode}`)).text()).match(/<script>([\s\S]+)<\/script>/)[1];
  const elements = {};
  const probes = [];
  const navigations = [];
  const events = [];
  class Image {
    set src(value) {
      const url = new URL(value);
      assert.ok(url.pathname.endsWith("/companion-probe.svg"));
      assert.equal(url.hash, "");
      assert.deepEqual([...url.searchParams.keys()], ["probe"]);
      const host = url.host;
      probes.push(host);
      Object.assign(this, { naturalWidth: 3, naturalHeight: 2 });
      events.push(() => availability[host] ? this.onload() : this.onerror());
    }
    removeAttribute() {}
  }
  const element = () => ({ addEventListener() {}, replaceChildren(...rows) { this.rows = rows; } });
  vm.runInNewContext(source, { Image, URL, performance, crypto, setTimeout, clearTimeout,
    document: { getElementById: id => elements[id] ??= element(), createElement: element },
    location: { replace: value => navigations.push(value) },
  });
  events.forEach(run => run());
  await new Promise(setImmediate);
  return { elements, probes, navigations };
}

const github = new URL(sites[0].url).host;
const oracle = new URL(sites[1].url).host;
const both = await launch("auto", { [github]: true, [oracle]: true });
assert.deepEqual(both.probes, [github, oracle]);
assert.equal(new URL(both.navigations[0]).host, github);
const backup = await launch("auto", { [oracle]: true });
assert.equal(new URL(backup.navigations[0]).host, oracle);
assert.equal(new URL(backup.navigations[0]).hash, `#wakfu-helper=${sites[1].session}`);
assert.equal((await launch("auto", {})).elements.retry.hidden, false);
const manual = await launch("oracle", {});
assert.deepEqual(manual.probes, []);
assert.equal(new URL(manual.navigations[0]).host, oracle);
const test = await launch("test", { [github]: true });
assert.deepEqual(test.navigations, []);
assert.match(test.elements.results.rows[0].textContent, /ms/);
assert.doesNotMatch(test.elements.results.rows[1].textContent, /ms/);

const frontend = await readFile(new URL("../../public/assets/js/modules/localCompanion.js", import.meta.url), "utf8");
const values = new Map();
const sessionStorage = { getItem: key => values.get(key), setItem: (key, value) => values.set(key, value) };
let location = new URL(`${sites[1].url}#wakfu-helper=${sites[1].session}`);
function openFrontend() {
  return vm.runInNewContext(`${frontend}\nisLocalCompanion ? fetchLocalCompanion("status") : null`, {
    document: { querySelector: () => null }, location, sessionStorage, AbortSignal,
    history: { replaceState: (_state, _unused, path) => { location = new URL(path, location); } },
    fetch(url, options) {
      assert.equal(url, "http://127.0.0.1:18432/local-api/status");
      assert.equal(options.headers["X-Wakfu-Session"], sites[1].session);
      return { ok: true };
    },
  });
}
assert.ok((await openFrontend()).ok);
assert.equal(location.hash, "");
assert.ok((await openFrontend()).ok);

console.log("Parallel probes, manual/test navigation, and scoped loopback access passed.");

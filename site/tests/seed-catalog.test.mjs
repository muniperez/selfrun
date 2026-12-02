import test from "node:test";
import assert from "node:assert/strict";
import { parseCatalog, fetchCatalog, catalogChoices, catalogConflict, catalogFreshness } from "../public/seed-catalog.mjs";
import { syntheticCatalog } from "./seed-catalog-fixture.mjs";

test("schema 1 consumes all three synthetic providers without inventing absent providers", () => {
  const fixture = syntheticCatalog();
  assert.deepEqual(Object.keys(parseCatalog(fixture)), ["hetzner", "digitalocean", "vultr"]);
  delete fixture.providers.hetzner;
  assert.equal(parseCatalog(fixture).hetzner, undefined);
  assert.deepEqual(Object.keys(parseCatalog({ schemaVersion: 1, providers: {} })), []);
});

test("unsupported roots, versions, unknown keys and provider names fail closed", () => {
  for (const value of [null, [], {}, { schemaVersion: 2, providers: {} },
    { schemaVersion: 1, providers: [] }, { schemaVersion: 1, providers: { hostinger: {} } },
    { ...syntheticCatalog(), token: "not-allowed" }]) {
    assert.throws(() => parseCatalog(value));
  }
});

test("malformed providers fall back independently instead of advertising partial choices", () => {
  const mutations = [
    data => { data.updatedAt = "yesterday"; },
    data => { data.updatedAt = "2020-02-31T00:00:00Z"; },
    data => { data.sources = ["https://evil.invalid/"]; },
    data => { data.sources = ["https://user:pass@docs.hetzner.cloud/"]; },
    data => { data.sources = ["javascript:alert(1)"]; },
    data => { data.regions[0].id = "invalid region"; },
    data => { data.regions[0].name = "x".repeat(241); },
    data => { data.regions.push(data.regions[0]); },
    data => { data.sizes[0].regionIds = ["absent"]; },
    data => { data.sizes[0].architecture = "x64"; },
    data => { data.sizes[0].priceLabel = "\u0000"; },
    data => { data.sizes[0].vcpus = -1; },
    data => { data.sizes[0].memoryMiB = Infinity; },
    data => { data.sizes[0].diskGiB = "20"; },
    data => { data.sizes[0].unexpected = true; },
    data => { data.images[0].id = "a".repeat(101); },
    data => { data.images[0].regionIds = "fsn1"; },
    data => { data.images = null; },
    data => { data.regions = Array(501).fill(data.regions[0]); },
    data => { data.sizes = Array(5001).fill(data.sizes[0]); },
    data => { data.images = Array(1001).fill(data.images[0]); },
  ];
  for (const mutate of mutations) {
    const fixture = syntheticCatalog();
    mutate(fixture.providers.hetzner);
    const result = parseCatalog(fixture);
    assert.equal(result.hetzner, undefined, mutate.toString());
    assert.ok(result.vultr);
  }
});

test("filters architecture and known region availability while preserving unknown availability", () => {
  const { hetzner } = parseCatalog(syntheticCatalog());
  assert.deepEqual(catalogChoices(hetzner, "region", "linux/arm64", "").map(row => row.id), ["hel1"]);
  assert.deepEqual(catalogChoices(hetzner, "size", "linux/amd64", "fsn1").map(row => row.id), ["cx-synthetic", "cx-synthetic-unknown"]);
  assert.deepEqual(catalogChoices(hetzner, "image", "linux/amd64", "hel1").map(row => row.id), ["ubuntu-24.04-other"]);
  assert.equal(catalogConflict(hetzner, "size", "cx-synthetic", "linux/amd64", "hel1"), true);
  assert.equal(catalogConflict(hetzner, "size", "manual-unknown", "linux/amd64", "hel1"), false);
  assert.equal(catalogConflict(undefined, "size", "anything", "linux/amd64", "hel1"), false);
  assert.deepEqual(catalogChoices(undefined, "region", "linux/amd64", ""), []);
});

test("freshness never advertises an old or future collection as current", () => {
  const data = syntheticCatalog().providers.hetzner;
  const date = Date.parse(data.updatedAt);
  assert.match(catalogFreshness(data, date + 8 * 86400000), /Stale/);
  assert.match(catalogFreshness(data, date), /Snapshot/);
  assert.match(catalogFreshness(data, date - 2 * 86400000), /future/);
});

test("one fixed credential-omitting same-origin JSON GET with no form-derived request data", async () => {
  let calls = 0;
  const value = await fetchCatalog(async (url, options) => {
    calls++;
    assert.ok(url.href.endsWith("/provider-catalog.json"));
    assert.equal(url.search, "");
    assert.equal(options.credentials, "omit");
    assert.equal(options.mode, "same-origin");
    assert.equal(options.redirect, "error");
    assert.equal(options.referrerPolicy, "no-referrer");
    assert.equal(options.method, "GET");
    assert.equal(options.body, undefined);
    return new Response(JSON.stringify(syntheticCatalog()), { headers: { "content-type": "application/json; charset=utf-8" } });
  });
  assert.equal(calls, 1);
  assert.ok(value.digitalocean);
});

test("fetch rejects missing, non-JSON, oversized, invalid UTF-8 and malformed payloads", async () => {
  for (const response of [
    new Response("missing", { status: 404 }),
    new Response("{}", { headers: { "content-type": "text/html" } }),
    new Response("{}", { headers: { "content-type": "application/json", "content-length": "2097153" } }),
    new Response(" ".repeat(2097153), { headers: { "content-type": "application/json" } }),
    new Response(new Uint8Array([0xff]), { headers: { "content-type": "application/json" } }),
    new Response("{", { headers: { "content-type": "application/json" } }),
  ]) await assert.rejects(() => fetchCatalog(async () => response));
});

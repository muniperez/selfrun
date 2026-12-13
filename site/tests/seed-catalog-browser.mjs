// All catalog responses here are SYNTHETIC TEST DATA ONLY, never published.
import { createRequire } from "node:module";
import { resolve } from "node:path";
import assert from "node:assert/strict";
import { syntheticCatalog } from "./seed-catalog-fixture.mjs";
import { encodeConnection } from "../public/seed-connection.mjs";

const [driver, baseURL] = process.argv.slice(2);
if (!driver || !baseURL) throw new Error("Usage: node site/tests/seed-catalog-browser.mjs PLAYWRIGHT_PACKAGE_DIR BASE_URL");
const { chromium } = createRequire(resolve(driver, "package.json"))("playwright");
const browser = await chromium.launch({ headless: true });
const failures = [];
let scenarios = 0;
const config = {
  seedId: "0123456789abcdef0123456789abcdef", provider: "hetzner", providerAccount: "synthetic-project",
  region: "fsn1", size: "cx-synthetic", architecture: "linux/amd64",
  domain: "cloud.example.com", appDomain: "apps.example.com", serverVersion: "server-v1.2.3",
};

async function newPage(prefix, catalog, { delay = false, missing = false } = {}) {
  const context = await browser.newContext({ permissions: ["clipboard-read", "clipboard-write"] });
  await context.addCookies([{ name: "synthetic-session", value: "must-not-accompany-catalog", url: baseURL }]);
  await context.addInitScript(() => {
    window.privacyWrites = [];
    for (const method of ["setItem", "removeItem", "clear"]) Storage.prototype[method] = () => window.privacyWrites.push("storage");
    for (const method of ["pushState", "replaceState"]) history[method] = () => window.privacyWrites.push("history");
  });
  const page = await context.newPage();
  page.on("pageerror", error => failures.push(error.message));
  const requests = [];
  let release;
  const gate = delay ? new Promise(resolve => { release = resolve; }) : Promise.resolve();
  await page.route("**/provider-catalog.json", async route => {
    await gate;
    await route.fulfill(missing ? { status: 404, body: "Missing" } : { contentType: "application/json", body: JSON.stringify(catalog) });
  });
  page.on("request", request => requests.push({ url: request.url(), method: request.method(), body: request.postData(), headers: request.headers() }));
  await page.goto(`${baseURL}/${prefix}seed.html`, { waitUntil: "domcontentloaded" });
  if (!delay) await page.waitForFunction(() => !document.getElementById("catalog-status").textContent.includes("Loading"));
  return { page, context, requests, release };
}

async function fillRequired(page) {
  for (const key of ["providerAccount", "domain", "appDomain", "serverVersion"]) await page.locator(`#${key}`).fill(config[key]);
}

async function importConfig(page, value) {
  await page.locator("#import-connection").fill(encodeConnection(value));
  await page.locator("#load-connection").click();
}

async function assertOutput(page, expected) {
  assert.equal(await page.locator("#seed-output").isVisible(), expected);
  for (const key of ["connection-output", "workflow-output"]) {
    assert.equal(Boolean(await page.locator(`#${key}`).inputValue()), expected, `${key} stale`);
  }
}

async function privacy(page, requests, prefix) {
  const catalogRequests = requests.filter(request => request.url.endsWith("/provider-catalog.json"));
  assert.equal(catalogRequests.length, 1);
  assert.equal(catalogRequests[0].method, "GET");
  assert.equal(catalogRequests[0].body, null);
  assert.equal(catalogRequests[0].headers.cookie, undefined);
  assert.equal(catalogRequests[0].headers.authorization, undefined);
  assert.equal(catalogRequests[0].headers.referer, undefined);
  assert.ok(requests.every(request => request.url.startsWith(`${baseURL}/`) && !request.url.includes("?")));
  const initialAssets = new Set(["seed.html", "styles.css", "seed.css", "seed-page.mjs", "seed-connection.mjs", "seed-catalog.mjs", "provider-catalog.json", "mark.svg"]);
  assert.ok(requests.every(request => initialAssets.has(new URL(request.url).pathname.split("/").pop())), JSON.stringify(requests));
  assert.deepEqual(await page.evaluate(() => window.privacyWrites), []);
  assert.equal(await page.evaluate(() => localStorage.length + sessionStorage.length), 0);
  assert.equal(page.url(), `${baseURL}/${prefix}seed.html`);
}

try {
  for (const prefix of ["", "selfrun/"]) {
    const fixture = syntheticCatalog();
    fixture.providers.hetzner.regions[0].name = '<img src="https://evil.invalid/leak" onerror="alert(1)">';
    const { page, context, requests } = await newPage(prefix, fixture);
    await page.getByText("Continue from an existing connection", { exact: true }).click();
    const id = await page.locator("#seedId").inputValue();
    await fillRequired(page);
    await assertOutput(page, false);
    assert.match(await page.locator("#catalog-status").textContent(), /Stale.*Sources:/s);
    assert.equal(await page.locator("#region-choice option").last().textContent(), "Custom");
    assert.equal(await page.locator("#size-choice option").last().textContent(), "Custom");
    assert.equal(await page.locator("#image-choice option").last().textContent(), "Custom");
    assert.equal(await page.locator("#region-choice img").count(), 0);
    assert.match(await page.locator("#region-choice").textContent(), /<img/);
    await page.locator("#region-choice").selectOption("fsn1");
    assert.equal(await page.locator("#region-manual").isVisible(), false);
    await page.locator("#size-choice").selectOption("cx-synthetic");
    await assertOutput(page, true);
    assert.match(await page.locator("#connection-output").inputValue(), /region=fsn1&size=cx-synthetic/);
    assert.equal(await page.locator("#size-choice option[value='cx-synthetic-other']").count(), 0);
    assert.equal(await page.locator("#size-choice option[value='cx-synthetic-unknown']").count(), 1);
    assert.match(await page.locator("#size-choice").textContent(), /2 vCPU.*2048 MiB RAM.*20 GiB disk.*Synthetic price/);
    await page.locator("#domain").fill("invalid");
    await assertOutput(page, false);
    assert.equal(await page.locator("#settings-summary").textContent(), "");
    assert.equal(await page.locator("#form-errors").isVisible(), false);
    assert.equal(await page.evaluate(() => document.activeElement.id), "domain");
    await page.locator("#domain").fill(config.domain);
    await assertOutput(page, true);
    await page.evaluate(() => {
      window.statusMutations = 0;
      new MutationObserver(() => window.statusMutations++).observe(document.getElementById("output-status"), { childList: true, subtree: true, characterData: true });
    });
    await page.locator("#providerAccount").fill("synthetic-edited-scope");
    await assertOutput(page, true);
    assert.equal(await page.evaluate(() => window.statusMutations), 0, "Valid keystrokes must not repeatedly announce status");

    await page.locator("#region-choice").selectOption("hel1");
    await assertOutput(page, false);
    assert.equal(await page.locator("#size").inputValue(), "cx-synthetic");
    assert.equal(await page.locator("#size-choice").inputValue(), "__custom");
    assert.match(await page.locator("#size-guidance").textContent(), /incompatible/);
    await page.locator("#size-choice").selectOption("cx-synthetic-other");
    await assertOutput(page, true);
    await page.locator("#architecture").selectOption("linux/arm64");
    await assertOutput(page, false);
    assert.equal(await page.locator("#region").inputValue(), "hel1");
    assert.equal(await page.locator("#region-choice option[value='fsn1']").count(), 0);
    await page.locator("#size-choice").selectOption("cax-synthetic");
    await assertOutput(page, true);
    assert.equal(await page.locator("#seedId").inputValue(), id);
    await page.getByText("Continue on an existing server", { exact: true }).click();
    await page.locator("#image-choice").selectOption("ubuntu-24.04-arm");
    await assertOutput(page, false);
    await page.locator("#serverId").fill("synthetic-server");
    await assertOutput(page, true);
    assert.match(await page.locator("#connection-output").inputValue(), /image=ubuntu-24.04-arm/);

    for (const provider of ["digitalocean", "vultr"]) {
      await page.locator("#provider").selectOption(provider);
      await assertOutput(page, false);
      assert.equal(await page.locator("#region").inputValue(), provider === "digitalocean" ? "hel1" : "nyc3");
      await page.locator("#architecture").selectOption("linux/amd64");
      await page.locator("#region-choice").selectOption(fixture.providers[provider].regions[0].id);
      await page.locator("#size-choice").selectOption(fixture.providers[provider].sizes[0].id);
      await page.locator("#image-choice").selectOption(fixture.providers[provider].images[0].id);
      await assertOutput(page, true);
      assert.match(await page.locator("#connection-output").inputValue(), new RegExp(`provider=${provider}`));
    }
    for (const key of ["region", "size", "image"]) {
      const previous = await page.locator(`#${key}`).inputValue();
      await page.locator(`#${key}-choice`).selectOption("__custom");
      assert.equal(await page.locator(`#${key}-manual`).isVisible(), true);
      assert.equal(await page.locator(`#${key}`).inputValue(), previous, "Choosing Custom must not overwrite an exact ID");
      await page.locator(`#${key}`).fill(`synthetic-custom-${key}`);
    }
    await assertOutput(page, true);

    // Unknown imported IDs, independent trust and the original identity survive.
    const unknown = { ...config, region: "private-region", size: "private-size", serverId: "123-abc", image: "private-image", primaryIpId: "private-ip", ipv4: "192.0.2.1", hostFingerprint: `SHA256:${"a".repeat(43)}` };
    await importConfig(page, unknown);
    await assertOutput(page, true);
    assert.equal(await page.locator("#connection-output").inputValue(), encodeConnection(unknown));
    for (const key of ["region", "size", "image"]) {
      assert.equal(await page.locator(`#${key}-choice`).inputValue(), "__custom");
      assert.equal(await page.locator(`#${key}-manual`).isVisible(), true);
      assert.equal(await page.locator(`#${key}`).inputValue(), unknown[key]);
    }
    await page.locator("#region").fill("manual-region");
    await page.locator("#size").fill("manual-size");
    await page.locator("#image").fill("manual-image");
    await assertOutput(page, true);
    assert.equal(await page.evaluate(() => document.activeElement.id), "image");
    await page.locator("#image").fill("invalid image");
    await assertOutput(page, false);
    await page.locator("#image").fill("manual-image");
    await assertOutput(page, true);
    await page.locator("#artifact-source").selectOption("local-source");
    await assertOutput(page, false);
    await page.locator("#serverVersion").fill("server-v1.2.3-local.reviewed");
    await assertOutput(page, true);
    assert.match(await page.locator("#workflow-output").inputValue(), /artifact_source: local-source/);
    await page.getByRole("button", { name: "Copy connection string", exact: true }).click();
    assert.equal(await page.evaluate(() => navigator.clipboard.readText()), await page.locator("#connection-output").inputValue());
    for (const width of [320, 360, 390]) {
      await page.setViewportSize({ width, height: 900 });
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, `${prefix} ${width}px`);
      for (const key of ["region-choice", "region", "size-choice", "image-choice", "connection-output"]) {
        const box = await page.locator(`#${key}`).boundingBox();
        assert.ok(box.width > 100 && box.x >= 0 && box.x + box.width <= width + 1);
      }
    }
    await privacy(page, requests, prefix);
    await context.close();
    scenarios++;
  }

  for (const [name, catalog, missing] of [
    ["missing", null, true], ["schema", { schemaVersion: 999, providers: {} }, false],
    ["malformed-provider", { schemaVersion: 1, providers: { hetzner: { regions: "<b>invalid</b>" } } }, false],
    ["absent-provider", { schemaVersion: 1, providers: { vultr: syntheticCatalog().providers.vultr } }, false],
  ]) {
    const { page, context, requests } = await newPage("", catalog, { missing });
    await fillRequired(page);
    assert.match(await page.locator("#catalog-status").textContent(), /No catalog is available/);
    for (const key of ["region", "size"]) {
      assert.equal(await page.locator(`#${key}-choice`).inputValue(), "__custom", name);
      await page.locator(`#${key}`).fill(config[key]);
    }
    await assertOutput(page, true);
    await privacy(page, requests, "");
    await context.close();
    scenarios++;
  }

  for (const mode of ["manual", "import", "conflict"]) {
    const { page, context, requests, release } = await newPage("selfrun/", syntheticCatalog(), { delay: true });
    const id = await page.locator("#seedId").inputValue();
    if (mode !== "manual") {
      await page.getByText("Continue from an existing connection", { exact: true }).click();
      await importConfig(page, mode === "import"
        ? { ...config, provider: "vultr", region: "custom-ewr", size: "custom-plan" }
        : { ...config, region: "hel1" });
    } else {
      await fillRequired(page);
      await page.locator("#region").fill("fsn1");
      await page.locator("#size").fill("cx-synthetic");
    }
    await assertOutput(page, true);
    const before = await page.locator("#connection-output").inputValue();
    release();
    await page.waitForFunction(() => !document.getElementById("catalog-status").textContent.includes("Loading"));
    if (mode === "conflict") {
      await assertOutput(page, false);
      assert.equal(await page.locator("#size").inputValue(), "cx-synthetic");
      assert.equal(await page.locator("#size-choice").inputValue(), "__custom");
      assert.match(await page.locator("#size-guidance").textContent(), /incompatible/);
    } else {
      assert.equal(await page.locator("#connection-output").inputValue(), before);
      for (const key of ["region", "size"]) assert.equal(await page.locator(`#${key}-choice`).inputValue(), "__custom");
    }
    assert.equal(await page.locator("#seedId").inputValue(), mode === "manual" ? id : config.seedId);
    await privacy(page, requests, "selfrun/");
    await context.close();
    scenarios++;
  }
  assert.deepEqual(failures, []);
  console.log(`PASS: ${scenarios} catalog browser scenarios (all 3 providers; root/project; Custom/import/filtering; live valid-invalid; stale/missing/invalid; late fetch races; privacy; 320/360/390px).`);
} finally {
  await browser.close();
}

// Use an existing Playwright installation; no site dependency or package install is needed.
import { createRequire } from "node:module";
import { mkdir } from "node:fs/promises";
import { resolve } from "node:path";
import assert from "node:assert/strict";

const [driver, baseURL, artifacts] = process.argv.slice(2);
if (!driver || !baseURL || !artifacts) throw new Error("Usage: node site/tests/seed-browser.mjs PLAYWRIGHT_PACKAGE_DIR BASE_URL ARTIFACT_DIRECTORY");
const { chromium } = createRequire(resolve(driver, "package.json"))("playwright");
await mkdir(artifacts, { recursive: true });
const browser = await chromium.launch({ headless: true });
const failures = [];
try {
  for (const prefix of ["", "selfrun/"]) {
    const context = await browser.newContext({ permissions: ["clipboard-read", "clipboard-write"] });
    const page = await context.newPage();
    page.on("pageerror", error => failures.push(error.message));
    const requests = [];
    page.on("request", request => requests.push(request.url()));
    await page.goto(`${baseURL}/${prefix}seed.html`);
    assert.equal(await page.locator("#artifact-source").inputValue(), "signed");
    const id = await page.locator("#seedId").inputValue();
    assert.match(id, /^[0-9a-f]{32}$/);
    await page.getByRole("button", { name: "Generate connection & workflow" }).click();
    await page.locator("#form-errors").waitFor({ state: "visible" });
    assert.equal(await page.locator("#seedId").inputValue(), id);
    assert.equal(await page.locator("#providerAccount").getAttribute("aria-invalid"), "true");
    const values = {
      providerAccount: "scope + café 東京 /?&=#% '\" ${{ untrusted }}",
      region: "fsn1", size: "reviewed-size", domain: "cloud.example.com",
      appDomain: "apps.example.com", serverVersion: "server-v1.2.3-test.1",
    };
    for (const [key, value] of Object.entries(values)) {
      await page.getByLabel(await page.locator(`label[for="${key}"]`).textContent(), { exact: true }).fill(value);
    }
    await page.locator("#initialCreationIntent").check();
    await page.getByRole("button", { name: "Generate connection & workflow" }).click();
    const connection = await page.locator("#connection-output").inputValue();
    assert.ok(connection.includes("%2B") && connection.includes("%E6%9D%B1"));
    assert.ok(connection.includes("initialCreationIntent=one-authorized-creator-no-unresolved-create"));
    assert.equal(await page.locator("#seedId").inputValue(), id);
    assert.ok((await page.locator("#settings-summary").textContent()).includes(values.providerAccount));
    assert.ok(!(await page.locator("#workflow-output").inputValue()).includes("untrusted"));
    assert.equal(await page.locator("#providerAccount").getAttribute("aria-describedby"), "account-help");
    await page.getByRole("button", { name: "Copy connection string", exact: true }).click();
    assert.equal(await page.evaluate(() => navigator.clipboard.readText()), connection);
    await page.getByRole("button", { name: "Copy caller YAML", exact: true }).click();
    assert.equal(await page.evaluate(() => navigator.clipboard.readText()), await page.locator("#workflow-output").inputValue());
    await page.locator("#provider").selectOption("vultr");
    assert.equal(await page.locator("#seedId").inputValue(), id);
    assert.equal(await page.locator("#seed-output").isVisible(), false);
    assert.equal(await page.locator("#connection-output").inputValue(), "");
    await page.getByText("Continue from an existing connection", { exact: true }).click();
    await page.locator("#import-connection").fill(connection + "&token=never-accepted");
    await page.getByRole("button", { name: "Load connection", exact: true }).click();
    assert.match(await page.locator("#import-error").textContent(), /Unknown field/);
    assert.equal(await page.locator("#provider").inputValue(), "vultr");
    await page.locator("#import-connection").fill(connection);
    await page.getByRole("button", { name: "Load connection", exact: true }).click();
    assert.equal(await page.locator("#provider").inputValue(), "hetzner");
    assert.equal(await page.locator("#seedId").inputValue(), id);
    assert.equal(await page.locator("#initialCreationIntent").isChecked(), true);
    await page.getByRole("button", { name: "Generate connection & workflow" }).click();
    assert.equal(await page.locator("#seed-output").isVisible(), true);
    await page.locator("#artifact-source").selectOption("local-source");
    assert.equal(await page.locator("#seed-output").isVisible(), false);
    assert.equal(await page.locator("#connection-output").inputValue(), "");
    assert.equal(await page.locator("#workflow-output").inputValue(), "");
    assert.match(await page.locator("#version-help").textContent(), /server-vX\.Y\.Z-local\.NAME/);
    assert.equal(await page.locator("#seedId").inputValue(), id);
    for (const version of ["server-v1.2.3-test.1", "server-v1.2.3"]) {
      await page.locator("#serverVersion").fill(version);
      await page.getByRole("button", { name: "Generate connection & workflow" }).click();
      assert.equal(await page.locator("#seed-output").isVisible(), false);
      assert.equal(await page.locator("#workflow-output").inputValue(), "");
      assert.equal(await page.locator("#serverVersion").getAttribute("aria-invalid"), "true");
      assert.match(await page.locator("#serverVersion-error").textContent(), /server-vX\.Y\.Z-local\.NAME/);
      assert.equal(await page.locator("#seedId").inputValue(), id);
      if (version === "server-v1.2.3") {
        await page.evaluate(() => scrollTo(0, 0));
        await page.screenshot({ path: `${artifacts}/${prefix ? "project" : "root"}-source-version-error.png`, fullPage: true });
      }
    }
    await page.locator("#artifact-source").selectOption("signed");
    await page.getByRole("button", { name: "Generate connection & workflow" }).click();
    assert.equal(await page.locator("#seed-output").isVisible(), true);
    assert.match(await page.locator("#workflow-output").inputValue(), /artifact_source: signed/);
    await page.locator("#artifact-source").selectOption("local-source");
    await page.locator("#serverVersion").fill("server-v1.2.3-local.reviewed");
    await page.getByRole("button", { name: "Generate connection & workflow" }).click();
    assert.match(await page.locator("#workflow-output").inputValue(), /artifact_source: local-source/);
    assert.equal(await page.locator("#seedId").inputValue(), id);

    // Both clipboard-denied/manual copy and trusted existing-target continuation.
    await context.clearPermissions();
    await page.evaluate(() => Object.defineProperty(navigator, "clipboard", { value: { writeText: async () => { throw new Error("denied"); } }, configurable: true }));
    await page.getByRole("button", { name: "Copy connection string", exact: true }).click();
    assert.match(await page.locator("#output-status").textContent(), /Clipboard unavailable/);
    assert.equal(await page.locator("#connection-output").evaluate(input => input.selectionEnd - input.selectionStart), (await page.locator("#connection-output").inputValue()).length);
    await page.locator("#initialCreationIntent").uncheck();
    await page.getByText("Existing target & independent host trust", { exact: true }).click();
    await page.locator("#serverId").fill("123-abc");
    await page.locator("#ipv4").fill("192.0.2.1");
    await page.locator("#hostFingerprint").fill("SHA256:" + "a".repeat(43));
    await page.getByRole("button", { name: "Generate connection & workflow" }).click();
    assert.equal(await page.locator("#seedId").inputValue(), id);
    assert.match(await page.locator("#connection-output").inputValue(), /serverId=123-abc/);
    assert.doesNotMatch(await page.locator("#connection-output").inputValue(), /initialCreationIntent/);
    const savedTarget = (await page.locator("#connection-output").inputValue()).replace(id, "a".repeat(32));
    await page.locator("#import-connection").fill(savedTarget);
    await page.getByRole("button", { name: "Load connection", exact: true }).click();
    assert.equal(await page.locator("#seedId").inputValue(), "a".repeat(32));
    assert.equal(await page.locator("#serverId").inputValue(), "123-abc");
    assert.equal(await page.locator("#hostFingerprint").inputValue(), "SHA256:" + "a".repeat(43));
    await page.getByRole("button", { name: "Generate connection & workflow" }).click();

    for (const width of [1440, 320, 360, 390]) {
      await page.setViewportSize({ width, height: 1000 });
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, `${prefix} width ${width} overflows`);
      for (const selector of ["#providerAccount", "#serverVersion", "#connection-output", "#workflow-output", ".copy-button"]) {
        for (const element of await page.locator(selector).all()) {
          const box = await element.boundingBox();
          assert.ok(box.width > 100 && box.x >= 0 && box.x + box.width <= width + 1, `${selector} at ${width}`);
        }
      }
      await page.evaluate(() => scrollTo(0, 0));
      await page.screenshot({ path: `${artifacts}/${prefix ? "project" : "root"}-${width}.png`, fullPage: true });
    }
    await page.locator("#provider").focus();
    await page.keyboard.press("Tab");
    assert.equal(await page.evaluate(() => document.activeElement.id), "providerAccount");
    for (const element of await page.locator("input, select, textarea").all()) assert.ok(await element.evaluate(input => input.labels.length > 0));
    assert.ok(requests.every(url => !url.includes("?") && url.startsWith(baseURL)), "Form data must not be sent over the network");
    assert.equal(await page.evaluate(() => localStorage.length + sessionStorage.length), 0);
    for (const width of [1440, 320, 360, 390]) {
      await page.setViewportSize({ width, height: 1000 });
      await page.goto(`${baseURL}/${prefix}`);
      assert.equal(await page.getByRole("link", { name: "Seed with Actions" }).isVisible(), true);
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, `Home page overflows at ${width}`);
    }
    await page.getByRole("link", { name: "Seed with Actions" }).click();
    assert.equal(page.url(), `${baseURL}/${prefix}seed.html`);
    await context.close();
  }
  assert.deepEqual(failures, []);
  console.log("PASS: root/project hosting; desktop/320/360/390px; source/version validation and mode-switch invalidation; encoding/import/stable identity; clipboard/fallback; labels/keyboard; no data requests or storage.");
} finally {
  await browser.close();
}

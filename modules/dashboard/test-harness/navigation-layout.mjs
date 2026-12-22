// Run a copy beside the isolated Playwright installation under .local/artifacts.
import assert from "node:assert/strict";
import { mkdir, writeFile } from "node:fs/promises";
import path from "node:path";
import { chromium } from "playwright";

const out = path.resolve(".local/artifacts/navigation-layout");
await mkdir(out, { recursive: true });
const base = process.env.HARNESS_URL ?? "http://127.0.0.1:3199/test-harness/shell.html";
const browser = await chromium.launch({
  executablePath: process.env.CHROME_EXE ?? "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
  headless: true,
});
const routes = [
  ["/apps", "Apps"],
  ["/apps/new", "Create app", "/apps"],
  ["/apps/app_munipages/environments/runtime_munipages_prod/services", "production", "/apps/app_munipages"],
  ["/databases", "Databases"],
  ["/databases/navigation-test", "Database", "/databases"],
  ["/deployments", "Deployments"],
  ["/deployments/20261110.1", "Deployment 20261110.1", "/deployments"],
  ["/plans", "Plans"],
  ["/plans/accounts", "Provider accounts", "/plans"],
  ["/settings/account", "Settings"],
  ["/settings/team", "Team"],
  ["/settings/github", "GitHub", "/settings/account"],
  ["/settings/api-keys", "API Keys", "/settings/account"],
  ["/settings/cloudflare", "Cloudflare", "/settings/account"],
  ["/getting-started", "Provider and plan guide", "/apps"],
];
const results = [];

try {
  for (const width of [1440, 390, 320]) {
    for (const [route, label, parent] of routes) {
      const page = await browser.newPage({ viewport: { width, height: 900 } });
      await page.goto(`${base}?theme=light&route=${encodeURIComponent(route)}`);
      const navigation = page.locator('nav[aria-label="Breadcrumb"]');
      const current = navigation.locator('[aria-current="page"]');
      await page.waitForFunction((expected) =>
        document.querySelector('nav[aria-label="Breadcrumb"] [aria-current="page"]')?.textContent === expected,
      label);
      assert.equal(await current.count(), 1);
      assert.equal(await current.textContent(), label);
      const back = page.getByRole("link", { name: /^Back to / });
      if (parent) {
        assert.equal(await back.getAttribute("href"), parent);
      } else {
        assert.equal(await page.getByRole("button", { name: "Back (no parent page)" }).isDisabled(), true);
      }
      const fit = await navigation.evaluate((nav) => {
        const box = nav.getBoundingClientRect();
        return {
          left: box.left,
          right: box.right,
          viewport: document.documentElement.clientWidth,
          overflow: nav.scrollWidth - nav.clientWidth,
        };
      });
      assert.ok(fit.left >= 0 && fit.right <= fit.viewport + 1 && fit.overflow <= 1, JSON.stringify({ route, width, fit }));
      results.push({ route, width, current: label, parent: parent ?? null, fit });
      if (route === "/plans/accounts") {
        await back.focus();
        await page.keyboard.press("Enter");
        await page.getByRole("heading", { name: "Plans", exact: true }).waitFor();
        assert.equal(await navigation.locator('[aria-current="page"]').textContent(), "Plans");
      }
      if (route.includes("/environments/")) {
        await page.screenshot({ path: path.join(out, `environment-${width}.png`) });
      }
      await page.close();
    }
  }
  await writeFile(path.join(out, "measurements.json"), JSON.stringify(results, null, 2));
  console.log(`${results.length} synthetic authenticated route/viewport navigation checks passed; keyboard parent navigation passed.`);
} finally {
  await browser.close();
}

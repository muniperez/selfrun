// Real settings route + shell + responsive table; synthetic transport only.
// Run beside an installed puppeteer, with the fixture-enabled Vite server running.
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { execFileSync } from "node:child_process";
import puppeteer from "puppeteer";

const root = execFileSync("git", ["rev-parse", "--show-toplevel"], { encoding: "utf8" }).trim();
const output = path.join(root, ".local/artifacts/sleep-layout");
execFileSync("git", ["check-ignore", output], { cwd: root });
fs.mkdirSync(output, { recursive: true });

const browser = await puppeteer.launch({
  executablePath: process.env.CHROME_EXE,
  headless: true,
});
const results = [];
const environmentId = "runtime_munipages_staging";
const selectId = `sleep-timeout-${environmentId}`;
const triggerSelector = `#environment-${environmentId} button[aria-controls="sleep-settings-${environmentId}"]`;

try {
  for (const width of [1440, 1280, 768, 640, 390, 320]) {
    const page = await browser.newPage();
    await page.setViewport({ width, height: 1000 });
    const base = process.env.HARNESS_URL ?? "http://127.0.0.1:3199";
    await page.goto(`${base}/test-harness/shell.html?theme=light&route=/apps/app_munipages/settings`);
    await page.waitForSelector(triggerSelector);
    await page.focus(triggerSelector);
    await page.keyboard.press("Enter");
    await page.waitForSelector(`#${selectId}:enabled`);

    const measure = () => page.evaluate((id) => {
      const select = document.getElementById(id);
      const panel = select.closest("fieldset").parentElement;
      const table = select.closest("table");
      const style = getComputedStyle(select);
      const context = document.createElement("canvas").getContext("2d");
      context.font = style.font;
      const textWidth = Math.max(...[...select.options].map(option => context.measureText(option.text).width));
      return {
        panelWidth: panel.getBoundingClientRect().width,
        tableWidth: table.getBoundingClientRect().width,
        selectWidth: select.getBoundingClientRect().width,
        // Reserve padding, borders, and native select arrow space, not just scrollWidth.
        requiredSelectWidth: textWidth + parseFloat(style.paddingLeft) + parseFloat(style.paddingRight) + 26,
        selected: select.selectedOptions[0].text,
        pageOverflow: document.documentElement.scrollWidth - document.documentElement.clientWidth,
        panelOverflow: panel.scrollWidth - panel.clientWidth,
        colSpan: select.closest("td").colSpan,
      };
    }, selectId);

    const measurements = await measure();
    results.push({ width, ...measurements });
    console.log(JSON.stringify(results.at(-1)));
    assert.equal(measurements.colSpan, 7, "sleep policy must span the environment table");
    assert.equal(measurements.selected, "2 hours");
    assert.ok(measurements.panelWidth >= Math.min(600, measurements.tableWidth - 32),
      `unusable panel width at ${width}px`);
    assert.ok(measurements.selectWidth >= measurements.requiredSelectWidth,
      `timeout text/arrow would be clipped at ${width}px`);
    assert.ok(measurements.pageOverflow <= 1, "page must not overflow horizontally");
    assert.ok(measurements.panelOverflow <= 1, "panel must not overflow horizontally");

    await page.select(`#${selectId}`, "custom");
    const customId = `sleep-custom-timeout-${environmentId}`;
    await page.waitForSelector(`#${customId}`);
    const custom = await page.evaluate((ids) => {
      const select = document.getElementById(ids[0]).getBoundingClientRect();
      const input = document.getElementById(ids[1]).getBoundingClientRect();
      return {
        sameRow: Math.abs(select.top - input.top) < 1,
        stacked: input.top >= select.bottom,
        inputWidth: input.width,
      };
    }, [selectId, customId]);
    assert.ok(custom.inputWidth >= 150, "custom input needs usable width");
    if (width >= 1024) assert.ok(custom.sameRow, "wide detail rows should pair timeout fields");
    if (measurements.panelWidth < 400) assert.ok(custom.stacked, "narrow containers should stack timeout fields");
    await page.screenshot({ path: path.join(output, `sleep-custom-${width}.png`), fullPage: true });
    await page.select(`#${selectId}`, "120");
    await page.screenshot({ path: path.join(output, `sleep-settings-${width}.png`), fullPage: true });

    await page.focus(triggerSelector);
    await page.keyboard.press("Space");
    assert.equal(await page.$(`#${selectId}`), null, "Space should close the disclosure");
    assert.equal(await page.$eval(triggerSelector, element => element.getAttribute("aria-expanded")), "false");

    // Keep the backend authoritative: render a denied policy in the same parent layout.
    await page.evaluate((envId) => {
      const fetch = window.fetch;
      window.fetch = async (...args) => {
        const response = await fetch(...args);
        if (String(args[0]).endsWith(`/environments/${envId}`)) {
          const environment = await response.json();
          environment.sleep.policyEligible = false;
          environment.sleep.policyIneligibleReason = "Synthetic provider does not support sleep.";
          return new Response(JSON.stringify(environment), { headers: { "content-type": "application/json" } });
        }
        return response;
      };
    }, environmentId);
    await page.keyboard.press("Enter");
    await page.waitForFunction(() => document.body.textContent.includes("Synthetic provider does not support sleep."));
    assert.ok(await page.$eval(`#${selectId}`, element => element.matches(":disabled")));
    assert.ok(await page.$eval(`#${selectId}`, element =>
      [...element.closest("fieldset").parentElement.querySelectorAll("button")]
        .some(button => button.textContent === "Save sleep settings" && button.disabled)));
    await page.close();
  }
} finally {
  fs.writeFileSync(path.join(output, "measurements.json"), `${JSON.stringify(results, null, 2)}\n`);
  await browser.close();
}
console.log(`Sleep layout: ${results.length} viewports passed.`);

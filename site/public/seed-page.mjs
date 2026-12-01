import { connectionKeys, creationIntent, newSeedId, validateGeneration, encodeConnection, parseConnection, callerWorkflow } from "./seed-connection.mjs";
import { fetchCatalog, catalogChoices, catalogConflict, catalogFreshness } from "./seed-catalog.mjs";

const form = document.getElementById("seed-form");
const output = document.getElementById("seed-output");
const errorSummary = document.getElementById("form-errors");
const status = document.getElementById("output-status");
const field = key => document.getElementById(key);
const catalogKeys = ["region", "size", "image"];
const selection = Object.fromEntries(catalogKeys.map(key => [key, { custom: false, confirm: false }]));
let catalog = Object.create(null);
let catalogLoading = true;
let cryptoReady = false;

function catalogErrors() {
  const errors = {};
  const data = catalog[field("provider").value];
  for (const key of catalogKeys) {
    if (selection[key].confirm && field(key).value) errors[key] = "Provider changed. Explicitly choose or edit this ID for the selected provider.";
    else if (catalogConflict(data, key, field(key).value, field("architecture").value, field("region").value)) {
      errors[key] = "This catalog ID is incompatible with the selected architecture or region. Choose a compatible ID or verify a different Custom ID.";
    }
  }
  return errors;
}

function refreshChoices() {
  const data = catalog[field("provider").value];
  const errors = catalogErrors();
  for (const key of catalogKeys) {
    const select = field(`${key}-choice`);
    const choices = catalogChoices(data, key, field("architecture").value, field("region").value);
    const value = field(key).value;
    const matched = choices.some(row => row.id === value);
    if (value && !matched) selection[key].custom = true;
    select.replaceChildren();
    const option = (value, label) => {
      const element = document.createElement("option");
      element.value = value;
      element.textContent = label;
      select.append(element);
    };
    option("", key === "image" ? "Not recorded" : "Choose a published ID");
    for (const row of choices) {
      const resources = key === "size"
        ? [row.vcpus && `${row.vcpus} vCPU`, row.memoryMiB && `${row.memoryMiB} MiB RAM`, row.diskGiB && `${row.diskGiB} GiB disk`, row.priceLabel].filter(Boolean).join(", ")
        : "";
      option(row.id, `${row.name} (${row.id})${resources ? ` — ${resources}` : ""}`);
    }
    option("__custom", "Custom");
    const custom = selection[key].custom || !choices.length;
    select.value = custom ? "__custom" : matched ? value : "";
    field(`${key}-manual`).hidden = !custom;
    field(`${key}-guidance`).textContent = errors[key] || (!data
      ? "Published data unavailable for this provider. Enter the exact ID manually."
      : !choices.length ? "No compatible published choices. Enter a verified exact ID manually."
        : "Custom IDs and imported values are preserved. Unknown availability must be checked with the provider.");
  }
  const provenance = field("catalog-status");
  provenance.replaceChildren();
  const message = document.createElement("p");
  message.textContent = data ? `Collected ${data.updatedAt}. ${catalogFreshness(data)}`
    : catalogLoading ? "Loading published provider choices. Manual IDs remain available."
      : "Published catalog unavailable for this provider. Manual entry remains available; verify IDs with the provider.";
  provenance.append(message);
  if (data) {
    const sources = document.createElement("p");
    sources.textContent = `Sources: ${data.sources.join(" · ")}`;
    provenance.append(sources);
  }
}

function invalidateOutput() {
  output.hidden = true;
  field("connection-output").value = "";
  field("workflow-output").value = "";
  status.textContent = "";
}

function clearErrors() {
  errorSummary.replaceChildren();
  errorSummary.hidden = true;
  form.querySelectorAll("[aria-invalid]").forEach(input => input.removeAttribute("aria-invalid"));
  form.querySelectorAll("[aria-describedby]").forEach(input => {
    const remaining = input.getAttribute("aria-describedby").split(" ").filter(id => !id.endsWith("-error")).join(" ");
    if (remaining) input.setAttribute("aria-describedby", remaining);
    else input.removeAttribute("aria-describedby");
  });
  form.querySelectorAll(".field-error").forEach(error => error.remove());
}

function showErrors(errors) {
  errorSummary.hidden = false;
  const heading = document.createElement("p");
  heading.textContent = "Review these settings:";
  errorSummary.append(heading);
  const list = document.createElement("ul");
  for (const [key, message] of Object.entries(errors)) {
    const input = catalogKeys.includes(key) && field(`${key}-manual`).hidden ? field(`${key}-choice`) : field(key);
    input.setAttribute("aria-invalid", "true");
    const detail = document.createElement("p");
    detail.className = "field-error";
    detail.id = `${key}-error`;
    detail.textContent = message;
    input.setAttribute("aria-describedby", [...(input.getAttribute("aria-describedby") || "").split(" ").filter(id => id && !id.endsWith("-error")), detail.id].join(" "));
    input.after(detail);
    const item = document.createElement("li");
    const link = document.createElement("a");
    link.href = `#${input.id}`;
    link.textContent = `${input.labels[0].textContent}: ${message}`;
    link.addEventListener("click", () => {
      input.closest("details")?.setAttribute("open", "");
      input.focus();
    });
    item.append(link);
    list.append(item);
  }
  errorSummary.append(list);
  errorSummary.focus();
}

function readConfig() {
  const config = {};
  for (const key of connectionKeys) {
    const input = field(key);
    if (key === "initialCreationIntent") {
      if (input.checked) config[key] = creationIntent;
    } else if (input.value !== "") config[key] = input.value;
  }
  return config;
}

function updatePreview(review = false) {
  clearErrors();
  const config = readConfig();
  const errors = { ...validateGeneration(config, field("artifact-source").value), ...catalogErrors() };
  if (!cryptoReady || Object.keys(errors).length) {
    invalidateOutput();
    field("settings-summary").replaceChildren();
    field("preview-guidance").textContent = "Complete or review your settings. No stale connection or workflow is available to copy.";
    if (review && Object.keys(errors).length) showErrors(errors);
    return;
  }
  field("connection-output").value = encodeConnection(config);
  field("workflow-output").value = callerWorkflow(field("artifact-source").value);
  const summary = field("settings-summary");
  summary.replaceChildren();
  for (const [key, value] of [...Object.entries(config), ["image policy", "Official Ubuntu 24.04 only"], ["artifact source", field("artifact-source").selectedOptions[0].textContent]]) {
    const term = document.createElement("dt");
    term.textContent = field(key)?.labels?.[0]?.textContent || key;
    const definition = document.createElement("dd");
    definition.textContent = value;
    summary.append(term, definition);
  }
  output.hidden = false;
  field("preview-guidance").textContent = "Preview is current. Review settings and replace both workflow pins before use.";
  const message = "Prepared locally. Review settings and replace both workflow pins before use.";
  if (status.textContent !== message) status.textContent = message;
}

function onEdit(event) {
  const key = event.target.id;
  if (key === "provider") {
    for (const name of catalogKeys) {
      selection[name].custom = Boolean(field(name).value);
      selection[name].confirm = Boolean(field(name).value);
    }
  }
  for (const name of catalogKeys) {
    if (key === `${name}-choice`) {
      selection[name].custom = event.target.value === "__custom";
      selection[name].confirm = false;
      if (!selection[name].custom) field(name).value = event.target.value;
    } else if (key === name) {
      selection[name].custom = true;
      selection[name].confirm = false;
    }
  }
  if (["provider", "architecture", ...catalogKeys, ...catalogKeys.map(name => `${name}-choice`)].includes(key)) refreshChoices();
  updatePreview();
}
form.addEventListener("input", onEdit);
form.addEventListener("change", onEdit);
field("artifact-source").addEventListener("change", () => {
  clearErrors();
  const localSource = field("artifact-source").value === "local-source";
  field("serverVersion").placeholder = localSource ? "server-v1.2.3-local.reviewed" : "server-vMAJOR.MINOR.PATCH";
  field("version-help").textContent = localSource
    ? "TEST mode requires server-vX.Y.Z-local.NAME, for example server-v1.2.3-local.reviewed. Choose the reviewed package version matching your exact source SHA; a plain version or -test.1 is not supported."
    : "Enter a reviewed version. A signed V1 release is not asserted available. Verify the exact signed release assets independently.";
});
form.addEventListener("submit", event => {
  event.preventDefault();
  updatePreview(true);
});

field("load-connection").addEventListener("click", () => {
  const error = field("import-error");
  error.textContent = "";
  field("import-connection").removeAttribute("aria-invalid");
  try {
    const config = parseConnection(field("import-connection").value);
    for (const key of connectionKeys) {
      if (key === "initialCreationIntent") field(key).checked = config[key] === creationIntent;
      else field(key).value = config[key] || (key === "architecture" ? "linux/amd64" : "");
    }
    for (const key of catalogKeys) selection[key] = { custom: false, confirm: false };
    refreshChoices();
    updatePreview();
    field("target-details").open = Boolean(config.serverId);
    field("import-connection").value = "";
    error.textContent = "Loaded locally. Identity and exact IDs preserved; preview updates automatically when valid.";
  } catch (reason) {
    error.textContent = reason.message;
    field("import-connection").setAttribute("aria-invalid", "true");
  }
});

for (const button of document.querySelectorAll("[data-copy]")) {
  button.addEventListener("click", async () => {
    const target = field(button.dataset.copy);
    if (output.hidden || !target.value) return;
    try {
      await navigator.clipboard.writeText(target.value);
      status.textContent = `${button.dataset.copy === "connection-output" ? "Connection string" : "Caller YAML"} copied.`;
    } catch {
      target.focus();
      target.select();
      status.textContent = "Clipboard unavailable. Text selected; use your browser's Copy command.";
    }
  });
}

try {
  field("seedId").value = newSeedId();
  field("seed-fields").disabled = false;
  cryptoReady = true;
} catch {
  const error = field("startup-error");
  error.hidden = false;
  error.textContent = "Secure browser crypto is unavailable. Use HTTPS or localhost in a supported browser; no weak identity was generated.";
  field("load-connection").disabled = true;
}

refreshChoices();
fetchCatalog().then(value => {
  catalog = value;
}).catch(() => {
  catalog = Object.create(null);
}).finally(() => {
  catalogLoading = false;
  refreshChoices();
  updatePreview();
});

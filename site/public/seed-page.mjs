import { connectionKeys, creationIntent, newSeedId, validateGeneration, encodeConnection, parseConnection, callerWorkflow } from "./seed-connection.mjs";

const form = document.getElementById("seed-form");
const output = document.getElementById("seed-output");
const errorSummary = document.getElementById("form-errors");
const status = document.getElementById("output-status");
const field = key => document.getElementById(key);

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
  heading.textContent = "Review these settings before generating:";
  errorSummary.append(heading);
  const list = document.createElement("ul");
  for (const [key, message] of Object.entries(errors)) {
    const input = field(key);
    input.setAttribute("aria-invalid", "true");
    const detail = document.createElement("p");
    detail.className = "field-error";
    detail.id = `${key}-error`;
    detail.textContent = message;
    input.setAttribute("aria-describedby", [...(input.getAttribute("aria-describedby") || "").split(" ").filter(id => id && !id.endsWith("-error")), detail.id].join(" "));
    input.after(detail);
    const item = document.createElement("li");
    const link = document.createElement("a");
    link.href = `#${key}`;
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

form.addEventListener("input", invalidateOutput);
form.addEventListener("change", invalidateOutput);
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
  invalidateOutput();
  clearErrors();
  const config = readConfig();
  const errors = validateGeneration(config, field("artifact-source").value);
  if (Object.keys(errors).length) return showErrors(errors);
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
  status.textContent = "Generated locally. Review settings and replace both workflow pins before use.";
  field("output-title").focus();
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
    clearErrors();
    invalidateOutput();
    field("target-details").open = Boolean(config.serverId);
    field("import-connection").value = "";
    error.textContent = "Loaded locally. Identity preserved; review settings and generate again.";
    field("provider").focus();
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
} catch {
  const error = field("startup-error");
  error.hidden = false;
  error.textContent = "Secure browser crypto is unavailable. Use HTTPS or localhost in a supported browser; no weak identity was generated.";
  field("load-connection").disabled = true;
}

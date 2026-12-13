export const creationIntent = "one-authorized-creator-no-unresolved-create";
export const requiredKeys = ["seedId", "provider", "providerAccount", "region", "size", "domain", "appDomain", "serverVersion"];
export const optionalKeys = ["architecture", "initialCreationIntent", "serverId", "ipv4", "hostFingerprint", "image", "primaryIpId"];
export const connectionKeys = [...requiredKeys, ...optionalKeys];
const controls = /[\p{Cc}]/u;

export function newSeedId(cryptoSource = globalThis.crypto) {
  return Array.from(cryptoSource.getRandomValues(new Uint8Array(16)), byte => byte.toString(16).padStart(2, "0")).join("");
}

export function validateConnection(config) {
  const errors = {};
  for (const key of Object.keys(config)) {
    if (!connectionKeys.includes(key)) errors[key] = "Unknown field; credentials and keys are never accepted.";
    else if (typeof config[key] !== "string" || controls.test(config[key])) errors[key] = "Use text without control characters.";
  }
  for (const key of requiredKeys) {
    if (!config[key]?.trim()) errors[key] = "This field is required.";
  }
  const check = (key, valid, message) => {
    if (config[key] && !valid && !errors[key]) errors[key] = message;
  };
  check("seedId", /^[0-9a-f]{32}$/.test(config.seedId), "Use the original 32-character lowercase hex seed ID.");
  check("provider", ["hetzner", "digitalocean", "vultr"].includes(config.provider), "Choose a supported provider.");
  check("providerAccount", config.providerAccount?.length <= 200, "Use a stable account scope of at most 200 characters, never a credential.");
  for (const key of ["region", "size"]) {
    check(key, /^[a-zA-Z0-9][a-zA-Z0-9._-]{0,100}$/.test(config[key]), "Use an explicit provider ID (letters, digits, dot, underscore or hyphen).");
  }
  const hostname = value => typeof value === "string" && value.length <= 253 && value.includes(".")
    && !/^[0-9.]+$/.test(value) && !/\.(localhost|local|internal|invalid|test|example)$/.test(value)
    && value.split(".").every(label => /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(label));
  for (const key of ["domain", "appDomain"]) {
    check(key, hostname(config[key]), "Use a lowercase public DNS hostname, not a URL, IP, wildcard or local name.");
  }
  const overlap = (a, b) => a === b || a.endsWith("." + b) || b.endsWith("." + a);
  if (!errors.domain && !errors.appDomain && config.domain && config.appDomain) {
    if (("api." + config.domain).length > 253 || overlap(config.domain, config.appDomain) || overlap("api." + config.domain, config.appDomain)) {
      errors.appDomain = "The app suffix must not overlap the dashboard or api.<dashboard> hostname.";
    }
  }
  check("serverVersion", /^server-v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$/.test(config.serverVersion),
    "Use an exact server-vMAJOR.MINOR.PATCH[-prerelease]; verify its availability separately.");
  check("architecture", ["linux/amd64", "linux/arm64"].includes(config.architecture), "Choose linux/amd64 or linux/arm64.");
  if (config.architecture === "linux/arm64" && config.provider !== "hetzner") errors.architecture = "Only Hetzner supports ARM64 in this seed flow.";
  check("initialCreationIntent", config.initialCreationIntent === creationIntent, "Unknown creation assertion; reconcile before continuing.");
  check("serverId", /^[A-Za-z0-9-]{1,100}$/.test(config.serverId), "Use the independently obtained provider server ID.");
  for (const key of ["ipv4", "hostFingerprint", "image", "primaryIpId"]) {
    if (config[key] && !config.serverId) errors[key] = "Existing-target details require a server ID.";
  }
  check("ipv4", /^(0|[1-9]\d{0,2})(\.(0|[1-9]\d{0,2})){3}$/.test(config.ipv4) && config.ipv4.split(".").every(part => +part <= 255), "Use a valid public IPv4 address from your provider.");
  check("hostFingerprint", /^SHA256:[A-Za-z0-9+/]{43}$/.test(config.hostFingerprint), "Use the pinned ed25519 SHA256 fingerprint from a prior seed report (43 base64 characters, no padding).");
  check("image", /^[A-Za-z0-9._-]{1,100}$/.test(config.image), "Use the existing target's exact image ID, not a new-image selection.");
  return errors;
}

export function validateGeneration(config, artifactSource) {
  const errors = validateConnection(config);
  if (artifactSource === "local-source" && !/^server-v\d+\.\d+\.\d+-local\.[A-Za-z0-9.-]+$/.test(config.serverVersion)) {
    errors.serverVersion = "TEST local-source requires server-vX.Y.Z-local.NAME, for example server-v1.2.3-local.reviewed. Use the reviewed version matching your source SHA.";
  }
  return errors;
}

function assertValid(config) {
  const errors = validateConnection(config);
  if (Object.keys(errors).length) throw new Error(Object.entries(errors).map(([key, value]) => `${key}: ${value}`).join("\n"));
}

export function encodeConnection(config) {
  assertValid(config);
  return "selfrun://seed?" + connectionKeys.filter(key => config[key] !== undefined && config[key] !== "")
    .map(key => `${key}=${encodeURIComponent(config[key])}`).join("&");
}

export function parseConnection(text) {
  if (typeof text !== "string" || controls.test(text) || !/^selfrun:\/\/seed\/?\?[^#]+$/.test(text)) {
    throw new Error("Use selfrun://seed? with no credentials, port, fragment or extra path.");
  }
  const config = Object.create(null);
  const decode = value => decodeURIComponent(value.replace(/\+/g, " "));
  for (const pair of text.slice(text.indexOf("?") + 1).split("&")) {
    const equals = pair.indexOf("=");
    if (equals < 1) throw new Error("Each query field must have a name and value.");
    let key, value;
    try {
      key = decode(pair.slice(0, equals));
      value = decode(pair.slice(equals + 1));
    } catch {
      throw new Error("Malformed URL escape or UTF-8; import was not changed.");
    }
    if (!connectionKeys.includes(key)) throw new Error("Unknown field; credentials and key material are not accepted.");
    if (Object.hasOwn(config, key)) throw new Error(`Duplicate field: ${key}.`);
    if (!value || controls.test(value)) throw new Error(`Empty value or control character in ${key}.`);
    config[key] = value;
  }
  assertValid(config);
  return config;
}

export function callerWorkflow(source = "signed") {
  if (!["signed", "local-source"].includes(source)) throw new Error("Unknown artifact source.");
  const version = source === "signed" ? "REPLACE_WITH_EXACT_SIGNED_CLI_TAG" : "REPLACE_WITH_REVIEWED_CANONICAL_MAIN_40_HEX_SHA";
  return `# Save as .github/workflows/selfrun-seed.yml in YOUR repository.
# Replace BOTH unresolved pins after reviewing the integrated seed workflow.
# No signed V1 availability is implied. Never pin to a mutable branch.
name: Seed Selfrun
on:
  workflow_dispatch:
    inputs:
      operation:
        type: choice
        options: [check, plan, apply]
        default: check
        required: true
      environment:
        description: Protected GitHub Environment with seed variable and secrets
        type: environment
        required: true
      approve:
        description: Exact reviewed plan digest; apply only
        type: string
        default: ''
      new_seed:
        description: Allow ONE new billable VPS; same value for plan and apply
        type: boolean
        default: false
permissions:
  contents: read
jobs:
  seed:
    uses: muniperez/selfrun/.github/workflows/seed.yml@REPLACE_WITH_REVIEWED_WORKFLOW_40_HEX_SHA
    with:
      operation: \${{ inputs.operation }}
      environment: \${{ inputs.environment }}
      selfrun_version: '${version}'
      artifact_source: ${source}
      approve: \${{ inputs.approve }}
      new_seed: \${{ inputs.operation != 'check' && inputs.new_seed }}
# The executing job reads its selected Environment directly:
# variable SELFRUN_SEED_CONNECTION
# secrets SELFRUN_SEED_PROVIDER_CREDENTIAL and SELFRUN_SEED_SSH_KEY
# Do not also set legacy SELFRUN_SEED_CONFIG.
${source === "local-source" ? "# TEST ONLY: explicitly trust the same clean source SHA for CLI and server.\n" : "# Signed server assets are required; never fall back to source on verification failure.\n"}`;
}

const providers = ["hetzner", "digitalocean", "vultr"];
const architectures = ["linux/amd64", "linux/arm64"];
const maxBytes = 2 * 1024 * 1024;
const text = (value, limit) => typeof value === "string" && value.length > 0 && value.length <= limit && !/[\p{Cc}]/u.test(value);
const record = value => value !== null && typeof value === "object" && !Array.isArray(value);
const id = value => text(value, 101) && /^[A-Za-z0-9][A-Za-z0-9._-]*$/.test(value);
const list = (value, limit, check) => Array.isArray(value) && value.length <= limit && value.every(check);
const unique = values => new Set(values.map(value => value.id)).size === values.length;
const keys = (value, allowed) => Object.keys(value).every(key => allowed.includes(key));

function providerData(value, provider) {
  if (!record(value) || !keys(value, ["updatedAt", "sources", "regions", "sizes", "images"])) return false;
  if (!text(value.updatedAt, 30) || !/^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,3})?Z$/.test(value.updatedAt) || !Number.isFinite(Date.parse(value.updatedAt))) return false;
  const timestamp = value.updatedAt.replace(/(?:\.(\d{1,3}))?Z$/, (_, fraction = "") => `.${fraction.padEnd(3, "0")}Z`);
  if (new Date(value.updatedAt).toISOString() !== timestamp) return false;
  const officialSource = source => {
    if (!text(source, 2048)) return false;
    try {
      const url = new URL(source);
      const domains = provider === "hetzner" ? ["hetzner.com", "hetzner.cloud"] : [`${provider}.com`];
      return url.protocol === "https:" && !url.username && !url.password && !url.port
        && domains.some(domain => url.hostname === domain || url.hostname.endsWith(`.${domain}`));
    } catch { return false; }
  };
  if (!list(value.sources, 8, officialSource) || value.sources.length === 0) return false;
  const region = row => record(row) && keys(row, ["id", "name"]) && id(row.id) && text(row.name, 240);
  if (!list(value.regions, 500, region) || !unique(value.regions)) return false;
  const regionIds = new Set(value.regions.map(row => row.id));
  const item = (row, size) => {
    if (!record(row) || !keys(row, ["id", "name", "architecture", "regionIds", ...(size ? ["vcpus", "memoryMiB", "diskGiB", "priceLabel"] : [])])) return false;
    const validId = size ? id(row.id) : typeof row.id === "string" && /^[A-Za-z0-9._-]{1,100}$/.test(row.id);
    if (!validId || !text(row.name, 240) || !architectures.includes(row.architecture)) return false;
    if (provider !== "hetzner" && row.architecture !== "linux/amd64") return false;
    if (!list(row.regionIds, 500, value => id(value) && regionIds.has(value)) || new Set(row.regionIds).size !== row.regionIds.length) return false;
    for (const key of ["vcpus", "memoryMiB", "diskGiB"]) {
      if (Object.hasOwn(row, key) && (typeof row[key] !== "number" || !Number.isFinite(row[key]) || row[key] <= 0 || row[key] > 1e9)) return false;
    }
    return !Object.hasOwn(row, "priceLabel") || text(row.priceLabel, 160);
  };
  return list(value.sizes, 5000, row => item(row, true)) && unique(value.sizes)
    && list(value.images, 1000, row => item(row, false)) && unique(value.images);
}

// Reject an unusable provider as a whole; never publish partially trusted choices.
export function parseCatalog(value) {
  if (!record(value) || !keys(value, ["schemaVersion", "providers"]) || value.schemaVersion !== 1 || !record(value.providers)
    || !keys(value.providers, providers)) throw new Error("Unsupported provider catalog.");
  const result = Object.create(null);
  for (const provider of providers) {
    if (Object.hasOwn(value.providers, provider) && providerData(value.providers[provider], provider)) {
      result[provider] = value.providers[provider];
    }
  }
  return result;
}

export async function fetchCatalog(fetcher = globalThis.fetch) {
  const response = await fetcher(new URL("./provider-catalog.json", import.meta.url), {
    method: "GET", credentials: "omit", mode: "same-origin", redirect: "error", referrerPolicy: "no-referrer",
    signal: AbortSignal.timeout(8000),
  });
  if (!response.ok || !/^application\/json(?:\s*;|$)/i.test(response.headers.get("content-type") || "")) throw new Error("Catalog unavailable.");
  const length = response.headers.get("content-length");
  if (length && (!/^\d+$/.test(length) || Number(length) > maxBytes)) throw new Error("Catalog too large.");
  const reader = response.body.getReader();
  const decoder = new TextDecoder("utf-8", { fatal: true });
  let bytes = 0, json = "";
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      bytes += value.byteLength;
      if (bytes > maxBytes) throw new Error("Catalog too large.");
      json += decoder.decode(value, { stream: true });
    }
    json += decoder.decode();
    return parseCatalog(JSON.parse(json));
  } finally {
    await reader.cancel();
    reader.releaseLock();
  }
}

export function catalogChoices(data, key, architecture, region) {
  if (!data) return [];
  const compatible = row => row.architecture === architecture && (!region || !row.regionIds.length || row.regionIds.includes(region));
  if (key === "region") {
    // Unknown availability is not a guarantee, but must not hide possible regions.
    const sizes = data.sizes.filter(row => row.architecture === architecture);
    return data.regions.filter(row => !data.sizes.length || sizes.some(size => !size.regionIds.length || size.regionIds.includes(row.id)));
  }
  return data[key === "size" ? "sizes" : "images"].filter(compatible);
}

export function catalogConflict(data, key, value, architecture, region) {
  if (!data || !value) return false;
  const rows = data[key === "region" ? "regions" : key === "size" ? "sizes" : "images"];
  return rows.some(row => row.id === value) && !catalogChoices(data, key, architecture, region).some(row => row.id === value);
}

export function catalogFreshness(data, now = Date.now()) {
  const age = now - Date.parse(data.updatedAt);
  if (age < -86400000) return "Collection time is in the future; verify independently.";
  return age > 7 * 86400000 ? "Stale (over 7 days old); verify current IDs and availability." : "Snapshot only; verify availability, quota and current price.";
}

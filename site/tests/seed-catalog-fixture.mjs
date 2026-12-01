// SYNTHETIC TEST DATA ONLY. Never stage this fixture as a published catalog.
export function syntheticCatalog() {
  const providers = {};
  for (const [provider, region, other, size, image] of [
    ["hetzner", "fsn1", "hel1", "cx-synthetic", "ubuntu-24.04"],
    ["digitalocean", "nyc3", "ams3", "s-synthetic", "ubuntu-24-04-x64"],
    ["vultr", "ewr", "ams", "vc2-synthetic", "synthetic-1743"],
  ]) {
    providers[provider] = {
      updatedAt: "2020-01-01T00:00:00Z",
      sources: [`https://docs.${provider === "hetzner" ? "hetzner.cloud" : `${provider}.com`}/`],
      regions: [{ id: region, name: "Synthetic primary region" }, { id: other, name: "Synthetic other region" }],
      sizes: [
        { id: size, name: "Synthetic small", architecture: "linux/amd64", regionIds: [region], vcpus: 2, memoryMiB: 2048, diskGiB: 20, priceLabel: "Synthetic price, not an offer" },
        { id: `${size}-other`, name: "Synthetic other-region size", architecture: "linux/amd64", regionIds: [other] },
        { id: `${size}-unknown`, name: "Synthetic unknown availability", architecture: "linux/amd64", regionIds: [] },
      ],
      images: [
        { id: image, name: "Synthetic official Ubuntu 24.04 identity", architecture: "linux/amd64", regionIds: [region] },
        { id: `${image}-other`, name: "Synthetic other-region Ubuntu 24.04", architecture: "linux/amd64", regionIds: [other] },
      ],
    };
  }
  providers.hetzner.sizes.push({ id: "cax-synthetic", name: "Synthetic ARM", architecture: "linux/arm64", regionIds: ["hel1"] });
  providers.hetzner.images.push({ id: "ubuntu-24.04-arm", name: "Synthetic ARM Ubuntu 24.04", architecture: "linux/arm64", regionIds: ["hel1"] });
  return { schemaVersion: 1, providers };
}

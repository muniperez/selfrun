import test from "node:test";
import assert from "node:assert/strict";
import { callerWorkflow, creationIntent, encodeConnection, newSeedId, parseConnection, validateGeneration } from "../public/seed-connection.mjs";

const config = {
  seedId: "0123456789abcdef0123456789abcdef",
  provider: "hetzner",
  providerAccount: "hetzner-project:123",
  region: "fsn1",
  size: "reviewed-size",
  domain: "cloud.example.com",
  appDomain: "apps.example.com",
  serverVersion: "server-v1.2.3-test.1",
};

test("all supported providers round-trip without implicitly authorizing creation", () => {
  for (const provider of ["hetzner", "digitalocean", "vultr"]) {
    const value = { ...config, provider };
    assert.deepEqual({ ...parseConnection(encodeConnection(value)) }, value);
    assert.equal(parseConnection(encodeConnection(value)).initialCreationIntent, undefined);
  }
});

test("UTF-8, literal plus, spaces and reserved characters survive exactly", () => {
  const value = { ...config, providerAccount: "Account + café 東京 /?&=#%:@ !" };
  const encoded = encodeConnection(value);
  assert.ok(encoded.includes("%2B") && encoded.includes("%20") && encoded.includes("%26"));
  assert.equal(parseConnection(encoded).providerAccount, value.providerAccount);
  assert.equal(parseConnection(encoded.replace("%20", "+")).providerAccount, value.providerAccount);
  assert.equal(parseConnection(encoded.replace("seed?", "seed/?")).providerAccount, value.providerAccount);
});

test("creation assertion and independently supplied continuation details round-trip", () => {
  const initial = { ...config, initialCreationIntent: creationIntent, architecture: "linux/arm64" };
  assert.equal(parseConnection(encodeConnection(initial)).initialCreationIntent, creationIntent);
  const target = { ...config, serverId: "123-abc", ipv4: "192.0.2.1", hostFingerprint: "SHA256:" + "a".repeat(43), image: "ubuntu-24.04", primaryIpId: "primary + 東京" };
  assert.deepEqual({ ...parseConnection(encodeConnection(target)) }, target);
});

test("TEST generation requires the existing packager's local version without changing wire imports or signed mode", () => {
  for (const serverVersion of ["server-v1.2.3", "server-v1.2.3-test.1"]) {
    const value = { ...config, serverVersion };
    assert.deepEqual(validateGeneration(value, "signed"), {});
    assert.match(validateGeneration(value, "local-source").serverVersion, /server-vX\.Y\.Z-local\.NAME/);
    assert.equal(parseConnection(encodeConnection(value)).serverVersion, serverVersion);
  }
  for (const serverVersion of ["server-v1.2.3-local.reviewed", "server-v1.2.3-local.reviewed.1"]) {
    assert.deepEqual(validateGeneration({ ...config, serverVersion }, "local-source"), {});
  }
  for (const serverVersion of ["server-v1.2.3-local", "server-v1.2.3-local.", "server-v1.2.3-local.a/b"]) {
    assert.ok(validateGeneration({ ...config, serverVersion }, "local-source").serverVersion);
  }
});

test("wire format rejects ambiguous, malformed, credential-bearing and control input", () => {
  const valid = encodeConnection(config);
  for (const value of [
    valid + "&region=other", valid + "&%72egion=other", valid + "&Region=other",
    valid + "&providerCredential=secret", valid + "&sshKey=secret", valid + "&__proto__=x",
    valid + "&unknown=value", valid + "&image=", valid + "&", valid + "&broken",
    valid.replace("hetzner-project", "%ZZ"), valid.replace("hetzner-project", "%C0%AF"),
    valid.replace("hetzner-project", "%"), valid.replace("hetzner-project", "%0A"),
    valid.replace("hetzner-project", "%C2%85"), valid + "#fragment", valid + "#",
    valid.replace("seed?", "user@seed?"), valid.replace("seed?", "seed:443?"),
    valid.replace("seed?", "seed/path?"), valid.replace("selfrun", "SELFRUN"),
    valid.replace("seed?", "SEED?"), valid.replace("seedId=", "SeedId="),
    valid.replace("provider=hetzner", "provider="), "\n" + valid,
  ]) assert.throws(() => parseConnection(value), undefined, value);
});

test("invalid settings fail before a connection is generated", () => {
  const cases = [
    { seedId: "wrong" }, { provider: "other" }, { providerAccount: " " }, { region: "has space" },
    { size: "../bad" }, { architecture: "linux/other" }, { architecture: "linux/arm64", provider: "vultr" },
    { domain: "https://cloud.example.com" }, { domain: "127.0.0.1" }, { domain: "cloud.internal" },
    { domain: "CLOUD.example.com" }, { appDomain: "child.cloud.example.com" }, { appDomain: "example.com" },
    { appDomain: "api.cloud.example.com" }, { serverVersion: "latest" }, { serverVersion: "v1.2.3" },
    { serverVersion: "server-v01.2.3" }, { initialCreationIntent: "true" },
    { ipv4: "192.0.2.1" }, { image: "ubuntu" }, { hostFingerprint: "SHA256:" + "a".repeat(43) },
    { primaryIpId: "1" }, { serverId: "1", ipv4: "999.1.1.1" }, { serverId: "1", ipv4: "1.2.3" },
    { serverId: "1", hostFingerprint: "guessed" }, { serverId: "../other" }, { credential: "no" },
  ];
  for (const change of cases) assert.throws(() => encodeConnection({ ...config, ...change }), undefined, JSON.stringify(change));
});

test("browser crypto generates 128-bit lowercase identities without a weak fallback", () => {
  let calls = 0;
  const identity = newSeedId({ getRandomValues(bytes) { calls++; bytes.set(Array.from({ length: 16 }, (_, i) => i)); return bytes; } });
  assert.equal(calls, 1);
  assert.equal(identity, "000102030405060708090a0b0c0d0e0f");
  assert.throws(() => newSeedId({}));
  const edited = { ...config, seedId: identity, provider: "vultr", region: "ewr" };
  assert.equal(parseConnection(encodeConnection(edited)).seedId, identity);
});

test("caller uses Environment resolution, unresolved exact pins and manual approval inputs", () => {
  for (const source of ["signed", "local-source"]) {
    const yaml = callerWorkflow(source);
    assert.match(yaml, /workflow_dispatch:/);
    assert.doesNotMatch(yaml, /\n  (push|pull_request|schedule):/);
    for (const input of ["operation", "environment", "selfrun_version", "approve", "new_seed", "artifact_source"]) assert.match(yaml, new RegExp(`      ${input}:`));
    assert.match(yaml, /@REPLACE_WITH_REVIEWED_WORKFLOW_40_HEX_SHA/);
    assert.match(yaml, /environment: \$\{\{ inputs.environment \}\}/);
    assert.doesNotMatch(yaml, /vars\.|secrets: inherit|connection_string:|server-v1\.0\.0|selfrun_version: 'v1\.0\.0'/);
    assert.match(yaml, /SELFRUN_SEED_CONNECTION/);
    assert.match(yaml, /SELFRUN_SEED_PROVIDER_CREDENTIAL/);
    assert.match(yaml, /SELFRUN_SEED_SSH_KEY/);
    assert.match(yaml, new RegExp(`artifact_source: ${source}`));
  }
  assert.match(callerWorkflow("local-source"), /REVIEWED_CANONICAL_MAIN_40_HEX_SHA/);
  assert.match(callerWorkflow(), /EXACT_SIGNED_CLI_TAG/);
  assert.throws(() => callerWorkflow("signed\nrun: injected"));
});

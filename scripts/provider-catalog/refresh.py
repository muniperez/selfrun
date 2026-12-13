#!/usr/bin/env python3
"""Publish allowlisted official catalog metadata, retaining successful snapshots."""

import argparse
import copy
import datetime as dt
import http.client
import json
import math
import os
from pathlib import Path
import re
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid


ROOT = Path(__file__).resolve().parents[2]
ASSET = ROOT / "site/public/provider-catalog.json"
PUBLISHED_URL = "https://muniperez.github.io/selfrun/provider-catalog.json"
BASES = {
    "hetzner": "https://api.hetzner.cloud/v1",
    "digitalocean": "https://api.digitalocean.com/v2",
    "vultr": "https://api.vultr.com/v2",
}
PATHS = {
    "hetzner": {"locations", "server_types", "images", "pricing"},
    "digitalocean": {"regions", "sizes", "images"},
    "vultr": {"regions", "plans", "os"},
}
SOURCES = {
    "hetzner": [
        "https://docs.hetzner.cloud/reference/cloud",
        *[BASES["hetzner"] + "/" + p for p in ("locations", "server_types", "images", "pricing")],
    ],
    "digitalocean": [
        "https://docs.digitalocean.com/reference/api/reference/",
        "https://docs.digitalocean.com/products/droplets/details/features/",
        *[BASES["digitalocean"] + "/" + p for p in ("regions", "sizes", "images")],
    ],
    "vultr": [
        "https://www.vultr.com/api/",
        *[BASES["vultr"] + "/" + p for p in ("regions", "plans", "os")],
    ],
}
TOKEN_NAMES = {p: "SELFRUN_CATALOG_" + p.upper() + "_TOKEN" for p in BASES}
MAX_BYTES = 2 * 1024 * 1024
MAX_PAGES = 20
MAX_ROWS = 5000
ID = re.compile(r"[a-zA-Z0-9][a-zA-Z0-9._-]{0,100}\Z")
ARCHES = {"linux/amd64", "linux/arm64"}


class CatalogError(Exception):
    """Only static, non-sensitive failure codes may cross the command boundary."""


def require(condition, code="invalid-metadata"):
    if not condition:
        raise CatalogError(code)


def obj(value):
    require(isinstance(value, dict))
    return value


def rows(value, maximum=MAX_ROWS):
    require(isinstance(value, list) and len(value) <= maximum)
    return value


def text(value, maximum=200):
    require(isinstance(value, str) and 0 < len(value) <= maximum)
    require(not any(ord(c) < 32 or ord(c) == 127 for c in value))
    return value


def identifier(value, maximum=101):
    value = text(value, maximum)
    require(ID.fullmatch(value) is not None)
    return value


def image_id(value):
    require(type(value) is int and value > 0)
    return identifier(str(value), 100)


def number(value, maximum=100000000):
    require(type(value) in (float, int) and 0 <= value <= maximum and math.isfinite(value))
    return value


def timestamp(value):
    text(value, 40)
    require(value.endswith("Z"))
    try:
        parsed = dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        raise CatalogError("invalid-timestamp") from None
    require(parsed.utcoffset() == dt.timedelta(0))
    require(parsed <= dt.datetime.now(dt.timezone.utc) + dt.timedelta(minutes=5), "future-timestamp")
    return parsed


def unique(entries, key):
    seen = set()
    for entry in entries:
        value = key(entry)
        require(value not in seen, "duplicate-metadata")
        seen.add(value)


def validate_provider(provider, value):
    value = obj(value)
    require(set(value) == {"updatedAt", "sources", "regions", "sizes", "images"})
    timestamp(value["updatedAt"])
    sources = rows(value["sources"], 10)
    require(sources and all(s in SOURCES[provider] for s in sources))
    for kind, maximum in (("regions", 500), ("sizes", 5000), ("images", 1000)):
        entries = rows(value[kind], maximum)
        require(entries, "empty-catalog")
        for entry in entries:
            obj(entry)
            required = {"id", "name"} if kind == "regions" else {"id", "name", "architecture", "regionIds"}
            optional = {"vcpus", "memoryMiB", "diskGiB", "priceLabel"} if kind == "sizes" else set()
            require(required <= set(entry) <= required | optional)
            identifier(entry["id"], 100 if kind == "images" else 101)
            text(entry["name"])
            if kind != "regions":
                require(isinstance(entry["architecture"], str) and entry["architecture"] in ARCHES)
                require(provider == "hetzner" or entry["architecture"] == "linux/amd64")
                for region in rows(entry["regionIds"], 500):
                    identifier(region)
                unique(entry["regionIds"], lambda r: r)
            for key in ("vcpus", "memoryMiB", "diskGiB"):
                if key in entry:
                    number(entry[key])
            if "priceLabel" in entry:
                text(entry["priceLabel"])
        unique(entries, lambda e: (e["id"], e.get("architecture")))
    region_ids = {r["id"] for r in value["regions"]}
    require(all(set(e["regionIds"]) <= region_ids for k in ("sizes", "images") for e in value[k]))
    return value


def validate_catalog(value):
    obj(value)
    require(set(value) == {"schemaVersion", "providers"} and type(value["schemaVersion"]) is int
            and value["schemaVersion"] == 1, "invalid-schema")
    require(set(obj(value["providers"])) <= set(BASES))
    for provider, snapshot in value["providers"].items():
        validate_provider(provider, snapshot)
    return value


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        raise CatalogError("redirect-rejected")


def get_json(url, token=None):
    headers = {"Accept": "application/json", "User-Agent": "Selfrun-provider-catalog/1"}
    if token:
        headers["Authorization"] = "Bearer " + token
    request = urllib.request.Request(url, headers=headers, method="GET")
    try:
        with urllib.request.build_opener(NoRedirect).open(request, timeout=15) as response:
            data = response.read(MAX_BYTES + 1)
            require(len(data) <= MAX_BYTES, "response-too-large")
    except urllib.error.HTTPError as error:
        if error.code == 404:
            raise CatalogError("http-404") from None
        if error.code in (401, 403):
            raise CatalogError("authentication-required") from None
        raise CatalogError("http-error") from None
    except (OSError, ValueError, http.client.HTTPException):
        raise CatalogError("request-failed") from None
    try:
        return obj(json.loads(data))
    except (ValueError, UnicodeError):
        raise CatalogError("invalid-json") from None


class Client:
    def __init__(self, provider, token=None, fetch=get_json):
        self.provider, self.token, self.fetch = provider, token, fetch

    def request(self, path, params):
        require(path in PATHS[self.provider], "endpoint-rejected")
        url = BASES[self.provider] + "/" + path + "?" + urllib.parse.urlencode(params)
        # Vultr catalog endpoints are public; never send an unnecessary credential.
        return self.fetch(url, None if self.provider == "vultr" else self.token)

    def all(self, path, key, **filters):
        params = {"per_page": 50 if self.provider == "hetzner" else 100, **filters}
        result, seen, expected_total = [], set(), None

        def finish():
            require(expected_total is None or len(result) == expected_total, "incomplete-pagination")
            return result

        for page in range(1, MAX_PAGES + 1):
            data = obj(self.request(path, params))
            batch = rows(data.get(key))
            result.extend(batch)
            require(len(result) <= MAX_ROWS, "too-many-rows")
            meta = obj(data.get("meta"))
            total_source = obj(meta.get("pagination")) if self.provider == "hetzner" else meta
            total_key = "total_entries" if self.provider == "hetzner" else "total"
            require(total_key in total_source, "invalid-pagination")
            total = total_source[total_key]
            require(total is None and self.provider == "hetzner" or
                    type(total) is int and len(result) <= total <= MAX_ROWS, "invalid-pagination")
            if expected_total is not None:
                require(total == expected_total, "invalid-pagination")
            expected_total = total
            if self.provider == "hetzner":
                pagination = obj(meta.get("pagination"))
                require("next_page" in pagination)
                next_page = pagination["next_page"]
                if next_page is None:
                    return finish()
                require(type(next_page) is int and next_page == page + 1, "invalid-pagination")
                params["page"] = next_page
            elif self.provider == "digitalocean":
                links = obj(data.get("links"))
                next_url = obj(links.get("pages", {})).get("next")
                if next_url is None:
                    return finish()
                parsed = urllib.parse.urlsplit(text(next_url, 4096))
                expected = urllib.parse.urlsplit(BASES[self.provider] + "/" + path)
                require((parsed.scheme, parsed.netloc, parsed.path) ==
                        (expected.scheme, expected.netloc, expected.path)
                        and not parsed.fragment, "invalid-pagination")
                query = urllib.parse.parse_qs(parsed.query, keep_blank_values=True)
                require(set(query) <= set(params) | {"page"} and
                        query.get("page") == [str(page + 1)], "invalid-pagination")
                require(all(values == [str(params[k])] for k, values in query.items() if k != "page"),
                        "invalid-pagination")
                params["page"] = page + 1
            else:
                links = obj(meta.get("links"))
                require("next" in links)
                cursor = links["next"]
                if cursor in ("", None):
                    return finish()
                text(cursor, 2048)
                require(cursor not in seen, "invalid-pagination")
                seen.add(cursor)
                params["cursor"] = cursor
            require(batch, "invalid-pagination")
        raise CatalogError("page-limit")


def region_list(values, known):
    return sorted({identifier(v) for v in rows(values, 500)} & known)


def size(identifier_value, name, architecture, regions, cpu, memory, disk, price=None):
    entry = {
        "id": identifier(identifier_value), "name": text(name), "architecture": architecture,
        "regionIds": regions, "vcpus": number(cpu), "memoryMiB": number(memory), "diskGiB": number(disk),
    }
    if price is not None:
        entry["priceLabel"] = price
    return entry


def normalize_hetzner(client):
    regions = [{"id": identifier(r["name"]), "name": text(r["description"])}
               for r in client.all("locations", "locations")]
    known = {r["id"] for r in regions}
    pricing = obj(client.request("pricing", {})).get("pricing")
    currency = obj(pricing).get("currency")
    require(currency in ("EUR", "USD"), "unknown-currency")
    sizes = []
    for s in client.all("server_types", "server_types"):
        arch = {"x86": "linux/amd64", "arm": "linux/arm64"}.get(s.get("architecture"))
        if not arch or s.get("deprecation") is not None:
            continue
        locations = rows(s["locations"], 500)
        supported = [l["name"] for l in locations if l.get("available") is True and l.get("deprecation") is None]
        available = region_list(supported, known)
        if not available:
            continue
        prices = [float(p["price_monthly"]["net"]) for p in rows(s["prices"], 500)
                  if p["location"] in available]
        price = f"From {currency} {number(min(prices)):.2f}/month excl. tax; indicative" if prices else None
        sizes.append(size(s["name"], s["description"], arch, available, s["cores"],
                          number(s["memory"]) * 1024, s["disk"], price))
    images = []
    for i in client.all("images", "images", type="system", status="available",
                        name="ubuntu-24.04", include_deprecated="false"):
        arch = {"x86": "linux/amd64", "arm": "linux/arm64"}.get(i.get("architecture"))
        if (arch and i.get("type") == "system" and i.get("status") == "available"
                and i.get("name") == "ubuntu-24.04" and i.get("os_flavor") == "ubuntu"
                and i.get("os_version") == "24.04" and i.get("deprecation") is None
                and i.get("deleted") is None):
            images.append({"id": image_id(i["id"]), "name": text(i["description"]),
                           "architecture": arch, "regionIds": []})
    return regions, sizes, images


def normalize_digitalocean(client):
    regions = [{"id": identifier(r["slug"]), "name": text(r["name"])}
               for r in client.all("regions", "regions") if r.get("available") is True]
    known = {r["id"] for r in regions}
    sizes = []
    for s in client.all("sizes", "sizes"):
        if (s.get("available") is not True or s.get("gpu_info") or s["slug"].startswith("gpu-")
                or s.get("architecture") not in (None, "x86", "x86_64", "amd64")):
            continue
        available = region_list(s["regions"], known)
        if not available:
            continue
        sizes.append(size(s["slug"], s["slug"], "linux/amd64", available, s["vcpus"],
                          s["memory"], s["disk"],
                          f"USD {number(s['price_monthly']):.2f}/month; indicative"))
    images = []
    for i in client.all("images", "images", type="distribution", private="false"):
        if (i.get("public") is True and i.get("type") == "base" and i.get("distribution") == "Ubuntu"
                and i.get("slug") == "ubuntu-24-04-x64" and i.get("status") == "available"):
            images.append({"id": image_id(i["id"]), "name": text(i["name"]),
                           "architecture": "linux/amd64", "regionIds": region_list(i["regions"], known)})
    return regions, sizes, images


def normalize_vultr(client):
    regions = [{"id": identifier(r["id"]), "name": text(r["city"] + ", " + r["country"])}
               for r in client.all("regions", "regions")]
    known = {r["id"] for r in regions}
    sizes = []
    for s in client.all("plans", "plans"):
        if (s.get("type") not in ("vc2", "vhf", "vhp", "voc") or s.get("cpu_vendor") not in ("Intel", "AMD")
                or s["id"].endswith(("-v6", "-free")) or s.get("deploy_ondemand") is not True):
            continue
        supported = region_list(s["locations"], known)
        if not supported:
            continue
        costs = [number(s["monthly_cost"])]
        for location, cost in obj(s.get("location_cost", {})).items():
            if location in supported:
                costs.append(number(obj(cost)["monthly_cost"]))
        sizes.append(size(s["id"], s["id"], "linux/amd64", supported, s["vcpu_count"],
                          s["ram"], number(s["disk"]) * number(s.get("disk_count", 1)),
                          f"From USD {min(costs):.2f}/month; indicative"))
    images = [{"id": image_id(i["id"]), "name": text(i["name"]),
               "architecture": "linux/amd64", "regionIds": []}
              for i in client.all("os", "os") if i.get("family") == "ubuntu"
              and i.get("arch") == "x64" and i.get("name") == "Ubuntu 24.04 LTS x64"]
    return regions, sizes, images


NORMALIZERS = {"hetzner": normalize_hetzner, "digitalocean": normalize_digitalocean, "vultr": normalize_vultr}


def contains_secret(value, secrets):
    if isinstance(value, str):
        return any(secret and secret in value for secret in secrets)
    if isinstance(value, dict):
        return any(contains_secret(k, secrets) or contains_secret(v, secrets) for k, v in value.items())
    if isinstance(value, list):
        return any(contains_secret(v, secrets) for v in value)
    return False


def refresh(previous, tokens, fetch=get_json, now=None):
    result = copy.deepcopy(validate_catalog(previous))
    statuses = {}
    secrets = list(tokens.values())
    for provider, normalize in NORMALIZERS.items():
        try:
            if provider != "vultr" and not tokens.get(provider):
                raise CatalogError("missing-read-only-token")
            regions, sizes, images = normalize(Client(provider, tokens.get(provider), fetch))
            snapshot = {
                "updatedAt": (now or dt.datetime.now(dt.timezone.utc)).isoformat(timespec="seconds").replace("+00:00", "Z"),
                "sources": SOURCES[provider],
                "regions": sorted(regions, key=lambda e: e["id"]),
                "sizes": sorted(sizes, key=lambda e: (e["id"], e["architecture"])),
                "images": sorted(images, key=lambda e: (e["id"], e["architecture"])),
            }
            validate_provider(provider, snapshot)
            require(not contains_secret(snapshot, secrets), "credential-in-metadata")
            result["providers"][provider] = snapshot
            statuses[provider] = "refreshed"
        except CatalogError as error:
            statuses[provider] = str(error)
        except (KeyError, TypeError, ValueError, OverflowError, AttributeError):
            statuses[provider] = "invalid-metadata"
    return validate_catalog(result), statuses


def load_previous(path, published=False, fetch=get_json):
    previous = validate_catalog(json.loads(path.read_text(encoding="utf-8")))
    if not published:
        return previous
    try:
        deployed = validate_catalog(fetch(PUBLISHED_URL))
    except CatalogError as error:
        # A first deployment may not contain the new catalog. Network/parse errors
        # must block publication: otherwise we could overwrite a newer last-good.
        if str(error) == "http-404":
            return previous
        raise
    for provider, snapshot in deployed["providers"].items():
        local = previous["providers"].get(provider)
        if local is None or timestamp(snapshot["updatedAt"]) >= timestamp(local["updatedAt"]):
            previous["providers"][provider] = snapshot
    return previous


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=ASSET)
    parser.add_argument("--previous", type=Path, default=ASSET)
    parser.add_argument("--published", action="store_true", help="Require the last deployed Pages snapshot when present")
    args = parser.parse_args()
    try:
        previous = load_previous(args.previous, args.published)
        tokens = {p: os.environ.get(name, "") for p, name in TOKEN_NAMES.items()}
        result, statuses = refresh(previous, tokens)
        require(not contains_secret(result, list(tokens.values())), "credential-in-metadata")
        encoded = json.dumps(result, indent=2, ensure_ascii=False) + "\n"
        require(len(encoded.encode("utf-8")) <= MAX_BYTES, "catalog-too-large")
        args.output.parent.mkdir(parents=True, exist_ok=True)
        staging_dir = ROOT / ".local/artifacts/provider-catalog"
        staging_dir.mkdir(parents=True, exist_ok=True)
        staging = staging_dir / (uuid.uuid4().hex + ".json")
        try:
            staging.write_text(encoded, encoding="utf-8")
            staging.replace(args.output)
        finally:
            staging.unlink(missing_ok=True)
        for provider, status in statuses.items():
            state = "last-good retained" if provider in result["providers"] else "manual only"
            print(f"{provider}: {status}; {state if status != 'refreshed' else 'official metadata collected'}")
        return 0
    except (CatalogError, OSError, ValueError, TypeError, KeyError, UnicodeError):
        print("Catalog publication blocked: cannot safely load, refresh or retain metadata.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())

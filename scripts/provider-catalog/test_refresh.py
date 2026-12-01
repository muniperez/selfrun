"""Synthetic metadata is test-only; never used by the refresh command."""

import contextlib
import copy
import datetime as dt
import importlib.util
import io
import json
from pathlib import Path
import shutil
import unittest
from unittest.mock import patch
import urllib.error
import urllib.parse
import uuid


SPEC = importlib.util.spec_from_file_location("catalog_refresh", Path(__file__).with_name("refresh.py"))
catalog = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(catalog)
NOW = dt.datetime(2026, 1, 2, tzinfo=dt.timezone.utc)
OLD = "2026-01-01T00:00:00Z"
EMPTY = {"schemaVersion": 1, "providers": {}}
TOKENS = {"hetzner": "test-H-credential", "digitalocean": "test-D-credential", "vultr": "test-V-credential"}


def fixtures():
    return {
        "hetzner": {
            "locations": [{"name": "fsn1", "description": "Fixture Falkenstein"}],
            "pricing": {"currency": "EUR"},
            "server_types": [{
                "id": 1, "name": "cx-test", "description": "Fixture CX", "cores": 2, "memory": 4,
                "disk": 40, "architecture": "x86", "locations": [
                    {"name": "fsn1", "deprecation": None, "available": True},
                ], "prices": [{"location": "fsn1", "price_monthly": {"net": "3.50"}}],
                "labels": {"private": "do-not-publish"}, "project_id": "do-not-publish",
            }],
            "images": [{
                "id": 42, "name": "ubuntu-24.04", "description": "Fixture Ubuntu 24.04",
                "architecture": "x86", "type": "system", "status": "available",
                "os_flavor": "ubuntu", "os_version": "24.04",
            }],
        },
        "digitalocean": {
            "regions": [{"slug": "nyc1", "name": "Fixture NYC", "available": True}],
            "sizes": [{
                "slug": "s-test", "vcpus": 2, "memory": 4096, "disk": 80, "price_monthly": 24,
                "regions": ["nyc1"], "available": True, "account_id": "do-not-publish",
            }],
            "images": [{
                "id": 43, "name": "Fixture Ubuntu", "slug": "ubuntu-24-04-x64", "distribution": "Ubuntu",
                "public": True, "type": "base", "status": "available", "regions": ["nyc1"],
            }],
        },
        "vultr": {
            "regions": [{"id": "ewr", "city": "Fixture New Jersey", "country": "US"}],
            "plans": [{
                "id": "vc2-test", "vcpu_count": 2, "ram": 2048, "disk": 50, "disk_count": 1,
                "monthly_cost": 10, "type": "vc2", "cpu_vendor": "AMD", "locations": ["ewr"],
                "deploy_ondemand": True, "private_key": "do-not-publish",
            }],
            "os": [{"id": 44, "name": "Ubuntu 24.04 LTS x64", "family": "ubuntu", "arch": "x64"}],
        },
    }


class FixtureAPI:
    def __init__(self):
        self.data = fixtures()
        self.calls = []
        self.fail = set()

    def __call__(self, url, token=None):
        parsed = urllib.parse.urlsplit(url)
        provider = next(p for p, base in catalog.BASES.items() if url.startswith(base + "/"))
        path = parsed.path.rsplit("/", 1)[1]
        self.calls.append((provider, path, urllib.parse.parse_qs(parsed.query), token))
        if provider in self.fail:
            raise catalog.CatalogError("request-failed")
        value = copy.deepcopy(self.data[provider][path])
        if path == "pricing":
            return {"pricing": value}
        key = {"locations": "locations", "server_types": "server_types", "plans": "plans", "os": "os"}.get(path, path)
        envelope = {key: value}
        if provider == "hetzner":
            envelope["meta"] = {"pagination": {"next_page": None, "total_entries": len(value)}}
        elif provider == "digitalocean":
            envelope["links"] = {}
            envelope["meta"] = {"total": len(value)}
        else:
            envelope["meta"] = {"links": {"next": ""}, "total": len(value)}
        return envelope


class NormalizationTests(unittest.TestCase):
    def test_all_three_official_shapes_and_public_allowlist(self):
        api = FixtureAPI()
        result, statuses = catalog.refresh(EMPTY, TOKENS, api, NOW)
        self.assertEqual(statuses, dict.fromkeys(catalog.BASES, "refreshed"))
        for provider in catalog.BASES:
            snapshot = result["providers"][provider]
            self.assertEqual(snapshot["updatedAt"], "2026-01-02T00:00:00Z")
            self.assertEqual([len(snapshot[k]) for k in ("regions", "sizes", "images")], [1, 1, 1])
            self.assertEqual(snapshot["sizes"][0]["architecture"], "linux/amd64")
            self.assertEqual(snapshot["sources"], catalog.SOURCES[provider])
        self.assertEqual(result["providers"]["hetzner"]["sizes"][0]["memoryMiB"], 4096)
        self.assertEqual(result["providers"]["hetzner"]["sizes"][0]["priceLabel"],
                         "From EUR 3.50/month excl. tax; indicative")
        self.assertNotIn("do-not-publish", json.dumps(result))
        for provider, path, query, token in api.calls:
            self.assertEqual(token, None if provider == "vultr" else TOKENS[provider])
            if provider == "hetzner" and path == "images":
                self.assertEqual(query["type"], ["system"])
                self.assertEqual(query["name"], ["ubuntu-24.04"])
            if provider == "digitalocean" and path == "images":
                self.assertEqual(query["type"], ["distribution"])
                self.assertEqual(query["private"], ["false"])

    def test_architecture_os_private_and_unavailable_filters(self):
        api = FixtureAPI()
        h, d, v = (api.data[p] for p in catalog.BASES)
        h["server_types"] += [
            {**h["server_types"][0], "name": "arm-test", "architecture": "arm"},
            {**h["server_types"][0], "name": "bad-arch", "architecture": "riscv"},
            {**h["server_types"][0], "name": "old-type", "deprecation": {"unavailable_after": OLD}},
            {**h["server_types"][0], "name": "sold-out", "locations": [{"name": "fsn1", "available": False}]},
        ]
        h["images"] += [
            {**h["images"][0], "id": 45, "architecture": "arm"},
            {**h["images"][0], "id": 46, "name": "ubuntu-22.04", "os_version": "22.04"},
            {**h["images"][0], "id": 47, "type": "snapshot"},
            {**h["images"][0], "id": 48, "architecture": "riscv"},
            {**h["images"][0], "id": 49, "status": "unavailable"},
        ]
        d["regions"].append({"slug": "off1", "name": "Unavailable", "available": False})
        d["sizes"] += [{**d["sizes"][0], "slug": "off", "available": False},
                       {**d["sizes"][0], "slug": "gpu-test", "gpu_info": {"count": 1}},
                       {**d["sizes"][0], "slug": "arm-test", "architecture": "arm64"}]
        d["images"] += [{**d["images"][0], "id": 50, "public": False},
                        {**d["images"][0], "id": 51, "slug": "ubuntu-22-04-x64"},
                        {**d["images"][0], "id": 52, "slug": "ubuntu-24-04-arm64"}]
        v["plans"] += [{**v["plans"][0], "id": "vc2-v6"}, {**v["plans"][0], "id": "vc2-free"},
                       {**v["plans"][0], "id": "gpu-test", "type": "vcg"},
                       {**v["plans"][0], "id": "arm-test", "cpu_vendor": "ARM"}]
        v["os"] += [{**v["os"][0], "id": 53, "arch": "arm64"},
                    {**v["os"][0], "id": 54, "name": "Ubuntu 22.04 LTS x64"}]
        result, statuses = catalog.refresh(EMPTY, TOKENS, api, NOW)
        self.assertTrue(all(s == "refreshed" for s in statuses.values()))
        self.assertEqual(len(result["providers"]["hetzner"]["sizes"]), 2)
        self.assertEqual(len(result["providers"]["hetzner"]["images"]), 2)
        for provider in ("digitalocean", "vultr"):
            self.assertEqual(len(result["providers"][provider]["sizes"]), 1)
            self.assertEqual(len(result["providers"][provider]["images"]), 1)
        self.assertEqual(result["providers"]["vultr"]["images"][0]["regionIds"], [])
        self.assertEqual(result["providers"]["hetzner"]["images"][0]["regionIds"], [])

    def test_failed_or_missing_credentials_retain_original_timestamp(self):
        api = FixtureAPI()
        previous, _ = catalog.refresh(EMPTY, TOKENS, api, NOW)
        api.fail.add("vultr")
        later = NOW + dt.timedelta(days=2)
        result, statuses = catalog.refresh(previous, {}, api, later)
        self.assertEqual(result, previous)
        self.assertEqual(statuses, {"hetzner": "missing-read-only-token",
                                    "digitalocean": "missing-read-only-token", "vultr": "request-failed"})
        result, _ = catalog.refresh(EMPTY, {}, api, later)
        self.assertEqual(result, EMPTY)

    def test_one_provider_failure_does_not_prevent_other_updates(self):
        api = FixtureAPI()
        previous, _ = catalog.refresh(EMPTY, TOKENS, api, NOW)
        api.fail.add("hetzner")
        result, _ = catalog.refresh(previous, TOKENS, api, NOW + dt.timedelta(days=1))
        self.assertEqual(result["providers"]["hetzner"], previous["providers"]["hetzner"])
        self.assertNotEqual(result["providers"]["vultr"]["updatedAt"], previous["providers"]["vultr"]["updatedAt"])

    def test_malformed_missing_empty_and_duplicate_snapshots_never_replace_last_good(self):
        for provider in catalog.BASES:
            for kind in ("missing-field", "missing-images", "empty-sizes", "duplicate-region", "invalid-id", "invalid-image-id"):
                with self.subTest(provider=provider, kind=kind):
                    api = FixtureAPI()
                    previous, _ = catalog.refresh(EMPTY, TOKENS, api, NOW)
                    data = api.data[provider]
                    region = "locations" if provider == "hetzner" else "regions"
                    sizes = "server_types" if provider == "hetzner" else "plans" if provider == "vultr" else "sizes"
                    images = "os" if provider == "vultr" else "images"
                    if kind == "missing-field":
                        del data[sizes][0]["disk"]
                    elif kind == "missing-images":
                        data[images] = []
                    elif kind == "empty-sizes":
                        data[sizes] = []
                    elif kind == "duplicate-region":
                        data[region].append(copy.deepcopy(data[region][0]))
                    elif kind == "invalid-image-id":
                        data[images][0]["id"] = True
                    else:
                        data[region][0]["name" if provider == "hetzner" else "slug" if provider == "digitalocean" else "id"] = "../bad"
                    result, statuses = catalog.refresh(previous, TOKENS, api, NOW + dt.timedelta(days=1))
                    self.assertNotEqual(statuses[provider], "refreshed")
                    self.assertEqual(result["providers"][provider], previous["providers"][provider])

    def test_reflected_credential_is_never_published(self):
        for provider in catalog.BASES:
            with self.subTest(provider=provider):
                api = FixtureAPI()
                kind = "locations" if provider == "hetzner" else "regions"
                name = {"hetzner": "description", "digitalocean": "name", "vultr": "city"}[provider]
                api.data[provider][kind][0][name] = TOKENS[provider]
                result, statuses = catalog.refresh(EMPTY, TOKENS, api, NOW)
                self.assertEqual(statuses[provider], "credential-in-metadata")
                self.assertNotIn(provider, result["providers"])
                self.assertFalse(catalog.contains_secret(result, list(TOKENS.values())))

    def test_partial_paginated_response_does_not_replace_complete_snapshot(self):
        api = FixtureAPI()
        previous, _ = catalog.refresh(EMPTY, TOKENS, api, NOW)

        def partial(url, token):
            data = api(url, token)
            if "/plans?" in url:
                data["meta"]["links"]["next"] = "repeated-cursor"
            return data

        result, statuses = catalog.refresh(previous, TOKENS, partial, NOW + dt.timedelta(days=1))
        self.assertEqual(statuses["vultr"], "invalid-pagination")
        self.assertEqual(result["providers"]["vultr"], previous["providers"]["vultr"])

    def test_regional_prices_and_unknown_currency(self):
        api = FixtureAPI()
        plan = api.data["vultr"]["plans"][0]
        plan["monthly_cost"] = 20
        plan["location_cost"] = {"ewr": {"monthly_cost": 12}, "unknown": {"monthly_cost": 1}}
        api.data["hetzner"]["pricing"]["currency"] = "UNKNOWN"
        result, statuses = catalog.refresh(EMPTY, TOKENS, api, NOW)
        self.assertEqual(statuses["hetzner"], "unknown-currency")
        self.assertEqual(result["providers"]["vultr"]["sizes"][0]["priceLabel"],
                         "From USD 12.00/month; indicative")


class PaginationTests(unittest.TestCase):
    def test_all_three_pagination_protocols(self):
        for provider in catalog.BASES:
            with self.subTest(provider=provider):
                calls = []

                def fetch(url, token):
                    query = urllib.parse.parse_qs(urllib.parse.urlsplit(url).query)
                    calls.append(query)
                    first = len(calls) == 1
                    result = {"images": [{"id": len(calls)}]}
                    if provider == "hetzner":
                        result["meta"] = {"pagination": {"next_page": 2 if first else None, "total_entries": 2}}
                    elif provider == "digitalocean":
                        result["links"] = {"pages": {"next": catalog.BASES[provider] +
                                                    "/images?type=distribution&private=false&per_page=100&page=2"}} if first else {}
                        result["meta"] = {"total": 2}
                    else:
                        result["meta"] = {"links": {"next": "opaque+cursor==" if first else ""}, "total": 2}
                    return result

                filters = {"type": "distribution", "private": "false"} if provider == "digitalocean" else {}
                result = catalog.Client(provider, fetch=fetch).all("images" if provider != "vultr" else "os", "images", **filters)
                self.assertEqual(result, [{"id": 1}, {"id": 2}])
                self.assertEqual(len(calls), 2)
                if provider == "vultr":
                    self.assertEqual(calls[1]["cursor"], ["opaque+cursor=="])
                else:
                    self.assertEqual(calls[1]["page"], ["2"])
                if provider == "digitalocean":
                    self.assertEqual(calls[1]["private"], ["false"])

    def test_missing_metadata_malformed_next_and_page_limits(self):
        cases = [
            ("hetzner", {}), ("digitalocean", {}), ("vultr", {}),
            ("hetzner", {"meta": {"pagination": {"next_page": "2", "total_entries": 2}}}),
            ("vultr", {"meta": {"links": {"next": "repeated-cursor"}, "total": 3}}),
            ("digitalocean", {"links": {"pages": {"next": "https://evil.invalid/steal?page=2"}}, "meta": {"total": 2}}),
            ("digitalocean", {"links": {"pages": {"next": catalog.BASES["digitalocean"] + "/images?page=2&private=true"}}, "meta": {"total": 2}}),
            ("digitalocean", {"links": {"pages": {"next": catalog.BASES["digitalocean"] + "/droplets?page=2"}}, "meta": {"total": 2}}),
            ("hetzner", {"meta": {"pagination": {"next_page": None, "total_entries": 2}}}),
            ("digitalocean", {"links": {}, "meta": {"total": 2}}),
            ("vultr", {"meta": {"links": {"next": ""}, "total": 2}}),
        ]
        for provider, metadata in cases:
            with self.subTest(provider=provider, metadata=metadata):
                def fetch(url, token):
                    return {"items": [{"id": 1}], **metadata}
                with self.assertRaises(catalog.CatalogError):
                    catalog.Client(provider, fetch=fetch).all(
                        "os" if provider == "vultr" else "images", "items", private="false")
        def endless(url, token):
            page = int(urllib.parse.parse_qs(urllib.parse.urlsplit(url).query).get("page", ["1"])[0])
            return {"items": [page], "meta": {"pagination": {"next_page": page + 1, "total_entries": None}}}
        with self.assertRaisesRegex(catalog.CatalogError, "page-limit"):
            catalog.Client("hetzner", fetch=endless).all("images", "items")

    def test_inventory_endpoint_is_rejected_without_fetch(self):
        for provider in catalog.BASES:
            with self.assertRaisesRegex(catalog.CatalogError, "endpoint-rejected"):
                catalog.Client(provider, fetch=lambda *_: self.fail("must not fetch")).request("servers", {})


class TransportAndRetentionTests(unittest.TestCase):
    def test_http_errors_and_redirects_do_not_leak_response_or_token(self):
        error = urllib.error.HTTPError("https://secret.invalid/token", 401, "test-secret", {}, None)
        with patch.object(catalog.urllib.request, "build_opener") as opener:
            opener.return_value.open.side_effect = error
            with self.assertRaisesRegex(catalog.CatalogError, "^authentication-required$"):
                catalog.get_json("https://api.hetzner.cloud/v1/locations", "test-secret")
            request = opener.return_value.open.call_args.args[0]
            self.assertEqual(request.method, "GET")
            self.assertEqual(request.get_header("Authorization"), "Bearer test-secret")
        with self.assertRaisesRegex(catalog.CatalogError, "redirect-rejected"):
            catalog.NoRedirect().redirect_request(None, None, 302, None, None, "https://evil.invalid/")

    def test_invalid_json_and_oversize_response(self):
        for value, code in ((b"{", "invalid-json"), (b"x" * (catalog.MAX_BYTES + 1), "response-too-large")):
            with patch.object(catalog.urllib.request, "build_opener") as opener:
                opener.return_value.open.return_value.__enter__.return_value.read.return_value = value
                with self.assertRaisesRegex(catalog.CatalogError, code):
                    catalog.get_json("https://api.vultr.com/v2/os")

    def test_published_last_good_survives_checkout_and_network_failure_blocks(self):
        deployed, _ = catalog.refresh(EMPTY, TOKENS, FixtureAPI(), NOW)
        with patch.object(Path, "read_text", return_value=json.dumps(EMPTY)):
            self.assertEqual(catalog.load_previous(Path("unused"), True, lambda _: deployed), deployed)
            for reason in ("request-failed", "invalid-json", "authentication-required"):
                def fail(_):
                    raise catalog.CatalogError(reason)
                with self.assertRaises(catalog.CatalogError):
                    catalog.load_previous(Path("unused"), True, fail)
            def missing(_):
                raise catalog.CatalogError("http-404")
            self.assertEqual(catalog.load_previous(Path("unused"), True, missing), EMPTY)

    def test_newest_per_provider_wins_without_freshening_old_snapshots(self):
        local, _ = catalog.refresh(EMPTY, TOKENS, FixtureAPI(), NOW)
        deployed = copy.deepcopy(local)
        deployed["providers"]["vultr"]["updatedAt"] = OLD
        deployed["providers"]["hetzner"]["updatedAt"] = "2026-01-03T00:00:00Z"
        with patch.object(Path, "read_text", return_value=json.dumps(local)):
            retained = catalog.load_previous(Path("unused"), True, lambda _: deployed)
        self.assertEqual(retained["providers"]["vultr"]["updatedAt"], local["providers"]["vultr"]["updatedAt"])
        self.assertEqual(retained["providers"]["hetzner"]["updatedAt"], deployed["providers"]["hetzner"]["updatedAt"])

    def test_untrusted_previous_schema_fields_sources_future_dates_rejected(self):
        previous, _ = catalog.refresh(EMPTY, TOKENS, FixtureAPI(), NOW)
        for mutate in (
            lambda v: v.update(schemaVersion=2),
            lambda v: v.update(private="account"),
            lambda v: v["providers"]["vultr"].update(updatedAt="2999-01-01T00:00:00Z"),
            lambda v: v["providers"]["vultr"].update(updatedAt="not-a-date"),
            lambda v: v["providers"]["vultr"].update(sources=["https://evil.invalid/"]),
            lambda v: v["providers"]["vultr"]["sizes"][0].update(account="private"),
            lambda v: v["providers"]["vultr"]["sizes"][0].update(architecture={}),
            lambda v: v["providers"]["vultr"]["sizes"][0].update(regionIds=["unknown"]),
        ):
            value = copy.deepcopy(previous)
            mutate(value)
            with self.assertRaises(catalog.CatalogError):
                catalog.validate_catalog(value)

    def test_main_never_prints_untrusted_errors(self):
        output = io.StringIO()
        with patch.object(catalog, "load_previous", side_effect=ValueError("SECRET")), \
                patch("sys.argv", ["refresh.py"]), contextlib.redirect_stderr(output):
            self.assertEqual(catalog.main(), 1)
        self.assertNotIn("SECRET", output.getvalue())

    def test_main_writes_atomically_without_credential_logs_or_fixture_fallback(self):
        directory = catalog.ROOT / ".local/artifacts/catalog-tests" / uuid.uuid4().hex
        directory.mkdir(parents=True)
        self.addCleanup(shutil.rmtree, directory)
        previous = directory / "previous.json"
        destination = directory / "provider-catalog.json"
        previous.write_text(json.dumps(EMPTY))
        output = io.StringIO()
        real_refresh = catalog.refresh
        api = FixtureAPI()

        def run_refresh(value, tokens):
            return real_refresh(value, tokens, api, NOW)

        with patch.object(catalog, "refresh", side_effect=run_refresh), \
                patch.dict(catalog.os.environ, {catalog.TOKEN_NAMES[p]: t for p, t in TOKENS.items()}), \
                patch("sys.argv", ["refresh.py", "--previous", str(previous), "--output", str(destination)]), \
                contextlib.redirect_stdout(output):
            self.assertEqual(catalog.main(), 0)
        self.assertEqual(len(json.loads(destination.read_text())["providers"]), 3)
        self.assertTrue(all(token not in output.getvalue() for token in TOKENS.values()))
        before = destination.read_bytes()
        with patch.object(catalog, "load_previous", side_effect=catalog.CatalogError("request-failed")), \
                patch("sys.argv", ["refresh.py", "--previous", str(previous), "--output", str(destination)]), \
                contextlib.redirect_stderr(output):
            self.assertEqual(catalog.main(), 1)
        self.assertEqual(destination.read_bytes(), before)


class PublicationTests(unittest.TestCase):
    def test_main_only_daily_manual_pages_retention_and_asset_staging(self):
        root = catalog.ROOT
        workflow = (root / ".github/workflows/pages.yml").read_text()
        self.assertIn("workflow_dispatch:", workflow)
        self.assertIn("schedule:", workflow)
        self.assertIn("cron:", workflow)
        self.assertIn("--published", workflow)
        self.assertIn("provider-catalog.json", workflow)
        self.assertIn("SELFRUN_CATALOG_HETZNER_TOKEN", workflow)
        self.assertIn("SELFRUN_CATALOG_DIGITALOCEAN_TOKEN", workflow)
        self.assertGreaterEqual(workflow.count("if: github.ref == 'refs/heads/main'"), 3)
        self.assertIn("name: github-pages", workflow)
        self.assertIn("selfrun-seed-*", workflow)
        self.assertIn("linux-x64 linux-arm64 osx-arm64 win-x64", workflow)
        self.assertNotIn("contents: write", workflow)
        self.assertNotIn("pull_request_target", workflow)
        build = (root / "site/build.sh").read_text()
        self.assertIn("provider-catalog.json", build)
        self.assertIn("seed-catalog.mjs", build)
        cli = (root / ".github/workflows/cli-seed-review.yml").read_text()
        self.assertIn("github.event_name == 'schedule'", cli)
        self.assertIn("github.ref == 'refs/heads/main'", cli)


if __name__ == "__main__":
    unittest.main()

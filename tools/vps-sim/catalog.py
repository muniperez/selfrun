# SPDX-License-Identifier: MPL-2.0
"""Synthetic, deliberately non-authoritative Hetzner-shaped catalog."""

LOCATIONS = [
    {"id": 1, "name": "fsn1", "description": "Synthetic simulator location"},
    {"id": 2, "name": "nbg1", "description": "Synthetic simulator location"},
]

SERVER_TYPES = [
    {
        "id": 101, "name": "cx23", "architecture": "x86", "cores": 2,
        "memory": 4, "disk": 40,
        "locations": [{"name": "fsn1", "available": True},
                      {"name": "nbg1", "available": True}],
    },
    {
        "id": 102, "name": "cx22", "architecture": "x86", "cores": 2,
        "memory": 4, "disk": 40,
        "locations": [{"name": "fsn1", "available": True},
                      {"name": "nbg1", "available": True}],
    },
    # This entry exercises seed's datacenter-availability fallback.
    {
        "id": 201, "name": "cax11", "architecture": "arm", "cores": 2,
        "memory": 4, "disk": 40,
    },
]

DATACENTERS = [
    {
        "id": 11, "name": "fsn1-dc-sim", "location": LOCATIONS[0],
        "server_types": {"available": [101, 102, 201]},
    },
    {
        "id": 12, "name": "nbg1-dc-sim", "location": LOCATIONS[1],
        "server_types": {"available": [101, 102]},
    },
]

IMAGES = [
    {
        "id": 1001, "name": "ubuntu-24.04", "type": "system",
        "status": "available", "os_flavor": "ubuntu", "os_version": "24.04",
        "architecture": "x86", "disk_size": 10, "deprecated": None,
    },
    {
        "id": 1002, "name": "ubuntu-24.04", "type": "system",
        "status": "available", "os_flavor": "ubuntu", "os_version": "24.04",
        "architecture": "arm", "disk_size": 10, "deprecated": None,
    },
]


def _price(location, monthly, hourly):
    return {
        "location": location,
        "price_monthly": {"net": monthly},
        "price_hourly": {"net": hourly},
        "included_traffic": 20000000000,
        "price_per_tb_traffic": {"net": "1.00"},
    }


PRICING = {
    "currency": "EUR",
    "server_types": [
        {"id": size["id"], "prices": [
            _price(location["name"], "4.00", "0.010")
            for location in LOCATIONS
        ]}
        for size in SERVER_TYPES
    ],
    "primary_ips": [{
        "type": "ipv4", "prices": [
            _price(location["name"], "0.50", "0.001")
            for location in LOCATIONS
        ],
    }],
}

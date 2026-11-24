#!/usr/bin/env python3
"""Summarize matched #122 native trials: correctness equivalence first, then CPU/allocation/throughput."""
import glob, json, os, statistics, sys

root = os.path.join(os.path.abspath(os.environ.get("PERF_ROOT", os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", ".local", "artifacts", "perf-122-native"))), "runs")
runs = [json.load(open(p)) for p in sorted(glob.glob(os.path.join(root, "r*-*", "summary.json")))]


def rng(v):
    v = sorted(v)
    return f"{statistics.median(v):.3f} ({v[0]:.3f}-{v[-1]:.3f})"


print(f"trials: {len(runs)}")
print("\n## Equivalence")
problems = [(r["label"], r["variant"], r["mode"], r["problems"]) for r in runs if r["problems"]]
print("problems:", problems or "none")
for key in ("inserted", "noentries_records", "cursor_writes_observed", "cursor_writes_expected", "cycles", "log_posts", "max_batch"):
    print(f"{key}: " + ", ".join(f"{r['label']}/{r['variant'][0]}/{r['mode'][0]}={r[key]}" for r in runs))
print("inserted_by_source distinct:", {json.dumps(r["inserted_by_source"], sort_keys=True) for r in runs})
print("inserted digests (excluding no-entries):", {r["inserted_digest_excluding_noentries"] for r in runs})
print("final cursor sources:", {tuple(r["final_cursor_sources"]) for r in runs})

print("\n## Measurements, median (min-max)")
for mode in ("plain", "counters"):
    for v in ("historical", "candidate"):
        rs = [r for r in runs if r["mode"] == mode and r["variant"] == v]
        if not rs:
            continue
        line = (f"{mode:8} {v:10} n={len(rs)} cpu_total_s={rng([r['cpu_total_s'] for r in rs])} "
                f"user={rng([r['cpu_user_s'] for r in rs])} sys={rng([r['cpu_sys_s'] for r in rs])} "
                f"maxrss_MB={rng([r['maxrss_kb'] / 1024 for r in rs])} "
                f"collect_ms_median={rng([r['collect_ms']['median'] for r in rs])} "
                f"collect_ms_p95={rng([r['collect_ms']['p95'] for r in rs])} "
                f"submitted={rng([r['submitted'] for r in rs])} post_MB={rng([r['log_post_bytes'] / 1e6 for r in rs])} "
                f"inserted_per_cpu_s={rng([r['inserted'] / r['cpu_total_s'] for r in rs])} wall_s={rng([r['wall_s'] for r in rs])}")
        if mode == "counters":
            a = [r["allocation"] for r in rs]
            line += (f" alloc_MB={rng([x['total_allocated_bytes'] / 1e6 for x in a])}"
                     f" agent_proc_cpu_s={rng([x['process_cpu_user_s'] + x['process_cpu_system_s'] for x in a])}"
                     f" gen0={rng([x['gc_gen0'] for x in a])}")
        print(line)

#!/usr/bin/env python3
"""Local native matched trial for #122: a real runtime-agent binary against local Docker,
a local mock runtime API, and a journal shim. Synthetic workload only."""
import ctypes, hashlib, http.server, json, os, re, signal, socketserver, statistics, struct, subprocess, sys, threading, time

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.environ.get("PERF_ROOT", os.path.join(HERE, "..", "..", ".local", "artifacts", "perf-122-native")))
PROJECT = "minicloud-perf122"
APP = "app_perf122"
SERVICES = ["a", "b", "c", "d"]

variant, mode, label = sys.argv[1], sys.argv[2], sys.argv[3]
N = int(os.environ.get("PERF_N", "1000"))
INTERVAL = os.environ.get("PERF_INTERVAL", "0.25")
E = int(os.environ.get("PERF_E", "260"))
STOP_AFTER_T0 = float(os.environ.get("PERF_STOP", "300"))
out = os.path.join(ROOT, "runs", f"{label}-{variant}-{mode}")
os.makedirs(out, exist_ok=False)
state_dir = os.path.join(out, "state")
os.makedirs(state_dir)
shim_t0 = os.path.join(out, "journal-t0")

lock = threading.Lock()
events, inserted, sim_cursors = [], {}, {}
stats = {"expected_cursor_writes": 0, "submitted": 0, "max_batch": 0, "log_post_bytes": 0, "requests": {}}


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *a): pass

    def _body(self):
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            parts = []
            while True:
                size = int(self.rfile.readline().split(b";")[0].strip(), 16)
                if size == 0:
                    while self.rfile.readline() not in (b"\r\n", b"\n", b""):
                        pass
                    return b"".join(parts)
                parts.append(self.rfile.read(size))
                self.rfile.readline()
        return self.rfile.read(int(self.headers.get("Content-Length", 0)))

    def _reply(self, body):
        data = json.dumps(body).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        self._handle(None)

    def do_POST(self):
        self._handle(self._body())

    def _handle(self, raw):
        now, path = time.time(), self.path
        with lock:
            stats["requests"][path] = stats["requests"].get(path, 0) + 1
            if path == "/api/runtime/routing":
                events.append((now, path, 0, 0))
                return self._reply({"version": "v1", "appId": APP, "composeProject": PROJECT, "routes": []})
            if path == "/api/runtime/ingest/logs":
                batch = json.loads(raw)["records"]
                stats["submitted"] += len(batch)
                stats["max_batch"] = max(stats["max_batch"], len(batch))
                stats["log_post_bytes"] += len(raw)
                cursors, new = {}, 0
                for r in batch:
                    key = (r["source"], r["cursor"], r["observedAt"])
                    if key not in inserted:
                        inserted[key] = r
                        new += 1
                    cursors[r["source"]] = r["cursor"]
                if any(sim_cursors.get(k) != v for k, v in cursors.items()):
                    stats["expected_cursor_writes"] += 1
                sim_cursors.update(cursors)
                events.append((now, path, len(batch), new))
                return self._reply({"accepted": new, "rejected": 0, "lastAcceptedCursorBySource": cursors})
            events.append((now, path, 0, 0))
            if path == "/api/runtime/routing/apply-results":
                return self._reply({"accepted": len(json.loads(raw).get("results", []))})
            return self._reply({"accepted": True})


class Server(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True


server = Server(("127.0.0.1", 0), Handler)
threading.Thread(target=server.serve_forever, daemon=True).start()
port = server.server_address[1]

# inotify on the agent state directory: count atomic replacements of the cursor file.
libc = ctypes.CDLL("libc.so.6", use_errno=True)
IN_MOVED_TO, IN_CLOSE_WRITE = 0x80, 0x8
fd = libc.inotify_init1(0)
libc.inotify_add_watch(fd, state_dir.encode(), IN_MOVED_TO | IN_CLOSE_WRITE)
fs_events = []


def watch():
    while True:
        buf = os.read(fd, 65536)
        i = 0
        while i < len(buf):
            _, mask, _, ln = struct.unpack_from("iIII", buf, i)
            name = buf[i + 16:i + 16 + ln].rstrip(b"\0").decode()
            fs_events.append((time.time(), mask, name))
            i += 16 + ln


threading.Thread(target=watch, daemon=True).start()

with open(os.path.join(out, "token"), "w") as f:
    f.write("synthetic-local-token\n")
config = {"serverId": "perf122-server", "organizationId": "org_perf122", "appId": APP,
          "apiBaseUrl": f"http://127.0.0.1:{port}", "composeProject": PROJECT,
          "composeFile": os.path.join(HERE, "compose.yml"), "tokenPath": os.path.join(out, "token"),
          "statePath": os.path.join(state_dir, "agent-state.json")}
with open(os.path.join(out, "config.json"), "w") as f:
    json.dump(config, f)

compose = ["docker", "compose", "-p", PROJECT, "-f", os.path.join(HERE, "compose.yml")]
cenv = dict(os.environ, PERF_N=str(N), PERF_INTERVAL=INTERVAL, PERF_GO=os.path.join(out, "go"))
os.makedirs(cenv["PERF_GO"])
subprocess.run(compose + ["down", "-v", "-t", "1"], env=cenv, check=True, capture_output=True)
subprocess.run(compose + ["up", "-d", "--force-recreate"], env=cenv, check=True, capture_output=True)

env = dict(os.environ, PATH=os.path.join(HERE, "shim") + ":" + os.environ["PATH"], PERF_JOURNAL_T0=shim_t0, PERF_E=str(E))
load_start = os.getloadavg()
agent_log = open(os.path.join(out, "agent.log"), "w")
t_start = time.time()
agent = subprocess.Popen([os.path.join(ROOT, f"bin-{variant}", "Minicloud.RuntimeAgent"), os.path.join(out, "config.json")],
                         env=env, stdout=agent_log, stderr=subprocess.STDOUT)
counters = None
if mode == "counters":
    time.sleep(1)
    counters = subprocess.Popen([os.path.join(ROOT, "tools", "dotnet-counters"), "collect", "-p", str(agent.pid),
                                 "--counters", "System.Runtime", "--refresh-interval", "5", "--format", "csv",
                                 "-o", os.path.join(out, "counters.csv")], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

while not any(e[1] == "/api/runtime/routing" for e in list(events)):
    if agent.poll() is not None:
        sys.exit(f"agent exited early: {agent.returncode}")
    time.sleep(0.05)
time.sleep(5)
t0 = time.time()
with open(shim_t0, "w") as f:
    f.write(str(int(t0)))
open(os.path.join(cenv["PERF_GO"], "go"), "w").close()
while time.time() < t0 + STOP_AFTER_T0:
    time.sleep(0.2)
if counters:
    counters.send_signal(signal.SIGINT)
    counters.wait(30)
agent.send_signal(signal.SIGTERM)
_, status, ru = os.wait4(agent.pid, 0)
t_end = time.time()
load_end = os.getloadavg()
server.shutdown()
subprocess.run(compose + ["down", "-v", "-t", "1"], env=cenv, check=True, capture_output=True)

# Verification against the deterministic ground truth.
recs = list(inserted.values())
problems = []
msg_re = re.compile(r"^perf122 svc=(\w) seq=(\d{6}) ")
for svc in SERVICES:
    got = {}
    for r in recs:
        if r["source"] == f"service:{svc}":
            m = msg_re.match(r["message"])
            if not m:
                problems.append(f"unparsed {svc}: {r['message'][:80]}")
                continue
            seq = int(m.group(2))
            if seq in got:
                problems.append(f"duplicate {svc} {seq}")
            got[seq] = r
    missing = sorted(set(range(1, N + 1)) - set(got))
    if missing:
        problems.append(f"{svc} missing {len(missing)} first={missing[:5]}")
    for seq, r in got.items():
        want = "stderr" if seq % 2 == 0 else "stdout"
        if r["stream"] != want:
            problems.append(f"{svc} {seq} stream {r['stream']}")
        if f"synthetic{seq} " in r["message"] or f"synthetic.{seq}.token" in r["message"]:
            problems.append(f"{svc} {seq} unredacted")
journal = [r for r in recs if r["source"] == "caddy" and "synthetic caddy n=" in r["message"]]
noentries = [r for r in recs if r["source"] == "caddy" and r["message"].strip() == "-- No entries --"]
jn = sorted(int(re.search(r"n=(\d+)", r["message"]).group(1)) for r in journal)
if jn != list(range(E)):
    problems.append(f"journal got {len(jn)} distinct={len(set(jn))} expected {E}")
for r in recs:
    if not (r["source"].startswith("service:") or r in journal or r in noentries):
        problems.append(f"unexpected record {r['source']}: {r['message'][:80]}")

digest = hashlib.sha256("\n".join(sorted(f"{r['source']}\t{r['stream']}\t{r['message']}" for r in recs
                                          if r["message"].strip() != "-- No entries --")).encode()).hexdigest()
state_writes = sum(1 for _, m, n in fs_events if m & IN_MOVED_TO and n == "agent-state.json")
with open(config["statePath"]) as f:
    final_cursors = json.load(f)["cursors"]
if state_writes != stats["expected_cursor_writes"]:
    problems.append(f"cursor writes {state_writes} != expected {stats['expected_cursor_writes']}")
if final_cursors != sim_cursors:
    problems.append("final cursor file differs from acknowledged cursors")

hb = [e[0] for e in events if e[1] == "/api/runtime/heartbeat"]
logs = [e for e in events if e[1] == "/api/runtime/ingest/logs"]
routing = [e[0] for e in events if e[1] == "/api/runtime/routing"]
# Collection time: routing response (last request before log collection) to the logs POST.
collect_ms = []
for i, h in enumerate(hb):
    nxt = hb[i + 1] if i + 1 < len(hb) else float("inf")
    r = [t for t in routing if h <= t < nxt]
    post = [e[0] for e in logs if h <= e[0] < nxt]
    if r and post:
        collect_ms.append((post[0] - r[-1]) * 1000)
alloc = None
if mode == "counters":
    sums = {}
    for l in open(os.path.join(out, "counters.csv")):
        parts = l.rstrip("\n").split(",")
        if len(parts) >= 5 and parts[3] == "Rate":
            sums[parts[2]] = sums.get(parts[2], 0.0) + float(parts[4])
    alloc = {"total_allocated_bytes": sums.get("dotnet.gc.heap.total_allocated (By / 5 sec)"),
             "process_cpu_user_s": sums.get("dotnet.process.cpu.time (s / 5 sec)[cpu.mode=user]"),
             "process_cpu_system_s": sums.get("dotnet.process.cpu.time (s / 5 sec)[cpu.mode=system]"),
             "gc_gen0": sums.get("dotnet.gc.collections ({collection} / 5 sec)[gc.heap.generation=gen0]"),
             "gc_gen1": sums.get("dotnet.gc.collections ({collection} / 5 sec)[gc.heap.generation=gen1]"),
             "gc_gen2": sums.get("dotnet.gc.collections ({collection} / 5 sec)[gc.heap.generation=gen2]")}

def dist(v):
    v = sorted(v)
    return {"median": statistics.median(v), "p95": v[int(0.95 * (len(v) - 1))], "max": v[-1], "n": len(v)} if v else None


summary = {
    "variant": variant, "mode": mode, "label": label, "N_per_container": N, "interval_s": float(INTERVAL), "journal_E": E,
    "t_start": t_start, "t0": t0, "t_end": t_end, "wall_s": t_end - t_start,
    "exit_status": status, "cpu_user_s": ru.ru_utime, "cpu_sys_s": ru.ru_stime, "cpu_total_s": ru.ru_utime + ru.ru_stime,
    "maxrss_kb": ru.ru_maxrss, "loadavg_start": load_start, "loadavg_end": load_end,
    "cycles": len(hb), "log_posts": len(logs), "submitted": stats["submitted"], "inserted": len(recs),
    "inserted_by_source": {s: sum(1 for r in recs if r["source"] == s) for s in sorted({r["source"] for r in recs})},
    "noentries_records": len(noentries), "max_batch": stats["max_batch"], "log_post_bytes": stats["log_post_bytes"],
    "cursor_writes_observed": state_writes, "cursor_writes_expected": stats["expected_cursor_writes"],
    "final_cursor_sources": sorted(final_cursors), "requests": stats["requests"],
    "collect_ms": dist(collect_ms), "allocation": alloc,
    "inserted_digest_excluding_noentries": digest, "problems": problems,
}
with open(os.path.join(out, "summary.json"), "w") as f:
    json.dump(summary, f, indent=2)
with open(os.path.join(out, "inserted.jsonl"), "w") as f:
    for r in recs:
        f.write(json.dumps(r) + "\n")
with open(os.path.join(out, "events.jsonl"), "w") as f:
    for e in events:
        f.write(json.dumps(e) + "\n")
print(json.dumps({k: summary[k] for k in ("variant", "mode", "label", "cpu_total_s", "inserted", "submitted", "cycles",
                                          "cursor_writes_observed", "noentries_records", "problems")}))

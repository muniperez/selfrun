#!/bin/sh
# Deterministic synthetic emitter: PERF_N lines, odd seq -> stdout, even seq -> stderr.
while [ ! -f /go/go ]; do sleep 0.1; done
pad="GET /api/items?page=1 status=200 bytes=5321 ua=synthetic-perf-agent/1.0 trace=00000000000000000000000000000000"
i=1
while [ "$i" -le "$PERF_N" ]; do
  s=$(printf '%06d' "$i")
  case $((i % 10)) in
    0) echo "perf122 svc=$SVC seq=$s password=synthetic$i end $pad" >&2 ;;
    5) echo "perf122 svc=$SVC seq=$s Authorization: Bearer synthetic.$i.token end $pad" ;;
    *) if [ $((i % 2)) -eq 0 ]; then echo "perf122 svc=$SVC seq=$s $pad" >&2; else echo "perf122 svc=$SVC seq=$s $pad"; fi ;;
  esac
  i=$((i + 1))
  sleep "$PERF_INTERVAL"
done
exec sleep 100000

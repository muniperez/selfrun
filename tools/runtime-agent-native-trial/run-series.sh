#!/bin/bash
# Matched interleaved series: per mode, 3 repetitions in ABBA order. Run under `sg docker`.
set -euo pipefail
cd "$(dirname "$0")"
export DOTNET_ROOT=$HOME/.dotnet PERF_N=1000 PERF_INTERVAL=0.25 PERF_E=260 PERF_STOP=300
for mode in plain counters; do
  for rep in 1 2 3; do
    if [ $((rep % 2)) -eq 1 ]; then order="historical candidate"; else order="candidate historical"; fi
    for v in $order; do
      python3 harness.py "$v" "$mode" "r$rep"
      sleep 10
    done
  done
done
echo SERIES-DONE

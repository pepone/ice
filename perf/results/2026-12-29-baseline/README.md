# Baseline before any change to Ice

Measured on a 4-vCPU cloud machine. Known faults, to be fixed by repeating the run:

- `cpp.json`: a bug left the gRPC client out of `rss_mb` in most rounds of the rows of 100 KB and less, so gRPC really uses
  about twice the memory shown there. Ice's numbers include both processes. No verdict depends on it.
- `cpp.json`: other programs used more than 5% of the CPU in four rows.
- `js.json`: measured before `bench.py` checked for other programs.

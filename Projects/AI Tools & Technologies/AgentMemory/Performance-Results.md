# Performance results

One run per version on 2026-12-20: 1,000 synthetic memories, then 200 searches, keyword search only. Windows 11, 16 logical processors, with Mindora and other programs running. Raw data: `poc/results/perf-*.json`.

| Measure | Baseline | Improved |
|---|---|---|
| Start | 4.4 s | 5.0 s |
| Save one memory, median / 95th percentile (6 at a time) | 40 / 55 ms | 47 / 67 ms |
| Search, median / 95th percentile | 43 / 61 ms | 47 / 56 ms |
| Exact reference found first | 198 of 200 | 198 of 200 |
| Memory use, idle / after the load | 279 / 464 MB | 279 / 484 MB |
| Processor time for 200 searches | 34 s | 36 s |
| Storage per memory of about 200 characters | 692 bytes | 692 bytes |
| Confirmed memories kept after a forced kill | 20 of 20, twice | 20 of 20, twice |
| Restart after the kill | 2.9 to 3.0 s | 3.4 to 3.5 s |

## Quality measures
| Measure | Baseline | Improved |
|---|---|---|
| Retrieval precision / recall in the top 5 | 42% / 81% | same |
| Cross-session recall, right answer first | 13 of 17 | same |
| Foreign results with the project given | 0 | 0 |
| Provenance fields correct, except the session link | 17 of 17 | same |
| Credential detection, expanded suite | 18% (15 of 85) | 100% (85 of 85) |
| Detection, cases meant to defeat it | 0% | 38% (13 of 34) |
| False alarms, test lines / public text | 1 of 44 / 0.01% | 0 of 44 / 0.15% |
| Deletion leaves nothing behind, 4 cases | 0 of 4 | 4 of 4 |

## Reading the numbers
- Differences of a few milliseconds between single runs are not meaningful.
- The processor cost is high: about 0.17 seconds of processor time per search, spread over several programs.
- 11 of the 1,000 saves were refused or merged with a similar memory. The test did not separate the two, and the generated texts share a small vocabulary.
- Stopping sometimes took longer than expected, and after the forced kills older engine processes were still running. They had to be stopped separately.

Not measured: long running, more than about 1,000 memories, embedding speed, or disk failure.

## Reproduce
    node tests/perf.mjs baseline 1000
    node tests/perf.mjs improved 1000

# CRF Runtime Execution Budget evidence

## Desktop Wizard baseline · 2026-12-08 PHT

All eight samples are diagnostic S10 windows. The [Runtime Execution Budget policy](../systems/runtime-execution-budget.md) defines qualification. Runtime verdict is **NOT QUALIFIED**, with measured budget failures as marked in the raw reports. Baseline acceptance goes through independent desktop QA.

### Provenance and replay

| Item | Pin |
|---|---|
| Server and runner source | `e50cdf9c73361e09c08cabc3c223cded9c4130af` on a clean `crf/desktop` checkout |
| Desktop host | Ubuntu 26.04 x64, Linux 7.0.0-44-generic, Intel Core i7-12700, 20 logical CPUs, .NET SDK 11.0.100, app runtime 10.0.15 |
| Isolated content | Recovered `tests/fixtures/recovered/rbp04-realm/gamedata` from the local `raganok-client-research` checkout at `da1d0f803f20f0303ba30dcde05e2668a6c05ad2`. Copied to `.loadtest/reb-data`. SHA-256 of `input.sha256` is `002a9ad3343be5a2f0761fca3f8b72e0d4a1fd87ef1444a86ba98ae8371b12ef`. |
| Server DLL SHA-256 | `91c9f9de051387284927737dc6b91255ee7de84046d509fabb2dc1b7a68a2654` |
| Runner DLL SHA-256 | `e2e8edee8fc12842b06f3d182eae042a0a632b2683f6460366b5e1704c42c0a2` |
| Raw artifacts | `.loadtest/reb-v01-evidence` on the CRF desktop. `files.sha256` SHA-256 is `a92f06cb41953d6cb3b3e12d5bc2f20bf1d715bd130607d28ba70b48337b9133`. |

Each run used a fresh server on loopback with ephemeral ports and a disposable SQLite data directory. The runner start environment was reduced to the local SDK path and locale. The raw directory records replay arguments, restore and build output, environment, source and input manifests, full before/after endpoint payloads, route profiles, periodic metrics, per-bot summaries, persistence and ownership evidence, and local process logs. `isolation.log` records a process environment check. The desktop keeps raw data and logs outside the published tree.

Select the measured revision in the CRF desktop checkout and reuse an isolated copy of the pinned fixture. Run from the repository root with the local .NET SDK on `PATH`.

```bash
scripts/crf/verify-desktop
(cd .loadtest/reb-data && sha256sum -c ../reb-v01-evidence/input.sha256)
(cd .loadtest/reb-v01-evidence && sha256sum -c files.sha256)
scripts/crf/run-reb-wizard .loadtest/reb-data .loadtest/reb-v01-replay
```

### Workloads and observations

Wizard preset 2200 in map 10111 used 1210005 for single target, 1210905 for targeted area and 1210610 for ground effects. The four group arms used four independent connections on the same field. Group quiet suppressed auction offers. The market, writer-delay and bag-eager arms offered 82005 on each farming connection every 525 ms. Writer-delay injected 15 ms per writeful grouped commit, before the commit statement. Bag-eager used zero milliseconds of quiet time for eligible 5009 refreshes. The other arms used 2,000 ms.

| Arm | Elapsed (s) | Bots | 31102 successful / offered | 82005 reply packets | Casts with paired first hit | Paired hit packets / targets / death flags | Max targets per hit |
|---|---:|---:|---:|---:|---:|---:|---:|
| single | 75.1 | 1 | 60/60 | 0 | 59 | 59/59/59 | 1 |
| area | 100.1 | 1 | 12/12 | 0 | 12 | 12/18/18 | 2 |
| ground | 100.1 | 1 | 12/12 | 0 | 12 | 12/12/12 | 1 |
| sustained | 180.1 | 1 | 163/163 | 0 | 163 | 163/163/163 | 1 |
| group-quiet | 90.1 | 4 | 280/280 | 0 | 70 | 70/70/70 | 1 |
| group-market | 90.1 | 4 | 320/320 | 688 | 79 | 79/79/79 | 1 |
| group-writer-delay | 90.1 | 4 | 316/316 | 688 | 79 | 79/79/79 | 1 |
| group-bag-eager | 90.1 | 4 | 320/320 | 685 | 80 | 80/80/80 | 1 |

The area skill demonstrated an actual two-target hit. The ground arm exercised the ground skill and its first-hit path with one target per observed hit. The fixture has map exports for 10100 and 10111 and has no exported `skills/` templates. The timelines demonstrate the server behavior with its available config and template fallback. Repeat with full client-owned exports for actual template and longer ground-effect coverage.

| Arm | Ticks/s | Tick p50 / p99 / max (ms) | Overruns / ticks | Busy | Queue depth p99 (items) / age p99 (ms) | GC pause p99 (ms) |
|---|---:|---:|---:|---:|---:|---:|
| single | 20.01 | 0.5 / 5 / 55.6 | 1/1502 | 1.33% | 5 / 2 | 2.6 |
| area | 19.98 | 0.5 / 5 / 128.2 | 2/1999 | 1.34% | 5 / 2 | 7.9 |
| ground | 20 | 1 / 8 / 83.9 | 2/2001 | 1.85% | 5 / 5 | 20 |
| sustained | 20 | 1 / 5 / 65 | 2/3601 | 1.85% | 5 / 2 | 5.6 |
| group-quiet | 19.99 | 0.5 / 5 / 76 | 2/1801 | 1.48% | 5 / 3 | 2.5 |
| group-market | 20.01 | 1 / 8 / 45.8 | 0/1802 | 2.42% | 5 / 3 | 8.1 |
| group-writer-delay | 19.98 | 1 / 8 / 52.8 | 2/1800 | 1.9% | 5 / 3 | 4.2 |
| group-bag-eager | 19.99 | 1 / 8 / 58.2 | 3/1801 | 2.47% | 5 / 5 | 6.7 |

The campaign covered 815.6 measured seconds and received successful replies to all 1,483 offered casts. Many group casts had no matched hit. The shared map and overlapping target opportunities limit comparisons of kill counts between arms. Group first-hit ranges use only bots with matched hits.

The percentiles in these tables are conservative bucket bounds where applicable. Maxima are same-epoch observed values. A bucket can be capped at the observed maximum. Each phase has its own population, so the phase percentiles cannot be added or subtracted to assign an individual delay.

| Arm | 31102 dispatch p99 (ms) | Handler p99 (ms) | Reply enqueue-to-socket p99 (ms) | Decoded frame-to-socket p99 (ms) | Bot ACK p99 (ms) | Timeline-to-first-hit per-bot p50 range (ms) | Highest per-bot p99 (ms) |
|---|---:|---:|---:|---:|---:|---:|---:|
| single | 0.57 | 22.629 | 0.152 | 22.694 | 25.317 | 720 | 820.6 |
| area | 0.087 | 21.645 | 1.345 | 21.695 | 25.378 | 638 | 820.6 |
| ground | 0.13 | 21.825 | 0.195 | 21.853 | 24.549 | 624 | 785.2 |
| sustained | 0.2 | 5 | 0.353 | 5 | 6 | 730 | 770 |
| group-quiet | 0.991 | 3 | 1 | 5 | 7 | 718–722 | 895.3 |
| group-market | 1.743 | 2 | 0.5 | 3 | 4 | 720–733 | 855.6 |
| group-writer-delay | 2 | 3 | 1 | 3 | 5 | 741–748 | 870.1 |
| group-bag-eager | 2 | 3 | 1 | 3 | 5 | 724–737 | 861.9 |

The timeline broadcasts reported 586 ms chant plus 500 ms action for 1210005 and 492 ms plus 420 ms for the area and ground skills. `SkillCastingService` schedules impact on the game loop, and the first hit can occur during action. A lethal hit can also wait for reward settlement. In the fallback path, the ordinary cast timer is armed at chant plus 20% of action, or 686 ms for the single-target timeline and 576 ms for the other two timelines. The bot measures the interval between the two received packets. The result includes the server schedule, timer and owner delays, settlement where applicable, and delivery to the bot. It cannot measure renderer or Lua event work.

| Arm | SQL commits | Grouped writer jobs committed | Total writer plan execution (ms) | SQL commit statement p99 (ms) | Lifetime max writer queue age (ms) | 5009 / 5066 / 31322 outbound |
|---|---:|---:|---:|---:|---:|---:|
| single | 158 | 82 | 67.56 | 13.03 | 31.22 | 8 / 59 / 118 |
| area | 62 | 22 | 44.01 | 84.64 | 33.08 | 12 / 12 / 36 |
| ground | 50 | 16 | 43.21 | 14.1 | 23.88 | 12 / 12 / 24 |
| sustained | 379 | 175 | 397.82 | 20 | 36.3 | 15 / 162 / 324 |
| group-quiet | 202 | 159 | 82.37 | 14.43 | 43.6 | 23 / 70 / 140 |
| group-market | 196 | 108 | 204.78 | 18.1 | 35.7 | 16 / 79 / 158 |
| group-writer-delay | 195 | 108 | 123.09 | 20 | 58.48 | 17 / 79 / 158 |
| group-bag-eager | 192 | 103 | 217.44 | 19.71 | 46.86 | 80 / 80 / 160 |

### Budget findings

- **Intentional timing dominates the typical cast-to-hit wait in this fixture.** Server 31102 and bot acknowledgment p99 are far below the observed timeline-to-first-hit median. Usual game-loop cadence stayed close to 20 Hz. The first-hit measurements include intentional timing and do not establish the size or cause of a delay a player perceived.
- **The desktop exceeded the 50 ms tick maximum.** The area arm reached 128.193 ms. In that window the loop profiler reported a 122.431 ms `CombatService.CommitMonsterDeathAsync` slow-item sample and an 84.636 ms maximum SQL commit statement. They are separate observations without a shared event trace. The ground arm measured a 20.017 ms GC pause p99 against the 10 ms budget. These samples identify investigation points. They cannot assign the slow ticks to SQL, a specific callback, GC or OS scheduling. Queue p99 stayed small and busy ratio stayed low in the recorded windows.
- **Synchronous database waits violated the zero budget.** The direct-on-loop statement and open counters were zero in the Wizard windows. `RoleStore.RewardRealmId` lazily calls `ReadSync` on the first monster reward source allocation. The observed `R reward/read-source` origin resolves to that plan. Each market-traffic arm also measured a cold `R auction/read-OfType` wait from the self-list cache path in `AuctionStore.ItemsOfType`. These fractions of a millisecond identify concrete policy violations. They do not account for the measured tick maxima.
- **Background reads and writer delay affected different stages.** The normal market arm handled 688 same-connection auction reads, with server decoding-to-socket p99 ≤3 ms for both 82005 and 31102. With forced writer delay, 31102 remained ≤3 ms and 82005 rose to ≤8 ms. The largest `auction/self-read` owner wait was 2.8 ms at baseline and 29.6 ms with writer delay. Both arms observed 79 paired hits. Per-bot first-hit medians spanned 720–733 ms at baseline and 741–748 ms with delay. This is a settlement sensitivity result from one pair of runs. It does not recreate a failure on the stock writer. The measured SQL commit statement and plan execution exclude the forced wait, and both lifetime maximum writer queue ages were already present before the measured window.
- **Connection attribution begins at game-frame decode.** Same-ID reply egress was small in the measured game replies. The per-connection reader can wait for earlier dispatch before decoding a buffered frame. Bot receipt and the market comparison bound the observed symptoms for these loads, while pre-decode blocking, notification-specific egress and a real client's Lua or rendering cost remain unmeasured.
- **Inventory presentation comparison.** With no injected delay, coalescing sent 16 message 5009 packets for 79 death flags, and eager sync sent 80 for 80. Both delivered one 5066 per death flag and two 31322 per death flag. The measured 5009 per death ratio fell about 80% with coalescing, while decoded-to-socket p99 for 31102 was 3 ms in both arms. The comparison demonstrates server packet behavior. The historical #708 report described a client Lua bag-listener stall. Timing client frames is necessary to test that mechanism on this build.

Seven of eight arms exceeded the 50 ms tick maximum and all eight observed a routed loop wait. No Wizard window recorded a server exception or socket writer error. The longest observed Realm hold was 0.2 ms. These are reduced runs, so the report leaves otherwise unqualified performance rows as `NOT MEASURED`. The single arm ran its full measured window but exceeded the runner’s 100 ms scheduling-lag gate at 210.863 ms p99. The measurement is lateness of a farm turn and can include work the bot awaited earlier.

### Scenario coverage and protection

Three reduced scenario smoke runs exercised the same pinned server and runner with the same inputs. They all finished with exit code 2 and a `NOT QUALIFIED` report.

| Scenario | Requested | Observations |
|---|---|---|
| S1 | 8 bots, 60 s | 8/8 entered the scene with p99 ≤276.6 ms. Tick maximum was 65.4 ms, scene reply 1007 server p50 had a 30 ms bucket bound, GC pause p99 was 21.5 ms, and the Realm hold projection reached 6.7 ms. There were 99 synchronous loop waits, totaling 85 ms. |
| S2 | 8 bots, 22 s | All 236 paired movement offers reached a viewer, with p99 6 ms. Outbound traffic averaged 258 bytes/player/s. Two synchronous loop waits totaled 3 ms. |
| S3 | 20 bots, 20 s | Tick maximum was 117.6 ms with 5 overruns in 417 ticks. Worst observed same-ID reply p99 was 249.9 ms. There were 228 synchronous loop waits, totaling 58 ms. The ledger check found zero issues in 39 denominations, with 11 mutation families uncovered and zero completed gathering or tower entry. Exactness remains `NOT MEASURED`. |

The raw smoke manifest is `.loadtest/reb-v01-smoke/files.sha256`, with SHA-256 `d97f6bb0e74822c626fb2ffae9ec933d00ee407cbb33aac1cf87d6a0f5b37ec1`. Its `commands.sh` contains the empty-environment launches and original output paths. To replay into new paths with the local SDK on `PATH` after building the runner, use the same isolated game data.

```bash
mkdir -p .loadtest/reb-v01-smoke-replay
runner=src/Ro3Emu.LoadTest/bin/Release/net10.0/Ro3Emu.LoadTest.dll
dotnet "$runner" --scenario S1 --server-local --game-data .loadtest/reb-data --bots 8 --duration-seconds 60 --output .loadtest/reb-v01-smoke-replay/s1
dotnet "$runner" --scenario S2 --server-local --game-data .loadtest/reb-data --bots 8 --duration-seconds 22 --output .loadtest/reb-v01-smoke-replay/s2
dotnet "$runner" --scenario S3 --server-local --game-data .loadtest/reb-data --bots 20 --duration-seconds 20 --output .loadtest/reb-v01-smoke-replay/s3
```

S4–S9 were reviewed for workload applicability and have no runtime samples in this baseline. The reduced S1–S3 observations do not close the scale, duration or proof gaps in the policy.

The qualification regression tests reject missing counter evidence and keep diagnostic or failed cohorts from receiving a performance pass. They check that a bucket spanning the strict queue limit leaves that predicate unmeasured. The transport test checks that dispatch and egress timing stay with the original epoch even if a reply completes after reset. Existing tests protect game-loop ownership and route admissions, receipt field names, writer faults and refused queue operations, deferred kill-bag synchronization, durable reward and economy replay, and SCE activation and pack isolation. The Wizard windows provide protocol and runtime observations. Use the S3 ledger proof and isolated recovery tests for economy exactness and crash loss, and the SCE suite for authored content behavior.

### Priorities for the next increment

1. Plan a scoped follow-up for the confirmed loop waits. Evaluate initialization outside the loop for the reward realm key and the existing asynchronous reader path on auction cache misses. Cover cold misses, cache invalidation, ownership and durable replay as acceptance checks.
2. Reproduce the long ticks in cool and warm arms and capture event-level timing across scheduled impact, the lethal continuation, writer group hold and OS/GC events. Preserve ownership and commit-before-publication while isolating each contribution.
3. Pair desktop real-client frame telemetry with 31100/31101, 5009 and reward packets. Repeat default and eager refresh with comparable kills in the same fixture. Confirm full exported skill template and ground-effect behavior with that client data.
4. Qualify the normal mixes with complete exports and scenario-sized cohorts. Complete the missing proof for SDK/micro/deferred reply latency, write-behind p99, disconnect/desync and crash recovery using existing diagnostics and disposable state.

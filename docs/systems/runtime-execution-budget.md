# CRF Runtime Execution Budget v0.1

REB governs desktop server performance evidence and qualification. An accepted baseline means the workload, measurement boundaries, source binding and limitations are reproducible and independently reviewed. Runtime compliance is a separate verdict for a specified host, build, content set and workload. A baseline may establish a budget violation.

The 50 ms `GameLoop` owns gameplay state. Existing route and continuation reservations, writer plans and commit callbacks keep mutations ordered and durable. REB uses those boundaries, the existing metrics and operator endpoints, and the S1–S10 protocol runner. It preserves the CRF and SCE content lifecycle and the original protocol. [Server architecture](../architecture.md) · [CRF desktop operating model](../guide/crf-desktop.md) · [Scripted Content Engine](sce-v1-readiness.md)

## Execution budgets

| Area | Existing budget | Qualifying evidence |
|---|---|---|
| Loop work and cadence | Tick p50 ≤5 ms, p99 ≤20 ms, maximum ≤50 ms, 19–21 ticks/s | Measured tick histogram and elapsed time from the same epoch. The maximum must be attributable to the measured window. |
| Loop overruns and occupancy | Overruns <0.5% of ticks. Busy ratio ≤60%. | Monotonic counter deltas over the workload window. |
| Loop queue | Queue length p99 <200 and no sustained growth | Queue histogram plus at least six samples. Compare earliest and latest thirds, with the runner's existing 20-item tolerance. |
| Request latency | Server receive to socket completion p50 ≤10 ms and p99 ≤50 ms | Per-ID samples across the applicable request paths. Phase measurements for active same-ID game replies can show violations. Full SDK, micro and deferred coverage is pending. |
| Movement latency | Paired viewer p99 ≤80 ms | S2 walk offers correlated to observed movement in the same runtime and AOI. Coverage includes all applicable offers. |
| Login and map changes | S1 100% login completion and client scene p99 ≤3 s. S4 client scene p99 ≤2 s. | Scenario-sized completion/latency and S4 transfer evidence. |
| Visibility and line admission | At most 149 other players per viewer. Per-line occupied plus reserved ≤configured hard limit. | Continuous protocol reducer for each client and admission manager observations with caps. Report sampling coverage separately. |
| Network | S2 ≤20 KiB/s outbound per player | Server socket byte delta over the S2 window divided by requested and verified player count. |
| CPU and memory | S3 process mean ≤2 cores. Working set ≤2 GiB and <5% growth over 30 min. | Same-epoch process CPU delta and working-set observations over the verified S3 window. Preserve intermediate snapshots when available. |
| Garbage collection | Gen2 ≤1/min and pause p99 ≤10 ms | Gen2 delta and observed pause histogram. |
| Persistence on loop | Zero synchronous SQL statements, connection opens or routed waits on the writer or readers | SQLite hooks with profiler health and routed database access counters with origins. |
| Deferred persistence | Write-behind p99 ≤500 ms | Age from first dirty state to committed write. A lifetime maximum alone does not establish a window p99. |
| Crash durability and economy | Non-economic loss ≤1 s. Economy acknowledgment follows commit. S3 ledger exact. | Controlled interruption/recovery on disposable data and before/after/economic replay or ledger checks. Normal shutdown and generic commit counts provide limited evidence. |
| Correctness | Zero exceptions, disconnects and desynchronization | Exceptions, complete connection lifecycle evidence and reducer/cohort checks. A zero exception count provides partial coverage. |
| Ownership | Longest Realm hold ≤5 ms | Reset-scoped ownership metrics by origin. Record other reservation waits and holds for attribution. |

**PASS** requires a valid window, applicable workload and evidence for every predicate in the row. **FAIL** records a supported threshold violation even in a reduced or diagnostic run. **NOT MEASURED** covers missing, stale, incompatible, incomplete and insufficient evidence for a pass. A scenario's overall `NOT QUALIFIED` includes requirements that its workload cannot exercise. Full runtime qualification needs the applicable rows across a campaign on the same build and input, plus separately pinned correctness and durability proof. The runner has no campaign promotion mechanism.

The runner's existing performance eligibility uses requested S1/S4 60 s, S2 600 s, S3 1,800 s and S10 at least 1,200 s, with a same-epoch window of at least 98% of the relevant minimum. S3 memory needs a measured 1,800 seconds. S10 uses complete cohorts of 11 with the capture mix. Record cast and request offer/admission/completion coverage, refusals, bot failures, unsupported actions and generator lag. Forced writer latency, Wizard selectors and modified S10 cohorts are diagnostic. S5–S9 provide stress evidence and failure detection while scenario-specific offer and proof contracts are pending. S3 exact-ledger evidence can qualify independently of its duration when the full ledger proof is present. [Load scenarios and options](../development.md#load-tests)

| Scenario | REB coverage |
|---|---|
| S1 | Login/scene and broad admission pressure |
| S2 | Town AOI, paired movement, line and network bounds |
| S3 | Mixed load, process resources, durable economy and exact ledger |
| S4 | Map-transfer and relog critical paths |
| S5 | Siege and concentrated AOI stress |
| S6 | Field combat pressure |
| S7 | S6 plus background requests |
| S8 | Party ownership and kill settlement under background requests |
| S9 | Level-99 farming pressure and mixed request traffic |
| S10 | Captured farming/town mix and the local Wizard diagnostic variants |

## Interpreting Wizard delays

| Stage | Evidence and limits |
|---|---|
| Intentional timing | 31100 or its high-level route supplies the scaled chant and action. 31102 is the cast acknowledgment. 31101 is the hit event. Pair the caster's own timeline and hits by skill and session ID. The first paired hit is measured on the bot receive clock. The action duration can extend beyond the first hit. Ground or channel hits can follow different effect timing. |
| Loop dispatch and work | `inbound.<id>.dispatchDelayMs` runs from decoded game frame to dispatch start. Compare with `loop.queueAgeMs`, tick work, scheduled timer lateness and profiler origins. These are different populations. |
| Reservations and handling | `inbound.<id>.handlingMs` is wall time from handler entry through completion and can include reservation or asynchronous waits. Use ownership wait/hold origins and the routes profiler for attribution. |
| Connection ingress blocking | The game reader awaits dispatch before reading the next frame. The measurement starts after decode and cannot see bytes already waiting behind an earlier frame. Compare the same-client background traffic arms and check per-ID handling against bot acknowledgment timing. This is an indirect test. |
| Persistence | Compare `database.routedAccess` by origin, writer queue, commit timings, and persistence snapshots. Match injected-delay and normal runs. A forced delay is a sensitivity test. Reward notification counts are not an exact ledger or crash recovery proof. |
| Outbound delivery | `inbound.<id>.replyEgressMs` runs from enqueue of the first attributed same-ID reply through socket completion. `wireReplyMs` includes decoded receipt through that completion. Compare with socket backlog, byte/frame counts and bot receipt. Independent histograms cannot be subtracted to recover per-request phase percentiles. |
| Client | The runner receives protocol data on loopback. Unity frame time, animation, Lua listeners and rendering are outside this observation. Use an isolated real-client reproduction with synchronized event and frame timing to test presentation hypotheses. |

For inventory sync, `CharacterService.Awards` and `KillBagSync` keep reward settlement separate from eligible kill-generated 5009 refreshes. The default is 2 s of quiet with a 15 s cap after the first pending sync. A new item instance or another authoritative bag sync can deliver sooner. 31322 reward pop-ups and 5066 EXP are sent independently. The historical #708 report associates 5009 bag-change listeners with a client frame stall. It is a hypothesis to retest with a desktop client. `--kill-bag-sync-ms 0` toggles eager sync on a disposable host to measure server-side packet rate and load sensitivity. [Inventory protocol evidence](../research/world-role-operations-evidence.md)

## Run and review

Run the desktop guard, build Release with the local .NET SDK, and provide a copied game-data export, a clean CRF revision and a new evidence directory under `.loadtest`. The Wizard replay script starts a separate loopback server and data path for each arm and uses the same S10 farmer and protocol bot. It runs single-target, targeted area and ground skills, a sustained solo run, and four matched group arms with background market reads, writer delay or eager bag sync varied individually. The supplied recovered input must support maps 10100 and 10111 and Wizard preset 2200.

```bash
scripts/crf/verify-desktop
scripts/crf/run-reb-wizard .loadtest/reb-data .loadtest/reb-v01-replay
(cd .loadtest/reb-v01-replay && sha256sum -c files.sha256)
```

Retain the source revision and binary hashes, input manifest, environment, commands, raw beginning/ending metrics and histogram deltas, persistence and ownership snapshots, periodic snapshots and local logs. Inspect `abortReason`, accepted casts, correlated first hits and target/death counts before citing a workload. Record effects the workloads did not generate. Keep raw artifacts, exported tables, disposable database files and credentials in the desktop workspace. The reviewed summary can link to local paths and stable hashes.

The first desktop campaign records the Wizard timing stages, threshold violations, inventory comparison and reduced S1–S3 integration checks. [REB v0.1 baseline evidence](../research/runtime-execution-budget-evidence.md)

Run the existing focused regressions for receipt field names, transaction/replay failure handling, route/loop ownership, delayed bag sync, and SCE activation/isolation. Include the server and runner Release builds, fast suite and whitespace check in the handoff. An independent reviewer uses a fresh context and isolated data to replay a pinned revision, check the measurements and failure paths, and record the outcome on the Kaneo ticket. The operator accepts the framework separately from performance compliance. [Testing guide](../guide/testing.md) · [CRF QA workflow](../guide/crf-desktop.md#assignment-and-review)

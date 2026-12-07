# Durable activity settlement (payout obligations)

An activity that ends with rewards for several roles (a match, a boss kill, a raid) must never lose a payout and
never pay one twice, whatever fails in between: a refused commit, a disconnect, a restart. The server does this with
**payout obligations**: one row per (settlement, role), saved before anyone is told the result and paid on its own
afterwards. `Game/Character/RoleObligations.cs` owns the rules; `Accounts/Persistence/RoleObligationPlans.cs` holds the shared
plans.

## The rules

1. **Persist, then announce.** The settlement's rows are saved in one transaction (`RoleObligations.FreezeAsync`, or
   `RoleObligations<T>.CreatePlan` added to a larger settlement commit) before the settlement counts as done and before
   any result notice. A refused save leaves nothing durable: keep the settlement in memory and try again later.
   `FreezeAsync` adopts a save whose acknowledgement was lost (the stored rows of the scope are exactly these).
2. **Pay each row once.** A row is paid by the activity's pay callback in **one** commit holding the goods, the role
   state it changes, the activity's receipt (its idempotent source is the row's `source_key`) and
   `RoleObligations<T>.DeliverPlan(row)`. The deliver plan refuses unless the row is still undelivered, so a second
   payment can never commit. Pay under `CharacterService.Lock(session, [RoleObligations<T>.Key(source)])`.
3. **Retry.** With `ObligationRetry.TickWithBackoff` a failed payment stays pending and `Tick()` (call it from the
   service's tick) retries it after 5, 10, 20 ... 300 s while the role is online. `NextRecovery` (MVP) leaves it to
   the activity's next delivery pass and the next login.
4. **Deliver on login.** Add `LoginKeysAsync(role)` to `RoleSystems.LoginKeysAsync` (the role select reserves the
   pending rows) and call `DeliverPendingAsync(session, role, current)` from the activity's login step.
5. **Account for it.** The table is classified by the economy snapshot reader.

## Adding an activity

1. A table with `source_key TEXT PRIMARY KEY`, a role column, the frozen columns (keep the payout as data: grants,
   a JSON result, pool ids) and `delivered INTEGER NOT NULL DEFAULT 0 CHECK(delivered IN (0,1))`, an index on
   `(role, delivered)` and the `owner_revision` seed, in a schema plan listed in `DatabaseSchema`
   (`CasualBattleSchemaPlan` is the smallest example).
2. A row record implementing `IRoleObligationRow<TRow>`: its `RoleObligationTable` (table, revision kind, role column,
   columns, pending order, labels, optional scope column such as `match_id`), `Read`, `Values`, `Detach`, `SameFrozen`.
3. A `RoleObligations<TRow>` in the service, with the pay callback (rule 2), wired to its tick and login (rules 3-4).
4. The economy reader: the table's columns in `EconomySnapshotReader.KnownColumns`, a reader for its unpaid rows
   (frozen goods as `Pending`, an unrolled reward as a `RecoveryDebt`, see `ReadCasualBattle`) and, when a JSON
   payload type is new, its entry in the format manifest (`S3EconomyTests.Persisted_type_surface` prints the new hash).
   `RoleObligationsTests.EveryObligationTableMatchesItsSchemaAndIsKnownToTheEconomyReader` fails until the table and
   its columns are known.

## Activities on it

| Activity | Table | Retry | Notes |
|---|---|---|---|
| Mock Battle | `casual_battle_obligation` | tick with backoff | rows saved alone (`FreezeAsync`); pools rolled at payment |
| MVP | `mvp_award_obligation` (revision kind `mvp_obligation`) | next kill / login | rows saved with the kill's settlement (`mvp_settlement`, counters, realm receipt); goods rolled at the kill |
| Survivor, Dragon Island, Rift | `timed_battle_obligation` | login | shared plans and login reservation; delivery stays in `TimedBattleService` (role + row scope right after the settlement commit, again at login) |
| Dungeons | `dungeon_reward_obligation` | own | not on the shared component: two-phase rows (prepared, then activated by the terminal kill) with their own ledger earn rows (`DungeonObligationLedger`) |

## Receipts and their retention

Every economy commit writes one `operation_receipt` row: its gap-free `commit_seq`, the request fingerprint, the
intent (`intent_hash` and `intent_payload`), the result returned to the caller (`outcome`), its child receipts and
the owner revisions it moved. A repeated operation id (a lost acknowledgement, a crash before the reply) is matched
against that row and gets the stored result instead of a second payment; a different request under the same id is a
conflict.

- **Intent v2.** The intent no longer embeds the outcome (it used to, in base64, so large activity results were stored
  twice); it binds it with `OutcomeHash`. Receipts written with the v1 intent stay valid: replay and
  `EconomyLedgerReader` recompute the v1 bytes (`LegacyIntent()`) when the stored hash is not the v2 one.
- **Retention** (`Accounts/ReceiptRetention.cs`, options `ReceiptRetention`). A receipt older than `Days` (1) has its
  `intent_payload` replaced by the marker `compacted`, its `outcome` emptied, its `child_receipts` replaced by the
  same marker, its revision vectors emptied and its `owner_operation_receipt` row deleted, at most `BatchSize` (500) rows
  per write transaction, every `IntervalMinutes` (60). Every retention batch runs on the writer's background lane
  (`DbWriter.ExecuteInBackgroundAsync`): it starts only when no game write is queued (or once it waited 10 s) and never
  joins a group of game writes. A phase starts at 16 rows and sizes each batch by how long the last one held the writer
  (about 20 ms), then waits at least that long before the next, so on a cold file on a slow disk a batch shrinks to a
  few rows instead of holding every save for seconds (issue #692). The row, its hashes, sequence, legs and source claims stay. A replay
  of a compacted operation is refused as a conflict (`EconomyTransactionPlan.DecodeChildReceipts`): it is never paid
  twice, but it is no longer answered with its old result, which only a retry within seconds of the commit needs.
  Kept forever, the child results and owner acknowledgements of monster kills grew a small realm by about 3 GB a week
  (issue #473). The ledger reader exposes the stored marker on each receipt in the window as `PayloadCompacted`
  and counts compacted receipts read in `CompactedReceipts`. It still checks sequence, leg counts and numbering,
  source linkage, legal reasons and locations, and transfer pairs for the rows that remain. The checker reports
  `ledger/compacted` for intent-dependent checks in the cut. New compactions keep the verified progression revisions
  and resolved EXP endpoints. If historical compaction removed those endpoints, progression checks resume from
  the next verified reward's after-state. They still check for backwards revisions across historical gaps and
  compare the closing progression when an anchor survives.
  Mail waits for its own cutoff. Escrow receipts keep their typed child results. Each run starts from
  `economy_meta.compacted_seq` and stops at the first receipt that is due in a future run. The earlier backfill cursor
  `compacted_full_seq` advances without removing historical child or owner acknowledgements.
- **Mail compaction** (`Accounts/Persistence/EconomyRetentionPlan.cs`, option `MailDays`, 2). The verified keyed
  delivery acknowledgement is written into `mail_delivery_replay` in the same transaction that removes the intent.
  Replay requires the exact committed source, a valid acknowledgement, and consistent ledger evidence. A successful retry
  returns the original letter ID even after the mailbox changes.
- **Ledger pruning** (`Accounts/Persistence/EconomyRetentionPlan.cs`, option `LedgerDays`, 3). Older legs roll into
  `economy_daily_aggregate` (day, asset, reason, leg kind) and `economy_owner_daily_aggregate` (the same per owner).
  In the same transaction, pruning records `operation_receipt.pruned_leg_count` for each complete operation it rolls
  up and deletes. Partial or contradictory leg sets stay available for audit. Maintenance checks the affected global
  and owner buckets before adding to them. An impossible historical total stays visible, and a contribution outside the
  integer range leaves its original rows available. Panel and suspicion totals still include the rollups. Legs pruned before the per-owner table existed count in the global sums only.
  `economy_meta.pruned_entry_seq` is a scan cursor. A receipt with a future timestamp can still have all its rows
  below it. Reconciliation and replay check the retained rows, and intact payloads still supply evidence such as
  resolved EXP. A cut reports `ledger/pruned` only when it includes an operation whose legs were actually pruned.
  Migration v11 records a zero attestation for positive-count operations that already had no rows below the old
  cursor. That historical absence yields `ledger/legacy-prune` coverage. If an operation still had rows at migration,
  their subsequent disappearance is corruption. A read-only pre-v11 file can only report the historical uncertainty.
  Actual gaps suppress exact whole-window asset and location residuals. Fingerprint continuity is checked within
  each retained segment, and the opening and closing balances anchor the adjacent retained segments.
- **Expiry** (`Accounts/Persistence/ReceiptExpiryPlan.cs`, option `ExpireDays`, 3, never before `Days`, `LedgerDays` or
  `MailDays`). A compacted receipt still kept about 1 KB forever (issue #667). Once a single-use receipt is behind both
  the compaction and ledger scan cursors and past the window, expiry requires a verified compacted receipt, an exact
  natural-source claim, no surviving leg or owner acknowledgement, and verified pruning or a verified zero-leg receipt.
  Single use means an explicit kind with the exact key shape its builder mints (`Accounts/Persistence/SingleUseSources.cs`):
  monster kills `kill/{realm}/{run}/{generation}` (three server GUIDs, `RewardSourceId`), gathering, the per-call
  `{kind}/{role}/{guid}` keys of login reconciles, item-consuming casts, EXP and bound grants, and quest awards
  `task/{role}/{quest}/{count}/{daily epoch}/{weekly epoch}` once their day closed (epochs only move forward and the
  completion count commits with the award; the week is not waited for, since the walk passes each receipt once). Starter kits, daily resets, mail and escrow stay compacted.
  Kills a dungeon reward obligation names (`KillSourceKey`) stay. Each consecutive run of deleted receipts writes
  `economy_expiry(from_seq, to_seq, expired)`. The reader also supports historical counted batches that contain kept
  receipts. It verifies the full count of a batch even when a historical closing cut splits it, and reports
  `ledger/expired` only for a cut containing an actual gap. The asset evidence gap remains after expiry. Progression
  remains checkable where an expiry run preserves its witnesses. The walk starts from `economy_meta.expired_seq`.
- New realms use incremental auto-vacuum and retention returns freed pages to the disk; an older file shrinks with
  `Ro3Emu.Server --vacuum` (`Accounts/DatabaseVacuum.cs`).

### Retention integrity lifecycle

Compaction, pruning, expiry and receipt replay use the ledger reader's operation validator. Audit and maintenance check
the same operation-level evidence, including source claims, postings at the receipt's sequence, mail projections,
and the witness occupying the sequence. Scoped maintenance uses indexed lookups in the writer transaction. It passes
over contradictory operations with their evidence intact. The cursor tracks attempted work and later healthy
operations can proceed. A database or transaction failure aborts the batch and its cursor update. Full audit also
checks realm-wide evidence such as orphan rows and cross-operation progression chains.

Before compaction removes a verified intent, it records a SHA-256 fingerprint of the ordered ledger legs and seals the
retained receipt. The seal binds the original intent hash, receipt and source identities, timestamps, retained typed
results, pruning state, mail projection and, for new compactions, the progression witness hash. The witness records
the original sequence, operation, actor, command kind, and the progression revision pairs returned by the economic,
event, escrow and envelope validators, together with each recorded progress pair's lifecycle epoch. This includes any
other role whose progress is recorded in the same operation. Reward commands also record both resolved EXP endpoints.
With pruning first, pruning records the ledger fingerprint and seals
the intact intent and outcome. With compaction first, pruning checks the stored fingerprint against the remaining
rows and renews the receipt seal when it records the pruning attestation. The attestation, both rollups, deletion and
cursor update commit atomically. Expiry verifies the surviving seal before removing the eligible receipt and source.
It commits an ordered digest of the witness hashes with the exact expiry range. A cut that splits a range still
checks the whole digest and consumes only the witnesses within the cut. The witness carries progression evidence
for reconciliation and confers no replay authority. Missing or contradictory required evidence is corruption.

Migration v12 marks already compacted or attested rows as historical. It preserves source claims, payloads, typed
outcomes, projections and rollups as stored. Historical compacted receipts cannot authorize fresh pruning or expiry
when their earlier semantics cannot be verified. Historical keyed mail projections without enough original evidence
keep their source claims and fail closed on retries. Migration v13 preserves existing seals and records no new evidence
for previously compacted or expired receipts. Audit uses escrow vectors that survived earlier compaction. Where an
earlier compaction discarded a revision pair, reconciliation can only use the other surviving evidence.
New global daily buckets require owner totals to match count, net and absolute delta exactly. The bucket key uses
an ISO UTC day stored as SQLite text and integer asset, reason and leg identifiers. Owner IDs also use text.
Historical buckets can carry a feasible unattributed residual, which audit reports as coverage. An impossible
residual, a malformed bucket row or owner totals without a global bucket produces `Fail`. Pruning and
reconciliation share the projection check. A
pruning batch checks each touched bucket once, using its indexed owner rows, and leaves contradictory buckets and the
operations that would add to them intact. The realm-wide verdict stays `NotMeasured` while evidence or family coverage
remains incomplete. Concrete contradictions take precedence and produce `Fail`.

### Writer-to-evidence contract

The writer's transaction defines which fields the reader can check together. Every receipt binds its operation,
realm and natural source claim. A role-scoped actor's account must own that role. Active epochs must agree wherever
the writer copies the same lifecycle vector, and an active epoch cannot be later than the durable role epoch or equal
to a currently deleted epoch. An earlier epoch remains admissible after deletion or restoration when consistent with
commit order. Reconciliation checks that the known epochs of each role never go backwards across whole receipts,
compacted witnesses and expiry ranges. A lifecycle transition can skip epoch numbers. Missing historical epochs
leave the last observed lower bound in place. The receipt seal protects the validated result and the progression
witness carries the epoch alongside its revision pair. Maintenance preserves those witnesses in bounded transactions.

| Authoritative writer | Evidence checked together | Reproducible cases |
| --- | --- | --- |
| `EconomyTransactionPlan` for purchases, awards and dungeon delivery | Actor lifecycle and exact command-specific required and optional parts, typed child shape, natural source, settled denominations and actor holdings. Credited kill roles match the participant vectors and their task writes. A dungeon delivery binds its completed frozen obligation and earned source. | `EconomyTransactionTests`, `EconomyShopTests`, `EconomyRewardTests`, `KillEconomyTests`, `DungeonTests`, and the reward cases in `RetainedEconomyEvidenceTests`. |
| `FamilyEconomyTransactionPlan` and `ProgressionEconomyTransactionPlan` | Actor lifecycle, inventory plus the command's allowed state parts, typed output, and the family-specific posting and outcome rules. For reset, the hashed blobs determine the exact written parts. | `FamilyEconomyTransactionTests`, `ProgressionEconomyTransactionTests`, and `EconomyMixedFamilyTests`. |
| `DungeonObligationLedger` and `DungeonObligationFreezePlan` | The earned operation ID derives from the earned source. The actor and frozen obligation agree on recipient, frozen state, EXP and pending goods. Earn has no costs. A required terminal kill follows the earned receipt in the same transaction. Repeated freeze checks the existing receipt through the operation validator. | `DungeonTests`, `StoryOptionalSandboxTests` party-dungeon cases, and `DungeonFreezeReplayChecksTheEarnedReceiptBeforeReturningSuccess`. |
| `EventEconomyTransactionPlan` | The actor is pinned when present. Every role part belongs to a pin and has that pin's epoch in both vectors. Revisions hold or advance once, and entity existence agrees with the transition. Frozen beneficiary totals match surviving postings. Inventory, currency, mail and guild treasury postings also require the scope that the event snapshot writer captures. | `EventEconomyTransactionTests` and the event cases in `RetainedEconomyEvidenceTests`. These include paired epoch changes, the one-sided control, missing captured holdings and an actual replay attempt. |
| `EconomyEnvelopePlan` | Frozen child and guard declarations supply pins and write ownership. Successful typed child results determine which declared role and entity parts advance once, including when multiple children write the same part. Unchanged captures keep their revisions. A generated guild ID must match the creation result and its absent-to-revision-one transition. Frozen semantic effects bind surviving ledger owners and amounts. | `EconomyEnvelopeTests`, `MergedEconomyEnvelopeTests`, and the envelope cases in `RetainedEconomyEvidenceTests`, including a valid unchanged pair for a successful child and vectors moved to a different existing role. |
| `EscrowEconomyTransactionPlan`, including keyed financial mail | Frozen per-child write declarations determine role ownership and exact revision bumps conditional on the typed outcome. Ledger locations and item metadata match authorized transfers and realizations. Keyed mail binds the original acknowledgement to its claim, attachment postings and retained projection. | `EscrowEconomyTransactionTests`, `MailRetentionIntegrityTests`, and the escrow cases in `RetainedEconomyEvidenceTests`, including a healthy typed no-op and an unchanged pair that contradicts a write. |

The paired event probe changes both copies of one role part's epoch from 1 to 2 and leaves its lifecycle pin at 1.
The fixture requires `Fail` at the same audit cut before and after default maintenance. It verifies that the full
receipt and both legs survive, and that an unrelated account still compacts and prunes and reopens with its committed
balance of 90. The corresponding replay probe verifies that the success callback stays unapplied. The positive
historical controls verify that a real subsequent role deletion leaves the earlier receipt admissible and its epoch
available on the compacted witness.

The durable lifecycle row supplies an upper bound. It does not reconstruct the exact epoch of an older standalone
receipt where no second copy survives. Earlier witnesses that omit epochs retain their original meaning. Event receipts
store a detached child-plan hash rather than the full child declarations, so audit can verify captured scopes and
transitions while replay additionally compares the supplied plan fingerprint. Realm-level pending holdings can belong
to offline beneficiaries. Their owner totals and the relevant scope decoders provide evidence where available.
Verified pruning and expiry still remove the original postings and replay data as described above. The supported
receipt matrix leaves unjournaled families and missing historical evidence as coverage limits. Realm-wide settlement
remains `NotMeasured` where coverage is incomplete.

The desktop regression matrix uses synthetic data and checks the same opening and closing cuts across each transition.

| Invariant | Cases and expected result |
| --- | --- |
| RIL-I01 Preserve committed outcomes | Healthy and damaged mixed-family chains retain committed sequence, role progress and revision through maintenance. Keyed mail keeps the original healthy acknowledgement. |
| RIL-I02 Validate surviving evidence | Whole, compacted and pruned receipts still check present legs, typed results, seals and mail projections. Expiry validates the whole witness digest even when a cut splits the range. |
| RIL-I03 Keep contradictions detectable | Backward revisions and epochs across reward, event, envelope and escrow receipts fail before and after compaction, pruning and eligible expiry. Invalid EXP endpoints, altered postings and impossible global or owner totals still fail. |
| RIL-I04 Preserve available progression evidence | Economic and reward, event, escrow and envelope receipts feed the role revision chain. The envelope participant probe tracks the beneficiary independently of the actor. The mixed-family cases exercise both compaction and pruning orders and preserve the eligible reward witness at expiry. |
| RIL-I05 Apply equivalent operation checks | Audit flags a witness placed at a whole receipt's sequence. Maintenance leaves the same receipt and postings intact. The separate-account control verifies normal compaction, pruning and expiry. |
| RIL-I06 Isolate invalid operations | The misplaced-witness fixture checks that the separate account compacts and prunes and remains readable after reopening the store. The invalid bucket fixture preserves the affected entries while a healthy bucket advances. |
| RIL-I07 Preserve atomicity, uncertainty and exactly-once settlement | Failure injection covers witness, rollup, deletion, expiry and cursor writes with rollback and retry. Historical absence remains coverage loss. Keyed mail replay, eligible expiry and pending partner delivery across restart exercise the settlement guarantees. |

The cumulative regression matrix exercises the writer contracts and the lifecycle invariants together.

| Area | Fixtures and required behavior |
| --- | --- |
| Structural integrity | `RetainedEconomyEvidenceTests` deletes and alters required witnesses, misplaces one on a whole receipt, and stores a daily key or owner ID as a BLOB. Audit reports corruption with the affected operation or projection key. |
| Individual operation integrity | The writer cases in `RetainedEconomyEvidenceTests` change both copies of an event epoch, remove captured holdings, substitute an existing beneficiary and contradict a successful child's revision advance. Controls include writer-produced unchanged and historical pairs. |
| Cross-operation and progression integrity | `ProgressionChainSurvivesBothMaintenanceOrdersAndExpiry` repeats a locally valid reward revision pair or changes a resolved EXP endpoint. The cut returns `Fail` before maintenance, in both maintenance orders and after expiry. `MixedProgressionWitnessesSurviveCompactionPruningAndExpiry` covers other transaction families. `ObservedProgressEpochsCannotGoBackwardsAcrossCommits` changes both copies of an epoch after a real restore and compares the damaged and healthy histories at each transition. |
| Aggregate and projection integrity | `PruningUsesTheSameProjectionContractAsReconciliation` checks the global sink totals `(1, -10, 10)` against owner totals `(2, -11, 11)`, missing or excess projections, and historical residuals. Affected legs remain available, a healthy bucket advances, and a feasible historical residual reports `NotMeasured`. |
| Replay and acknowledgement consistency | `MailRetentionIntegrityTests` checks the same acknowledgement in both maintenance orders. A changed acknowledgement, missing source or proof, or missing legs refuses replay. `ReceiptRetentionTests` checks a compacted reward replay. `ReceiptExpiryTests` covers eligible expiry and source-key boundaries. |
| Retention and historical evidence | `RetainedEconomyEvidenceTests` preserves uncertainty on migration, tests absent or altered evidence, and verifies a cut through an expiry range against the whole range digest. `ReceiptExpiryTests` checks that omitted older evidence produces coverage where the cut genuinely lacks history. |
| Transactional atomicity | `WitnessAndExpirySealAreAtomicAndMissingWitnessesAreCorruption` injects failures at witness and expiry insertion and retries. `LedgerRollupRollsBackWithItsAttestationAndCursor` checks that rollup, attestation, deletion and cursor writes roll back together. |
| Bounded operational continuity | `ReceiptRetentionTests` checks adaptive batch sizing, indexed owner reads and watermark resumption. `MisplacedWitnessLeavesEvidenceIntactAndUnrelatedMaintenanceAdvancesAcrossRestart` checks that another account's maintenance and committed state survive a restart. The checks exercise desktop workloads. |

Run the writer, retention and expiry fixtures from the repository root.

```bash
RO3EMU_NO_CLIENT_DATA=1 dotnet test tests/Ro3Emu.Tests -c Release --filter 'FullyQualifiedName~EconomyTransactionTests|FullyQualifiedName~EconomyEnvelopeTests|FullyQualifiedName~EconomyMixedFamilyTests|FullyQualifiedName~EconomyShopTests|FullyQualifiedName~EconomyRewardTests|FullyQualifiedName~KillEconomyTests|FullyQualifiedName~DungeonTests|FullyQualifiedName~StoryOptionalSandboxTests|FullyQualifiedName~MailRetentionIntegrityTests|FullyQualifiedName~RetainedEconomyEvidenceTests|FullyQualifiedName~ReceiptRetentionTests|FullyQualifiedName~ReceiptExpiryTests'
```

## Daily reset and equipment appraisal evidence

A daily reset moves `progress` and `daily` in one commit with its currency sinks. The frozen reset outcome
binds the hashes of the blobs it writes to the request fingerprint. The reader requires `tasks` and
`wild_afk` revisions exactly when their corresponding hashes are present. Story-disabled resets carry
the original task bytes and revision forward. The rule also validates earlier receipts with the same
outcome format.

Login equipment normalization commits the inventory change and its receipt together before login sync.
Appraisal-only changes have zero-quantity metadata legs with both fingerprints. Splitting an old
equipment stack uses paired inventory relocation legs and retains the original GUID for the first piece.

Older starter grants for items `2010121` and `2550120` predate journaled appraisal. The checker can
account for the original transition from empty metadata to the inferred appraisal marker once per
instance. It requires the retained original starter receipt and its typed item GUID, the original unit
grant at that location, and an exact fingerprint at the first later witness. The witness can be another
ledger entry or the closing snapshot. The comparison exports these matches as
`HistoricalStarterAppraisals`. Quantities, locations and other metadata still go through normal
reconciliation. The comparison leaves the receipts and holdings as stored. A compacted grant or pruned
entry can remove the evidence needed to certify the historical transition.

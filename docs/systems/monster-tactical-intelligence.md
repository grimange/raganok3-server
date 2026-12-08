# Monster Tactical Intelligence foundation

Extend `MonsterService` as the single decision authority for autonomous monsters. Keep `MonsterUnit` and its existing
world lifecycle, and bring action admission, ownership and interruption under that service as each behavior migrates.
The first milestone should consolidate ordinary swing admission for players, tower pets and companions with stock
behavior as the regression baseline. Authored tactical behavior follows after actor actions have explicit owners.

This assessment reads the implementation at `6fd73f89fae99c4a66a9703d391ca398cd1a7233` on `crf/desktop`. **Verified**
describes repository control flow, configuration or tests. **Inferred** identifies reconstructed behavior whose original
server rule is unknown, or a possible interaction deduced from code without a reproduction. **Proposed** describes
future changes. Here, *stock* means RO3Emu's existing behavior under the same profile, data and options. It includes
reconstructed behavior. CRF-authored rules need their own label and explicit enablement.

## Verified execution and ownership

### Loop, spawning, death and retirement

| Responsibility | Current owner and path |
| --- | --- |
| Tick an autonomous monster | Core composition registers `MonsterService` and, in the stock host, `MvpService`. The service-level monster tick records the clock and advances public-line deadlines. The world registers each `MapInstance` on the same `GameLoop`. Its unit pass calls `MonsterUnit.Tick`, which delegates through `Brain` to `MonsterService.Tick(monster, map)` for service-spawned units. [Core composition](../../src/Ro3Emu.Server/Composition/CoreComposition.cs), [world](../../src/Ro3Emu.Server/Maps/World.cs), [monster unit](../../src/Ro3Emu.Server/Maps/MonsterUnit.cs), [monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs) |
| Create and replenish public populations | `SceneService` initializes the public line. `MonsterService` consumes scene spawn groups through `WorldData`, chooses a valid position, assigns UID and spawn generation, registers the unit with the world and invokes `Born`. Line state owns its own population and deadlines. After a grouped death the body is removed and a replacement is scheduled against that group and runtime. The replacement's lifetime is distinct. [Scene service](../../src/Ro3Emu.Server/Game/Core/SceneService.cs), [world data](../../src/Ro3Emu.Server/Maps/WorldData.cs), [monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs) |
| Create singletons and run encounters | `SpawnSingleCoreAsync` goes through the same actor factory and world, with a sentinel group instead of the replenishing field group. MVP, instance and CRF services decide when these actors spawn again or when their encounter ends. An encounter can set phase and damage gates or disable specials in its actor's template. Some structures and escorted units use `MonsterUnit` as a damageable world representation with no autonomous brain. [Monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs), [field MVP](../../src/Ro3Emu.Server/Game/Activities/MvpService.cs), [instance](../../src/Ro3Emu.Server/Game/Dungeon/InstanceService.cs), [CRF dungeon](../../src/Ro3Emu.Server/Game/Dungeon/CrfDungeonService.cs), [CRF encounter](../../src/Ro3Emu.Server/Game/Activities/CrfEncounterService.cs), [territory escort](../../src/Ro3Emu.Server/Game/Territory/TerritoryEscortService.Actors.cs) |
| Commit a rewarded death | Combat owns the lethal transition and its durability. `CommitMonsterDeathAsync`, `BeforeKilled` and `PublishDurableKillAsync` coordinate encounter gates and reward hooks before publishing the accepted kill. `MonsterService.KillAsync` stops movement, clears combat state, ends active specials, publishes death and takes the appropriate corpse path. Public groups use line deadlines, private or event corpses may use a room-lifetime callback, and CRF encounter code has its own cleanup path. [Combat](../../src/Ro3Emu.Server/Game/Combat/CombatService.cs), [rewards](../../src/Ro3Emu.Server/Game/Character/RewardService.cs), [monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs) |
| Remove an actor or retire a runtime | `World.RemoveUnitAsync` removes membership, spatial indexing and AOI before removal hooks clean up dependent state. A removal for room teardown, encounter cleanup or a GM command is distinct from a rewarded kill. Public-line retirement invalidates population work and waits for pending runtime work through the world hooks. Instance code owns private room shutdown. [World](../../src/Ro3Emu.Server/Maps/World.cs), [world hooks](../../src/Ro3Emu.Server/Game/Core/WorldCoreService.cs), [monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs), [instance](../../src/Ro3Emu.Server/Game/Dungeon/InstanceService.cs) |

### Perception, threat and positioning

- **Acquisition.** An idle aggressive monster searches its AOI `Viewers` within its view range, with ordinary acquisition
  staggered across four ticks. Engagement also uses combat visibility, including stealth and flight restrictions, and
  actor-specific exclusions. The target branches give an engaged tower pet priority, then a player, then a companion.
  Companion pursuit can yield to a nearby player. `MayEngage` and the pet and companion predicates are distinct, and
  companion engagement currently has a separate service-side target map. [Monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs),
  [companions](../../src/Ro3Emu.Server/Game/Combat/MonsterService.Companions.cs), [combat visibility](../../src/Ro3Emu.Server/Game/Combat/CombatEffectsService.Stealth.cs)
- **Threat and group aggression.** The player threat table takes damage, qualifying healing and Provoke contributions.
  Challengers must strictly exceed the configured change threshold. Stale or distant entries can expire or decay, and
  replacement selection favors hatred and then distance. A hidden current target can be held for a bounded wait or
  replaced by a visible hater or a pet. `SetTarget` resets target-dependent positioning state and dispatches lock and
  hatred updates. Group help searches nearby eligible idle allies and suppresses recursive calls. The optional RO1-style
  aggression rule is already an inferred opt-in. [Hatred](../../src/Ro3Emu.Server/Game/Combat/MonsterService.Hatred.cs),
  [monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs), [RO1 aggression](../../src/Ro3Emu.Server/Game/Combat/MonsterService.Ro1Aggression.cs)
- **Movement.** The actor owns the movement segment. The service updates position and spatial membership as it ticks,
  applies walk controls and uses ground and navigation checks. Player and tower-pet pursuits check line of fire for
  mobile attackers, can detour around obstacles, and repath on a cadence. Detours have a node budget and per-monster
  backoff. Configured surround assigns player-relative ring slots and gives due swings precedence over shifting slots.
  Companion pursuit uses direct approach segments and omits the line-of-fire and detour checks. [Monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs),
  [surround](../../src/Ro3Emu.Server/Game/Combat/MonsterService.Surround.cs), [navigation](../../src/Ro3Emu.Server/Maps/NavGrid.cs)
- **Disengagement.** Ordinary leash or target loss clears combat, then returns home and applies configured reset behavior.
  Scripted marchers instead resume their route. March has its own routed waypoints, bounded retries, limited cache and
  explicit halt controls for scenarios such as siege. Home return carries reset semantics, including conditional heal.
  A future tactical retreat would need to retain combat and threat explicitly. [Monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs),
  [march](../../src/Ro3Emu.Server/Game/Combat/MonsterService.March.cs), [existing leash and surround notes](monster-ai.md)

### Action authorities and extension points

| Path | Decision, commitment and execution |
| --- | --- |
| Ordinary attack | `MonsterService` supplies pursuit, due-time and swing admission inside its target branches. `Swing` consumes the next interval before the downstream combat gate. `CombatService` applies the player strike and uses skill action/hit timing. `PetCombatService` executes attacks on tower pets or companions with their own validation. The player delayed hit revalidates the captured victim and lifetime, source, reach with tolerance and combat conditions. It does not require that victim to remain the threat winner. [Monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs), [combat](../../src/Ro3Emu.Server/Game/Combat/CombatService.cs), [tower pets](../../src/Ro3Emu.Server/Game/Combat/PetCombatService.TowerPets.cs), [companions](../../src/Ro3Emu.Server/Game/Combat/PetCombatService.Companions.cs) |
| Generic monster specials | Resolved `BossSkillSets` supplies books for qualifying monsters. `TryBossSkill` considers phase openers, cooldown, range and time since use. `MonsterService` starts a cast, sets busy time and tracks a cast serial/session. `CombatEffectsService` owns warnings, timed impacts, damage and direct skill displacement. Delayed generic effects recheck the cast runtime. Death and reset can interrupt a live cast. The removal hook cleans up with interruption publication disabled. [Scheduler](../../src/Ro3Emu.Server/Game/Combat/MonsterService.BossSkills.cs), [books](../../src/Ro3Emu.Server/Game/Combat/BossSkillSets.cs), [effects](../../src/Ro3Emu.Server/Game/Combat/CombatEffectsService.BossSkills.cs) |
| Field MVP | `MvpService` owns event spawn, summons and activity effects. `SpecialsOwnedByMvp` excludes generic scheduling for that actor on the map tick. The activity tick tries its native plan and may fall back to the generic scheduler. Native plans keep their own readiness and next-cast timers and can advance the generic special gap. A native plan does not acquire the generic cast serial or set `BusyUntilMs`. [MVP activity](../../src/Ro3Emu.Server/Game/Activities/MvpService.cs), [MVP skills](../../src/Ro3Emu.Server/Game/Activities/MvpService.Skills.cs), [generic scheduler](../../src/Ro3Emu.Server/Game/Combat/MonsterService.BossSkills.cs) |
| Dungeon and raid scripts | `DungeonService` starts `RaidTrialsService` on an attempt. Scheduled mechanics own room timing, actors, player checks, hazards and phase gates. Some call `CastBossSkillNow`. Others publish their own effects, move actors or set busy holds for the boss (`Compose`, `Shelter`, reaction paths). Existing room-current checks protect attempt callbacks. The GM forced-cast entry point exercises the forced path separately from ordinary scheduling. [Dungeon](../../src/Ro3Emu.Server/Game/Dungeon/DungeonService.cs), [raid dispatch](../../src/Ro3Emu.Server/Game/Dungeon/RaidTrialsService.RaidTrials.cs), [compose](../../src/Ro3Emu.Server/Game/Dungeon/RaidTrialsService.Compose.cs), [shelter](../../src/Ro3Emu.Server/Game/Dungeon/RaidTrialsService.Shelter.cs), [GM combat](../../src/Ro3Emu.Server/Game/Core/GmCommands.Combat.cs) |

The existing extension surfaces include typed `NPCConfig`, `AIConfig` and `SkillConfig` views, template/build-time
specialization, boss books, movement and target hooks, and encounter-owned phase and gate state. These already support
variation by NPC, reactive effects, proximity coordination and navigated positioning. Runtime actor state mostly lives
on `MonsterUnit` (threat, targets, timers, movement, boss cast). Population and slot occupancy are service-owned runtime
indexes. MVP and dungeon state own legitimate activity concerns alongside some overlapping actor timers. New rules about
original behavior need a client field, symbol or message reference, or an explicit inferred label.
[NPCConfig](../../src/Ro3Emu.Server/Data/Config/Tables/NPCConfig.cs), [AIConfig](../../src/Ro3Emu.Server/Data/Config/Tables/AIConfig.cs),
[SkillConfig](../../src/Ro3Emu.Server/Data/Config/Tables/SkillConfig.cs), [unit state](../../src/Ro3Emu.Server/Maps/MonsterUnit.cs)

### Cost and client contract

`MapInstance` snapshots units for iteration and slows an empty resting map to one pass per second. An unseen resting
monster on an active map takes a cheap path, while movement, fights, scripted routes and timers can keep units active.
Acquisition stagger, chase cadence, spatial group calls and bounded pathfinding already limit work. Some work still
scales with crowd size, including viewer scans, heal-threat iteration over the runtime and sorting threat candidates.
The existing runtime budget documents describe the baseline and measurement discipline. This assessment supplies no MTI
benchmark. [World tick](../../src/Ro3Emu.Server/Maps/World.cs), [monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs),
[hatred](../../src/Ro3Emu.Server/Game/Combat/MonsterService.Hatred.cs), [runtime execution budget](runtime-execution-budget.md)

The server publishes actor state via AOI `31037`, movement `31081` and facing `31014`, combat state and target messages
`31050`–`31052`, HP/attribute and base changes including `31048` and `31049`, and skill messages including cast `31102`,
hit `31101`, interruption `31103` and skill movement `31112`. Generic boss cooldowns use `31125`–`31127`. A new viewer
receives a base and current movement snapshot through the same world path. Existing executors own show IDs, warnings,
hit timing, cooldown publication and cast-session correlation. Those contracts constrain new decisions, especially casts
whose telegraph, displacement and hit must agree. [AOI sink](../../src/Ro3Emu.Server/Maps/GameAoiSink.cs),
[world core](../../src/Ro3Emu.Server/Game/Core/WorldCoreService.cs), [combat](../../src/Ro3Emu.Server/Game/Combat/CombatService.cs),
[skill protocol](../../src/Ro3Emu.Server/Game/Combat/SkillCastingService.Protocol.cs)

## Evidence boundaries and architectural gaps

| Verified source finding | Implication or inferred risk |
| --- | --- |
| Player, tower-pet and companion branches independently handle chase, range, stopping and attack dispatch. Target and phase are represented by combinations of references, flags and timers. Some activity resets assign fields directly. | A new behavior could retain a stale target-dependent slot or delayed commitment if it bypasses the normal transition. Unify the transition entry points while keeping target-specific visibility and impact rules. There is no demonstrated stale-slot defect in this assessment. [Monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs), [companions](../../src/Ro3Emu.Server/Game/Combat/MonsterService.Companions.cs), [training](../../src/Ro3Emu.Server/Game/Dungeon/TrainingService.cs) |
| Normal attacks use interval and animation timing, generic specials use a busy time and cast serial, and native MVP skills use separately scheduled plans. Some encounter scripts can set and later shorten the same busy deadline. | Source permits overlaps without a common precedence rule. A scalar release has no owner identity to prove it is releasing its own hold. Characterize existing accepted overlaps and cleanup before replacing those writes. This is an inferred collision risk, not a reproduced encounter defect. [Generic scheduler](../../src/Ro3Emu.Server/Game/Combat/MonsterService.BossSkills.cs), [MVP skills](../../src/Ro3Emu.Server/Game/Activities/MvpService.Skills.cs), [compose](../../src/Ro3Emu.Server/Game/Dungeon/RaidTrialsService.Compose.cs) |
| Delayed hits and effects validate their own source and target conditions. A generic cast serial, raid attempt identity and ordinary target lifetime check serve different scopes. | Use an actor action identity for work that belongs to a committed actor action. Keep attempt identity on room hazards so a threat switch or separate action cannot cancel the encounter. Characterize ordinary versus scripted impact timing before changing it. [Combat](../../src/Ro3Emu.Server/Game/Combat/CombatService.cs), [boss effects](../../src/Ro3Emu.Server/Game/Combat/CombatEffectsService.BossSkills.cs), [raid dispatch](../../src/Ro3Emu.Server/Game/Dungeon/RaidTrialsService.RaidTrials.cs) |
| The only general group behavior traced is proximity assist and spatial slot spacing. Normal skill choice is primarily a basic attack, with richer selection in boss logic and per-encounter plans. | MTI still needs contextual legality and preference, positioning tied to an action, bounded ally coordination, morale decisions, and counterplay that the existing client can represent. A failed route home and a deliberate combat retreat must have distinct consequences. [Monster service](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs), [surround](../../src/Ro3Emu.Server/Game/Combat/MonsterService.Surround.cs), [generic scheduler](../../src/Ro3Emu.Server/Game/Combat/MonsterService.BossSkills.cs) |

Client data and presentation establish such facts as skill timing fields, configured leash values, surround flags,
ability shows and protocol contracts. They cannot establish the original server's ordering or scoring. Existing
implementation choices such as ring slot assignment, threat decay details, path cadence, return heuristics and boss
selection remain subject to their inferred labels. Stock regression fixes RO3Emu's behavior as it exists today. Any
intentional correction or change needs its own evidence and acceptance. [Existing monster AI evidence](monster-ai.md),
[boss skill books](../../src/Ro3Emu.Server/Game/Combat/BossSkillSets.cs)

## Proposed architecture

**Keep one actor decision point.** Extend the existing `MonsterService` tick and its action entry points on `GameLoop`.
Use short methods for target evaluation, positioning and selecting from legal actions. Run only the capabilities enabled
for the actor's resolved template and encounter. Reuse typed config views, threat queries, nav and surround reservations,
boss books, buffs, existing executors and lifecycle hooks. Start with ordinary code and a small typed profile if and when
authored choices need configuration. Default to stock, validate enabled profiles and row references at load time, and
gate authored capability selection to the desktop CRF profile. No new graph, script language, planner loop or global scan
is needed for the proposed progression.

**Put actor commitments on the actor.** Keep threat, movement and authoritative action state on the instance's
`MonsterUnit`, with host-owned indexes for queries and occupancy. When target handling is consolidated, keep one canonical
engaged target representation and implement the existing target priority and validity on top of it. Threat remains the
source for player hatred and Provoke. A snapshotted cast victim, aim point or ally is an input to a committed action. It
does not become a new threat winner. Keep encounter phases and hazard lifetimes in their activity services.

**Centralize starting and releasing actor actions.** The same game-loop entry point should admit tick decisions,
encounter actor requests and intentional GM overrides. Give delayed work belonging to an actor commitment an identity
scoped to the actor lifetime and map. Resolve mutually exclusive movement, attacks, casts and holds explicitly. An
accepted action owns the resources it consumes until completion or an allowed interruption. Preserve characterized stock
overlaps and separate cooldown consumption from the busy period. An expired or canceled action can release only its own
hold. Stock input order and current target-specific admission rules remain in force until an explicitly approved change.

For authored actions, validate actor and attempt lifetime first. Respect a committed action or encounter hold until it
finishes or accepts a permitted interrupt. At a free decision point, prefer the eligible phase action, then the legal
tactical action, then the ordinary swing or movement fallback. Displacement that the accepted cast owns goes through
its existing executor. Give hard movement or combat controls precedence over starting the action they forbid, and make
an authorized GM override an explicit policy. Apply these priorities only where the behavior is authored or stock
characterization has established the same order.

**Make invalidation and impact policy explicit.** Actor death, removal and runtime retirement invalidate pending actor
actions. Target death or departure invalidates a victim-bound hit according to its existing lease and validation rules.
A threat switch alone need not cancel a valid snapshotted swing. A ground cast can keep its aim and evaluate occupants at
impact. Controls apply to what they forbid, such as a root for walking, and an interruptible cast has a single completion
or interruption outcome. Apply existing timing, visibility, reach and impact adapters. Preserve the durable kill boundary
and route persistent effects through the existing commit path. The activity remains free to advance a room hazard even
when one actor action is interrupted.

**Use bounded decisions for authored tactics.** Start with stable priorities among legal choices, distance bands and
existing skill cooldowns. Introduce scoring only when two real capabilities need to compare tradeoffs. Use a stable tie
break and change thresholds or cooldowns to prevent oscillation. Reuse the spatial index for capped local ally queries
and tick them only when due. Require a distinct, observable response for an authored action such as stepping outside an
existing warning area before the hit. Use the stock leash as a hard boundary and keep an authored retreat inside combat
unless stock disengagement actually occurs.

| Alternative | Assessment |
| --- | --- |
| Keep independent tactics or encounter controllers ticking alongside the stock brain | Each path would need to recreate decision timing and coordinate writable movement, target and busy state. The existing MVP split already shows the actor ownership problem this would amplify. |
| Make configurable boss books the entire AI | Books provide useful legal skill rows and phase ordering. They lack lifecycle, non-boss target rules, ordinary movement and action arbitration. Keep them as a source of choices under the same decision point. |
| Move monster thinking wholesale into a new executor, graph or global scheduler | The current per-map brain already provides AOI dormancy, lifecycle and bounded movement. A replacement would add new scheduling and parity risk before the authored use cases justify it. |
| Extend the monster tick and migrate actor action entry points incrementally | Keeps stock traceability and exploits existing lifetime, threat and movement rules. The migration cost is characterizing which existing overlaps are intentional and moving each writer when its replacement appears. |

## Proposed migration and acceptance

1. **Unify ordinary swing admission.** Trace and characterize the player, tower-pet and companion
   branches on invented fixture data. Route normal attack start and cadence through one `MonsterService` admission and
   dispatch path. Keep the existing executors and their hit validation. Within the same change, remove superseded
   per-target start or cadence writes. Preserve valid captured hits and apply the ordinary swing lifetime correction
   defined below. Leave movement, boss/raid admission and gameplay content outside this milestone.
2. **Migrate actor specials and holds using the same entry point.** Introduce the minimum action identity and ownership
   needed for the generic boss cast, then migrate field MVP actor actions and raid actor actions/holds separately. Verify
   each migration with phase, timing, release, interruption, death, summon cleanup and room/current-runtime tests. Each
   migrated action's old start or scalar writer is retired in the same change. Keep native activity-owned hazards and
   phase clocks. Retire the old MVP selector exclusion only when its priority and generic fallback are represented in
   the shared decision path. Verify deliberate GM overrides through explicit policy at that same entry point.
3. **Prove one authored species capability.** Use one CRF-selected species and an existing, client-visible skill. For
   example, let it reposition to use a warned area skill and offer an escape during the warning. Verify choice and
   timing are reproducible on an invented fixture, players can avoid the impact with the intended response, a blocked
   route falls back within budget, removal cancels actor-owned work, and the same template with CRF disabled follows
   stock. Qualify warning, hit, displacement where used and a late AOI entry on a local stock-client desktop session.
4. **Add cooperation and morale only when authored encounters use them.** Reuse proximity and slots for bounded ally
   assistance and positioning preferences, then add a small actor-owned morale decision for authored retreat and regroup.
   Verify isolated allies, unavailable slots, blocked routes, leashes and same-tick peer changes. Require a stable fallback
   and verify the retreat does not grant the stock reset heal or rewards before a legitimate disengage or death.

Before selecting authored content, compare matched stock and candidate desktop runs using the repository's runtime-budget
method. Include empty and crowded public lines, active combat, obstructed navigation and multiple boss/attempt actors.
Record p95/p99 tick time, allocation, spatial candidate and path search work, and outstanding scheduled work. Enforce the
existing applicable budgets and keep candidate or navigation work capped for each due decision, with a cheap resting path.
Run stock and authored scenarios in independent host state. Revert a parity regression by reverting its scoped migration.
Disable authored profile entries to return to stock through the same decision system. Do not retain a runtime toggle
between two implementations of the same migrated action. [Runtime execution budget](runtime-execution-budget.md),
[regression test guide](../guide/testing.md)

### Recommended first implementation milestone

**Verified stock lifetime behavior.** A synthetic game-loop probe engaged a player, advanced 400 ms until a normal
swing with a two-second impact delay was pending, and removed the living monster while the victim stayed in the same
runtime. Advancing another 2.1 seconds yielded a positive-damage `SkillHitInfo` (`31101`) from the removed source.
Killing the source at the same point suppressed the hit. The ordinary player callback and its damage-commit guard
check death and the victim lease and omit source removal. The tower-pet and companion callbacks also omit that source
check in the assessed code. Their removal outcomes require separate map-tick characterization.
[World membership](../../src/Ro3Emu.Server/Maps/World.cs) ·
[Player executor](../../src/Ro3Emu.Server/Game/Combat/CombatService.cs) ·
[Tower-pet executor](../../src/Ro3Emu.Server/Game/Combat/PetCombatService.TowerPets.cs) ·
[Companion executor](../../src/Ro3Emu.Server/Game/Combat/PetCombatService.Companions.cs)

**Proposed acceptance.** Run the same deterministic map-tick scenarios before and after migration for players, tower
pets and companions. For a valid action, compare initial and recurring cadence, start and hit timing, stopping, facing,
publication order and interval consumption when an executor refuses a swing. Characterize range, line of fire, hidden
targets and controls by target kind. Preserve a valid captured hit across a threat switch and preserve overlapping valid
impacts when the stock timing permits them. A single actor can start at most one ordinary swing per due window.

CRF-27 expressly requires stale callbacks to be harmless. Cancellation across invalid action lifetimes is the intentional
stock behavior change authorized by that requirement. Replay the removal probe with the same timing and require the
candidate to drain the callback with no damage or hit message. Keep the stock no-hit death result. Exercise source and
victim removal and replacement, including removal and re-add of the same unit, and runtime retirement for the applicable
target paths. Check the effect boundary after any suspension. An old callback must leave the replacement and unrelated
valid actions untouched. Use a separate host to verify isolation.

Keep the same effect adapters and retire per-target admission and cadence writers in the same change. Reward, respawn,
boss, MVP, raid and siege regression paths remain gates. Record parity checks, invalid-lifetime outcomes and matched
baseline and candidate measurements against the applicable runtime execution budgets.

### Ordinary swing ownership

On a map tick, `Fight`, `FightPet` and `FightsCompanion` retain their target selection, reach, line-of-fire,
positioning and chase rules. In-reach branches converge on `MonsterService.AdmitOrdinarySwing`. It stops movement,
checks the existing cast hold and due time, spends one cadence interval, sets facing and dispatches to the target's
existing combat executor. `PrimeOrdinarySwing` retains the inferred first-swing delay on each target's existing
engagement transition. Cadence advances on admission, including when the executor declines the swing. The player
surround logic reads the due time to decide whether to move. The existing special-cast code still owns its holds.
[Ordinary admission](../../src/Ro3Emu.Server/Game/Combat/MonsterService.cs) ·
[Companion targeting](../../src/Ro3Emu.Server/Game/Combat/MonsterService.Companions.cs)

The executor captures the source's world membership and the target lifetime when it starts the timeline. Player
identity uses the role, attachment and scene generation. Unit victims use world membership, and tower pets also
require the same loaded, unsettled attempt. World membership includes a generation incremented on insertion,
so removing and re-adding the same object invalidates an old capture. The timer remains in the starting map
runtime and retains its own timeline session ID. A valid impact can overlap a later swing or hit its original
victim after a threat change. The executors keep their existing impact checks and recheck lifetime before modifying
HP after asynchronous work. Ordinary player and tower-pet hits commit HP and finite shield changes before
publishing those changes. Automatic lethal protection commits recovery with the spent charge. Timed protection
commits the offer, cooldown and held HP together. An ordinary lethal hit removes death-cleared buffs with the
committed HP transition. The scene owns cleanup on exit. Death presentation checks the captured victim through
skill and buff notices, life status, revive information and ordered hooks. An already committed resurrection
keeps its restored HP and SP. Its combat notices and any in-map reposition apply within the captured scene.

Ordinary timelines and hit broadcasts recheck both actors. Each guarded world broadcast captures recipient
attachments, loaded scene generations and channels before its first send. At each send it uses the current
AOI membership, and ownership-deferred sends repeat the check when released. Player HP and staged buff
updates follow the victim lifetime. Reactions and ordered taken hooks check both actors between handlers.
[World membership](../../src/Ro3Emu.Server/Maps/WorldUnit.cs) ·
[Player executor](../../src/Ro3Emu.Server/Game/Combat/CombatService.cs) ·
[Tower-pet executor](../../src/Ro3Emu.Server/Game/Combat/PetCombatService.TowerPets.cs) ·
[Companion executor](../../src/Ro3Emu.Server/Game/Combat/PetCombatService.Companions.cs)

The invented-fixture map-tick tests compare cadence, moving holds, hit range, threat switches and overlapping impacts
with stock. They also cover stale lifetimes and compare HP and protocol results after delayed callbacks. The structural
guards constrain executor dispatch and cadence writes to their existing owners. Review the pinned desktop runs on the
CRF-27 ticket for workload and runtime-budget results. [Map-tick regressions](../../tests/Ro3Emu.Tests/OrdinaryMonsterSwingTests.cs) ·
[Ownership guards](../../tests/Ro3Emu.Tests/CodeShapeTests.cs)

### Existing regression anchors

| Area | Existing evidence to carry forward |
| --- | --- |
| Threat, control, return and positioning | [Monster threat](../../tests/Ro3Emu.Tests/MonsterThreatTests.cs), [control](../../tests/Ro3Emu.Tests/MonsterControlTests.cs), [leash](../../tests/Ro3Emu.Tests/MonsterLeashTests.cs), [surround](../../tests/Ro3Emu.Tests/MonsterSurroundTests.cs), [RO1 aggression](../../tests/Ro3Emu.Tests/Ro1AggressiveMonstersTests.cs) and [dormancy](../../tests/Ro3Emu.Tests/MonsterDormancyTests.cs). |
| Population and settlement | [Map line spawning](../../tests/Ro3Emu.Tests/MapLineSpawnTests.cs) covers public line separation, retirement, private ownership and home-point respawn with client data. [Kill reward state](../../tests/Ro3Emu.Tests/KillRewardStateTests.cs) covers settlement and failure handling. |
| Target adapters | [Tower pet combat](../../tests/Ro3Emu.Tests/TowerPetCombatTests.cs) covers the pet path. [Dungeon companions](../../tests/Ro3Emu.Tests/DungeonTests.Companions.cs) covers player preemption and companion engagement with client data. |
| Specials and encounters | [Boss scheduler](../../tests/Ro3Emu.Tests/BossSkillSchedulerTests.cs) for cadence, phases and lifecycle, [boss books](../../tests/Ro3Emu.Tests/BossSkillSetsTests.cs) for data resolution, [MVP plan tests](../../tests/Ro3Emu.Tests/MvpBossSkillsTests.cs) for native plan data and scoring, [MVP integration](../../tests/Ro3Emu.Tests/MapTests.MvpSkills.cs) for client-data effects, and [raid trials](../../tests/Ro3Emu.Tests/RaidTrialTests.cs) and [siege](../../tests/Ro3Emu.Tests/SiegeTests.cs) for scripted encounter behavior. |
| Additional coverage needed for MTI | Add synthetic tests for three-target ordinary action parity, delayed action invalidation across lifetimes, simultaneous requests and stale hold release as those paths migrate. Keep client-dependent content tests for real books, shows and encounter data. A synthetic run cannot establish retail parity, client visuals or production load. |

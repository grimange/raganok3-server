# Story-Optional Sandbox

CRF-3 adds a local profile that supports new characters, movement, travel, basic combat, ordinary experience
and loot, and the bag without original quest progression. The standard realm remains the default when
`Ro3Emu:StoryOptionalSpawnScene` is zero.

## Start an isolated desktop host

Install the SDK pinned in [global.json](../../global.json) and the .NET and ASP.NET Core 10 runtimes.
Set `CRF_CATALOGUE` to the absolute path of the read-only game-data export and `CRF_STATE` to a separate
absolute path for disposable server state. Set `CRF_SPAWN` to an enterable city, field or cave in that catalogue
with a scene-editor born point on the nav grid. A scene with a `DungeonConfig` row requires private admission
and cannot serve as the spawn or an ordinary travel destination. The catalogue must also contain the Novice
normal attack and the client-known `FirstTask` row. Use dedicated local identities and three available loopback ports.

```sh
dotnet run --project src/Ro3Emu.Server -c Release --no-launch-profile -- \
  --Ro3Emu:StoryOptionalSpawnScene="$CRF_SPAWN" \
  --Ro3Emu:GameDataDir="$CRF_CATALOGUE" --Ro3Emu:DataDir="$CRF_STATE" \
  --Ro3Emu:BindAddress=127.0.0.1 --Ro3Emu:PublicHost=127.0.0.1 \
  --Ro3Emu:HttpPort=15380 --Ro3Emu:MicroGatePort=22000 --Ro3Emu:GameGatePort=34100 \
  --Ro3Emu:OpenContent:Enabled=false --Ro3Emu:GmOpenWhenEmpty=false
```

The state and catalogue directories must be disjoint. Use physical directories with link-free ancestors
and contents. Startup checks both trees for symbolic links and reparse points before it creates state.
The first launch requires an empty state directory. The server creates a profile marker and subsequent
launches reuse that directory and its dedicated database and keys. A standard host refuses a sandbox-marked
directory. The profile binds and advertises the configured IPv4 loopback addresses and disables voice
listeners, external update checks, Discord feedback forwarding, in-process bots, and HTTP GM and gift
redemption endpoints. The GM account list must be empty. The panel is off by default. The opt-in
[SCE Beta configuration](sce-beta.md#start-the-managed-desktop) enables a dedicated loopback panel
for content authoring and inspection.

## Gameplay admission and task state

- **Capabilities.** The CRF profile opens Skills (10), Bag (26 and the item view 2601), and Map (57) in
  function sync. The game gate admits the corresponding combat, skill loadout, bag sort, and map requests,
  along with login, movement, settings and guide reports. The micro gate admits login and session calls.
  Generic NPC requests can use world portals and Kafra travel to ordinary maps. The profile excludes
  original story dialogue and triggers, scripted jumps, equipment decomposition, dungeons, and activities.
- **Original tasks.** Fresh roles keep an empty task dataset in storage. Existing task and task-runtime
  records are loaded and preserved across online and offline daily and weekly resets. Quest enrollment,
  progress, settlement, quest-dependent drops, tutorial quest callbacks, and original dungeon or activity
  task mirrors are suppressed at their server entry points.
- **Daily rewards and recovery.** The shared day and week advance, and the ending day’s liveness balance
  resets. Original activity counters, ring selection, claims and compensation already owed stay in storage.
  Login and rollover cannot turn them into mail or new quests. Startup, role selection and scheduled work
  also leave disabled content dormant, including pending dungeon auctions and frozen battle awards.
- **Wire datasets.** 5027 carries known delivered history without follow flags. When the task map is empty,
  it uses an inactive `FirstTask` entry with zero target counters and a zero completion-count entry so the
  client can parse both maps. Those placeholders exist only in the wire dataset. 5055 uses the standard guide
  dataset and preserves recorded guides. 5056 contains the admitted function set.

## Activation and ownership matrix

Constructing an original service can subscribe it to monster deaths, scene entry or clock changes.
`ServerHost` therefore chooses the profile before registering gameplay services. The standard host
installs the original feature modules. The desktop's owners, tickers and event connections are
listed in `SandboxComposition`. Both hosts use the same game loop, role reservations, persistence,
world and AOI publisher. A shared service that reads a historical record can have different
authority to project, update or settle that record.

| Activation path | Enabled in CRF | Disabled in CRF and point of enforcement | Regression evidence |
|---|---|---|---|
| Host construction and startup recovery | Local gates, shared storage, session ownership, public server-open date | Original gameplay modules and startup initializers are absent. Auction storage can be inspected, while the dungeon auction recovery worker has no registration. The public clock does not load original season history. | Seed an unfinished auction and season history, restart both profiles and inspect the stored and recovered state. |
| Role selection, movement and logout | Role, stats, inventory, skills, guides, task history, public world, position and settings | Only the registered lifecycle participants run. Selection cannot recover frozen battle awards, guild/dungeon sessions, pets, or Bonus Time. Typed AFK settings have no clock owner. | Inspect the sandbox lifecycle roster, enter with saved claims and AFK time, send a settings update, relog and compare the records. |
| Scene selection and transitions | Public city, field or cave with navigation, Kafra and portal travel | Scene admission rejects private, dungeon and other unsupported destinations. A saved unsupported scene returns to the configured spawn. | Verify startup refusals, Kafra responses, scene handoff and recovery from a saved activity map. |
| World population and AOI | Players, travel NPCs, and ordinary normal or elite monsters with their configured combat buffs | Gathering has no scene subscriber or refresh ticker. The shared map loader excludes original static and point NPCs. The monster template owner admits ordinary monster subtypes before spawning or respawning. | Inspect live world units and decode 31037 on entry, travel, relog and restart. Standard publishes the gathering point, generic NPC, boss and special monster. Both profiles publish Kafra, the portal and the ordinary monster with its configured combat effect. |
| Combat, rewards and subscriptions | Ordinary attacks, shared combat effects, field XP and loot, bag operations and skill loadouts | Original feature constructors and event wiring are absent. Quest, MVP, companion, AFK and activity owners cannot attach riders to an ordinary kill. Shared monster birth buffs are wired by combat. | Kill a field monster on each profile and verify ordinary XP and loot. Check sandbox task bytes and progress after restart. |
| Timers, heartbeat, day and week | Shared deadlines, combat, day/week clocks, position and settings flushes | Only the explicit desktop tickers run. Daily rollover advances the shared epoch, retaining original quest and activity rows, ring selection and debt. No original payout, mail, AFK charge or season tick runs. | Advance the clock online and offline across reset boundaries with ending liveness, debt and saved AFK time. Check storage and mail against standard. |
| Protocol and projections | Session, movement, allowed skills and bag, guide reports, task/function wire projections | Game and micro gates enforce the profile. Shared cast, revive, guide and NPC messages route to their ordinary owners. Original interceptors, dialogue, decomposition, activity claims and GM/gift endpoints are excluded. | Send admitted and closed messages on loopback, inspect 5027/5055/5056 and compare standard enrollment and gates. |
| Persistent combat effects | Effects earned during sandbox play that satisfy shared logout rules | Legacy offline buffs lack a granting-feature identity. The sandbox preserves that field, restores only its own checkpoint and merges new effects at logout. Standard retains its original restore path. | Seed a legacy timed effect, grant a new one in play, restart and compare active effects and original stored data. |

### Operations inside shared services

| Operation and trigger | Sandbox owner and observable effect | Standard owner or exclusion |
|---|---|---|
| First eligible selection | `CharacterService.FinishLoadAsync` commits the starter kit, currency and marker together. Later selections preserve it. | Same kit. The next ordered load step belongs to `StandardCharacterRecovery`, which exchanges historical Battle Pass vouchers for rolled cards and records the conversion. Only standard registers that step and the original award resolver. |
| Load existing gear, plans and bag | Character and inventory services split legacy equipment stacks into individual instances, retain the quantity and existing attributes, fill missing ordinary appraisal/affixes, repair pack placement, and remove ineligible gear from the worn set and plan. | Same integrity rules. Only standard can initialize a missing historical time-bound expiry. Desktop preserves the old timestamp. |
| Login or rank change with historical Job EXP debt | The desktop omits both the login settlement and the rank-change callback. Existing marker bytes survive, and a missing marker stays missing. | `StandardCharacterRecovery` computes or settles debt using the existing award keys and markers. Stored Job EXP has no per-grant provenance. Neither profile needs to infer which part of an old balance was earned to award today's kill. |
| Gain Base and Job EXP | `CharacterService.ApplyExp` stages ordinary progression and caps Base EXP. Earned Job EXP follows its own rank rules. Historical Astral level and EXP pass through the transaction intact. | `ParagonService` alone supplies the conversion from the old Astral pair and Base overflow to the new pair. The result commits in the original reward transaction. |
| Field kill, loot and post-commit notifications | `RewardService` stages ordinary drops and XP, with ordinary level, field and party factors when applicable. Inventory, progress and the kill receipt commit together. Notifications follow that commit. | Standard wires pass-enhanced drops, quest-drop eligibility, Valhalla auto-battle EXP and Bonus Time. Card first-sight and auto-decomposition have no desktop callback. |
| Compute attack, defense, HP and other combat properties | `CharacterStatsService` includes ordinary worn attributes, rolled affixes, career attributes, ordinary passives, buffs and the shared stat calculation. | Only standard registers `IEquipmentFeatureStats` for enchants, stunts, socketed cards, strengthen/refine bonuses and Soul Echo. `ICombatRestraints` owns Job Resonance stats and the original PvP counters. Saved equipment fields survive desktop stat refresh. Card-granted skills require the standard card producer. |
| Skill selection and loadout edits | `SkillService` reconciles ordinary career skills and persists plan switches, names, validated allocations and queues. The paired protocol test reloads the selected plan after restart and compares the stored bytes before and after refusals for an unknown group. Learn notifications can refresh career capacity. | Pet/mount wheel entries and card-granted skills require their respective original providers. The desktop has no progression route for these features. |
| Arrange inventory | `BagSortAdmission` admits only `PackType.Item`. The sort may change basic-bag sort indices. Every other pack value returns `FeatureUnavailable` with the requested subtype before staging any change. | Standard retains its existing pack selection. The desktop gate also excludes item-use, decomposition, cart transfer and feature-specific requests. |
| Warm reconnect and role switch | Gate rebind restores the attached session and replays the scene. Switch uses the ordinary leave/selection lifecycle. | The standard all-assets follow-up (1023) lies outside desktop protocol admission and returns `FeatureUnavailable`. The standard host serves the replay. |

The desktop protocol has 26 game requests. Thirteen cover heartbeat, role creation/selection/switch/logout, SDK and
main-UI reports, scene acknowledgement, settings, walking, facing and the two guide reports. Four handle cast, lock,
interrupt and revive. Four handle skill plans and queues. One handles qualified bag sorting. Four handle teleport,
NPC interaction and map lines. Micro admission comprises `verifySdk`, `getRoleInfo`, gate `bind`, `unbind`,
`refreshAuth` and cluster recommendation. The protocol regression enumerates server message constants and micro pairs.

The lifecycle snapshot names all 12 desktop owners and their ordered contributions: four load steps, ten login steps,
three move steps and seven leave steps. The hook snapshot names the subscribers to the exposed gameplay hooks on
the registered services, including those with zero subscribers. The fixed 14 tickers are supplemented by public
map instances and their rebalancer. Startup recovery, dynamic world population, queued rewards, deferred saves
and presentation are covered by the activation matrix above.

When adding an operation, identify its producer and the fields, actors, receipts or packets it can change. A new
producer inside a shared service requires the same ownership review as a newly registered module. The source checks
cover the reviewed character-load calls, progression writes, original recovery methods and feature bindings. The
profile tests pin lifecycle and hook order and exercise durable effects on independently seeded hosts.

## Reproduce the server qualification

```sh
dotnet test tests/Ro3Emu.Tests -c Release --filter 'FullyQualifiedName~StoryOptionalSandboxTests'
```

The tests use invented catalogue data, dedicated temporary state and real loopback protocol connections.
They compare the sandbox and standard profiles on separate databases. Visual behavior and compatibility
with the reconstructed client are tracked separately in CRF-2 and Phase 2.

For a disposable whole-history ledger run, append these options when starting the isolated host and keep
them set on restart.

```text
--Ro3Emu:ReceiptRetention:Days=0 --Ro3Emu:ReceiptRetention:MailDays=0
--Ro3Emu:ReceiptRetention:LedgerDays=0 --Ro3Emu:ReceiptRetention:ExpireDays=0
```

With `CRF_DATABASE` set to the isolated SQLite database path, take an opening snapshot after host startup
and before creating roles. Use the same database and catalogue for the final comparison.

```sh
dotnet run --project tools/EconomyProbe -c Release -- snapshot \
  "$CRF_DATABASE" "$CRF_CATALOGUE" auto "$CRF_STATE/ledger-opening"
dotnet run --project tools/EconomyProbe -c Release -- compare \
  "$CRF_DATABASE" "$CRF_CATALOGUE" auto "$CRF_STATE/ledger-opening.json" "$CRF_STATE/ledger-final"
```

Check the report for complete history, zero asset and location residuals, and fingerprint or schema
errors. `NotMeasured` reports declared coverage limits. The applicable ledger checks and the report of
historical appraisal matches remain available in the JSON artifact.

# CRF content packs

The story-optional desktop host can load a catalogue of external JSON packs at startup. Packs place NPCs and groups of ordinary monsters in existing, enterable public scenes. The active catalogue can also define concurrent solo quests, chains and repeatable hunts. The game catalogue provides scene navigation, NPC presentation, monster combat templates and reward items. Authored definitions and identities belong to CRF. The standard profile uses the original catalogue and rejects content pack options.

## Activate content packs

Start with the [story-optional desktop profile](story-optional-sandbox.md), a dedicated loopback host and disposable state. For a single pack, add `--Ro3Emu:CrfContentPackDir=/absolute/path/to/pack` to its usual server arguments. For a catalogue, supply the absolute path to each selected pack directory as an indexed option. Use one option form per host, or omit both to run the profile alone. Each selected directory must contain a readable `manifest.json`. Restart the host to apply edits.

[Mira's trail hunt](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/trail-quest/manifest.json) is a complete example built against the invented catalogue in the protocol tests. For a desktop catalogue, substitute known scene, template, action and item references with suitable placements. Client-side display and selection of an adapter depend on the matched client and catalogue.

The two invented fixture packs below show a catalogue selection. The [Ridge Watch manifest](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/ridge-watch/manifest.json) declares the [Trail Crossing pack](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/trail-crossing/manifest.json) as a dependency. Both own a `trail-guide` NPC and a `trail-patrol` spawn group. The Ridge Watch guide issues a hunt for `trail-crossing/trail-patrol`. Only kills of that group can count.

```text
--Ro3Emu:CrfContentPackDirs:0=/absolute/path/to/ridge-watch
--Ro3Emu:CrfContentPackDirs:1=/absolute/path/to/trail-crossing
```

## Manifest version 1

| Field | Meaning |
| --- | --- |
| `schemaVersion` | Integer `1`. |
| `id` | Stable pack ID. |
| `npcs[]` | Actor definitions with `id`, `name`, `scene`, `position`, `action` and `presentation`. The action ID is scoped to its actor. |
| `npcs[].presentation` | `npcTemplateId` names a non-monster `NPCConfig` row. `interactionId` names an `NPCInteractConfig` action listed on that row. Portal and Kafra travel IDs are reserved to the stock travel adapter. |
| `spawns[]` | Groups with `id`, `scene`, `monsterTemplateId`, `population`, `respawnSeconds` and `points`. Use an ordinary normal or elite `NPCConfig` monster. |
| `position`, `points[]` | Numeric `x`, `y`, `z` in scene metres and optional `face` in degrees (default zero). Each point must be on a walkable nav layer at the given height. Accepted points are grounded on that layer. |
| `quest` | Optional quest with stable `id`, the pack-owned `npcId` and a plain-text `briefing` of up to 1,000 characters. |
| `quest.objective` | Pack-owned `spawnId` in the NPC's scene and a `killCount` from 1 to 1,000. |
| `quest.reward` | A known `itemId` and a `count` from 1 to 1,000. The two virtual experience entries are reserved. |
| `quest.presentation` | `acceptInteractionId` and `turnInInteractionId` are distinct non-travel actions on the same NPC template. Its ordinary pack action reads the briefing and current progress. |

IDs have 1–64 lowercase ASCII letters, digits or hyphens and begin with a letter. NPC, spawn group and quest IDs share a namespace within the pack. NPC names have 1–80 characters and contain visible text. Each list can hold up to 64 entries and the manifest must define at least one actor or group. Each group defines 1–32 distinct positions, a population from one to the number of points, and a 1–3,600 second respawn interval. The sum of group populations is capped at 128 before public-line replication.

Version 1 uses local IDs for quest references. Existing version 1 packs require no edits and can be used on their own or in a mixed catalogue.

## Manifest version 2

Version 2 retains the version 1 fields and requires a `dependencies` array. Use `[]` for an independent pack. Each entry gives the selected pack's `id` and exact `schemaVersion`, for example `{"id":"trail-crossing","schemaVersion":1}`. The host loads explicitly selected directories. Select each dependency, including dependencies of dependencies. Duplicate pack and dependency IDs, missing packs, schema mismatches and dependency cycles reject the whole catalogue.

A v2 quest can use a local ID or the qualified form `pack-id/local-id` for the NPC and objective. A qualified owner must be the current pack or a declared direct dependency. Resolution uses the expected kind for each field. The `npcId` field resolves an NPC, while `spawnId` resolves a spawn group. The NPC and group must share a scene. Local IDs can repeat across owners and remain unique within a pack.

The loader visits pack IDs in ordinal order and follows each manifest's dependency list in its declared order. It registers dependencies before their consumers and preserves each pack's placement order. Selecting the same set of directories in a different option order yields the same catalogue.

## Manifest version 3

Version 3 retains `id`, `dependencies`, `npcs` and `spawns`. Use a required `quests` array in place of `quest`. A pack may define only quests by setting `npcs` and `spawns` to empty arrays and referencing actors and spawn groups from declared dependencies. A placement-only v3 pack uses `"quests": []`.

| Field | Meaning |
| --- | --- |
| `quests[].id`, `npcId`, `briefing` | Stable local quest ID, local or qualified actor ID, and plain text of up to 1,000 characters. |
| `objectives` | One to eight entries, each with a stable `id` unique within that quest, `"type": "kill"`, a local or qualified `spawnId` in the NPC's scene, and a `killCount` from 1 to 1,000. |
| `prerequisites` | Optional object. Supply `minimumLevel` from `BaseLvConfig` and `completedQuests`, an array of up to 16 distinct local or qualified quest IDs. The default is level 1 with no completion requirements. All listed conditions must hold. |
| `repeatable` | Optional boolean, false by default. The role can immediately accept the next attempt after committed turn-in. Completing any attempt permanently satisfies a completion prerequisite for this quest. |
| `reward` | A known `itemId` and a `count` from 1 to 1,000. Experience entries are reserved. |
| `presentation` | `briefInteractionId`, `acceptInteractionId` and `turnInInteractionId` are distinct non-travel actions listed on the NPC template. A quest can use the NPC's default action for briefing. Each actor and interaction pair can belong to only one quest action. |

Qualified NPC, spawn and quest references require the current pack or an explicitly declared direct dependency, with the expected definition kind. The loader rejects prerequisite cycles, even between quests in the same pack.

Activate the following invented manifests together against the synthetic compatibility catalogue. [Trail Crossing hunt](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/trail-quest/manifest.json) provides the unchanged v1 pack and the shared patrol. [Crossing Survey](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/crossing-quests/manifest.json) credits a quick check and a two-kill objective from that patrol. [Ridge Quests](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/ridge-quests/manifest.json) adds a repeatable patrol and a follow-up available at level 2 after survey turn-in. The fixtures reuse the same local NPC and objective IDs under different owners.

## Catalogue validation and limits

All versions reject unknown and duplicate JSON properties, unknown references, inaccessible maps, missing nav, invalid placements and invalid bounds. Each manifest is limited to 1 MiB. The selected set can contain up to 16 packs, 512 total NPC, spawn group, quest and v3 objective entries, and 512 authored monsters before public-line replication. The loader validates the full catalogue before it registers any authored content or admits HTTP, micro or game connections. Each v3 pack can define up to 64 quests. Manifest errors report the file and field or JSON path.

## Runtime ownership

The server publishes pack NPCs with the normal scene actors and allocates numeric actor UIDs through the map's NPC namespace. The existing role-admitted 32700 route resolves pack inputs by actor UID and configured action. The role must occupy the actor's public scene, have completed scene loading, be alive and stand within four metres in 3D. The server measures range from its authoritative position. A valid input resolves the pack, NPC and action IDs at the scene service boundary. Quest actions return the authored briefing or settled state through the existing 83270 reply notice to the interacting player.

Monster groups use public-line occupancy and the existing combat, corpse, respawn and retirement paths. Each live monster retains its group's pack and content ID alongside its runtime line. A stock spawn using the same template has its original group identity. The compatibility template supplies ordinary attributes, experience and drops under the sandbox's existing reward rules. Respawn delay starts at corpse removal. A replacement retains group ownership and receives a fresh live UID. Treat actor UIDs, numeric group IDs and presentation IDs as runtime values. Use the pack and content IDs for authored references.

## Quest requests, credit and rewards

On the v3 NPC adapter, send the normal `NpcInteractionReq` (32700) with the live actor UID and authored action. Briefing includes the qualified quest ID, the current `Attempt N.` if one exists, each objective's count, and `Accept attempt N.` when acceptance is available. For accept and turn-in set the request's signed 64-bit `Timestamp` field to the positive attempt number from the notice. Briefing can leave this field unset. Acceptance checks the expected attempt and re-evaluates authoritative level and committed prerequisites. Turn-in requires the exact active attempt and all its objectives; replaying the completed attempt before the next begins returns the settled state without another award. After the next attempt begins, requests for the previous attempt are refused. A duplicate accept for the current active attempt preserves progress. This wire mapping is exercised by the protocol harness. Client display and adapter integration depend on the matched client and catalogue.

Quest state follows the role across sessions and public lines. A single committed death increments each unfinished objective whose qualified spawn matches, across and within all the recipient's eligible active quests. Each objective receives one credit up to its required count. The owner is the role receiving the existing solo kill settlement, on the same public runtime line as the monster. The role book and the normal kill reward commit under one kill-source claim. A write failure leaves every count unchanged. Re-admission of the same death uses the attempts eligible at first admission, and a committed death cannot credit again when its settlement is replayed.

Successful turn-in commits completion and the reward in one transaction. One-shot quests retain the source `crf-quest/<role>/<pack>/<quest>`. Repeatable quests append `/attempt/<number>` from the durable role book. Reconnect or restart preserves progress, the current attempt, completion and source claims. V1 and v2 hunts use their original request and reply behavior, stored completion/count format and one-shot source. An upgraded host reads their role book directly and leaves existing receipts intact.

Keep pack, quest and objective IDs and objective target ownership stable across compatible edits such as a different briefing, required count, reward or placement. The host uses the revised definition after restart and preserves committed progress and completion. Use a new quest ID when changing the objective set, target ownership, repeat rule or migrating a v1/v2 quest definition to v3. Leave the older definition selected if players still need to finish its existing progress.

## Reproduce

Use the SDK pinned in `global.json` and run from the repository root with loopback excluded from HTTP proxies.

```sh
RO3EMU_NO_CLIENT_DATA=1 NO_PROXY=127.0.0.1 dotnet test tests/Ro3Emu.Tests -c Release \
  --filter 'FullyQualifiedName~StoryOptionalSandboxTests'
```

The synthetic fixtures start local hosts with separate mutable state. Use `--filter 'FullyQualifiedName~MultiPack'` with the same command to run the multi-pack cases separately. The full story-optional suite covers pre-listener rejection, 32700 and AOI behavior, scoped kill credit, failed writes, replay after lost acknowledgement, a lost turn-in reply, and quest edits across restart. It also covers ordinary combat, public-line retirement and original story bootstrap on a separate standard host.

Use the same environment with `--filter 'FullyQualifiedName~GeneralizedQuests|FullyQualifiedName~GeneralizedCatalogue'` for concurrent quest, chain, repeat, catalogue and settlement tests. The normal test run skips the executable upgrade case when no MVP data path is supplied. Run it with the disposable fixture generator:

```sh
scripts/crf/verify-quest-upgrade
```

The script detaches a local clone at accepted MVP revision `4c12caeb79033153051c126c67397426c0db1794`. It builds the unchanged server, checks that compiling the protocol driver leaves the server DLL byte-for-byte identical, then creates one partially completed role and one rewarded role over normal NPC and combat routes. The current server opens a disposable copy of that SQLite state with v1 and v3 packs selected. The test runs the legacy and v3 quests side by side, checks the original source claim and receipt bytes, and retries legacy settlement after restart. The script removes the checkout and generated state on exit.

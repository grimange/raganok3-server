# CRF content packs

The story-optional desktop host can load a catalogue of external JSON packs at startup. Packs place NPCs and groups of ordinary monsters in existing, enterable public scenes. The active catalogue can also define one solo hunt quest. The game catalogue provides scene navigation, NPC presentation, monster combat templates and reward items. Authored definitions and identities belong to CRF. The standard profile uses the original catalogue and rejects content pack options.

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

## Catalogue validation and limits

Both versions reject unknown and duplicate JSON properties, unknown references, inaccessible maps, missing nav, invalid placements and invalid bounds. Each manifest is limited to 1 MiB. The selected set can contain up to 16 packs, 512 total NPC, spawn group and quest entries, and 512 authored monsters before public-line replication. The loader validates the full catalogue before it registers any authored content or admits HTTP, micro or game connections. Manifest errors report the file and field or JSON path.

## Runtime ownership

The server publishes pack NPCs with the normal scene actors and allocates numeric actor UIDs through the map's NPC namespace. The existing role-admitted 32700 route resolves pack inputs by actor UID and configured action. The role must occupy the actor's public scene, have completed scene loading, be alive and stand within four metres in 3D. The server measures range from its authoritative position. A valid input resolves the pack, NPC and action IDs at the scene service boundary. Quest actions return the authored briefing or settled state through the existing 83270 reply notice to the interacting player.

Monster groups use public-line occupancy and the existing combat, corpse, respawn and retirement paths. Each live monster retains its group's pack and content ID alongside its runtime line. A stock spawn using the same template has its original group identity. The compatibility template supplies ordinary attributes, experience and drops under the sandbox's existing reward rules. Respawn delay starts at corpse removal. A replacement retains group ownership and receives a fresh live UID. Treat actor UIDs, numeric group IDs and presentation IDs as runtime values. Use the pack and content IDs for authored references.

Quest state follows the role across sessions and public-line changes. An eligible kill matches the authored spawn ID, credit recipient and that recipient's current public runtime line. The role's CRF progress and the ordinary death reward commit together under the existing kill source claim. The standard combat rollback keeps an unpublished monster alive on a proven write failure, so the original kill can settle on a retry. Successful turn-in commits the completion marker and direct award in one transaction under a source keyed by role, pack and quest. Repeating the interaction returns the committed completion.

Keep the pack and quest IDs stable across compatible edits such as a new briefing, kill count, reward or placement. In-progress roles keep their committed count and use the revised definition after restart. Completion remains final for that ID.

## Reproduce

Use the SDK pinned in `global.json` and run from the repository root with loopback excluded from HTTP proxies.

```sh
RO3EMU_NO_CLIENT_DATA=1 NO_PROXY=127.0.0.1 dotnet test tests/Ro3Emu.Tests -c Release \
  --filter 'FullyQualifiedName~StoryOptionalSandboxTests'
```

The synthetic fixtures start local hosts with separate mutable state. Use `--filter 'FullyQualifiedName~MultiPack'` with the same command to run the multi-pack cases separately. The full story-optional suite covers pre-listener rejection, 32700 and AOI behavior, scoped kill credit, failed writes, replay after lost acknowledgement, a lost turn-in reply, and quest edits across restart. It also covers ordinary combat, public-line retirement and original story bootstrap on a separate standard host.

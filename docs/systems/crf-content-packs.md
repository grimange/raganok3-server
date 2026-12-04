# CRF content packs

The story-optional desktop host can load one external JSON pack at startup. A pack places original NPCs and groups of ordinary monsters in existing, enterable public scenes and can define one solo hunt quest. The game catalogue provides scene navigation, NPC presentation, monster combat templates and reward items. Pack definitions and IDs belong to CRF. The standard profile uses the original catalogue and rejects a configured pack directory.

## Activate a pack

Start with the [story-optional desktop profile](story-optional-sandbox.md), a dedicated loopback host and disposable state. Add `--Ro3Emu:CrfContentPackDir=/absolute/path/to/pack` to its usual server arguments. Put `manifest.json` at that path. Keep the pack and compatibility catalogue available to the host for reading. The author can edit the manifest and restart the host to apply changes. Omit the option to run the story-optional profile alone.

[Mira's trail hunt](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/trail-quest/manifest.json) is a complete example built against the invented catalogue in the protocol tests. For a desktop catalogue, substitute known scene, template, action and item references with suitable placements. Client-side display and selection of an adapter depend on the matched client and catalogue.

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

The loader validates the entire manifest before startup admits HTTP, micro or game connections. Startup errors give the file and entry or JSON path. Version 1 rejects unknown and duplicate JSON properties, unknown references, inaccessible maps, missing nav, invalid placements and invalid bounds. Any failed entry rejects the whole pack.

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

The synthetic fixtures start local hosts with separate mutable state. They cover pre-listener rejection, 32700 and AOI behavior, scoped kill credit, failed writes, replay after lost acknowledgement, a lost turn-in reply, and quest edits across restart. The story-optional suite also covers ordinary combat, public-line retirement and original story bootstrap on a separate standard host.

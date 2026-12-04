# CRF content packs

The story-optional desktop host can load one external JSON pack at startup. A pack places original NPCs and groups of ordinary monsters in existing, enterable public scenes. The game catalogue provides scene navigation, NPC presentation and monster combat templates. Pack definitions and IDs belong to CRF. The standard profile uses the original catalogue and rejects a configured pack directory.

## Activate a pack

Start with the [story-optional desktop profile](story-optional-sandbox.md), a dedicated loopback host and disposable state. Add `--Ro3Emu:CrfContentPackDir=/absolute/path/to/pack` to its usual server arguments. Put `manifest.json` at that path. Keep the pack and compatibility catalogue available to the host for reading. The author can edit the manifest and restart the host to apply changes. Omit the option to run the story-optional profile alone.

[Trail Crossing](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/trail-crossing/manifest.json) is a complete example built against the invented catalogue in the protocol tests. For a desktop catalogue, substitute known scene, template and action references with suitable placements. Client-side display and selection of an adapter depend on the matched client and catalogue.

## Manifest version 1

| Field | Meaning |
| --- | --- |
| `schemaVersion` | Integer `1`. |
| `id` | Stable pack ID. |
| `npcs[]` | Actor definitions with `id`, `name`, `scene`, `position`, `action` and `presentation`. The action ID is scoped to its actor. |
| `npcs[].presentation` | `npcTemplateId` names a non-monster `NPCConfig` row. `interactionId` names an `NPCInteractConfig` action listed on that row. Portal and Kafra travel IDs are reserved to the stock travel adapter. |
| `spawns[]` | Groups with `id`, `scene`, `monsterTemplateId`, `population`, `respawnSeconds` and `points`. Use an ordinary normal or elite `NPCConfig` monster. |
| `position`, `points[]` | Numeric `x`, `y`, `z` in scene metres and optional `face` in degrees (default zero). Each point must be on a walkable nav layer at the given height. Accepted points are grounded on that layer. |

IDs have 1–64 lowercase ASCII letters, digits or hyphens and begin with a letter. NPC and spawn group IDs share a namespace within the pack. NPC names have 1–80 characters and contain visible text. Each list can hold up to 64 entries and the manifest must define at least one actor or group. Each group defines 1–32 distinct positions, a population from one to the number of points, and a 1–3,600 second respawn interval. The sum of group populations is capped at 128 before public-line replication.

The loader validates the entire manifest before startup admits HTTP, micro or game connections. Startup errors give the file and entry or JSON path. Version 1 rejects unknown and duplicate JSON properties, unknown references, inaccessible maps, missing nav, invalid placements and invalid bounds. Any failed entry rejects the whole pack.

## Runtime ownership

The server publishes pack NPCs with the normal scene actors and allocates numeric actor UIDs through the map's NPC namespace. The existing role-admitted 32700 route resolves pack inputs by actor UID and configured action. The role must occupy the actor's public scene, have completed scene loading, be alive and stand within four metres in 3D. The server measures range from its authoritative position. A valid input resolves the pack, NPC and action IDs at the scene service boundary and logs them before replying. This action has no progression or reward effect.

Monster groups use public-line occupancy and the existing combat, corpse, respawn and retirement paths. Each live monster retains its group's pack and content ID alongside its runtime line. A stock spawn using the same template has its original group identity. The compatibility template supplies ordinary attributes, experience and drops under the sandbox's existing reward rules. Respawn delay starts at corpse removal. A replacement retains group ownership and receives a fresh live UID. Treat actor UIDs, numeric group IDs and presentation IDs as runtime values. Use the pack and content IDs for authored references.

## Reproduce

Use the SDK pinned in `global.json` and run from the repository root with loopback excluded from HTTP proxies.

```sh
RO3EMU_NO_CLIENT_DATA=1 NO_PROXY=127.0.0.1 dotnet test tests/Ro3Emu.Tests -c Release \
  --filter 'FullyQualifiedName~StoryOptionalSandboxTests'
```

The synthetic fixture starts local hosts with separate mutable state. It covers pre-listener rejection, 32700 and AOI behavior, ordinary pack monster combat, line isolation and retirement, and placement and respawn edits across restart. The story-optional suite also covers original-content isolation and original story bootstrap on a separate standard host.

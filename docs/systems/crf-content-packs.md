# CRF content packs

The story-optional desktop host can load a catalogue of external JSON packs at startup. Packs place NPCs and groups of ordinary monsters in existing, enterable public scenes. The active catalogue can also define concurrent solo quests, chains and repeatable attempts. The game catalogue provides scene navigation, NPC presentation, monster combat templates and items. Authored definitions and identities belong to CRF. The standard profile uses the original catalogue and rejects content pack options.

## Activate content packs

The [SCE Beta desktop panel](sce-beta.md) can import these manifests into immutable revisions, inspect dependencies, validate the full catalogue and select a revision for restart. For file-backed operation, use the startup options below.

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
| `objectives` | One to eight entries. Each has a stable `id` unique within that quest, a `type` and the fields for that type. All objectives must be satisfied at turn-in. |
| `prerequisites` | Optional object. Supply `minimumLevel` from `BaseLvConfig` and `completedQuests`, an array of up to 16 distinct local or qualified quest IDs. The default is level 1 with no completion requirements. All listed conditions must hold. |
| `repeatable` | Optional boolean, false by default. The role can immediately accept the next attempt after committed turn-in. Completing any attempt permanently satisfies a completion prerequisite for this quest. |
| `reward` | A known `itemId` and a `count` from 1 to 1,000. Experience entries are reserved. |
| `presentation` | `briefInteractionId`, `acceptInteractionId` and `turnInInteractionId` are distinct non-travel actions listed on the NPC template. A quest can use the NPC's default action for briefing. Each actor and interaction pair can belong to only one quest action. |

Qualified NPC, spawn and quest references require the current pack or an explicitly declared direct dependency, with the expected definition kind. The loader rejects prerequisite cycles, even between quests in the same pack.

Activate the following invented manifests together against the synthetic compatibility catalogue. [Trail Crossing hunt](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/trail-quest/manifest.json) provides the unchanged v1 pack and the shared patrol. [Crossing Survey](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/crossing-quests/manifest.json) credits a quick check and a two-kill objective from that patrol. [Ridge Quests](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/ridge-quests/manifest.json) adds a repeatable patrol and a follow-up available at level 2 after survey turn-in. The fixtures reuse the same local NPC and objective IDs under different owners.

### Objective definitions

| `type` | Additional fields | Requirement |
| --- | --- | --- |
| `kill` | `spawnId`, `killCount` | Defeat 1–1,000 monsters from the referenced authored spawn group in the issuing NPC's scene. |
| `collect` | `itemId`, `count` | Hold 1–1,000 eligible units of a catalogue bag item. |
| `deliver` | `npcId`, `action`, `itemId`, `count` | Hand over 1–1,000 eligible units to the referenced authored NPC. The exchange consumes the full quantity in one settlement. |
| `interact` | `npcId`, `action` | Perform the authored NPC's action once in the active attempt. |
| `explore` | `scene`, `position`, `radius` | Walk into the area around a grounded position in an enterable public scene. The radius is greater than zero and at most 100 metres. |

Use a local or qualified `npcId` and the referenced actor's authored `action` string, such as `confirm-route`. The actor's default numeric `interactionId` supplies the wire adapter. Reserve each actor and interaction pair for one quest command or objective across the selected catalogue. A delivery or interaction target can be in a different public scene from the issuing NPC. Currency and virtual experience are excluded from item objectives. Equipped and reserved units are excluded from eligible holdings.

The [Waystation manifest](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/waystation/manifest.json) combines all five types in a repeatable quest and adds a chained quest that can be active during the next attempt. Select it with the [Trail Crossing hunt](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/trail-quest/manifest.json) against the invented test catalogue. Its objective array is a complete authoring example.

## Manifest version 4

Version 4 adds the required `dialogues` array and keeps the version 3 quest format. Use empty `quests`, `npcs` and `spawns` arrays for a dialogue-only pack that references actors and quests from selected, declared dependencies. Use `dialogues: []` for a pack without dialogue. A dialogue has a stable `id`, a local or qualified `npcId`, ordered `entries` and named `nodes`. Each actor can open one dialogue through its default interaction.

| Field | Meaning |
| --- | --- |
| `entries[].node`, `when` | Choose the first entry whose conditions all hold. Supply 1–8 entries and end with the unconditional entry `"when": []`. |
| `nodes[].id`, `text`, `choices` | Supply 1–16 nodes with local IDs, single-line text of up to 1,000 characters, and up to eight choices per node. Use `"choices": []` for an end node. |
| `choices[].id`, `text`, `next`, `when` | Use a stable ID unique in the dialogue, a single-line label of up to 160 characters, a destination node in the same dialogue, and an array of conditions that must all hold. |
| `choices[].interactionId` | Use a distinct non-travel interaction listed on the actor's compatibility template. The actor's default interaction opens the dialogue. |
| `choices[].action` | Omit for navigation. Use `{"type":"acceptQuest","questId":"marshal-patrol"}` or `turnInQuest` to invoke the corresponding quest command. The choice must use that quest's registered accept or turn-in interaction on its issuing NPC. |

Both entries and choices accept up to eight conditions. Quest conditions use local IDs or qualified `pack-id/quest-id` references to a declared direct dependency. The author controls precedence when conditions overlap. For example, put `ready` before `active` to show a turn-in prompt when the objectives are met.

| Condition | Server evaluation |
| --- | --- |
| `{"minimumLevel":2}` | The character's current level meets the threshold. The value must exist in `BaseLvConfig`. |
| `{"questId":"marshal-patrol","state":"available"}` | The character meets the quest's level and completed-quest prerequisites and can begin a new attempt. |
| `state: "active"` | The character has an unfinished attempt, including an attempt whose objectives are met. |
| `state: "ready"` | The attempt is active, the character meets its prerequisites and all objectives are currently satisfied, including eligible bag holdings for collect objectives. |
| `state: "completed"` | The character has a recorded completion. For a repeatable quest, this includes a previous completion while a newer attempt is active. |

The Crossing Marshal starts with a level gate. At level 2 the marshal offers the patrol. An active patrol adds the option to ask directions. A credited kill changes the opening to a report prompt, and turn-in rewards three items and changes the opening to a completed greeting. The manifest includes the NPC, quest, five conditional openings and a navigation branch. [Crossing Marshal authoring example](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/trail-dialogue/manifest.json)

### Dialogue action contract

The server's CRF action service is called on the game loop with an authenticated, attached `GameSession` and the role reservation. The service derives the actor's role ID, runtime map and scene generation from that session. A request names the live NPC UID to open dialogue, or adds a stable choice ID and opaque offer token to select a choice. The result reports `Refused` with an `ErrorCodes` value, `Observed` for a read or navigation, or `Committed` for a successful quest mutation. A dialogue result includes the dialogue ID, node ID, text, and permitted choices with their action kinds and any qualified quest IDs.

The service binds one current offer to the role attachment, runtime line, scene generation and NPC. Reopening or making a successful selection replaces the offer. On selection it rechecks the interaction scope, opening branch, choice conditions and quest attempt against current authoritative state. If eligibility changed, open the dialogue again for the current choices. Navigation has no durable effect. Acceptance uses the existing quest writer. Turn-in uses the existing atomic completion, reward and receipt settlement. A failed write allows a retry while the offer and eligibility still match. A lost reply or restart leaves committed rewards and quest state available on the next opening. Dialogue adds no persistent role state or receipt fields. Unbound quest inputs keep their existing handling.

The desktop protocol adapter maps the default interaction on `NpcInteractionReq` (32700) to an opening. On success, the interacting player receives a 83270 notice whose first line is node text. If there are choices, the second line is `Offer <token>.` and the remaining lines are `<choice-id> [<interaction-id>]: <label>`. To choose, send 32700 with the same live actor UID, the offered interaction ID and the decimal token in the signed 64-bit `Timestamp` field. This use of `Timestamp` applies to dialogue-bound choices. The typed action service takes the stable choice ID directly and is independent of the notice format. Native client dialogue presentation remains deferred.

## Version 5 merchants

Version 5 keeps the version 4 fields and adds a required `merchants` array. Each merchant has a stable `id`, a local or qualified `npcId` for the authored actor, a `when` array of level and quest conditions, and one to 64 `offers`. An empty `when` array makes the service available whenever the opening choice is eligible. An authored NPC can have one merchant. Use unique commodity IDs across the selected CRF catalogue because the existing purchase counters use those IDs.

```json
{
  "id": "patrol-supplies",
  "npcId": "quartermaster",
  "when": [
    { "minimumLevel": 2 },
    { "questId": "trail-dialogue/marshal-patrol", "state": "completed" }
  ],
  "offers": [
    { "commodityId": 9871, "currencyItemId": 1, "unitPrice": 31 },
    { "commodityId": 9872, "currencyItemId": 2, "unitPrice": 9 }
  ]
}
```

Use a known `ShopCommodityConfig` ID belonging to a stock NPC shop (`ShopConfig._iShopType = 3`). The stock row supplies the inventory item, quantity delivered per unit and purchase limit. A valid grant is a known non-currency item and the commodity must have no appearance. Set `currencyItemId` to a known currency in `ItemConfig` (`_iType = 1`) and `unitPrice` to a positive 32-bit integer. CRF uses this currency, price and eligibility for the authored offer. Existing goods quantities and per-role daily, weekly, monthly, lifetime and seasonal counters still come from stock shop data. Standard-profile purchases use their existing catalogue, price rules and gates.

On desktop, authored merchants load and project existing shop counters without migrating stored state. A legacy seasonal counter with an empty period counts toward the first season's quota. A purchase records the current period for the purchased commodity in the same transaction as payment and delivery, preserving unrelated counters and favorites. Standard-profile login retains its seasonal migration and shop gift recovery.

In a dialogue on the same NPC, bind an eligible choice with `"action": { "type": "openMerchant", "merchantId": "patrol-supplies" }`. Use a distinct non-travel interaction from that actor's compatibility template. Authors can combine conditions on the entry, choice and merchant. The action returns `Observed` and the authoritative catalogue to typed callers. The 83270 notice appends `Merchant <pack-id>/<merchant-id>.` and one `Commodity <id> | Currency <id> | Unit price <price>` line per offer after the destination node's text and choices. The complete example adds a quartermaster alongside the Crossing Marshal, with the patrol turn-in unlocking the browsable catalogue. [Crossing Quartermaster manifest](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/crossing-merchant/manifest.json)

On the desktop, send the selected live actor's UID in `npcId` on 82332 for one commodity or 82340 for a batch of up to 64 lines. Send the count and notice unit price for every line. ShopService checks the current role attachment, public line, scene generation, conversation and NPC range, then rechecks the current entry and choice and the merchant's conditions for every purchase. Reopening an authored dialogue or taking a successful choice replaces the current access. The role must open the merchant again after reconnecting, entering a new scene attachment or restarting. Requests with a missing or wrong actor or a forged unit quote are refused. ShopService computes the total and settles each accepted line's debit, inventory grant, counter and economy receipt together. The stock batch response reports a separate outcome per line, so valid lines can settle when another line is refused.

The typed purchase entry uses the same ShopService admission and settlement. A successful line is `Committed` and a rejected line is `Refused`. On lost database acknowledgement the server resolves the same admitted operation through its durable receipt, including the original inventory IDs and quota. An internal replay of that operation returns the original receipt. The wire requests have no operation or retry token. Each new valid packet is a separate purchase, even when its contents match an earlier packet. These desktop routes use the existing messages and notice transport. Native client merchant presentation remains deferred.

## Version 6 trainers and crafting

Version 6 keeps the v5 manifest structure. Put a `trainSkill` or `craft` action on a dialogue choice. Each choice uses its own interaction on the NPC template. Its stable name is the pack, dialogue and choice ID. Use entry conditions to direct a player to a greeting, or choice conditions to gate individual services. The server checks the active entry, choice conditions, skill eligibility and available costs again when the player selects the offer.

| Action field | Authoring rule |
| --- | --- |
| `cost` | One to eight distinct catalogue currencies or bag items, each with `itemId` and a `count` of 1–1,000. Materials come from unlocked, unequipped bag stacks. Cart, storage and reserved instances are excluded. Virtual experience entries are reserved. |
| `trainSkill.skillRowId` | A mode-zero `SkillConfig` row specifying the group and the exact rank to teach. The active, unlocked career plan must be eligible for the next rank and have the required job-rank points. A manual allocation leaves the active preset. |
| `craft.output` | One catalogue bag item with a fixed positive count up to 1,000. At least one cost must be a bag material, and the output must differ from every input. |

For example, the instructor teaches a skill for 13 Zeny. The second choice takes one patrol reward and 7 Zeny for two supplies. Both become available at level two after completion of the marshal's patrol. The manifest uses invented catalogue IDs. Select `trail-crossing`, `trail-dialogue` and `crossing-workshop` together against the matching fixture catalogue. [Crossing Workshop manifest](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/crossing-workshop/manifest.json)

```json
{ "type": "trainSkill", "skillRowId": 982501, "cost": [{ "itemId": 1, "count": 13 }] }
```

```json
{ "type": "craft", "cost": [{ "itemId": 3990003, "count": 1 }, { "itemId": 1, "count": 7 }],
  "output": { "itemId": 3990004, "count": 2 } }
```

The ordinary NPC notice shows the price, grant and offer token. The typed adapter returns the same terms. Each admitted selection uses a role-owned character exchange. Training joins the paid skill level and active plan to payment. Crafting grants the configured item through normal bag accounting. Each receipt binds its detached plan and retains the resolved terms. Its source is `crf/service/<role>/<pack>/<dialogue>/<choice>/<offer>`. A fresh eligible offer allows another craft. Repeating the consumed offer or reconnecting with it cannot charge or deliver again.

The desktop projects historical skill data for play without migrating it at login. Training updates the target assignment and active preset in the saved format. Protobuf plans also store remaining points for the affected job rank. Legacy JSON derives points from role progression. Crafting leaves skill plans alone.

## Version 7 timed encounters

Version 7 adds an `encounters` array to the v6 manifest. IDs are stable within a pack and use the same dependency rules as other authored references.

| Field | Authoring rule |
| --- | --- |
| `id`, `scene`, `monsterTemplateId` | A stable content ID, an accessible public scene with nav, and an ordinary monster template from `NPCConfig`. |
| `points`, `population` | One to 32 distinct grounded positions. Spawn one monster at each of the first `population` positions, up to the number of points. No replacement monsters spawn during the encounter. |
| `opensAt`, `windowSeconds` | Realm-local `HH:mm` and a daily window of one to 3,600 seconds within the 05:00-to-05:00 realm game day. The closing instant is exclusive. |
| `autoStartAfterSeconds`, `durationSeconds` | A nonnegative offset within the window for automatic activation on occupied lines, and a lifetime of one second up to the window length. A late start clips the lifetime at window close. |
| `minimumLevel`, `killsPerReward` | Minimum level from 1 to 1,000 for the trigger and reward, and a personal killing-blow threshold from one up to the population. |
| `reward` | A fixed catalogue item or currency with `itemId` and a positive `count` up to 1,000. |

An NPC in the encounter's public scene can offer `{ "type": "startEncounter", "encounterId": "watch" }` on a dialogue choice. Entry and choice conditions can further restrict authorization. The common CRF action contract rechecks the role, attachment, public line, NPC range, level, conditions and offered game day. An eligible player can start before the automatic offset. At or after the offset, the clock checks occupied public lines once per game second until the window closes. Both paths share one durable activation per encounter, scene, line and game day.

Players fight the encounter monsters through ordinary combat on their own public line. Each eligible role earns one reward upon reaching the configured number of credited killing blows. An encounter kill yields only its authored reward when the threshold is met. Stock experience, drops and quest credit are excluded. An ordinary monster with the same template retains its normal rewards and ownership.

The encounter ends when all its monsters die, its deadline arrives, or its public line retires. At the deadline, its actors stop participating in combat even if their removal is still being sent to clients. Cleanup removes living monsters and corpses while any reward admitted before the deadline finishes settling. A failed grant can be retried through combat while the encounter is live. An in-flight activation or grant reserves its public line until it finishes. If the activation write commits after the deadline, the window stays spent and no wave opens. The durable source `crf/encounter/<pack>/<encounter>/<scene>/<line>/<game-day>/<role>` ties the grant to its original economy receipt. A process restart interrupts the encounter and discards its live monsters and incomplete kill counts. Its activation stays spent through the current window, even if the process stopped before spawning. Committed grants and receipts remain available after restart. There is no offline catch-up for a closed window.

The synthetic Crossing Watch Captain opens a two-minute window at noon, raises the alarm automatically after 30 seconds and can send out four monsters for up to 45 seconds. A level-two role earns three supplies after two killing blows. Select `trail-crossing`, `trail-dialogue`, `crossing-merchant` and `crossing-watch` against the matching synthetic fixture catalogue. Native client presentation remains deferred. [Crossing Watch manifest](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/crossing-watch/manifest.json)

## Version 8 private dungeons

Version 8 adds a `dungeons` array to the v7 manifest. The dungeon uses the selected scene's map, navigation and born point. Each eligible entry creates a private room for one role or two party members, with a separate actor population and encounter state.

| Field | Authoring rule |
| --- | --- |
| `id`, `scene` | A stable content ID within the pack and an accessible public scene template with a walkable born point. |
| `entryWhen` | An array of dialogue conditions. Use `[]` for unrestricted eligibility, or combine minimum level and authored quest states. |
| `durationSeconds` | One to 1,800 seconds from accepted entry. At the deadline all dungeon actors become unavailable for combat. |
| `partySize` | Use `1` for solo rooms, the default, or `2` for cooperative rooms. |
| `waves` | Exactly two waves in order. Each wave has a known `monsterTemplateId` and one to 32 distinct walkable `points`. The second wave opens after every first-wave death settles. For `partySize: 2`, the final wave has one point and a monster template classified as Mini, MVP or Boss by `NPCConfig`. |
| `completion`, `return` | Use `defeatAllWaves` for solo rooms or `defeatBoss` for cooperative rooms. Use `entryPoint` for both. The server saves each role's public scene, position and facing at admission. |
| `reward` | A fixed `itemId` and a positive `count` up to 1,000, awarded per eligible role. |

An NPC dialogue choice can use `{ "type": "enterDungeon", "dungeonId": "cellar" }`. The common action resolves the offered choice and rechecks its role, current NPC, range, scene, and eligibility before private entry. A player loads the room through the normal scene acknowledgement and fights through ordinary combat. A wave has no respawns. The shared instance service returns the player on completion, expiry or defeat, or when they use the ordinary leave request (30402).

The final solo kill admits one grant with the durable source `crf/dungeon/<pack>/<dungeon>/<room>/<role>`. It uses a normal economy receipt and inventory grant. Dungeon actors yield only the authored clear reward. A rolled-back grant lets the player retry the final kill while the room remains open. Solo defeat ends the run as soon as death is committed, even if the role revives before returning to the public scene. Defeat, exit or expiry clears the actors while any admitted grant settles independently. A restart interrupts the room and places the role at the saved public point. An interrupted room has no clear reward unless its grant was already admitted and committed. Replaying a committed source preserves one grant. A subsequent eligible visit has a fresh durable room ID.

The synthetic Crossing Cellar Keeper in scene 10112 offers level-two roles a 25-second run. The first wave has one pest and the second has two. A clear grants three supplies and returns the role to the public point where they entered. The desktop protocol tests carry out NPC interaction, scene load, combat and exit with a deterministic clock and disposable databases. Run `dotnet test tests/Ro3Emu.Tests -c Release --filter 'FullyQualifiedName~PrivateDungeon'` to reproduce the route, rollback, settlement and restart scenarios. Native client presentation remains deferred. [Crossing Cellar manifest](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/crossing-cellar/manifest.json)

### Cooperative rooms

The leader of an existing five-slot party with exactly two members selects the dialogue action. The sandbox exposes the ordinary team create, invite, invitation response and leave routes. Both roles must be online, alive, in range of the NPC on the same public line, free to enter, and satisfy `entryWhen`. The server reserves both roles and freezes the two seats. Waves wait for retained members to load. Later party membership changes grant no seats or credit in the room.

Either member can advance the shared objective. The boss uses the configured template's stats and standard attacks. Stock special boss scripts are outside the Alpha encounter slice. Individual defeat pauses that player's combat and permits ordinary revival in the room while another admitted player remains alive. Party defeat closes combat immediately when the last remaining player is defeated or leaves. Timeout ends the room for everyone.

Leaving the dungeon or ending the role attachment forfeits that player's frozen seat, including during scene entry. A closed game socket ends the attachment immediately. An authenticated silent reconnect while the old socket is still open also ends that attachment, closes the old socket, and returns `ReconnectRefused`. Logout, role switch, account replacement and administrative kick forfeit the seat through the same role handover. A dungeon exit uses normal public line selection. A fresh sign-in restores the saved public scene, position and facing. The remaining member can continue. Ordinary reconnect rules apply outside cooperative rooms. A restart discards unfinished rooms and returns both roles to those saved points on login.

At the lethal boss hit, settlement captures each loaded, alive, present member and freezes the resulting awards in a single writer transaction. Eligibility requires a retained seat and no individual damage threshold. A departed, disconnected or still-defeated member receives no grant from a subsequent clear. Each eligible role gets one durable obligation at `crf/party-dungeon/<pack>/<dungeon>/<room>/<role>`. A rollback of the freeze leaves the boss available to retry while the encounter is live. A departure during or after a successful freeze preserves that role's admitted obligation. The room can close while awards settle independently. Delivery atomically moves the role's pending award to their inventory. A failed delivery stays pending and retries on a subsequent public scene load or login, including after restart. The economy ledger records the earmarked award and its delivery separately. Repeated delivery attempts retain the same source key and award.

The synthetic Crossing Keep Warden in scene 10112 offers level-two parties a 45-second run through a guard and a Mini boss. Each eligible role receives three supplies. Run `dotnet test tests/Ro3Emu.Tests -c Release --settings tests/Ro3Emu.Tests/serial.runsettings --filter 'FullyQualifiedName~CooperativeDungeon'` for normal two-session protocol play, concurrent rooms, defeat and revival, departure, reconnect, timeout, database write faults and restart. [Crossing Keep manifest](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks/crossing-keep/manifest.json)

## Catalogue validation and limits

All versions reject unknown and duplicate JSON properties, unknown references, inaccessible maps, missing nav, invalid placements and invalid bounds. Each manifest is limited to 1 MiB. The selected set can contain up to 16 packs, 512 total entries across NPCs, spawn groups, quests, objectives, dialogues, entries, nodes, choices, merchants, offers, encounters and dungeons, and 512 authored monsters before runtime replication. The monster limit counts each encounter's population and the positions across both waves of each dungeon. The loader validates the full catalogue before it registers any authored content or admits HTTP, micro or game connections. Each eligible schema can define up to 64 quests, dialogues, merchants, encounters or dungeons per pack. The host can admit up to 16 simultaneous authored rooms across solo and cooperative content. Manifest errors report the file and field or JSON path.

## Runtime ownership

The server publishes pack NPCs with the normal scene actors and allocates numeric actor UIDs through the map's NPC namespace. The existing role-admitted 32700 route resolves pack inputs by actor UID and configured action. The role must occupy the actor's public scene, have completed scene loading, be alive and stand within four metres in 3D. The server measures range from its authoritative position. A valid input resolves the pack, NPC and action IDs at the scene service boundary. Quest actions return the authored briefing or settled state through the existing 83270 reply notice to the interacting player.

Monster groups use public-line occupancy and the existing combat, corpse, respawn and retirement paths. Each live monster retains its group's pack and content ID alongside its runtime line. A stock spawn using the same template has its original group identity. The compatibility template supplies ordinary attributes, experience and drops under the sandbox's existing reward rules. Respawn delay starts at corpse removal. A replacement retains group ownership and receives a fresh live UID. Treat actor UIDs, numeric group IDs and presentation IDs as runtime values. Use the pack and content IDs for authored references.

## Quest requests, credit and rewards

On the v3 NPC adapter, send the normal `NpcInteractionReq` (32700) with the live actor UID and authored action. Briefing includes the qualified quest ID, the current `Attempt N.` if one exists, each objective's count, and `Accept attempt N.` when acceptance is available. For accept, turn-in, delivery and interaction objectives, set the request's signed 64-bit `Timestamp` field to the positive attempt number from the notice. Briefing can leave this field unset. Acceptance checks the expected attempt and re-evaluates authoritative level and committed prerequisites. Turn-in requires the exact active attempt and all its objectives. Replaying a settled request for that attempt returns its state without another charge or award. After the next attempt begins, requests for the previous attempt are refused. A duplicate accept for the current active attempt preserves progress. This wire mapping is exercised by the protocol harness. Client display and adapter integration depend on the matched client and catalogue.

Quest state follows the role across sessions and public lines. A single committed death increments each unfinished kill objective whose qualified spawn matches, across and within all the recipient's eligible active quests. Each objective receives one credit up to its required count. The owner is the role receiving the existing solo kill settlement, on the same public runtime line as the monster. The role book and the normal kill reward commit under one kill-source claim. A write failure leaves every count unchanged. Re-admission of the same death uses the attempts eligible at first admission, and a committed death cannot credit again when its settlement is replayed.

Collect objectives read committed bag holdings when reporting progress and again at turn-in. Items already held when the attempt begins count. Concurrent collect objectives can check the same holdings. If an objective delivers the same item, the remaining or replenished bag quantity must satisfy collection at turn-in. Only delivery consumes objective items. The server records the settled collect count with completed quest progress.

Delivery commits the bag deduction, objective progress and one economy receipt under `crf-quest-delivery/<role>/<pack>/<quest>/attempt/<number>/<objective>`. A short stack leaves the bag and progress intact. The same authored actor and validated input path serves interaction objectives and records one completion per attempt. NPC targets are present on each public line of the actor's scene. A private room cannot use those public targets.

Exploration uses a server-accepted ground walk from outside to inside the authored area on a public line. The server measures distance in 3D from the authored centre to a nav-grounded position. Entering a scene, teleporting, standing still and movements that use a ride or bypass the normal nav path do not give exploration credit. A role already in the area can leave and walk back in. One entry can satisfy all matching objectives in concurrent active attempts. Scenes with delivery, interaction or exploration objectives enforce the existing walk budget and navigation checks for public ground movement even if the optional walk diagnostics are disabled.

Successful turn-in commits completion and the reward in one transaction. One-shot quests retain the source `crf-quest/<role>/<pack>/<quest>`. Repeatable quests append `/attempt/<number>` from the durable role book. Reconnect or restart preserves progress, the current attempt, completion and source claims. V1 and v2 hunts use their original request and reply behavior, stored completion/count format and one-shot source. An upgraded host reads their role book directly and leaves existing receipts intact.

## Quest compatibility across restarts

Before publishing the catalogue or opening listeners, the host checks each selected quest against its previously activated definition and existing role progress. The stable shape includes its state format, repeatability, objective IDs and the persistent meaning of each objective.

| Objective | Persistent meaning under the same objective ID |
| --- | --- |
| Kill | Fully qualified spawn group. A different pack owner changes the target. |
| Collect | Item ID. The required holding threshold can change. |
| Deliver | Fully qualified NPC, authored action, item ID and amount handed over. |
| Interact | Fully qualified NPC and authored action. |
| Explore | Scene, grounded centre and radius. |

The host refuses activation if this shape changes, including a change to an objective's type. It reports the manifest, quest and reason while preserving progress, completions, receipts and previously registered definitions. Use a new quest ID for an incompatible edit. Leave the older definition selected if players still need to finish it. Removing a quest leaves its stored progress and definition dormant. Reactivating the same ID requires the earlier shape. A prerequisite can use a completion only while its quest is selected and the stored progress is compatible. For repeatable quests that includes a completed earlier attempt while the next attempt is in progress.

Briefing, kill and collect thresholds, rewards, NPC placement, numeric interaction adapters and objective order can change under the same quest ID. The host applies those edits after restart, carries forward committed counts and completions, and uses the current reward on future turn-ins. V1 and v2 use the same hunt state format. V3 through v7 share the same quest state format. A quest can move between versions that share its format when its stable shape and dependencies still resolve. Moving between the two state formats requires a new quest ID.

For the first startup with this check, use the last active manifests before editing or retiring their quests. The host can check the attempt format, repeatability and objective targets recorded by existing v3 progress. Legacy MVP and v1/v2 records contain only a count and completion flag for their hunt, so the first successful activation records the qualified target from the supplied manifest. The check leaves those role books and receipts in their original format.

## Reproduce

Use the SDK pinned in `global.json` and run from the repository root with loopback excluded from HTTP proxies.

```sh
RO3EMU_NO_CLIENT_DATA=1 NO_PROXY=127.0.0.1 dotnet test tests/Ro3Emu.Tests -c Release \
  --filter 'FullyQualifiedName~StoryOptionalSandboxTests'
```

The synthetic fixtures start local hosts with separate mutable state. Use `--filter 'FullyQualifiedName~MultiPack'` with the same command to run the multi-pack cases separately. The full story-optional suite covers pre-listener rejection, 32700 and AOI behavior, scoped kill credit, failed writes, replay after lost acknowledgement, a lost turn-in reply, and quest edits across restart. It also covers ordinary combat, public-line retirement and original story bootstrap on a separate standard host.

Use `--filter 'FullyQualifiedName~QuestCompatibility'` to run the compatibility cases. The CRF-13 reproduction completes `crossing-quests/survey`, then restarts the same database with `repeatable` flipped. On revision `95bb9a333fdeda97f5f1d80ef50b00eafd3124a0`, the survey briefing returned error 105 while `ridge-quests/ridge-finish` still accepted attempt 1. The corrected host refuses activation before publishing the catalogue or opening ports. The cases compare the stored role book and original reward receipt byte-for-byte, then restore the original manifest and exercise the follow-up. They also cover same-local-ID spawn ownership changes, objective ID changes, state format changes, compatible JSON edits, and retiring and replacing an older quest.

Use the same environment with `--filter 'FullyQualifiedName~GeneralizedQuests|FullyQualifiedName~GeneralizedCatalogue'` for concurrent quest, chain, repeat, catalogue and settlement tests.

For the Waystation routes, item accounting, rollback, reconnect, repeat attempts and authored revisions, use `--filter 'FullyQualifiedName~MixedObjectivesUseOwnedRoutes|FullyQualifiedName~DeliveryRollsBackAndRecovers|FullyQualifiedName~CollectionRechecksCommittedHoldings|FullyQualifiedName~ObjectiveCompatibility|FullyQualifiedName~AdditionalObjectiveDefinitions'`. The mixed fixture earns its items through ordinary kills, consumes two supply units per attempt, preserves the specimens, and records two delivery receipts and three quest rewards across a restart and the chained follow-up.

Use `--filter 'FullyQualifiedName~StoryOptionalSandboxTests.Dialogue'` for the Crossing Marshal. The protocol tests open the level-gated and eligible branches, accept the patrol, take the directions branch, and refuse a stale directions offer after an ordinary kill. They exercise role and scene scope, then check that protocol and typed calls settle the same three-item reward and source claim per role. The restart case drops the turn-in reply after the durable commit, edits the completed greeting, and verifies the new greeting and the single reward after reconnect. Invalid targets and conflicting adapter bindings are startup failures in the same filter.

Use `--filter 'FullyQualifiedName~AuthoredMerchant|FullyQualifiedName~StandardNpcShop|FullyQualifiedName~MerchantCatalogue'` for the Crossing Quartermaster. The local fixture completes the patrol over NPC and combat routes, buys in both currencies, and checks denied requests and exact ledger movement for single, batch and typed purchases. A fault aborts the final ledger leg, then a lost database acknowledgement exercises recovery of the next admitted operation. The test replays that operation, checks its original inventory ID and unchanged revisions, and confirms that a new purchase and a restart preserve the expected quota. The historical-state cases seed seasonal counters and a favorite, then compare the saved bytes and shop revision across desktop login, reconnection, browsing, purchase and restart. Standard-profile controls verify stock pricing and seasonal migration.

Use `--filter 'FullyQualifiedName~StoryOptionalSandboxTests.Workshop'` for the trainer and recipe. The route tests exercise paid training, repeat crafting, eligibility changes, insufficient funds and ingredients, a rejected ledger write and recovery from lost acknowledgement. A separate case disconnects after the craft commits and before the reply. After restarting, it resubmits the admitted database plan and checks the original inventory IDs and ledger cut. The tests compare the saved plans, shop, balances, revisions, receipts and ledger against the expected changes across reconnect and restart.

Use `--filter 'FullyQualifiedName~StoryOptionalSandboxTests.Encounter'` for the Crossing Watch. The tests move a deterministic clock from before noon through the automatic trigger, expiration and the next eligible game day. They use the normal NPC and combat messages, check the four-monster limit, verify exclusion across lines and same-template ownership, and deny late and ineligible rewards. They also hold a reward across expiration, refuse combat against an actor awaiting removal, retry a rolled-back grant during an active window, and test a delayed activation and a partial spawn on a retiring line. Separate restart cases reject a reward transaction or disconnect after the durable grant. They check the spent window, saved inventory, source claim and economy ledger. The committed case resubmits the original plan and checks the returned inventory IDs and unchanged inventory revision.

The normal test run skips the executable upgrade case when no MVP data path is supplied. Run it with the disposable fixture generator.

```sh
scripts/crf/verify-quest-upgrade
```

The script detaches a local clone at accepted MVP revision `4c12caeb79033153051c126c67397426c0db1794`. It builds the unchanged server, checks that compiling the protocol driver leaves the server DLL byte-for-byte identical, then creates one partially completed role and one rewarded role over normal NPC and combat routes. The current server first refuses a same-ID v3 replacement against a disposable copy of that state. It then runs the original v1 hunt and v3 quests side by side, checks the original source claim and receipt bytes, and retries legacy settlement after restarting with a compatible v2 manifest. The script removes the checkout and generated state on exit.

# SCE Content Studio

Content Studio is the post-v1.0 structured authoring module for the RO3Emu desktop web panel (CRF-24). It edits the same SCE manifests as the advanced JSON editor. The existing loader checks the whole catalogue, the existing revision store keeps immutable snapshots, and gameplay uses the revision loaded at startup.

## Start the local panel

Install the SDK in [global.json](../../global.json). Set `CRF_CATALOGUE` to an absolute path to a compatible, read-only local game-data export, `CRF_STATE` to a separate physical directory for desktop state, and `CRF_SPAWN` to a public city, field or cave with a valid born point in that export. Use an empty state directory on the first launch. Keep the same state directory for subsequent launches. See the [desktop host prerequisites](story-optional-sandbox.md#start-an-isolated-desktop-host).

```sh
dotnet run --project src/Ro3Emu.Server -c Release --no-launch-profile -- \
  --Ro3Emu:StoryOptionalSpawnScene="$CRF_SPAWN" \
  --Ro3Emu:GameDataDir="$CRF_CATALOGUE" --Ro3Emu:DataDir="$CRF_STATE" \
  --Ro3Emu:BindAddress=127.0.0.1 --Ro3Emu:PublicHost=127.0.0.1 \
  --Ro3Emu:HttpPort=15380 --Ro3Emu:MicroGatePort=22000 --Ro3Emu:GameGatePort=34100 \
  --Ro3Emu:OpenContent:Enabled=false --Ro3Emu:GmOpenWhenEmpty=false \
  --Ro3Emu:CrfManageContent=true \
  --Ro3Emu:Panel:Enabled=true --Ro3Emu:Panel:Port=15381 \
  --Ro3Emu:Panel:BindAddress=127.0.0.1 \
  --Ro3Emu:Panel:Roles:local-content-operator=admin
```

Managed mode requires both file-backed content-pack options to be unset. Create the dedicated operator account through the normal game login pointed at this desktop host. Use the same account and password at [the local Content Studio panel](http://127.0.0.1:15381/admin/content). If the panel requires two-factor authentication, enroll through its account settings. Managed desktop mode uses an explicit panel Admin role, disables panel sign-up and requires a separate loopback port. [Panel accounts and roles](../guide/panel.md#staff-roles)

## Author and release a campaign

1. Open the revision to use as a base and choose **Add a pack**. Use a separate slot for each pack. Give it a pack ID and a schema version, then declare its exact dependencies. Use the sections below the pack's identity to edit individual records. Stage each pack from the most recent draft to assemble a multi-pack revision.
2. Use **Find** on compatible catalogue fields to search by name or exact ID. For authored references, the picker searches the open pack and eligible declared dependencies in the base revision. Stage the referenced pack first to make it discoverable. You can enter a known reference directly while assembling packs in a different order.
3. Use **Stage new revision** to save a snapshot. Changing one slot creates a new revision of the whole catalogue. You can open an older revision by ID and use it as a new branch. A tab temporarily retains unstaged edits across reloads. Stage them to keep them in the revision store. **Advanced JSON** can import a file or edit text directly. Switching modes preserves supported manifest fields, and text that cannot be shown in the structured editor stays available in Advanced JSON.
4. Use **Validate revision** to check the complete catalogue, including compatibility and persistent quest shapes. The first failure includes a path where available, and **Edit flagged pack** opens the relevant slot. A draft can contain unresolved dependencies while you work. A revision must pass validation before selection.
5. Use **Select for restart**, confirm the selection and restart the same desktop host with the same catalogue and state directory. The server revalidates on selection and startup. Check **Running** before testing game interactions. For rollback, open an older revision, validate it, select it and restart. Committed player progress and rewards remain stored. See [publication and recovery](sce-beta.md#publication-and-recovery) if the selected revision prevents startup.

## Supported authoring

| Area | Structured controls |
|---|---|
| Packs and dependencies | Slot, pack ID, schema version, exact dependency version and scope |
| Placements | Public map, NPC template and interaction, position and facing, ordinary monster groups and spawn points |
| Quests and dialogue | Legacy hunt, authored objectives, level and completion prerequisites, start and turn-in conditions, rewards, dialogue entries, nodes, choices and supported actions |
| Merchants and workshop | Merchant offers and prices using stock commodities and their existing limits, trainer skill and rank, recipes, costs and outputs through dialogue actions |
| Encounters and dungeons | Dialogue and realm-time scheduled world encounters, spawn points and participation rewards, solo and cooperative rooms, waves, ordinary enemies and bosses, time limits and clear rewards |
| Revision operations | Stage changes or slot removal, inspect history, validate, select, restart and roll back |

See the [SCE manifest reference](crf-content-packs.md) for each schema version, field constraints and examples. The catalogue picker uses the local compatibility export. It helps find references, while the full revision validator checks requirements such as placement, interaction ownership, item compatibility and recorded quest shapes. Coordinate fields use the map's existing coordinates and nav grid. Dialogue is edited as entries, nodes and choices. Visual map placement, a graph canvas and automatic restart are outside this workflow. Client presentation depends on the existing client adapters and the matching export. The authoring CLI remains a separate open requirement. Realm-wide economy measurement remains `NotMeasured`.

## Reproduce the browser and gameplay exercise

The opt-in test launches an isolated desktop host using invented fixture data. It drives Chromium through the real panel, records screenshots, compares the stored manifests to the fixtures, then uses the normal game protocol after restart. It also selects the empty initial revision, restarts again and checks that committed state survives rollback. The test needs Node.js and Playwright with Chromium. Neither is a runtime dependency of the panel.

```sh
studio_deps=$(mktemp -d)
npm install --prefix "$studio_deps" playwright@1.61.1
"$studio_deps/node_modules/.bin/playwright" install chromium
RO3EMU_STUDIO_PLAYWRIGHT="$studio_deps/node_modules/playwright" \
RO3EMU_STUDIO_RESULTS="$PWD/TestResults/crf24/browser" RO3EMU_NO_CLIENT_DATA=1 \
dotnet test tests/Ro3Emu.Tests -c Release \
  --filter 'FullyQualifiedName~ContentStudioBrowser' \
  --logger 'trx;LogFileName=browser.trx' --results-directory TestResults/crf24
```

Set `RO3EMU_STUDIO_CHROMIUM` to the absolute path of an installed Chromium-compatible executable to use it instead of the Playwright browser. [Browser driver](../../tests/Ro3Emu.Tests/Fixtures/ContentStudio/browser.cjs) · [Campaign test](../../tests/Ro3Emu.Tests/StoryOptionalSandboxTests.ContentStudio.cs)

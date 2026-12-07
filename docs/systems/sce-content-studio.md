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

1. In **Author**, choose a content pack or **Add a pack**. Give each new pack its own slot, pack ID and schema version, then declare exact dependencies in **Pack settings**. Stage each pack on the latest working revision to assemble a multi-pack catalogue.
2. Choose a category, search for a record or add one. Quests, workshop actions and dungeons also have filters. The editor groups related fields, such as quest objectives, merchant offers and dungeon waves. On a narrow screen, pick a **Content category** and switch between **Browse** and **Editor**. **Workshop** edits recipes and training directly on the dialogue choice that owns them. Use **Open in dialogue** to see the choice in context.
3. Use **Find** to look up catalogue entries by name or ID. Authored references come from the open pack and eligible declared dependencies in the working revision. Stage a pack before referencing it through the picker. You can enter an exact reference directly while assembling packs in a different order.
4. Use **Stage new revision** in the editor toolbar to save an immutable snapshot of the whole catalogue. The toolbar shows whether a draft is saved in this browser tab. Drafts survive reloads in the same tab. Stage them to keep them in the revision store. **Advanced JSON** edits or imports the same manifest and preserves supported fields when you switch modes. Manifests that the structured editor cannot open are still available in Advanced JSON.
5. Open **Validation** and choose **Validate revision** to check the complete saved catalogue, including dependencies and persistent quest shapes. The page flags any unstaged drafts in the working revision. When the validator identifies a specific pack and field, **Edit flagged pack** opens the relevant editor and focuses the field where possible.
6. Use **Select for restart**, confirm the selection and restart the same desktop host with the same catalogue and state directory. **Revisions** shows the running and selected revisions and lets you open an older revision. To roll back, open the older revision, validate it, select it and restart. Committed player progress and rewards remain stored. **Players** opens read-only saved-state inspection. See [publication and recovery](sce-beta.md#publication-and-recovery) if the selected revision prevents startup.

## Supported authoring

| Area | Structured controls |
|---|---|
| Packs and dependencies | Slot, pack ID, schema version, exact dependency version and scope |
| Placements | Public map, NPC template and interaction, position and facing, ordinary monster groups and spawn points |
| Quests and dialogue | Legacy hunt, authored objectives, level and completion prerequisites, start and turn-in conditions, rewards, dialogue entries, nodes, choices and supported actions |
| Merchants and workshop | Merchant offers and prices using stock commodities and their existing limits, trainer skill and rank, recipes, costs and outputs through dialogue actions |
| Encounters and dungeons | Dialogue and realm-time scheduled world encounters, spawn points and participation rewards, solo and cooperative rooms, waves, ordinary enemies and bosses, time limits and clear rewards |
| Revision operations | Stage changes or slot removal, inspect history, validate, select, restart and roll back |

See the [SCE manifest reference](crf-content-packs.md) for schema versions, field constraints and examples. The catalogue picker uses the local compatibility export. The full revision validator checks placement, interaction ownership, item compatibility and recorded quest shapes. Placement uses numeric coordinates on the existing map and navigation grid. Dialogue is edited as entries, nodes and choices without a graph canvas. Activation requires an explicit restart. Client presentation depends on the existing client adapters and the matching export. The authoring CLI remains a separate open requirement. Realm-wide economy measurement remains `NotMeasured`.

## Workspace screenshots

The initial Studio placed revision controls, expandable authoring forms and player lookup in one page. The workspace opens directly into authoring. Pack choice, searchable records and the open editor are visible together at desktop widths. The editor toolbar stays in view while long record sections scroll below it.

| View | Browser evidence |
|---|---|
| Authoring | [Quest briefing](sce-content-studio/01-quest-workspace.png), [authored reference search](sce-content-studio/02-authored-reference.png), [dialogue](sce-content-studio/03-dialogue.png), [recipe editor](sce-content-studio/04-workshop.png) |
| Release | [Unresolved dependency and repair](sce-content-studio/05-validation.png), [revision selected for restart](sce-content-studio/06-revisions.png) |
| Responsive authoring | [Light theme](sce-content-studio/07-mobile-light.png), [dark theme](sce-content-studio/08-mobile-dark.png) |

## Reproduce the browser and gameplay exercise

The opt-in test launches an isolated desktop host using invented fixture data. Chromium authors eight packs through the panel, compares every staged manifest to its fixture, and exercises draft recovery, catalogue search, content filters, the workshop, mode switching and an unresolved dependency. The game-protocol checks after restart cover quest and dialogue progression, merchants, training and crafting, timed encounters and solo and cooperative dungeons. The test then selects the empty initial revision, restarts again and checks that committed state survives rollback. Running the test requires Node.js and Playwright with Chromium.

```sh
studio_deps=$(mktemp -d)
npm install --prefix "$studio_deps" playwright@1.61.1
"$studio_deps/node_modules/.bin/playwright" install chromium
RO3EMU_STUDIO_PLAYWRIGHT="$studio_deps/node_modules/playwright" \
RO3EMU_STUDIO_RESULTS="$PWD/TestResults/crf24/workspace/browser" RO3EMU_NO_CLIENT_DATA=1 \
RO3EMU_TEST_PORT_RANGE=22000-24999 \
dotnet test tests/Ro3Emu.Tests -c Release \
  --filter 'FullyQualifiedName~ContentStudioBrowser|FullyQualifiedName~ManagedContentPanelRequires' \
  --logger 'trx;LogFileName=browser.trx' --results-directory TestResults/crf24/workspace
```

Set `RO3EMU_STUDIO_CHROMIUM` to the absolute path of an installed Chromium-compatible executable to use it instead of the Playwright browser. [Browser driver](../../tests/Ro3Emu.Tests/Fixtures/ContentStudio/browser.cjs) · [Campaign test](../../tests/Ro3Emu.Tests/StoryOptionalSandboxTests.ContentStudio.cs)

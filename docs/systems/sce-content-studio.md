# SCE Content Studio

Content Studio is the post-v1.0 structured authoring module for the RO3Emu desktop web panel (CRF-24). It edits the same SCE manifests as the advanced JSON editor. The existing loader checks the whole catalogue, the existing revision store keeps immutable snapshots, and gameplay uses the revision loaded at startup.

The immutable accepted Content Studio baseline is `d3dad118110af05db368d06577a04d0439a704ee`. It includes independent qualification of the same-account, same-tab draft lifecycle below. [Accepted baseline and QA record](custom-rpg-foundation.md#roadmap-after-v10)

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

1. In **Author**, choose a content pack or **Add a pack**. Give each new pack its own slot, pack ID and schema version, then declare exact dependencies in **Pack settings**. You can edit multiple packs before staging. Stage each pack in turn on the working revision to assemble the catalogue.
2. Choose a category, search for a record or add one. Quests, workshop actions and dungeons also have filters. The editor groups related fields, such as quest objectives, merchant offers and dungeon waves. On a narrow screen, pick a **Content category** and switch between **Browse** and **Editor**. **Workshop** edits recipes and training directly on the dialogue choice that owns them. Use **Open in dialogue** to see the choice in context.
3. Use **Find** to look up catalogue entries by name or ID. Authored references come from the open pack and eligible declared dependencies in the working revision. Stage a pack before referencing it through the picker. You can enter an exact reference directly while assembling packs in a different order.
4. Use **Stage new revision** in the editor toolbar to save an immutable snapshot of the whole catalogue. The toolbar shows whether the current draft is saved in this browser tab. **Pending drafts** lists the tab’s unstaged work across the workspace. **Advanced JSON** edits or imports the same manifest and preserves supported fields when you switch modes. Manifests that the structured editor cannot open are still available in Advanced JSON.
5. Open **Validation** and choose **Validate revision** to check the complete saved catalogue, including dependencies and persistent quest shapes. Catalogue validation checks the saved snapshot. A separate workspace check lists all pending drafts and blocks **Select for restart** until you stage or discard them. When the validator identifies a specific pack and field, **Edit flagged pack** opens the relevant editor and focuses the field where possible.
6. Use **Select for restart**, confirm the selection and restart the same desktop host with the same catalogue and state directory. **Revisions** shows the running and selected revisions and lets you open an older revision. To roll back, open the older revision, validate it, select it and restart. Committed player progress and rewards remain stored. **Players** opens read-only saved-state inspection. See [publication and recovery](sce-beta.md#publication-and-recovery) if the selected revision prevents startup.

## Staging after another save

**Stage new revision** and **Remove this pack in a new revision** stage from the working revision. Ordinary staging requires that revision to be the latest saved revision at commit time. Studio can stage incomplete manifests and dependencies for later repair. Validation and release selection still check the saved catalogue. [Shared revision admission](sce-authoring-cli.md#revision-and-draft-boundary)

When another tab or the CLI stages first, Studio keeps the pending draft and offers **Open latest revision**. If the saved manifest for the draft’s slot is unchanged, continue editing or stage from that newer revision. If the saved manifest changed or the slot was removed, review **Compare saved manifest**, merge any needed changes into your draft, then choose **Use this revision as draft base** and confirm. If a new draft’s slot is now occupied, choose another slot or open the saved pack to reconcile the contents there.

To deliberately stage from the historical base after a stale refusal, choose **Stage as historical branch** and **Confirm historical branch**. The child becomes the latest saved revision. Changes present only in newer revisions are excluded. When staging is unconfirmed, check **Revisions** and inspect the saved manifest before retrying. If it already matches your draft, use **Discard local draft** after confirming the save.

## Draft lifecycle

A draft belongs to the signed-in account and browser tab. Its identity records the original revision and pack slot. Its base records the saved manifest it was edited against. The draft keeps the same identity when you open a different revision or deliberately change its base. Use the same tab for recovery after reload. Stage drafts to store them on the server. Drafts do not sync between tabs or devices. If tab storage is full or unavailable, the editor retains the draft in memory and warns before leaving the page.

The authoring CLI can read and validate server revisions after they have been staged. Unstaged browser drafts are visible only in their originating Studio workspace. Use that workspace to resolve its pending drafts before coordinating a release across the two interfaces. [Shared server lifecycle and draft boundary](sce-authoring-cli.md#revision-and-draft-boundary)

| Contract | Workspace behavior |
| --- | --- |
| DL-01 · Preservation | Pack switching, workspace navigation, reloads in the same tab and editor mode changes retain pending text. **Advanced JSON** keeps its exact text until you make a structured edit, which serializes the supported manifest fields. |
| DL-02 · Visibility | **Pending drafts** is available across Author, Validation, Revisions and Players. It shows each draft’s base and opens its original context when the pack slot is absent from the working revision. |
| DL-03 · Revision continuity | Staging consumes only the submitted draft after the server confirms the new immutable revision. Other packs remain pending. Open them on the new working revision to keep editing against an unchanged saved manifest. Historical drafts stored by older versions keep their original identities. If a slot has multiple drafts, pick which one to open. |
| DL-04 · Conflict protection | If the saved manifest differs from the draft’s base, the editor keeps the draft and disables staging. Use **Compare saved manifest** and **Advanced JSON** to review or merge changes. Choose **Use this revision as draft base** and confirm when the draft is ready to replace that manifest. You can also open the draft’s base revision and continue there. A new pack with an occupied slot must be renamed before staging. |
| DL-05 · Explicit discard | **Discard local draft** clears the chosen draft only after confirmation. Removing a saved pack requires resolving drafts for that slot first. Importing over edited manifest text requires confirmation. |
| DL-06 · Release integrity | **Validate revision** checks the saved catalogue through the existing server loader. **Select for restart** also requires a workspace with no pending drafts, including drafts from other revisions. The saved catalogue can pass validation while release selection is blocked. This workspace guard applies to the Studio tab. The managed API continues to validate immutable server revisions and check the expected selection. |
| DL-07 · Failure recovery | A refused or unconfirmed stage leaves the draft listed under the same identity with the same text and slot. Fix the error and retry from the editor. Review **Revisions** if a response was interrupted after the server may have saved a revision. |

## Supported authoring

| Area | Structured controls |
|---|---|
| Packs and dependencies | Slot, pack ID, schema version, exact dependency version and scope |
| Placements | Public map, NPC template and interaction, position and facing, ordinary monster groups and spawn points |
| Quests and dialogue | Legacy hunt, authored objectives, level and completion prerequisites, start and turn-in conditions, rewards, dialogue entries, nodes, choices and supported actions |
| Merchants and workshop | Merchant offers and prices using stock commodities and their existing limits, trainer skill and rank, recipes, costs and outputs through dialogue actions |
| Encounters and dungeons | Dialogue and realm-time scheduled world encounters, spawn points and participation rewards, solo and cooperative rooms, waves, ordinary enemies and bosses, time limits and clear rewards |
| Revision operations | Stage changes or slot removal, inspect history, validate, select, restart and roll back |

The catalogue picker uses the local compatibility export. The full revision validator checks placement, interaction ownership, item compatibility and recorded quest shapes. Placement uses numeric coordinates on the existing map and navigation grid. Dialogue is edited as entries, nodes and choices without a graph canvas. Activation requires an explicit restart. Client presentation depends on the existing client adapters and the matching export. Realm-wide economy measurement remains `NotMeasured`. [SCE manifest schemas, constraints and examples](crf-content-packs.md)

## Workspace screenshots

The initial Studio placed revision controls, expandable authoring forms and player lookup in one page. The workspace opens directly into authoring. Pack choice, searchable records and the open editor are visible together at desktop widths. The editor toolbar stays in view while long record sections scroll below it.

| View | Browser evidence |
|---|---|
| Authoring | [Quest briefing](sce-content-studio/01-quest-workspace.png), [authored reference search](sce-content-studio/02-authored-reference.png), [dialogue](sce-content-studio/03-dialogue.png), [recipe editor](sce-content-studio/04-workshop.png) |
| Drafts | [Two pending packs](sce-content-studio/11-two-pending-drafts.png), [valid catalogue with selection blocked](sce-content-studio/12-saved-valid-release-blocked.png), [manifest conflict review](sce-content-studio/13-conflict-review.png), [failed stage recovery](sce-content-studio/14-failed-stage-keeps-draft.png) |
| Release | [Unresolved dependency and repair](sce-content-studio/05-validation.png), [revision selected for restart](sce-content-studio/06-revisions.png) |
| Responsive authoring | [Light theme](sce-content-studio/07-mobile-light.png), [dark theme](sce-content-studio/08-mobile-dark.png) |

## Reproduce the browser and gameplay exercise

The opt-in test launches an isolated desktop host using invented fixture data. Chromium authors eight packs through the panel, compares every staged manifest to its fixture, and exercises draft recovery, catalogue search, content filters, the workshop, mode switching and an unresolved dependency. A second browser phase edits two packs, stages them sequentially, checks draft recovery from historical revisions and reloads, resolves a manifest conflict, and verifies a real staging refusal and explicit discard. It checks that catalogue validation can pass while pending work blocks release selection. The game-protocol checks after restart cover quest and dialogue progression, merchants, training and crafting, timed encounters and solo and cooperative dungeons. The test then selects the empty initial revision, restarts again and checks that committed state survives rollback. Running the test requires Node.js and Playwright with Chromium.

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

Set `RO3EMU_STUDIO_CHROMIUM` to the absolute path of an installed Chromium-compatible executable to use it instead of the Playwright browser. [Browser driver](../../tests/Ro3Emu.Tests/Fixtures/ContentStudio/browser.cjs) · [Draft lifecycle replay](../../tests/Ro3Emu.Tests/Fixtures/ContentStudio/drafts.cjs) · [Campaign test](../../tests/Ro3Emu.Tests/StoryOptionalSandboxTests.ContentStudio.cs)

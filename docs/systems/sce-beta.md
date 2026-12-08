# Phase 1C — SCE Beta authoring and administration

SCE Beta gives a desktop operator a browser-based manifest editor, revision history, catalogue validation and read-only player inspection. It uses the accepted SCE Alpha pack formats and startup pipeline. The game server still owns action admission, quest progress and settlement.

## Phase 1C closure

The operator accepted CRF-20 at `ad99307b8746bc865c795a0d09836f6bcdbe8e9e` after independent qualification of the managed workflow and RIL-I01–I07. Phase 1C is closed. The same revision is the accepted SCE v1.0 product baseline. CRF-20 retains the independent verdict (`t54oidii55hzolmokf7hhct2`) and operator acceptance (`jhjvkpslalgtd2hqip4cpv3v`). The Phase 1 closure carried forward the dedicated authoring CLI requirement, which CRF-29 implements for separate qualification. [Accepted SCE v1.0 scope](custom-rpg-foundation.md#phase-1-closure) · [SCE Authoring CLI](sce-authoring-cli.md)

## Implementation sequence

CRF-20 built on the accepted Alpha baseline. It delivered the immutable revision store and catalogue validation, the desktop authoring and inspection panel, and the release and rollback exercise through ordinary game protocol. [SCE Alpha closure](sce-alpha.md#phase-1b-closure)

[SCE Content Studio](sce-content-studio.md) builds on this workflow with structured authoring in the same panel. The original JSON workflow and the Phase 1C qualification are recorded below.

## Start the managed desktop

Use the [story-optional desktop launch](story-optional-sandbox.md#start-an-isolated-desktop-host) and append the following arguments. Use a dedicated desktop account that exists in this host's database. You can create or sign in to that account through the normal local game login. Assign its account name the panel's `admin` role. The desktop panel accepts the existing panel sign-in and two-factor flow.

```sh
--Ro3Emu:CrfManageContent=true \
--Ro3Emu:Panel:Enabled=true --Ro3Emu:Panel:Port=15381 \
--Ro3Emu:Panel:BindAddress=127.0.0.1 \
--Ro3Emu:Panel:Roles:local-content-operator=admin
```

Leave `CrfContentPackDir` and `CrfContentPackDirs` unset. The panel uses a separate port on the same loopback address as the game and rejects proxy and public URL settings. Open `http://127.0.0.1:15381/admin/content`. The managed desktop exposes the content and account pages. It disables panel account registration and game administration from the panel.

The first managed launch selects revision 0, an empty authored catalogue. To migrate a file-backed catalogue, use the same isolated CRF `DataDir` and compatibility catalogue. Import each existing `manifest.json` into a separate slot, using the latest draft as the base for each successive import. Select and activate the complete catalogue before resuming play. Preserve authored pack and entry IDs to retain the associations with saved progress and settlements. File-backed startup remains available through the original options when management is disabled.

## Author, validate, publish and play

1. Open a revision from **Recent revisions** or by its ID. Add a slot with a name such as `trail-crossing`, then paste a manifest, load a JSON file or edit a starter manifest. Open an existing slot to change its contents or stage its removal. Every staging operation creates a new immutable revision from the open revision. Slot names organize manifests. References use the IDs declared inside the manifests. Ordinary staging requires the latest saved revision. [Studio stale-base recovery and historical branching](sce-content-studio.md#staging-after-another-save)
2. Inspect the pack IDs, manifest schema versions and declared dependencies in the revision. Select **Validate revision** to run SCE's full catalogue validation against the current compatibility data and the recorded quest shapes. The first failure gives the slot path, field or qualified identity where available. Edit that slot in a new revision and repeat. Stage dependent packs together before selecting the complete revision.
3. Choose **Select for restart** after validation. The server revalidates the revision and checks that the current selection still matches the one shown by the panel. Restart the same desktop server with the same `DataDir` and catalogue. After startup, confirm **Running** shows the expected revision and launch the game with the applicable existing client interactions.
4. Look up a character by exact name or ID on the content page. It shows saved base and job progression, quest attempts, the 50 most recent retained receipts for that character, and up to 50 authored dungeon reward obligations with pending entries first. These are committed records. Receipt retention applies. Use the settlement tools for whole-realm reports.
5. To revise content, stage edits from the selected version and repeat validation and restart. To roll back, open an older revision, validate it, select it and restart. The content selection changes without restoring a database backup. Already committed rewards, characters and quest progress remain in the same database. Completed settlements keep their original replay identities.

The editor accepts all [SCE manifest versions](crf-content-packs.md), including actor and spawn placement, quests and dialogue, merchant offers, timed encounters, solo and cooperative dungeons, recipes, trainers and rewards. Use the linked manifests in that reference for complete examples. They use invented assets and IDs for the synthetic catalogue. With a desktop export, supply assets, navigation points and interaction IDs valid for that export. Client presentation depends on the matching unchanged client's existing capabilities.

## Publication and recovery

Revisions store immutable manifests in the desktop database. A revision references the entire catalogue, and each revision records its parent and author. Editing an inactive revision can branch the history. A staged draft can be invalid while an operator assembles its dependencies. **Validate revision**, **Select for restart** and startup run full catalogue validation. Selection and its audit record commit together. The game continues using the running revision until the next successful startup. A selected revision that fails startup checks admits no player and requires recovery or a compatible catalogue.

If startup fails after selection, launch with the same settings and append `--Ro3Emu:CrfContentRecovery=true`. The desktop starts with an empty authored catalogue and keeps the selected revision and player records. Use the panel to validate and select a usable revision, including revision 0 if necessary. Remove the recovery flag and restart before resuming authored play.

Quest shape checks protect persistent progress across edits, removals and reintroduction. Give a materially different quest a new ID when the existing shape check rejects the change. Older revisions are subject to the same checks against the present catalogue and saved identities. Unfinished in-memory dialogue, encounter and dungeon sessions follow SCE's restart policies. Existing persisted obligations continue through their gameplay recovery path.

The Beta editor works with JSON and reports one validation failure at a time. It has no asset browser, specialized quest graphs or automatic restart. Detailed ledger reconciliation remains available through the existing [settlement tools](durable-settlement.md). This workflow uses the current client adapters. Export-backed and visual checks require the matching local export and client.

## Reproduce the workflow

```sh
dotnet build src/Ro3Emu.Server/Ro3Emu.Server.csproj -c Release
RO3EMU_NO_CLIENT_DATA=1 dotnet test tests/Ro3Emu.Tests -c Release --filter 'FullyQualifiedName~StoryOptionalSandboxTests.ManagedContent'
RO3EMU_NO_CLIENT_DATA=1 dotnet test tests/Ro3Emu.Tests -c Release --filter 'Category!=Slow'
```

The managed-content tests start isolated desktop hosts with an invented catalogue. They use the same HTTP mutations as the editor and the normal game protocol to accept a staged quest, fight its monsters and turn it in. They check persisted progress and the receipt across an edit, restart and rollback. The tests also exercise missing dependencies, incompatible quest edits, stale selections, recovery and the panel's authorization and port boundaries. See the [test fixture](../../tests/Ro3Emu.Tests/StoryOptionalSandboxTests.ContentManagement.cs).

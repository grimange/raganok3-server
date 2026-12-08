# SCE Authoring CLI

`scectl` discovers compatible RO3 assets, validates RPG content and manages immutable SCE revisions over the dedicated desktop panel. The CLI is tracked under CRF-29. [Desktop roadmap](custom-rpg-foundation.md#roadmap-after-v10)

## Install and connect

Use a checkout of the CRF desktop revision that provides `scectl` and Node.js 22 or later. The CLI uses Node's standard library. Run the repository launcher directly, or link it into a directory on your `PATH`.

```sh
./scripts/crf/scectl --help
mkdir -p "$HOME/.local/bin"
ln -s "$PWD/scripts/crf/scectl" "$HOME/.local/bin/scectl"
export PATH="$HOME/.local/bin:$PATH"
```

Run the matching desktop server with managed SCE enabled and its dedicated loopback panel. The default CLI URL is `http://127.0.0.1:15381`. Set `SCECTL_URL` or pass `--url` for a different dedicated port. The CLI accepts a numeric loopback URL. Connected commands use the same allowlisted Admin, second-factor policy and CSRF controls as Content Studio. [Isolated server setup](sce-content-studio.md#start-the-local-panel)

Provide `SCECTL_ACCOUNT` and `SCECTL_PASSWORD` from the local credential source and, when required, `SCECTL_OTP` with a current code. The CLI takes credentials through the environment. For a sequence of commands, create a session in a private directory, then remove the credentials from the command environment.

```sh
export SCECTL_SESSION="$CRF_STATE/scectl-session.json"
scectl auth login
unset SCECTL_PASSWORD SCECTL_OTP
scectl status
scectl auth logout
```

The session file is owner-only and tied to the exact panel origin. Keep it in disposable local state. A restart or session expiry requires a fresh login. A connected command without a session file signs in for that command using the same environment variables.

If `status` reports `running: null`, the host is in content recovery mode. Inspect the selected revision and schedule a usable target through the same release commands. Restart with recovery mode disabled to resume authored play. [Managed publication and recovery](sce-beta.md#publication-and-recovery)

## Command reference

Run `scectl --help` to discover commands and `scectl COMMAND --help` for flags. All authoring paths accept UTF-8. `--file -` reads a manifest from standard input. `--out` creates a new file and refuses an occupied path. Without `--out`, manifest-producing commands return the exact text in `result.manifestText` and its digest in `result.sha256`.

| Command | Required inputs and behavior |
| --- | --- |
| `auth login`, `auth logout` | Use `--session FILE` or `SCECTL_SESSION` to create or revoke a panel session. |
| `status`, `capabilities` | Read running, selected and latest revisions, pending restart, API version, schema range, catalogue kinds and limits. |
| `schema list`, `schema show` | Offline. Show supported versions or give `--version N` and optionally `--section LABEL` for fields, variants and catalogue hints. |
| `catalogue search`, `catalogue inspect` | Give `--kind KIND` and optional `--query TEXT` for search, or `--id N` for exact inspection. Use `--npc N` with `interaction` to check template ownership. |
| `pack create` | Offline. Give `--id ID --version N` with optional `--out FILE` to generate a scaffold for authoring. |
| `pack inspect`, `pack import` | Offline. Give `--file FILE` to parse and hash JSON, and `--out FILE` to import a byte-preserving copy. |
| `pack export` | Give `--revision N --slot SLOT` and optionally `--out FILE` to retrieve the exact saved manifest. |
| `validate candidate`, `revision stage` | Give `--base N --slot SLOT --file FILE`, or use `--remove` and a digest. Use `--expect-sha256 HASH` when editing an existing slot. Use `--branch` for a deliberate child of a historical base. Candidate validation and stage `--dry-run` are read-only. |
| `validate revision`, `revision show` | Give `--revision N` to validate the saved catalogue or to inspect its parent, packs and dependencies. |
| `revision history` | Read revisions newest first. Use `--before` with the returned `nextBefore` until the page is empty. |
| `revision diff` | Give `--from N --to N`. Use `--slot SLOT` for one slot and add `--details` to include both exact manifest texts. |
| `release select`, `release rollback` | Give `--revision N --expect-selected N` with exactly one of `--dry-run` or `--apply`. Rollback takes a target whose revision ID is lower than the expected selection. Both operations validate the target. Apply schedules it for the next operator-controlled restart. |

Results use one JSON object per invocation. Success carries `{"ok":true,"result":...}`. Failure carries `{"ok":false,"diagnostics":[{"code":"...","message":"..."}]}` and a nonzero exit. Diagnostic fields can include HTTP status or mutation context. Parse the code for control flow and retain the message for investigation.

| Exit | Meaning |
| --- | --- |
| 0 | Command completed |
| 2 | Invalid command, option or connection URL |
| 3 | Authentication, authorization or session policy refusal |
| 4 | Invalid input, content or dependencies, or a saved revision refused validation |
| 5 | Stale base, slot digest conflict or stale release selection |
| 6 | Managed API, revision, pack or compatible asset unavailable |
| 7 | Local file or execution failure |
| 8 | Panel transport or reply failure, including `mutation-unconfirmed` |

## AI worker workflow

1. Read `capabilities`, `status`, and command help. Use `schema show` for the version you plan to author. The schema fields come from the same metadata as Studio's structured editor. Check the manifest reference for field, cross-pack and policy constraints. [SCE manifest reference](crf-content-packs.md)
2. Use catalogue search and exact inspection to get scene, template, interaction and reward IDs from the current host. Use `revision show` to confirm dependency IDs and exact schema versions. Use `pack create` for a new slot or `pack export` for an existing slot. Author one manifest at a time and put dependencies ahead of consumers when staging.
3. Pin the working base explicitly. When replacing or removing a slot, save the exported SHA-256 from that base. Validate the full candidate, stage it and inspect the returned revision. Carry that revision into the next stage if it is still latest. On a conflict, compare manifests and decide whether to merge onto the current base or create an intentional branch. [Example campaign manifests](../../tests/Ro3Emu.Tests/Fixtures/ContentPacks)
4. After validation and review, preview the release using the selected revision you inspected. Apply only with authorization to schedule the release. Restart the isolated host under operator control and verify the running revision. To roll back, preview and apply the older target using the current selection, then restart again. [Managed publication and recovery](sce-beta.md#publication-and-recovery)

```sh
# Start with the latest revision ID read from scectl status.
base=0
scectl schema show --version 1 --section Placements
scectl catalogue search --kind scene --query synthetic
scectl pack create --id trail-crossing --version 1 --out trail-crossing.json
# Populate the manifest with assets from the target catalogue before validating.
scectl validate candidate --base "$base" --slot trail-crossing --file trail-crossing.json
scectl revision stage --dry-run --base "$base" --slot trail-crossing --file trail-crossing.json
scectl revision stage --base "$base" --slot trail-crossing --file trail-crossing.json
# Use the revision returned by the stage and the previously observed selection.
scectl revision show --revision 1
scectl release select --revision 1 --expect-selected 0 --dry-run
```

## Revision and draft boundary

Both interfaces use the same staging transaction. An ordinary stage or removal must name the latest saved revision as its base. The writer checks that base and creates the immutable child in the same transaction. A stale request creates no revision. The CLI reports exit 5 with `stale-base`. Studio receives HTTP 409 with `stale-base` and the latest revision reported by the writer. A historical child requires explicit branch intent via `--branch` or Studio’s branch confirmation. The child becomes the latest revision and includes only the chosen base plus the submitted change.

The CLI checks the expected digest for an existing slot and validates the complete candidate with the same loader, compatibility catalogue and recorded quest shapes used by Studio and startup. Staging does not change the release selection or running revision. Selection uses the existing compare-and-set operation and startup activates the selected revision. Rollback preserves saved player state.

Content Studio can stage a catalogue while assembling dependencies. The CLI guarded stage requires the entire candidate to pass validation. Studio's DL-01–DL-07 draft lifecycle applies to the signed-in account and originating browser tab. Browser-local unstaged drafts are invisible to the CLI. CLI release commands validate an immutable saved catalogue and compare the selection. Check the Studio workspace for pending drafts when coordinating a release across both tools. [Studio draft lifecycle](sce-content-studio.md#draft-lifecycle)

On exit 8 with `mutation-unconfirmed`, inspect `status`, `revision history` and the target manifests. A timed-out or lost response can follow a successful write. Compare the new revision's parent, slot and digest with the diagnostic before choosing a next operation. For a release, compare the current selection with the requested target. Local author files remain available for recovery.

## Reproduce desktop qualification

The opt-in fixture uses real CLI subprocesses, Chromium, a disposable managed host, a synthetic compatibility catalogue and normal game protocol bots. It discovers schemas and compatible assets, builds eight manifests with cross-pack dependencies, stages each child, and compares exact bytes. It proves CLI-to-Studio and Studio-to-CLI editing, rejects invalid, stale and conflicting writes, previews and schedules activation, plays the campaign after restart, and rolls back while preserving committed progress. It also drops a confirmed staging response and recovers the saved revision through CLI status, history and manifest inspection. The unchanged-client presentation and real compatibility exports are outside this synthetic desktop exercise.

| Checkpoint | Observed worker result |
| --- | --- |
| Author and stage | Eight CLI stages produced revisions 1–8. Missing dependencies returned exit 4. Stale bases and occupied or changed slots returned exit 5. Dry runs left history and selection intact. |
| Shared history | Chromium opened revision 8, changed the Trail Guide manifest and staged revision 9. CLI diff identified the changed slot and returned both manifest texts. |
| Select and activate | Selection changed from 0 to 9 while revision 0 was still running. After restart, revision 9 was running and the campaign passed quest, merchant, crafting, training, encounter and solo/cooperative dungeon checks. |
| Recover and roll back | A committed stage with a dropped response returned exit 8. The CLI found revision 10 as a child of 9 with the expected manifest digest. Selection remained 9 until rollback to 0 was applied. After restart, authored actors were absent and quest completion and training persisted. |
| Shared admission | The stale Studio save returned HTTP 409 and left the pending text and history intact. After same-pack review, the next immutable child retained both edits. Different-pack reconciliation kept the other saved pack. Concurrent ordinary submissions from one base admitted one child. A historical child required confirmation and could hold an incomplete Studio draft, which the CLI rejected as a candidate. |

```sh
studio_deps=$(mktemp -d)
npm install --prefix "$studio_deps" playwright@1.61.1
"$studio_deps/node_modules/.bin/playwright" install chromium
results="$PWD/TestResults/scectl"
RO3EMU_SCECTL="$PWD/scripts/crf/scectl" \
RO3EMU_STUDIO_PLAYWRIGHT="$studio_deps/node_modules/playwright" \
RO3EMU_STUDIO_RESULTS="$results/browser" RO3EMU_NO_CLIENT_DATA=1 \
RO3EMU_TEST_PORT_RANGE=22000-24999 \
dotnet test tests/Ro3Emu.Tests -c Release \
  --filter 'FullyQualifiedName~SceCtl|FullyQualifiedName~ContentStudioBrowser|FullyQualifiedName~ManagedContent' \
  --logger 'trx;LogFileName=desktop.trx' --results-directory "$results"
```

The results directory contains the TRX, CLI command traces and browser screenshots. The shared-admission fixture writes its trace to `browser/revision-admission/admission.log` and captures stale refusal, same-pack reconciliation and explicit branching. It checks simultaneous submissions through both interfaces, the winning revision’s parent, draft recovery after a dropped response, and deliberate staging of an incomplete Studio catalogue. Use a fresh results directory when repeating the test. You can set `RO3EMU_STUDIO_CHROMIUM` to an installed Chromium-compatible executable. [CLI qualification driver](../../tests/Ro3Emu.Tests/Fixtures/SceCtl/qualify.cjs) · [Shared-admission browser and CLI scenarios](../../tests/Ro3Emu.Tests/Fixtures/ContentStudio/revision-admission.cjs) · [Host and gameplay checks](../../tests/Ro3Emu.Tests/StoryOptionalSandboxTests.SceCtl.cs)

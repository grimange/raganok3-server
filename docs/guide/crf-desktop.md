# CRF desktop operating model

Use the existing **RO3 Custom RPG Foundation** Kaneo project. Git holds the implementation and durable technical
guidance. Kaneo holds assignments, dependencies, evidence handoffs, verdicts and operator acceptance. CRF-10
gates desktop readiness (CRF-2) and the first implementation (CRF-3). CRF-1 owns the assessment and roadmap.

## Using the accepted SCE v1.0 baseline

Phase 1A–1D is closed. For reproduction, check out the immutable product commit
`ad99307b8746bc865c795a0d09836f6bcdbe8e9e` and use the desktop qualification inputs recorded in CRF-21.
`crf/desktop` is the fork publication branch and can advance independently of the product pin. The reviewed
readiness report and operator decisions are indexed in the [Phase 1 closure](../systems/custom-rpg-foundation.md#phase-1-closure).

Use the [managed JSON workflow](../systems/sce-beta.md) to stage, validate and select content, then restart
the isolated host to activate it. Revalidate older revisions before rollback on the same database.
Realm-wide economy remains `NotMeasured`.

The accepted CRF-24 baseline adds structured authoring and same-tab draft recovery. CRF-29 adds a
repository-local headless client for the shared managed store and is submitted for independent QA.
[Content Studio startup and release workflow](../systems/sce-content-studio.md) ·
[SCE Authoring CLI installation and commands](../systems/sce-authoring-cli.md)

## Delivering desktop CRF changes

Prefer a working server slice through the normal host and protocol entry points. Reuse the game loop, durable
settlement, typed configuration views and synthetic host. Keep stock behavior as the default. Qualify the
opt-in CRF behavior with invented fixtures, including the relevant failure and restart cases. Use the repository
build, test and formatting instructions. Record what actually ran and which claims it establishes.

Use separate desktop state, identities and ports. Before starting a host, verify effective loopback listen
and advertised addresses and the disposable data path. Keep live AP services, hosts, data and deployment
configuration out of the assignment. SCE v1.0 acceptance covers qualified desktop server behavior. CRF-2 can
report bounded observations of the unchanged client and remains non-blocking. Phase 2 owns player-visible
qualification and remains deferred pending a qualified RO3 client reconstruction baseline.

See [Story-Optional Sandbox](../systems/story-optional-sandbox.md) for the desktop server profile and its
protocol qualification.

For timing and performance qualification, use the [Runtime Execution Budget framework](../systems/runtime-execution-budget.md).

## Assignment and review

Use `Plan CRF-N`, `Work CRF-N` or `QA CRF-N` with the shared repository skill. Within an authorized assignment
the worker chooses implementation details, diagnoses failures, retries reversible operations and delivers
through verification. Continue independent in-scope work when one step blocks. Seek an operator decision for
a material scope change, an irreversible action beyond the assignment, a missing prerequisite only they can
supply, or final acceptance. Keep routine QA and corrections on the original ticket.

| Ticket entry | Include |
|---|---|
| Planner brief | Outcome, scope, predecessor tickets, executable acceptance criteria |
| Worker handoff | Branch and full commit, source baseline, changes, exact replay commands, observed results, unverified claims, remaining blockers and cleanup |
| Independent verdict | Reviewer, reviewed commit, independently reproduced criteria and results, scope and boundary checks, defects, verdict and rework if needed |
| Operator acceptance | Explicit decision on the reviewed revision and disposition of outstanding findings |

## Fork and desktop checkout

The desktop base is `8237991900b45cd546e380ceb46caa86c7b9d858` from the fork's `deploy/utcp-dev01`.
Use `origin` for `https://github.com/grimange/raganok3-server.git` and `upstream` for fetches from
`https://github.com/aethai/ro3emu-server.git`. The local `crf/desktop` branch tracks `origin/crf/desktop`.
For a new desktop checkout, fetch the fork, check out the submitted CRF revision on the desktop branch,
set its upstream with `git branch --set-upstream-to=origin/crf/desktop crf/desktop`, then run:

```sh
scripts/crf/setup-desktop
scripts/crf/verify-desktop
```

Setup installs the two versioned hooks in the clone's common Git hooks directory and preserves other hooks.
On hook changes, review the difference against the installed copy before replacing it. Re-run verification
after changing remotes, tracking or hooks. The pre-push hook checks every destination ref and permits only
updates under `refs/heads/crf/` via the canonical fork origin. The reference-transaction hook also blocks
local AP branch moves. Upstream's push URL resolves to a local non-repository. GitHub CLI defaults to the
fork. For a CRF topic PR explicitly pass `--repo grimange/raganok3-server --base crf/desktop` and the CRF
head branch. Verify the base repository and branch in any UI or API request before submission.

These safeguards apply to this desktop clone. Other clones and direct GitHub operations have their own
permissions. Keep hooks enabled and use the fork explicitly in external tools. Server-side protection changes
for the shared AP branch belong to its deployment owner.

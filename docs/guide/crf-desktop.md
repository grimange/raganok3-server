# CRF desktop operating model

Use the existing **RO3 Custom RPG Foundation** Kaneo project. Git holds the implementation and durable technical
guidance. Kaneo holds assignments, dependencies, evidence handoffs, verdicts and operator acceptance. CRF-10
gates desktop readiness (CRF-2) and the first implementation (CRF-3). CRF-1 owns the assessment and roadmap.

Use the [CRF strategic vision](../systems/crf-vision.md) for milestone scope and the
[MVP assessment](../systems/custom-rpg-foundation.md) for M1–M6. Operator acceptance of CRF-7 qualifies
the Phase 1A MVP. Plan Alpha, Beta and v1.0 in detail after MVP qualification. Operator acceptance of
SCE v1.0 completes Phase 1. Phase 2 also requires a qualified reconstruction baseline.

## Delivering Phase 1

Prefer a working server slice through the normal host and protocol entry points. Reuse the game loop, durable
settlement, typed configuration views and synthetic host. Keep stock behavior as the default. Qualify the
opt-in CRF behavior with invented fixtures, including the relevant failure and restart cases. Use the repository
build, test and formatting instructions. Record what actually ran and which claims it establishes.

Use separate desktop state, identities and ports. Before starting a host, verify effective loopback listen
and advertised addresses and the disposable data path. Keep live AP services, hosts, data and deployment
configuration out of the assignment. Phase 1 acceptance concerns server behavior. CRF-2 can report bounded
observations of the unchanged client. Client reconstruction and player-visible qualification belong to Phase 2.

See [Story-Optional Sandbox](../systems/story-optional-sandbox.md) for the desktop server profile and its
protocol qualification.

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

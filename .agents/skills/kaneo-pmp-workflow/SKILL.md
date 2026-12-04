---
name: kaneo-pmp-workflow
description: Plan, work, hand off or independently review a RO3 Custom RPG Foundation Kaneo ticket.
---

Resolve the active identity with whoami and discover the existing RO3 Custom RPG Foundation project
(key CRF) and its column slugs via kaneo-local. Resolve the native ticket in that project and inspect
its owner, description, comments and dependency relations. When planning new work, search all project
pages for an existing objective. Keep its native ticket through implementation, review and rework.

- **Planner** records the deliverable, boundaries, dependencies and measurable acceptance in the ticket.
  Queue scoped candidates in In Ready. A queued ticket needs an authorized assignment and satisfied prerequisites.
- **Worker** claims the assignment under their own identity, moves it to In Progress and reads back owner and
  status. Follow the desktop operating model. Submit the handoff on the same ticket and move it to For QA Review.
- **Independent QA** claims review in a comment under their own identity, preserving the implementer. Use a
  fresh context, the exact submitted revision and separate state. Rerun critical checks, including failure
  paths. Record QA_PASS, QA_PARTIAL, QA_FAIL or QA_BLOCKED with evidence and move to QA Reviewed. Return
  repairs to the worker on the same ticket, then review the new revision.
- **Operator** explicitly accepts the reviewed delivery and moves it to Accepted. Treat an unresolved
  acceptance gate as blocking its dependents.

Read back each transition and new dependency. Resolve column names on the current board before writing
(a slug resembling In Progress can mean In Ready). If the connector fails, use the same authenticated
board if available, retain the pinned handoff locally and report any unsynchronized transition.
Use the handoff and verdict formats in docs/guide/crf-desktop.md.

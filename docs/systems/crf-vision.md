# RO3 Custom RPG Foundation vision

The operator-approved vision for CRF is a comprehensive RPG development framework built on RO3Emu. It adopts
rAthena's philosophy of extensibility so authors can define their own worlds, progression and encounters
without requiring feature parity or direct reuse of rAthena's implementation.

## Phase 1 — Server Content Engine (SCE)

Separate authored content from the gameplay engine so ordinary content changes require no server recompilation.
Reuse RO3Emu's world, combat, economy and persistence services wherever practical. The server validates player
actions and owns their outcomes. CRF rules are opt-in so the standard profile preserves original gameplay.
Qualify the engine on the desktop through normal server routes, independently of stock-client presentation.

### Phase 1A — SCE MVP

Prove the architecture with one independently authored quest. A player accepts it from a pack-defined NPC,
earns durable credit for the specified kills and turns it in for exactly one reward. Pack-only edits change
the quest, and retry and restart recover its committed state. **Operator acceptance of CRF-7 completes Phase 1A.**
The existing implementation sequence and M1–M6 criteria govern that decision. [MVP assessment and roadmap](custom-rpg-foundation.md)

### Phase 1B — SCE Alpha

Expand the qualified MVP so authors can build an RPG across the following areas.

- Define quest objectives, chains, prerequisites, branches and repeatability.
- Place NPCs and give them conditional dialogue and services.
- Configure worlds, monster populations and regional rules.
- Define character progression and feature eligibility independently of the original storyline.
- Author shops, economy rules, crafting, drops and rewards.
- Build world events, dungeon encounters and raids, including cooperative play and party objectives.
- Give human and autonomous players shared contracts for interacting with authored content.

Introduce controlled scripting where concrete authoring requirements justify it.

### Phase 1C — SCE Beta

Make authoring practical with content schemas, validation, actionable diagnostics and an authoring CLI with
supporting tools. Integrate administration with the existing RO3Emu web panel. Give authors control over content
versions, dependencies and activation, with developer documentation, templates and reusable examples.

### Phase 1D — SCE v1.0

Qualify the integrated engine with a representative, independently authored RPG campaign. Its authors must be
able to build the campaign without routine server-core changes. Demonstrate authoritative gameplay, cooperative
encounters, reliable persistence, failure recovery, regression protection and reproducibility across the campaign.
**Operator acceptance of SCE v1.0 completes Phase 1.**

Qualify the MVP before designing the detailed Alpha, Beta and v1.0 architecture or decomposing those milestones
into tasks. Use what authors and workers learn from each playable server slice to scope the next one. Workers
choose implementation details within their authorized assignments. [Desktop operating model](../guide/crf-desktop.md)

## Phase 2 — Reconstructed Client Transformation

Begin once the operator has accepted SCE v1.0 and the RO3 Unity reconstruction has a suitably qualified baseline.
Integrate that client with the SCE. Give human players generic quest presentation, dialogue and custom content
interfaces. Support manual exploration and remove unwanted automatic navigation. Acceptance requires a fully
playable human-client experience.

## Phase 3 — RPG Gameplay Experiments

Create, play and evaluate independently designed RPG content on the integrated platform. Investigate meaningful
progression, player agency, exploration, combat, cooperative play, living-world behavior and interactions with
autonomous adventurers. Transfer validated design knowledge to Raganok Original. Qualify any proposed code or
asset reuse independently.

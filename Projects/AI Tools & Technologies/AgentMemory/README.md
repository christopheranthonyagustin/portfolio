# AgentMemory: Phase 1 assessment

[AgentMemory](https://github.com/rohitg00/agentmemory) records what coding agents do and lets them search it later. This folder assesses whether it could give Claude Code and Codex a shared memory, next to Mindora.

**Recommendation: proceed to a separate proof of concept**, standalone, with synthetic data, and with no change to Mindora. Nothing has been installed. It waits for the owner's approval.

| Item | Status (2026-12-20) |
|---|---|
| Source review (version 0.9.38, commit `67424cb`) | Done |
| Redaction rules run on synthetic secrets | Tested |
| Supersession rule run on sample decisions | Tested |
| Running server, capture, retrieval, speed, storage | Not tested |
| Mindora integration | Documented, not implemented |

## Why not more than a proof of concept
- **Fit is good:** it runs locally, has REST and MCP interfaces, and has capture hooks for both Claude Code and Codex.
- **Automatic capture is not safe as it stands:** its redaction missed common secrets in our test, and it has no filter for personal information.
- **Project isolation fails with our folder layout:** it names a project after its git repository, so Mindora, CareerOps and AI-Assistant would all be "portfolio".
- **Wrong replacements are possible:** two different facts with similar wording can replace each other.
- **The benefit is unproven:** Claude Code already keeps project memory files and Mindora has `PROJECT_STATE.md`. The test must beat that baseline.

## Documents
[Architecture](Architecture-Assessment.md) · [Compatibility](Compatibility-Matrix.md) · [Mindora integration plan](Mindora-Integration-Plan.md) · [Security and privacy](Security-and-Privacy.md) · [Evaluation plan](Evaluation-Plan.md) · [Test cases](Test-Cases.md) · [Known issues](Known-Issues.md) · [Roadmap](Implementation-Roadmap.md) · [Mindora ingestion compatibility](Mindora-Ingestion-Compatibility-Assessment.md) · [Ingestion test cases](Ingestion-Test-Cases.md)

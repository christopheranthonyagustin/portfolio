# AgentMemory: assessment and isolated proof of concept

[AgentMemory](https://github.com/rohitg00/agentmemory) records what coding agents do and lets them search it later. This folder tests whether it could give Claude Code and Codex a shared memory next to Mindora.

**Recommendation after the reviewed-notes experiment (2026-12-21): REJECT.** A `PROJECT_STATE.md` file given the same search did as well as reviewed notes, and AgentMemory's engine cannot run without writing outside its folder. Details in [Reviewed notes](Reviewed-Notes-Results.md). The earlier PoC result (CONTINUE RESEARCH, 2026-12-20) is in the [completion report](PoC-Completion-Report.md).

| Item | Status |
|---|---|
| Source review (Phase 1) | Done |
| Isolated install, version 0.9.38 | Implemented and verified |
| Redaction, deletion, recall, isolation, speed | Tested with synthetic data |
| Improved copy | Exists only in `poc/.cache`, built by a script |
| Hooks, MCP interface, embeddings quality, long running | Not tested |
| Reviewed-notes mode (`poc/notes`) | Implemented and tested with synthetic data, not deployed |
| Mindora integration | Documented, not implemented, not approved |

## Main results
- The release caught **15 of 85** synthetic credentials and no personal data.
- The improved copy caught all 85, but only **13 of 34** cases written to defeat it.
- The right memory came first for **15 of 19** questions, but for only 1 of 5 worded differently.
- Half of the questions with no answer still returned something, always with the top score.
- A correction made by the other agent did not replace the old decision.

## Documents
**Reviewed notes:** [Results and recommendation](Reviewed-Notes-Results.md)

**Proof of concept:** [Completion report](PoC-Completion-Report.md) · [Redaction benchmark](Redaction-Benchmark.md) · [Expanded security test cases](Expanded-Security-Test-Cases.md) · [Security and privacy](Security-and-Privacy.md) · [Memory results](Memory-Evaluation-Results.md) · [Performance](Performance-Results.md) · [Known issues](Known-Issues.md) · [Mindora integration plan](Mindora-Integration-Plan.md) · [Architecture](Architecture-Assessment.md)

**Phase 1, written before the tests:** [Compatibility](Compatibility-Matrix.md) · [Evaluation plan](Evaluation-Plan.md) · [Test cases](Test-Cases.md) · [Roadmap](Implementation-Roadmap.md) · [Mindora ingestion compatibility](Mindora-Ingestion-Compatibility-Assessment.md) · [Ingestion test cases](Ingestion-Test-Cases.md)

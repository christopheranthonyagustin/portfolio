# Recommendation: defer

## Why
1. **No problem to solve yet.** Mindora's queue and n8n already cover retries, recovery and saved progress. No measured failure points to orchestration.
2. **Wrong runtime for Mindora.** It would add a Python service beside a .NET application.
3. **The GPU is the limit.** More agent steps mean more calls to one small model.
4. **A closer alternative exists.** Microsoft Agent Framework offers workflows, checkpoints and approval in .NET.

Rejecting it would be too strong: approval inside a model-driven loop is a real strength, and the library is local and MIT-licensed.

## When to look again
When all three conditions in [Mindora use cases](Mindora-Use-Cases.md) are true, or when an approval workflow in n8n fails in a way that can be measured.

## Next step
None for LangGraph. If an approval workflow is needed, build it in n8n first. Cover Agent Framework in the planned Semantic Kernel investigation.

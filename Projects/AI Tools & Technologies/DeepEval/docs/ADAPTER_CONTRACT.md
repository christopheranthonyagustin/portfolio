# Adapter contract

The core (`deepeval_eval/`: checks, judge, metrics, scoring, self-test, comparison) never calls an application. An **adapter** does, and maps the application's output into one record, `deepeval_eval.common.AppResponse`. To evaluate another RAG application you write one adapter module and one `config/apps/<app>.json`; datasets, checks, judge, metrics and reports are reused.

## Interface (see `deepeval_eval/adapters/mindora_cli.py`)
```python
class Adapter:
    name: str
    def __init__(self, adapter_config: dict): ...
    def identity(self) -> dict            # executable / service version and hashes, for the manifest
    def verify_executable(self) -> dict   # SystemExit if the application is not the pinned build
    def prepare(self, run_id, snapshot_dir) -> dict   # isolated session: copy data, set env, record "before" state
    def ask(self, case_id, question, raw_dir) -> AppResponse   # one question; save the raw payload under raw_dir
    def finish(self) -> dict              # record "after" state, e.g. audit rows written to the copy
```
Register it in `deepeval_eval/adapters/__init__.py` (`get` and `normalizer`). If the application cannot be called at all (answers exported by another team), use the **replay** adapter: a JSONL file of answers is enough. `config/apps/example.json` with `datasets/examples/` is a complete replay-only example.

## The record
| Field | Meaning | Used by |
|---|---|---|
| `case_id`, `user_input` | dataset case and the question sent | all |
| `response` | answer text as the user sees it | answer checks; faithfulness, answer relevancy, hallucination, G-Eval |
| `retrieved_contexts`, `retrieved_sources` | passages the answer step saw, in rank order, and their source ids | contextual metrics, faithfulness; `reference_source_recall` |
| `cited_sources`, `citation_markers` | sources the answer actually cites; the markers found in the text | `cites_required`, `source_traceable` |
| `abstained` | the application declined to answer | abstention checks; answer metrics flagged not meaningful |
| `grounding_validated`, `route`, `retrieval_strategy`, `generator` | the application's own verdict and how it answered | reported; manifest |
| `draft`, `rejection_stage` | an internal draft the application rejected, if it exposes one | `--drafts` faithfulness experiment |
| `elapsed_ms`, `error` | timing; failures are recorded, never hidden | reported |
| `metadata` | anything else worth keeping (trace, claim checks...) | reported |

Leave a field empty when the application does not provide it; do not guess. Checks that need it report `n/a`. Source ids are compared by file stem, case-insensitively.

## Writing an adapter: checklist
1. Call only an interface you are authorized to use (API, CLI, export). Never read its database or index directly.
2. Isolate side effects: copy data, use a test tenant, point background services at nothing.
3. Pin the build (hash or version) and refuse anything else.
4. Save the raw payload of every call before normalizing it.
5. Write offline tests with recorded payloads (`tests/fixtures/`) before calling a live system.

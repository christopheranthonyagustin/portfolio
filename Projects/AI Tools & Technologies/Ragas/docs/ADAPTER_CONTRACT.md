# Adapter contract

The core framework (`ragas_eval/`) never calls an application directly. An **adapter** does, and maps whatever the application returns into one common record, `ragas_eval.contract.EvaluationRecord`. To evaluate a new RAG application, you write one adapter and one config file; the datasets, checks, judge and reports are reused as they are.

## The interface
```python
class Adapter(Protocol):
    name: str
    def describe(self) -> dict          # facts for the run manifest: application, interface, versions, binary hashes
    def verify(self) -> None            # raise SystemExit if the application or its data is not the pinned version
    def prepare(self, run_dir, run_id)  # isolated session for one run (copy a snapshot, open a sandbox, ...)
    def ask(self, case, raw_dir) -> EvaluationRecord   # ask one case, save the raw output under raw_dir
```
Register the adapter in `adapters/__init__.py` and add `config/apps/<app>.json` with at least `"adapter"` and `"dataset_dir"`. Add `"corpus_dir"` if the dataset pins source files, and `"snapshot_manifest"` if the application reads a frozen data folder.

## The common record
| Field | Meaning | Used by |
|---|---|---|
| `case_id`, `user_input` | dataset case and the exact question sent | all; `check` flags a question that differs from the dataset |
| `response` | the generated answer text | answer checks, Ragas answer metrics |
| `retrieved_contexts` | passage texts the answer step saw | Ragas context and faithfulness metrics |
| `retrieved_sources` | source id per passage | `reference_source_recall` |
| `cited_sources` | sources the answer **actually** cites (not every passage in context) | `cites_required` |
| `insufficient_evidence` | the application said it cannot answer | abstention checks |
| `grounding_validated` | the application's own grounding verdict, if any | reported |
| `route` | retrieval strategy used | reported |
| `generator` | model or mode that produced the text | reported |
| `keyword_only` | dense retrieval did not run | reported |
| `elapsed_ms`, `error` | timing, and the failure if the call failed (never hidden) | reported |
| `metadata` | anything else worth keeping | reported |

**Missing fields.** Not every application exposes all of these. Leave a field at its default (`None` or empty) when the application doesn't provide it; don't guess. Checks that need it then report `n/a`. For example:
- If there are no passages, Ragas context metrics are skipped for that case.
- If there is no abstention flag, `abstained` falls back to an empty response.

**Source ids.** Checks compare file stems case-insensitively (`file:projects/orion/api-spec-v2.md` matches `API-spec-v2`). Any stable id works if the dataset's `must_cite` and `reference_sources` use the same stems.

**Refusal text.** If the application's refusal quotes source excerpts, and those excerpts should not count as assertions, make sure the refusal sets `insufficient_evidence`. The forbidden-claim check already ignores quoted spans and a "Relevant excerpts:" list of `- ` lines (Mindora's format). Other formats may need a small change in `ragas_eval/checks.py::assertions`.

## Mindora mapping (`adapters/mindora_cli.py`)
| Common field | Mindora `query --json` |
|---|---|
| `response` | `Text` |
| `retrieved_contexts` / `retrieved_sources` | `evidence[].Text` / `evidence[].SourceUri` |
| `cited_sources` | `Citations[]` entries whose `Number` appears as `[n]` in `Text`. Mindora lists every passage in `Citations[]`, cited or not, so the list is not used as-is |
| `insufficient_evidence`, `grounding_validated` | `InsufficientEvidence`, `GroundingValidated` |
| `route`, `generator` | `route`, `Generator` |
| `keyword_only` | `Trace` mentions "keyword-only", "dense retrieval did not run" or "lexical only" |

Isolation:
- Before every run, the adapter copies the snapshot's data folder to `%TEMP%`, because Mindora writes an audit row per query.
- It points `MINDORA__DATAPATH` at that copy and sends Qdrant to an unused port.
- It refuses any executable whose SHA-256 differs from the pin.

## Replay mapping (`adapters/replay.py`)
Reads a JSONL file whose lines already use the common field names, keyed by `case_id`. Use it when answers are exported by another team, to re-check archived answers, or for the demonstration in `datasets/examples/`. A pinned `responses_sha256` makes the file tamper-evident.

## Writing a new adapter: checklist
1. Call the application only through an interface you are authorized to use: an API, CLI or export. Don't read its internal database.
2. Isolate side effects. If the application writes logs, audit rows or caches, point it at a copy or a test tenant.
3. Pin what you evaluate: a binary hash, an API version, or a model and index version in `describe()`, and refuse mismatches in `verify()`.
4. Save the raw output per case under `raw_dir` before normalizing.
5. Map fields as in the tables above. Write a unit test of `normalize` with a recorded payload, as `tests/test_mindora.py` does.

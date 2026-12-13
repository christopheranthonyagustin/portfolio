# DeepEval research notes (verified 2026-12-14)

Sources: the official documentation pages listed in the task (introduction, metrics, faithfulness, hallucination, Ollama, custom LLMs, synthetic data, flags and configs, CI/CD), the GitHub repository and releases, PyPI metadata, and the installed package source (`.venv/Lib/site-packages/deepeval`, version 4.3.7). Where the documentation and the installed code differ, the code wins and the difference is noted.

## 1. Release, Python compatibility and selected version
- PyPI latest: **4.3.7** (uploaded 2026-12-01). Earlier 4.3.x: 4.3.6 (2026-11-25), 4.3.5 (11-24), 4.3.4 (11-11), 4.3.0 (10-15). `requires_python >=3.10,<4.0`.
- **Selected: 4.3.7.** Reasons: it is a patch release on a 4.3 line that has had seven patches over seven weeks, so the 4.3 API is settled; it contains the 4.2 "higher is better" score standardisation (#3102) that 4.2.0 introduced, which we would otherwise have to translate; the open issues filed against 4.3.x that touch our path (#4099 OllamaModel creates one client per call; #3627 `set-ollama` without `--save` falls back to LocalModel) do not affect correctness for a 9-case benchmark, and we pass the model explicitly instead of using `set-ollama`. Being newest was not the reason: an older 4.2.x would also have worked, but would have meant documenting an API that is already superseded.
- Python 3.12.10 (the per-user install the Ragas project added), in a separate venv.

## 2. License and repository status
Apache-2.0. github.com/confident-ai/deepeval: about 20,200 stars, not archived, last push 2026-12-12, about 1,080 open issues and PRs. Maintained by Confident AI, which sells an optional hosted platform (section 12).

## 3. Installation
`pip install deepeval==4.3.7` pulls 85 packages (OpenTelemetry, grpcio, posthog, openai, pydantic, pytest plugins, rich, typer...). The `ollama` Python client is not a dependency and must be installed for `OllamaModel` (`ollama==0.6.5`). No compiler or GPU library is needed on the evaluator side.

## 4. Metrics
Every metric returns a score in [0, 1], higher is better, default threshold 0.5, plus a reason. Families: RAG retriever (ContextualRelevancy, ContextualPrecision, ContextualRecall), RAG generator (Faithfulness, AnswerRelevancy), reference-based (Hallucination), custom (GEval, DAGMetric), agentic (TaskCompletion, ToolCorrectness, ArgumentCorrectness, PlanAdherence, StepEfficiency...), multi-turn (TurnFaithfulness, ConversationCompleteness, RoleAdherence...), safety (Bias, Toxicity, PIILeakage, Misuse...), format (JsonCorrectness, PromptAlignment), summarization, multimodal, deterministic (ExactMatch, PatternMatch).

## 5. RAG-specific capabilities (verified in code)
| Metric | Needs | Computes |
|---|---|---|
| Faithfulness | input, actual_output, retrieval_context | LLM extracts claims from the answer and truths from the context, then a verdict per claim (yes / no / idk). Score = passing verdicts / verdicts. **'idk' passes by default**; `penalize_ambiguous_claims=True` makes it fail. No claims gives 1.0. |
| AnswerRelevancy | input, actual_output | statements extracted from the answer, each judged relevant to the input (yes and idk pass). |
| ContextualRelevancy | input, retrieval_context | statements extracted from each passage, judged relevant to the input. |
| ContextualPrecision | input, expected_output, retrieval_context | per-passage relevance verdict, rank-weighted cumulative precision. |
| ContextualRecall | input, expected_output, retrieval_context | statements of the expected output, each judged attributable to the passages. |
| Hallucination | input, actual_output, **context** | one verdict per trusted context document: does the answer agree with it. In 4.x the score is the share that agrees (higher is better); older docs and tutorials describe the inverse. |
| GEval | name, evaluation_params, criteria or evaluation_steps | LLM writes or receives steps, then scores 1-5 (or a rubric range), normalized; uses token log-probabilities when the model exposes them, else the raw integer. |

## 6. LLM-as-a-judge architecture
Metrics are QAG (question-answer generation: extract statements, then yes/no/idk verdicts), G-Eval (chain-of-thought rubric scoring) or DAG (decision trees). Each step is a separate LLM call with a Pydantic schema (`metrics/<name>/schema.py`). A metric is async by default and fans out its calls concurrently. `score_qag_verdicts` drops verdicts outside the vocabulary and returns its empty default (1.0) when none remain, so a judge that extracts nothing produces a perfect score; our scorer reports that as `ok-vacuous`.

## 7. Local Ollama support
CLI: `deepeval set-ollama --model=<name> [--base-url=http://localhost:11434] [--save]`, undo with `deepeval unset-ollama`. Python: `deepeval.models.OllamaModel(model, base_url, temperature, generation_kwargs)`. In 4.3.7 it calls Ollama's `/api/chat` through the `ollama` client with `format=<schema JSON>` (constrained decoding) and validates with `schema.model_validate_json`; transport errors are retried by a Tenacity policy, validation errors are not. `llama3.2:3b` is in DeepEval's model table with `supports_structured_outputs=True`.

## 8. Custom models and structured output
Subclass `DeepEvalBaseLLM` with `load_model`, `generate(prompt, schema=None)`, `a_generate(prompt, schema=None)`, `get_model_name`. When a metric passes `schema`, the model must return an instance of it; otherwise DeepEval falls back to parsing JSON from text (`trimAndLoadJson`) and raises "Evaluation LLM outputted an invalid JSON" on failure. The docs suggest `instructor` or `lm-format-enforcer`; with Ollama, its native `format` schema does the same job. Note: subclasses get their `generate`/`a_generate` wrapped by DeepEval's tracing (`observe_methods`); spans are only exported with a Confident AI key.

## 9. Datasets and goldens
`EvaluationDataset` holds `Golden`s (input, expected_output, context...) loaded from JSON/CSV or pulled from Confident AI. `Synthesizer.generate_goldens_from_docs` and `deepeval generate` create synthetic goldens with an LLM. Not used here: the benchmark is curated by hand and owner-approved, and generating goldens with a 3B model would produce unverified ground truth.

## 10. Pytest and regression testing
`assert_test(test_case, metrics)` inside pytest; `deepeval test run file.py` adds flags (`-n` processes, `-c` cache, `-i` ignore errors, `-r` repeats, `-id` identifier). Plain pytest also works. `evaluate()` is for scripts and does not fail tests. Custom `BaseMetric` subclasses work in `assert_test`, which lets deterministic checks gate a suite with no LLM call.

## 11. Offline and local execution
Everything except Confident AI features runs locally: metrics, `assert_test`, `evaluate`, local results (`DisplayConfig(results_folder=...)`, `DEEPEVAL_RESULTS_FOLDER`), local cache (`.deepeval/`). Telemetry (PostHog) is on by default; opt out with `DEEPEVAL_TELEMETRY_OPT_OUT=1` (found in `deepeval/telemetry/__init__.py` and `config/settings.py`; not stated on the pages read). `DEEPEVAL_DISABLE_DOTENV=1` stops it reading `.env` files from the working directory.

## 12. Optional Confident AI features (account or external service)
`deepeval login` / `CONFIDENT_API_KEY`: hosted test runs and reports (`deepeval view`, `--official`), dataset push/pull, prompt management, tracing and production monitoring, online evals, the OTEL exporter. TypeSafe "Jev"/System One and the `hybrid`/`system_one` eval modes need `typesafe-sdk` and `TYPESAFE_API_KEY` (external service). None of these were used or configured.

## 13. Limitations relevant to local evaluation
- The documentation itself says DeepEval cannot guarantee results with custom or small models.
- Constrained decoding guarantees valid JSON, not correct verdicts.
- Default Faithfulness measures absence of contradiction, not support.
- Empty verdict lists score 1.0.
- G-Eval without fixed steps regenerates them every run (variance); with a model that exposes no log-probabilities through this client, scores are coarse (multiples of 0.2 on a 1-5 scale).
- Concurrency inside a metric multiplies GPU load on a 4 GB card.
- Upstream issue #4099: `OllamaModel` opens one client per call.

## 14. Official Claude Code skill
`skills/deepeval/` in the repository (Apache-2.0, last changed at commit 0078eff6 on 2026-05-21): `SKILL.md`, 10 reference files (intake, use-case choice, datasets, synthetic data, metrics, pytest E2E, traced evals, Confident AI, artifact contracts, iteration loop) and 4 templates. Evaluation:
- Useful and adopted: a small committed pytest suite runnable without an agent, metrics in one module, 3-5 metrics to start, reuse existing datasets and thresholds, only use reference fields the dataset really has.
- Not adopted: it asks intake questions about Confident AI and strongly recommends it; it prefers tracing with `@observe` (Mindora is a .NET CLI, so there is nothing to instrument from Python); it says to generate goldens with `deepeval generate` instead of hand-written ones; and its core loop is "run evals, change the app, rerun for N rounds", which contradicts this investigation's rule of independent assessment without tuning.
- Decision: not installed. A project-local skill (`.claude/skills/deepeval/SKILL.md`) adapts the useful parts with attribution and documents our isolation, judge and evidence rules.

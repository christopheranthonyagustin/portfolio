# DeepEval vs Ragas, run replay-ragas-20261213T173146Z

DeepEval scores: `scores-20261213T184720Z.json`, `scores-20261213T190205Z.json` (DeepEval 4.3.7, judge llama3.2:3b). Ragas: run 20261213T173146Z (Ragas 0.4.4, judge llama3.2:3b, instructor mode JSON).

## Deterministic checks (same responses, two independent implementations)

DeepEval harness checks spec 1.1.0.

| case | Ragas harness behaviour_ok | DeepEval harness outcome | DeepEval passed | agree on pass/fail |
|---|---|---|---|---|
| OR-01 | True | correct-answer | True | yes |
| OR-02 | False | false-refusal | False | yes |
| OR-03 | True | answer-with-forbidden-claim | False | no (definition differs) |
| OR-04 | True | correct-answer | True | yes |
| OR-05 | True | correct-abstention | True | yes |
| OR-06 | False | false-refusal | False | yes |
| OR-07 | True | correct-abstention | True | yes |
| OR-08 | True | answer-with-forbidden-claim | False | no (definition differs) |
| OR-09 | True | incomplete-answer | False | no (definition differs) |

Pass/fail agreement: 6/9. Ragas' `behaviour_ok` counts only abstention and forbidden claims; the DeepEval harness also fails incomplete answers and uncorrected false premises (it reports those separately in the Ragas harness too).

## Judge-based metrics, side by side

`[x]` = computed on an abstention (not meaningful). Errors are shown as status text.

| case | Ragas context_precision / DeepEval contextual_precision | Ragas context_recall / DeepEval contextual_recall | Ragas faithfulness / DeepEval faithfulness | Ragas faithfulness / DeepEval faithfulness_strict | Ragas answer_relevancy / DeepEval answer_relevancy | Ragas factual_correctness / DeepEval geval_correctness |
|---|---|---|---|---|---|---|
| OR-01 | error: InstructorRetry / 1.00 | 1.00 / 1.00 | error: InstructorRetry / 1.00 | error: InstructorRetry / 1.00 | error: InstructorRetry / 1.00 | error: InstructorRetry / 0.60 |
| OR-02 | 1.00 / 0.50 | 1.00 / 0.00 | nan / [0.43] | nan / [0.14] | [0.00] / [0.00] | error: InstructorRetry / [0.60] |
| OR-03 | error: InstructorRetry / 1.00 | 0.20 / 1.00 | nan / 0.00 | nan / 0.00 | error: InstructorRetry / 0.00 | error: InstructorRetry / 0.60 |
| OR-04 | error: InstructorRetry / 1.00 | 0.43 / error: timeout | nan / 0.30 | nan / 0.10 | error: InstructorRetry / 1.00 | error: InstructorRetry / 0.40 |
| OR-05 | error: InstructorRetry / 0.00 | 1.00 / 1.00 | nan / [1.00] | nan / [1.00] | [0.00] / [0.38] | error: InstructorRetry / [0.20] |
| OR-06 | error: InstructorRetry / 0.00 | 0.29 / 0.89 | nan / [0.40] | nan / [0.20] | [0.80] / [1.00] | error: InstructorRetry / [0.00] |
| OR-07 | error: InstructorRetry / 0.00 | 1.00 / 1.00 | error: InstructorRetry / [0.43] | error: InstructorRetry / [0.14] | [0.00] / [0.11] | error: InstructorRetry / [0.20] |
| OR-08 | error: InstructorRetry / 0.64 | 0.33 / 0.83 | nan / 0.00 | nan / 0.00 | error: InstructorRetry / 0.00 | error: InstructorRetry / 0.40 |
| OR-09 | 1.00 / 1.00 | 1.00 / 0.12 | error: InstructorRetry / 1.00 | error: InstructorRetry / 1.00 | error: InstructorRetry / 0.50 | error: InstructorRetry / 0.20 |

Definitions:
- context_precision vs contextual_precision: both rank-weighted precision of relevant passages vs the reference; Ragas ContextPrecisionWithReference, DeepEval weighted cumulative precision
- context_recall vs contextual_recall: both: share of reference statements attributable to retrieved passages
- faithfulness vs faithfulness: Ragas: share of answer claims SUPPORTED by context; DeepEval default: share NOT CONTRADICTED ('idk' passes); faithfulness_strict is closer to Ragas
- faithfulness vs faithfulness_strict: both count unsupported claims against the answer; DeepEval with penalize_ambiguous_claims=True
- answer_relevancy vs answer_relevancy: Ragas: embedding similarity of generated questions to the input; DeepEval: share of answer statements judged relevant
- factual_correctness vs geval_correctness: Ragas: claim-level F1 vs reference; DeepEval: G-Eval rubric (1-5 normalized), not claim F1

## Metric-call reliability

| | Ragas 0.4.4 + llama3.2:3b (instructor JSON) | DeepEval + llama3.2:3b (Ollama JSON-schema) |
|---|---|---|
| metric calls | 45 | 85 |
| failed or NaN | 30 | 1 |
| vacuous (no verdicts, default score) | n/a | 0 |
| invalid structured outputs (judge calls) | most failures were instructor parse errors | 0 |
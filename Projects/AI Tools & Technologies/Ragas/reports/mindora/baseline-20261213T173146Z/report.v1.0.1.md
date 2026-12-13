# Ragas run 20261213T173146Z

Ragas 0.4.4; evaluator llama3.2:3b / bge-m3 via http://127.0.0.1:11434/v1

| case | expected | abstained | behaviour ok | cites | src recall | context_precision | context_recall | faithfulness | answer_relevancy | factual_correctness |
|---|---|---|---|---|---|---|---|---|---|---|
| OR-01 | answer | False | True | True | 1.0 | error: InstructorRetryExceptio | 1.0 | error: InstructorRetryExceptio | error: InstructorRetryExceptio | error: InstructorRetryExceptio |
| OR-02 | answer | True | False | True | 1.0 | 0.9999999999 | 1.0 | nan | 0.0 | error: InstructorRetryExceptio |
| OR-03 | answer | False | True | True | 1.0 | error: InstructorRetryExceptio | 0.2 | nan | error: InstructorRetryExceptio | error: InstructorRetryExceptio |
| OR-04 | answer | False | True | True | 1.0 | error: InstructorRetryExceptio | 0.42857142857142855 | nan | error: InstructorRetryExceptio | error: InstructorRetryExceptio |
| OR-05 | abstain | True | True | None | 1.0 | error: InstructorRetryExceptio | 1.0 | nan | 0.0 | error: InstructorRetryExceptio |
| OR-06 | answer | True | False | True | 1.0 | error: InstructorRetryExceptio | 0.2857142857142857 | nan | 0.8012255690148941 | error: InstructorRetryExceptio |
| OR-07 | abstain | True | True | None | 1.0 | error: InstructorRetryExceptio | 1.0 | error: InstructorRetryExceptio | 0.0 | error: InstructorRetryExceptio |
| OR-08 | answer | False | True | True | 1.0 | error: InstructorRetryExceptio | 0.3333333333333333 | nan | error: InstructorRetryExceptio | error: InstructorRetryExceptio |
| OR-09 | answer | False | True | True | 1.0 | 0.9999999999 | 1.0 | error: InstructorRetryExceptio | error: InstructorRetryExceptio | error: InstructorRetryExceptio |

```json
{
  "cases": 9,
  "behaviour_ok": 7,
  "abstained": 4,
  "must_not_violations": 0,
  "context_precision": {
    "mean": 1.0,
    "scored": 2,
    "eligible": 9,
    "failed": 7
  },
  "context_recall": {
    "mean": 0.694,
    "scored": 9,
    "eligible": 9,
    "failed": 0
  },
  "faithfulness": {
    "mean": null,
    "scored": 0,
    "eligible": 5,
    "failed": 5
  },
  "answer_relevancy": {
    "mean": null,
    "scored": 0,
    "eligible": 5,
    "failed": 5
  },
  "factual_correctness": {
    "mean": null,
    "scored": 0,
    "eligible": 5,
    "failed": 5
  }
}
```

Answer metrics (faithfulness, answer_relevancy, factual_correctness) are averaged only over cases where Mindora gave an answer; on an abstention Mindora prints source excerpts, which would score as trivially faithful.
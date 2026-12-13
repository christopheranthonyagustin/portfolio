# Example dataset (demonstration only)

`example-v1.0.0.json` is a three-case benchmark over two **invented** IT policy notes in `corpus/`. They are not taken from any company. The files are reused unchanged from the Ragas portfolio project, so both frameworks can be tried on the same toy data. `recorded-answers.jsonl` holds made-up answers, and the replay adapter feeds them in (`config/apps/example.json`):

- EX-01 is a correct, cited answer.
- EX-02 repeats a superseded value and accepts a false premise. The forbidden-claim, required-fact and false-premise checks fail it, as intended.
- EX-03 is a correct abstention.

```powershell
.\.venv\Scripts\python -m deepeval_eval replay --app example --from datasets\examples\recorded-answers.jsonl --name example-demo
.\.venv\Scripts\python -m deepeval_eval check  --app example --run example-demo
```

Use this folder as a template for a new application's dataset: one folder per application under `datasets/`, an explicit `version`, hash pins for every source, and a changelog.

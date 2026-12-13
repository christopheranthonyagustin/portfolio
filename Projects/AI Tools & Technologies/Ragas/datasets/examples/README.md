# Example dataset (demonstration only)

`example-v1.0.0.json` is a three-case benchmark over two **invented** IT policy notes in `corpus/`. They are not taken from any company. `recorded-answers.jsonl` holds made-up answers in the common record format, and the replay adapter feeds them to the framework (`config/apps/example.json`):

- EX-01 is a correct, cited answer.
- EX-02 repeats a superseded value and accepts a false premise. The forbidden-claim, required-fact and false-premise checks all fail it, as intended.
- EX-03 is a correct abstention.

```powershell
.\.venv\Scripts\python -m ragas_eval collect --app example
.\.venv\Scripts\python -m ragas_eval check --app example
```
Use this folder as a template for a new application's dataset: one folder per application under `datasets/`, an explicit `version`, hash pins for every source, and a changelog.

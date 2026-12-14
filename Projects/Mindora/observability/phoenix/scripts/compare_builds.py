"""Compare Mindora builds as Phoenix experiments on one dataset (2026-12-14).

    .venv\\Scripts\\python.exe -I scripts\\compare_builds.py <dataset-name> <label>=<responses.jsonl> [...]

Each build's recorded answers (DeepEval collect runs on the same disposable Orion snapshot) are replayed as an experiment
with the same deterministic evaluator, so Phoenix shows the builds side by side per example. No model is called.
"""
from __future__ import annotations

import json
import re
import sys
from pathlib import Path

from phoenix.client import Client


def required_facts(output, expected):
    missing = [rx for rx in expected["required_facts"] if not re.search(rx, output["answer"])]
    ok = not missing and (output["grounded"] or expected["expect"] != "answer")
    return {"score": 1.0 if ok else 0.0, "label": "pass" if ok else "fail",
            "explanation": f"missing {missing}" if missing else ("not grounded" if not ok else "all facts present")}


def main() -> int:
    client = Client(base_url="http://127.0.0.1:6006")
    dataset = client.datasets.get_dataset(dataset=sys.argv[1])
    for arg in sys.argv[2:]:
        label, path = arg.split("=", 1)
        rows = {}
        for line in Path(path).read_text(encoding="utf-8").splitlines():
            if line.strip():
                r = json.loads(line)
                rows[r["user_input"]] = {"answer": r.get("response") or "", "grounded": bool(r.get("grounding_validated"))}

        def replay(input, _rows=rows):
            return _rows.get(input["question"], {"answer": "", "grounded": False})

        client.experiments.run_experiment(dataset=dataset, task=replay, evaluators=[required_facts],
                                          experiment_name=f"replay-{label}", experiment_metadata={"build": label, "responses": Path(path).parent.name},
                                          print_summary=False)
        passed = sum(required_facts(replay({"question": e["input"]["question"]}), e["output"])["score"] for e in dataset.examples)
        print(f"{label}: required_facts pass {int(passed)}/{len(dataset.examples)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())

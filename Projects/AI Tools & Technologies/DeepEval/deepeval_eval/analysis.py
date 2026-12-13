"""Post-hoc structural analysis of saved DeepEval results: does every extracted claim/statement have
exactly one verdict? DeepEval scores whatever verdict list comes back, so a short or long list makes
the score meaningless even when the JSON was valid."""
from __future__ import annotations

import glob
import json
from pathlib import Path


def mismatch(metric: str, ev: dict) -> str | None:
    if not ev:
        return None
    items = ev.get("claims") if "claims" in ev else ev.get("statements")
    v = ev.get("verdicts")
    if isinstance(items, list) and isinstance(v, list) and len(items) != len(v):
        return f"{len(v)} verdicts for {len(items)} items"
    return None


def analyse_scores(path: Path) -> dict:
    d = json.loads(path.read_text(encoding="utf-8"))
    out = {"file": path.name, "checked": 0, "mismatched": []}
    for row in d["rows"]:
        for n, m in row["metrics"].items():
            ev = m.get("evidence") or {}
            if ("claims" in ev or "statements" in ev) and "verdicts" in ev:
                out["checked"] += 1
                mm = mismatch(n, ev)
                if mm:
                    out["mismatched"].append(f"{row['case_id']} {n}: {mm}")
    return out


def analyse_selftest(path: Path) -> dict:
    d = json.loads(path.read_text(encoding="utf-8"))
    out = {"file": str(path), "checked": 0, "mismatched": []}
    for r in d["rows"]:
        ev = r.get("evidence") or {}
        if ("claims" in ev or "statements" in ev) and "verdicts" in ev:
            out["checked"] += 1
            mm = mismatch(r["metric"], ev)
            if mm:
                out["mismatched"].append(f"{r['id']}#{r['repeat']} {r['metric']}: {mm}")
    return out


if __name__ == "__main__":
    import sys
    for p in sys.argv[1:]:
        for f in glob.glob(p):
            f = Path(f)
            res = analyse_selftest(f) if f.name == "selftest.json" else analyse_scores(f)
            print(json.dumps({**res, "mismatched_count": len(res["mismatched"])}))

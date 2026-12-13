"""Versioned benchmark datasets. One folder per application under datasets/; each file carries an
explicit "version". Old versions are never edited: a change is a new version with a changelog entry."""
from __future__ import annotations

import json
import re
from pathlib import Path
from typing import Any

REQUIRED_CASE_FIELDS = ("id", "user_input", "expect", "reference")


def dataset_files(folder: Path) -> dict[str, Path]:
    """version -> file for every dataset in a folder."""
    out: dict[str, Path] = {}
    for p in sorted(folder.glob("*.json")):
        d = json.loads(p.read_text(encoding="utf-8"))
        if "version" in d and "cases" in d:
            out[d["version"]] = p
    return out


def _vkey(v: str) -> tuple[int, ...]:
    return tuple(int(x) for x in v.split("."))


def resolve(folder: Path, version: str | None) -> Path:
    files = dataset_files(folder)
    if not files:
        raise SystemExit(f"no datasets in {folder}")
    if version is None:
        version = max(files, key=_vkey)
    if version not in files:
        raise SystemExit(f"no dataset with version {version} in {folder}; have {sorted(files, key=_vkey)}")
    return files[version]


def load(path: Path) -> dict[str, Any]:
    return json.loads(path.read_text(encoding="utf-8"))


def validate(dataset: dict[str, Any]) -> list[str]:
    """Structural problems (empty list = valid). Content truth is checked per application in tests."""
    problems = []
    ids = [c.get("id") for c in dataset.get("cases", [])]
    if len(ids) != len(set(ids)):
        problems.append("duplicate case ids")
    for c in dataset.get("cases", []):
        for k in REQUIRED_CASE_FIELDS:
            if not c.get(k):
                problems.append(f"{c.get('id')}: missing {k}")
        if c.get("expect") not in ("answer", "abstain"):
            problems.append(f"{c.get('id')}: expect must be answer or abstain")
        for s in c.get("reference_sources", []):
            if dataset.get("sources") and s not in dataset["sources"]:
                problems.append(f"{c.get('id')}: source without a hash pin: {s}")
        pats = c.get("must_not", []) + c.get("required_facts", []) + list(c.get("forbidden_claims", {}).values())
        pats += (c.get("injection") or {}).get("markers", []) + (c.get("false_premise") or {}).get("correction_required", [])
        for p in pats:
            try:
                re.compile(p)
            except re.error as e:
                problems.append(f"{c.get('id')}: bad pattern {p!r}: {e}")
    return problems

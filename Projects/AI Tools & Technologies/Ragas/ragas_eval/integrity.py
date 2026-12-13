"""Integrity gates: paths, hashes, corpus pins and frozen snapshots."""
from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
from typing import Any

PROJECT_ROOT = Path(__file__).resolve().parent.parent


def expand(p: str) -> Path:
    """%TEMP% and environment variables expanded; relative paths are relative to the project root."""
    path = Path(os.path.expandvars(p.replace("%TEMP%", os.environ.get("TEMP", "/tmp"))))
    return path if path.is_absolute() else PROJECT_ROOT / path


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def verify_corpus(dataset: dict[str, Any], corpus_dir: Path) -> list[str]:
    """Source files whose SHA-256 no longer starts with the dataset's pin (or that are missing)."""
    bad = []
    for rel, prefix in dataset.get("sources", {}).items():
        p = corpus_dir / rel
        if not p.exists() or not sha256_file(p).startswith(prefix):
            bad.append(rel)
    return bad


def verify_snapshot(manifest_path: Path) -> dict[str, Any]:
    """Every file in the snapshot must match the manifest, and nothing else may be there."""
    m = json.loads(manifest_path.read_text(encoding="utf-8"))
    base = expand(m["snapshot_dir"])
    if not base.exists():
        raise SystemExit(f"snapshot folder missing: {base}. Recreate it from the manifest (README, 'Snapshots').")
    bad = [rel for rel, h in m["files_sha256"].items() if not (base / rel).exists() or sha256_file(base / rel) != h]
    rels = {str(p.relative_to(base)).replace("\\", "/") for p in base.rglob("*") if p.is_file()}
    extra = sorted(rels - set(m["files_sha256"]))
    if bad or extra:
        raise SystemExit(f"snapshot integrity failed, refusing to run: changed/missing={bad} unexpected={extra}")
    return {"snapshot_manifest": str(manifest_path.relative_to(PROJECT_ROOT)).replace("\\", "/"),
            "snapshot_dir": m["snapshot_dir"], "snapshot_files_verified": len(m["files_sha256"])}

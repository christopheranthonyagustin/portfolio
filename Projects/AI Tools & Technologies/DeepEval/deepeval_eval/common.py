"""Shared helpers: paths, hashing, the normalized response record, JSONL I/O."""
from __future__ import annotations

import hashlib
import json
import os
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parent.parent  # the evaluation project folder


def expand(p: str) -> Path:
    """Environment variables expanded (%TEMP% included); relative paths are relative to ROOT."""
    path = Path(os.path.expandvars(p.replace("%TEMP%", os.environ.get("TEMP", "/tmp"))))
    return path if path.is_absolute() else ROOT / path


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def sha256_text(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


@dataclass
class AppResponse:
    """One application answer, normalized. Every adapter must produce this record.

    retrieved_contexts / retrieved_sources: passages the answer step was given, in rank order.
    cited_sources: sources of citation markers that actually appear in the answer text.
    abstained: the application said it could not answer (insufficient evidence).
    draft: an internal draft the application rejected before answering, if it reports one.
    """
    case_id: str
    user_input: str
    response: str = ""
    retrieved_contexts: list[str] = field(default_factory=list)
    retrieved_sources: list[str] = field(default_factory=list)
    cited_sources: list[str] = field(default_factory=list)
    citation_markers: list[int] = field(default_factory=list)
    abstained: bool | None = None
    grounding_validated: bool | None = None
    route: str | None = None
    retrieval_strategy: str | None = None
    generator: str | None = None
    draft: str | None = None
    rejection_stage: str | None = None
    elapsed_ms: int = 0
    error: str | None = None
    metadata: dict[str, Any] = field(default_factory=dict)


def to_jsonl(rows: list[AppResponse], path: Path) -> None:
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        for r in rows:
            f.write(json.dumps(asdict(r), ensure_ascii=False) + "\n")


def from_jsonl(path: Path) -> list[AppResponse]:
    known = set(AppResponse.__dataclass_fields__)
    out = []
    for line in path.read_text(encoding="utf-8").splitlines():
        if line.strip():
            d = json.loads(line)
            out.append(AppResponse(**{k: v for k, v in d.items() if k in known}))
    return out


def write_json(path: Path, obj: Any) -> None:
    path.write_text(json.dumps(obj, indent=2, ensure_ascii=False), encoding="utf-8", newline="\n")


def read_json(path: Path) -> Any:
    return json.loads(path.read_text(encoding="utf-8"))

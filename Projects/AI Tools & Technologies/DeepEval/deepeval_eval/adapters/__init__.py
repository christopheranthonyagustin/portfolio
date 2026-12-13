"""Application adapters. Add a module here for a new application; it must produce AppResponse
records (see deepeval_eval.common). `get(name, cfg)` returns a live adapter."""
from __future__ import annotations

from typing import Any


def get(name: str, cfg: dict[str, Any]):
    if name == "mindora_cli":
        from .mindora_cli import MindoraCli
        return MindoraCli(cfg)
    if name == "replay":
        raise SystemExit("the replay adapter has no live application: use `replay --from <responses.jsonl>`")
    raise SystemExit(f"unknown adapter {name!r}")


def normalizer(name: str):
    if name == "mindora_cli":
        from .mindora_cli import normalize
        return normalize
    return None

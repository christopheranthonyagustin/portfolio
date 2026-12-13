"""Application adapters. Each maps one application's interface to ragas_eval.contract.EvaluationRecord.
To add an application: write a class with describe/verify/prepare/ask (docs/ADAPTER_CONTRACT.md),
register it here, and add config/apps/<app>.json naming it."""
from __future__ import annotations

from typing import Any


def get_adapter(cfg: dict[str, Any]):
    kind = cfg["adapter"]
    if kind == "mindora_cli":
        from adapters.mindora_cli import MindoraCliAdapter
        return MindoraCliAdapter(cfg)
    if kind == "replay":
        from adapters.replay import ReplayAdapter
        return ReplayAdapter(cfg)
    raise SystemExit(f"unknown adapter {kind!r}; known: mindora_cli, replay")

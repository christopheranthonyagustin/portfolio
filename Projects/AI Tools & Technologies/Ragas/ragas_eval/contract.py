"""The adapter contract: the one shape every application's output is mapped into.

The core framework (checks, judge, reports) only ever sees EvaluationRecord. An adapter is the only
code that knows how a particular application is called and what its output looks like.
See docs/ADAPTER_CONTRACT.md.
"""
from __future__ import annotations

import json
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Any, Protocol, runtime_checkable


@dataclass
class EvaluationRecord:
    """One application answer, in the common evaluation format.

    Fields an application cannot provide stay at their defaults (None or empty); checks that need
    them report n/a instead of guessing.
    """
    case_id: str
    user_input: str
    response: str = ""                                          # generated answer text
    retrieved_contexts: list[str] = field(default_factory=list)  # passages the answer step saw
    retrieved_sources: list[str] = field(default_factory=list)   # source id per passage
    cited_sources: list[str] = field(default_factory=list)       # sources the answer actually cites
    insufficient_evidence: bool | None = None                    # application said "cannot answer"
    grounding_validated: bool | None = None                      # application's own grounding verdict
    route: str | None = None                                     # retrieval strategy used
    generator: str | None = None                                 # model or mode that produced the text
    keyword_only: bool | None = None                             # dense retrieval did not run
    elapsed_ms: int = 0
    error: str | None = None                                     # call failed; never hidden
    metadata: dict[str, Any] = field(default_factory=dict)       # anything else the adapter records


@runtime_checkable
class Adapter(Protocol):
    """What the runner needs from an application adapter."""

    name: str

    def describe(self) -> dict[str, Any]:
        """Static facts for the run manifest: application, interface, versions, binary hashes."""

    def verify(self) -> None:
        """Refuse (raise SystemExit) if the application or its data is not the pinned version."""

    def prepare(self, run_dir: Path, run_id: str) -> None:
        """Set up an isolated session for one run (for example, copy a data snapshot)."""

    def ask(self, case: dict[str, Any], raw_dir: Path) -> EvaluationRecord:
        """Ask one dataset case; save the application's raw output under raw_dir."""


def to_jsonl(records: list[EvaluationRecord], path: Path) -> None:
    with open(path, "w", encoding="utf-8") as f:
        for r in records:
            f.write(json.dumps(asdict(r), ensure_ascii=False) + "\n")


def from_jsonl(path: Path) -> list[EvaluationRecord]:
    out = []
    for line in path.read_text(encoding="utf-8").splitlines():
        if line.strip():
            d = json.loads(line)
            d.setdefault("metadata", {})
            out.append(EvaluationRecord(**d))
    return out

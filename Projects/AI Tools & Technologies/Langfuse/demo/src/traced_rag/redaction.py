"""Redaction applied to every text value before it is exported (same rules as Mindora's TelemetryRedaction)."""
from __future__ import annotations

import re

MARKER = "[REDACTED]"
_PATTERNS = [
    re.compile(r"(?i)\b(bearer|basic)\s+[A-Za-z0-9._~+/=-]{8,}"),
    re.compile(r"(?i)\b(password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key|client[_-]?secret)\b\s*[:=]\s*\S+"),
    re.compile(r"\b(sk-lf-[A-Za-z0-9-]{8,}|pk-lf-[A-Za-z0-9-]{8,}|sk-[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|xox[abprs]-[A-Za-z0-9-]{10,})"),
    re.compile(r"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b"),
    re.compile(r"\b[A-Za-z0-9_\-]{40,}\b"),
]


def redact(text: str | None) -> str:
    if not text:
        return ""
    for p in _PATTERNS:
        text = p.sub(MARKER, text)
    return text

"""Prompt management: the answer prompt lives in Langfuse (versioned, labelled), with a local fallback.

The pipeline records the prompt name and version on its generation span (langfuse.prompt.name / .version), so a
Langfuse generation links to the exact prompt version that produced it. If Langfuse is unreachable the bundled
fallback is used and recorded as version 0, so tracing never decides whether the pipeline can answer.
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field

PROMPT_NAME = "orion-answer"
FALLBACK_TEXT = (
    "Answer the question using only the numbered passages. Cite the passage you used as [n]. "
    "If no passage answers it, say you could not verify an answer.\n\nPassages:\n{{passages}}\n\nQuestion: {{question}}"
)


@dataclass(frozen=True)
class ManagedPrompt:
    name: str
    version: int
    text: str
    labels: tuple[str, ...] = field(default_factory=tuple)
    source: str = "fallback"

    def compile(self, **values: str) -> str:
        """Fills {{name}} placeholders (Langfuse's text-prompt syntax). Unknown placeholders are left in place."""
        return re.sub(r"\{\{\s*(\w+)\s*\}\}", lambda m: values.get(m.group(1), m.group(0)), self.text)


DEFAULT_PROMPT = ManagedPrompt(PROMPT_NAME, 0, FALLBACK_TEXT, ("fallback",), "fallback")


def load(client, name: str = PROMPT_NAME, label: str = "production") -> ManagedPrompt:
    """Fetches the labelled prompt version from Langfuse; returns the local fallback on any error."""
    if client is None:
        return DEFAULT_PROMPT
    try:
        p = client.get_prompt(name, label=label)
        return ManagedPrompt(p["name"], int(p["version"]), p["prompt"], tuple(p.get("labels") or ()), "langfuse")
    except Exception:
        return DEFAULT_PROMPT

"""Local judge: DeepEval's official OllamaModel, instrumented.

DeepEval 4.3.7's OllamaModel sends `format=<pydantic JSON schema>` to Ollama's /api/chat, i.e.
Ollama's constrained decoding, and parses the reply with `schema.model_validate_json`. This subclass
keeps that behaviour and only adds:
  * a call log (schema, prompt size, seconds, outcome, raw reply excerpt),
  * classification of failures: transport/timeout vs invalid structured output,
  * a per-call timeout and a fixed seed, so repeat runs are comparable,
  * no silent fallback: a failure is raised to the metric and recorded by the scorer.
Nothing here calls a cloud service; base_url must be a loopback Ollama.
"""
from __future__ import annotations

import asyncio
import time
from typing import Any, Optional
from urllib.parse import urlparse

from pydantic import BaseModel, ValidationError

import deepeval_eval  # noqa: F401  (sets local-only DeepEval environment first)
from deepeval.models import OllamaModel


class JudgeCallLog:
    def __init__(self) -> None:
        self.calls: list[dict[str, Any]] = []

    def summary(self) -> dict[str, Any]:
        out = {"calls": len(self.calls)}
        for k in ("ok", "invalid_output", "timeout", "transport_error"):
            out[k] = sum(1 for c in self.calls if c["outcome"] == k)
        secs = [c["seconds"] for c in self.calls]
        out["seconds_total"] = round(sum(secs), 1)
        out["seconds_max"] = round(max(secs), 1) if secs else None
        return out


class InstrumentedOllama(OllamaModel):
    def __init__(self, model: str, base_url: str, temperature: float = 0.0, seed: int = 7,
                 num_ctx: int = 4096, timeout_s: float = 180.0, log: JudgeCallLog | None = None):
        host = urlparse(base_url).hostname
        if host not in ("127.0.0.1", "localhost", "::1"):
            raise SystemExit(f"judge base_url must be a local Ollama, got {base_url}")
        super().__init__(model=model, base_url=base_url, temperature=temperature,
                         generation_kwargs={"seed": seed, "num_ctx": num_ctx})
        self.timeout_s = timeout_s
        self.log = log or JudgeCallLog()
        self.config = {"model": model, "base_url": base_url, "temperature": temperature, "seed": seed,
                       "num_ctx": num_ctx, "timeout_s": timeout_s, "structured_output": "ollama format=<json schema>"}

    def _record(self, schema, prompt: str, t0: float, outcome: str, raw: str | None, err: str | None) -> None:
        self.log.calls.append({"schema": getattr(schema, "__name__", None), "prompt_chars": len(prompt),
                               "seconds": round(time.monotonic() - t0, 2), "outcome": outcome,
                               "raw_excerpt": (raw or "")[:300] or None, "error": (err or "")[:300] or None})

    async def a_generate(self, prompt: str, schema: Optional[BaseModel] = None, audio=None):
        client = self.load_model(async_mode=True)
        t0 = time.monotonic()
        raw = None
        try:
            resp = await asyncio.wait_for(client.chat(
                model=self.name, messages=[{"role": "user", "content": prompt}],
                format=schema.model_json_schema() if schema else None,
                options={"temperature": self.temperature, **self.generation_kwargs}), timeout=self.timeout_s)
            raw = resp.message.content
            result = schema.model_validate_json(raw) if schema else raw
        except asyncio.TimeoutError:
            self._record(schema, prompt, t0, "timeout", raw, "timeout")
            raise
        except (ValidationError, ValueError) as e:
            self._record(schema, prompt, t0, "invalid_output", raw, f"{type(e).__name__}: {e}")
            raise
        except Exception as e:
            self._record(schema, prompt, t0, "transport_error", raw, f"{type(e).__name__}: {e}")
            raise
        self._record(schema, prompt, t0, "ok", raw, None)
        return result, 0

    def generate(self, prompt: str, schema: Optional[BaseModel] = None, audio=None):
        return asyncio.run(self.a_generate(prompt, schema))

    def get_model_name(self) -> str:
        return f"ollama:{self.name}"


def make_judge(cfg: dict[str, Any], log: JudgeCallLog | None = None) -> InstrumentedOllama:
    j = cfg["judge"]
    return InstrumentedOllama(model=j["model"], base_url=j["base_url"], temperature=j.get("temperature", 0.0),
                              seed=j.get("seed", 7), num_ctx=j.get("num_ctx", 4096),
                              timeout_s=j.get("timeout_s", 180), log=log)

"""A minimal client for Langfuse's public REST API (standard library only, loopback only).

Used for what OpenTelemetry cannot do: prompt management, datasets, dataset runs (experiments), scores, model prices,
and reading traces back for verification. It is deliberately SDK-free, because the same calls are what a .NET
application such as Mindora would make with HttpClient (Langfuse ships SDKs for Python and JS/TS only).
"""
from __future__ import annotations

import base64
import json
import time
import urllib.error
import urllib.parse
import urllib.request

from .tracing import is_loopback


class LangfuseError(RuntimeError):
    def __init__(self, status: int, body: str):
        super().__init__(f"Langfuse API {status}: {body[:300]}")
        self.status = status


class LangfuseClient:
    def __init__(self, host: str, public_key: str, secret_key: str, timeout_s: float = 10.0):
        if not is_loopback(host):
            raise ValueError("Langfuse host must be http(s) on 127.0.0.1, ::1 or localhost")
        self.host = host.rstrip("/")
        self.timeout = timeout_s
        token = base64.b64encode(f"{public_key}:{secret_key}".encode()).decode()
        self._auth = f"Basic {token}"

    def _call(self, method: str, path: str, body=None, query: dict | None = None):
        url = self.host + path
        if query:
            url += "?" + urllib.parse.urlencode({k: v for k, v in query.items() if v is not None})
        data = json.dumps(body).encode() if body is not None else None
        req = urllib.request.Request(url, data=data, method=method,
                                     headers={"Authorization": self._auth, "Content-Type": "application/json"})
        try:
            with urllib.request.urlopen(req, timeout=self.timeout) as r:
                raw = r.read().decode() or "null"
                return json.loads(raw)
        except urllib.error.HTTPError as e:
            raise LangfuseError(e.code, e.read().decode(errors="replace")) from None

    # -- health --
    def health(self) -> dict:
        return self._call("GET", "/api/public/health")

    # -- prompts --
    def create_prompt(self, name: str, text: str, labels: list[str] | None = None, config: dict | None = None,
                      commit_message: str | None = None) -> dict:
        return self._call("POST", "/api/public/v2/prompts", {"type": "text", "name": name, "prompt": text,
                                                              "labels": labels or [], "config": config or {},
                                                              "commitMessage": commit_message})

    def get_prompt(self, name: str, label: str | None = None, version: int | None = None) -> dict:
        return self._call("GET", f"/api/public/v2/prompts/{urllib.parse.quote(name, safe='')}",
                          query={"label": label, "version": version})

    # -- datasets and experiments --
    def create_dataset(self, name: str, description: str = "", metadata: dict | None = None) -> dict:
        return self._call("POST", "/api/public/v2/datasets", {"name": name, "description": description, "metadata": metadata or {}})

    def create_dataset_item(self, dataset: str, item_id: str, input, expected_output, metadata: dict | None = None) -> dict:
        return self._call("POST", "/api/public/dataset-items", {"datasetName": dataset, "id": item_id, "input": input,
                                                                "expectedOutput": expected_output, "metadata": metadata or {}})

    def get_dataset(self, name: str) -> dict:
        return self._call("GET", f"/api/public/v2/datasets/{urllib.parse.quote(name, safe='')}")

    # Experiment runs are written through OTel attributes (tracing.ExperimentItem), not REST, in Langfuse v4.
    # Reading them back: the Experiments API (fromStartTime is required).
    def experiments(self, from_start: str) -> list[dict]:
        return self._paged("/api/public/experiments", {"fromStartTime": from_start, "limit": 100})

    def experiment_items(self, from_start: str) -> list[dict]:
        return self._paged("/api/public/experiment-items", {"fromStartTime": from_start, "limit": 100})

    # -- scores (evaluations, feedback, annotations) --
    def score(self, trace_id: str, name: str, value, data_type: str = "NUMERIC", comment: str | None = None,
              observation_id: str | None = None) -> dict:
        body = {"traceId": trace_id, "name": name, "value": value, "dataType": data_type, "comment": comment}
        if observation_id:
            body["observationId"] = observation_id
        return self._call("POST", "/api/public/scores", body)

    def scores(self, trace_ids: list[str]) -> list[dict]:
        """Scores API v3 (the v1/v2 score reads answer 404 on Langfuse v4)."""
        return self._paged("/api/public/v3/scores", {"traceId": ",".join(trace_ids), "fields": "details,subject", "limit": 100})

    def _paged(self, path: str, query: dict) -> list[dict]:
        rows, cursor = [], None
        while True:
            page = self._call("GET", path, query={**query, "cursor": cursor})
            rows.extend(page.get("data") or [])
            cursor = (page.get("meta") or {}).get("cursor")
            if not cursor:
                return rows

    # -- model prices (cost tracking for models Langfuse does not know) --
    def create_model(self, name: str, match_pattern: str, input_price: float, output_price: float) -> dict:
        return self._call("POST", "/api/public/models", {"modelName": name, "matchPattern": match_pattern, "unit": "TOKENS",
                                                         "inputPrice": input_price, "outputPrice": output_price})

    def list_models(self) -> dict:
        return self._call("GET", "/api/public/models", query={"limit": 100})

    # -- reading traces back --
    # Langfuse v4 self-hosted runs in "events_only" mode: GET /api/public/traces answers 400. Observations are read
    # from the v2 Observations API; a trace is the set of observations sharing a traceId (root: no parent).
    def observations(self, trace_id: str | None = None, from_start: str | None = None, to_start: str | None = None,
                     fields: str = "core,basic,usage,model,prompt,metadata,io") -> list[dict]:
        return self._paged("/api/public/v2/observations", {"limit": 1000, "fields": fields, "traceId": trace_id,
                                                           "fromStartTime": from_start, "toStartTime": to_start})

    def wait_for_trace(self, trace_id: str, expect_observations: int, timeout_s: float = 60.0) -> list[dict]:
        """Ingestion is asynchronous (web -> queue -> worker -> ClickHouse): poll until the trace is complete."""
        deadline, last = time.time() + timeout_s, []
        while time.time() < deadline:
            last = [o for o in self.observations(trace_id=trace_id) if o.get("traceId") == trace_id]
            if len(last) >= expect_observations:
                return last
            time.sleep(1.0)
        raise TimeoutError(f"trace {trace_id} not complete after {timeout_s}s ({len(last)}/{expect_observations} observations)")

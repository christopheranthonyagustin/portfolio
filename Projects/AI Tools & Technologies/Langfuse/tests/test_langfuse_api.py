"""Offline tests for the REST client, prompt management and evaluation helpers against a local fake Langfuse API."""
from __future__ import annotations

import json
import threading
from http.server import BaseHTTPRequestHandler, HTTPServer
from urllib.parse import parse_qs, urlparse

import pytest

from traced_rag import prompts
from traced_rag.evaluation import answers_question, load_dataset
from traced_rag.langfuse_api import LangfuseClient, LangfuseError


class FakeLangfuse(BaseHTTPRequestHandler):
    calls: list = []
    prompt_status = 200

    def _send(self, code, obj):
        body = json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        u = urlparse(self.path)
        q = {k: v[0] for k, v in parse_qs(u.query).items()}
        FakeLangfuse.calls.append(("GET", u.path, q, self.headers.get("Authorization"), None))
        if u.path.startswith("/api/public/v2/prompts/"):
            if FakeLangfuse.prompt_status != 200:
                return self._send(FakeLangfuse.prompt_status, {"message": "not found"})
            return self._send(200, {"name": "orion-answer", "version": 4, "prompt": "Q: {{question}}", "labels": [q.get("label")]})
        if u.path == "/api/public/v2/observations":
            if q.get("cursor") == "page2":
                return self._send(200, {"data": [{"id": "c", "traceId": "t"}], "meta": {}})
            return self._send(200, {"data": [{"id": "a", "traceId": "t"}, {"id": "b", "traceId": "t"}], "meta": {"cursor": "page2"}})
        return self._send(404, {"message": "no route"})

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"null")
        FakeLangfuse.calls.append(("POST", self.path, None, self.headers.get("Authorization"), body))
        self._send(200, {"id": "x", **(body or {})})

    def log_message(self, *a):
        pass


@pytest.fixture()
def api():
    srv = HTTPServer(("127.0.0.1", 0), FakeLangfuse)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    FakeLangfuse.calls.clear()
    FakeLangfuse.prompt_status = 200
    yield LangfuseClient(f"http://127.0.0.1:{srv.server_port}", "pk-lf-1", "sk-lf-2")
    srv.shutdown()


def test_client_refuses_non_loopback_hosts():
    with pytest.raises(ValueError):
        LangfuseClient("https://cloud.langfuse.com", "pk", "sk")


def test_prompt_is_fetched_by_label_with_basic_auth(api):
    p = prompts.load(api)
    assert (p.name, p.version, p.source) == ("orion-answer", 4, "langfuse")
    method, path, q, auth, _ = FakeLangfuse.calls[0]
    assert path == "/api/public/v2/prompts/orion-answer" and q == {"label": "production"}
    assert auth == "Basic cGstbGYtMTpzay1sZi0y"


def test_prompt_falls_back_when_langfuse_has_none(api):
    FakeLangfuse.prompt_status = 404
    assert prompts.load(api) is prompts.DEFAULT_PROMPT


def test_prompt_falls_back_when_langfuse_is_down():
    client = LangfuseClient("http://127.0.0.1:9", "pk", "sk", timeout_s=0.5)
    assert prompts.load(client) is prompts.DEFAULT_PROMPT
    assert prompts.load(None) is prompts.DEFAULT_PROMPT


def test_prompt_compile_fills_placeholders_only():
    p = prompts.ManagedPrompt("n", 1, "Q: {{ question }} P: {{passages}} X: {{unknown}}")
    assert p.compile(question="why", passages="[1] a") == "Q: why P: [1] a X: {{unknown}}"


def test_api_errors_carry_the_status(api):
    FakeLangfuse.prompt_status = 404
    with pytest.raises(LangfuseError) as e:
        api.get_prompt("missing", label="production")
    assert e.value.status == 404


def test_scores_and_dataset_items_send_the_documented_bodies(api):
    api.score("t1", "required_facts", 1.0, "NUMERIC", "ok")
    api.score("t1", "review", "grounded", "CATEGORICAL", observation_id="o1")
    api.create_dataset_item("ds", "item-1", {"question": "q"}, {"required_facts": ["x"]})
    posts = [(c[1], c[4]) for c in FakeLangfuse.calls if c[0] == "POST"]
    assert posts[0] == ("/api/public/scores", {"traceId": "t1", "name": "required_facts", "value": 1.0, "dataType": "NUMERIC", "comment": "ok"})
    assert posts[1][1]["observationId"] == "o1" and posts[1][1]["dataType"] == "CATEGORICAL"
    assert posts[2][0] == "/api/public/dataset-items" and posts[2][1]["datasetName"] == "ds" and posts[2][1]["id"] == "item-1"
    assert not any(p == "/api/public/dataset-run-items" for p, _ in posts)  # deprecated in Langfuse v4


def test_observations_follow_the_cursor(api):
    rows = api.observations(trace_id="t")
    assert [r["id"] for r in rows] == ["a", "b", "c"]
    assert FakeLangfuse.calls[0][2]["traceId"] == "t" and FakeLangfuse.calls[1][2]["cursor"] == "page2"


def test_dataset_file_is_synthetic_and_complete():
    ds = load_dataset()
    assert ds["name"] == "orion-demo-v1" and len(ds["items"]) == 5
    assert all(i["expected_output"]["required_facts"] for i in ds["items"])


def test_deterministic_evaluator():
    assert answers_question("What is the approved Orion budget?",
                            "The approved Orion budget is USD 250,000, approved by the finance committee [1].")["value"] == 1.0
    assert answers_question("What is the approved Orion budget?", "It is 2.5 million [1].")["value"] == 0.0

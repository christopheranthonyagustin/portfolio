# Limitations

## Of this project
- The pipeline is deterministic and tiny (5 invented documents, extractive "model", hashed bag-of-words "embedding").
  It exists to exercise tracing, prompts, datasets, experiments and scores, not to answer questions well.
- One question (`Who is the Orion security officer?`) is answered from the access policy instead of abstaining. The
  experiment's `behaviour` score catches it; it is left in on purpose as an example of what evaluation finds.
- The Langfuse UI (trace tree, dashboards, annotation queues, playground) was not driven by a browser; all checks use the
  public APIs.
- LLM-as-a-judge evaluators were not used: they need an LLM connection and no external or paid API is allowed.
- Docker Compose is a single-node local setup: no HA, scaling, backup or upgrade path tested. Langfuse documents
  Kubernetes (Helm) or Terraform for production.
- Container egress is not blocked at the network level (see `SECURITY.md`).
- Tested on Windows 11 with Docker Desktop and Python 3.12 only.

## Of Langfuse (as observed with 4.97.0)
- No .NET SDK; only Python and JS/TS SDKs. Other languages use OpenTelemetry plus REST.
- OTLP over HTTP only; no gRPC.
- v4 self-hosted runs in `events_only` mode: the v1 trace, observation, session, metrics, score and dataset-run read
  endpoints answer 400/404. Experiments are written through OTel attributes, not REST.
- Ingestion is asynchronous: data appears seconds after export, so automated checks must poll.
- Cost needs a model price; locally hosted models have none until one is registered.
- OpenInference RERANKER spans become plain SPAN observations; retrieval documents become flat metadata attributes
  rather than a rendered document list.
- Heavier than Phoenix: 6 services, about 2.2 GB RAM and 4.3 GB of images on the reference machine.
- The newest GitHub release (v4.98.0) had no container image yet on 2026-12-14; the stack is pinned to 4.97.0.

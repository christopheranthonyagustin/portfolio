# ADR 0001: One process, modular monolith

- Status: Accepted
- Date: 2026-12-06

## Context
Mindora Personal runs for one person on one Windows PC. It needs ingestion, indexing, retrieval, publishing, a capture receiver and a job queue. These could be split into separate services.

## Decision
Build one .NET 10 worker process (`mindora.exe`) with four projects:
- **Mindora.Core** holds the pure logic: dedup, chunking, routing, policy and classification, with no I/O.
- **Mindora.Infrastructure** holds SQLite, Qdrant, Ollama, the extractors, the vault writer and backup.
- **Mindora.App** holds the host, the CLI, the receiver and the worker.
- **Mindora.Tests** holds the tests.

Qdrant and Ollama remain separate local processes, because they are separate products.

## Consequences
- There is one thing to install, start, stop and back up. The core logic is unit-testable without any services.
- A crash takes every part down at once. The durable job queue with leases (ADR 0007) makes a restart safe.
- No Kubernetes, containers, message brokers or cloud services are used, which follows the brief.

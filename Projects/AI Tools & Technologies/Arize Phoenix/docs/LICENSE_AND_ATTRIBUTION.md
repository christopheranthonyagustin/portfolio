# License and attribution

| Component | License | Use here |
|---|---|---|
| Arize Phoenix server (`arize-phoenix` 23.0.0) | Elastic License 2.0 (ELv2) | run locally as a development tool; not redistributed |
| `arize-phoenix-client`, `arize-phoenix-otel`, `arize-phoenix-evals` | Apache-2.0 | analysis scripts |
| Phoenix agent skills (`phoenix-tracing`, `phoenix-experiments`) | Apache-2.0, by oss@arize.com | workflow ideas adapted in `.claude/skills/phoenix-observability` |
| OpenTelemetry .NET and Python SDKs and OTLP exporters | Apache-2.0 | instrumentation and export |
| OpenInference semantic conventions | Apache-2.0 | attribute names |

## What ELv2 means here
ELv2 is source-available, not OSI open source. It allows use, copying, modification and redistribution, with three limitations:
1. No providing the software to third parties as a hosted or managed service that gives them access to a substantial set of its features.
2. No circumventing license-key functionality.
3. No removing licensing, copyright or other notices.

Running Phoenix on your own machine, or inside an organisation for its own developers, is within the license. Offering Phoenix to customers as a service is not.

This project does not modify or redistribute Phoenix code. It installs it from PyPI and talks to it over OTLP and REST.

## Data
All traced data is synthetic: the invented "Orion" project and the demo corpus. No personal vault content, production database, credentials or company data is included.

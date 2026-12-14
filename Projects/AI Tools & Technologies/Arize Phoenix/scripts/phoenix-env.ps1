# Environment for the local, isolated Phoenix server of this project (also used by the Mindora observability investigation).
# Verified against arize-phoenix 23.0.0 (phoenix/config.py). Dot-source this file: . .\phoenix-env.ps1
$PhoenixRoot = Split-Path $PSScriptRoot -Parent
$env:PHOENIX_WORKING_DIR = Join-Path $PhoenixRoot 'data'         # isolated SQLite store (phoenix.db); never Mindora's data
$env:PHOENIX_HOST = '127.0.0.1'                                   # loopback only (also the 23.0.0 default)
$env:PHOENIX_PORT = '6006'                                        # UI, REST API and OTLP/HTTP (/v1/traces)
$env:PHOENIX_GRPC_PORT = '4317'                                   # OTLP/gRPC
$env:PHOENIX_TELEMETRY_ENABLED = 'false'                          # FullStory and Scarf.sh pixels off
$env:PHOENIX_ALLOW_EXTERNAL_RESOURCES = 'false'                   # no public-internet requests of its own (fonts, telemetry, price updates)
$env:PHOENIX_DISABLE_MODEL_COST_AUTO_UPDATE = 'true'
$env:PHOENIX_DEFAULT_RETENTION_POLICY_DAYS = '30'                 # traces older than 30 days are purged (0 = keep forever)

"""DeepEval evaluation harness: application adapters, deterministic checks, an instrumented local
judge, a judge self-test and DeepEval metric scoring. Application-specific code lives only in
`deepeval_eval.adapters`; everything else works on the normalized `AppResponse` record."""

import os

# Local-only defaults, set before deepeval is imported anywhere in this package.
# Telemetry off, no .env discovery, no update check. Nothing here talks to Confident AI.
os.environ.setdefault("DEEPEVAL_TELEMETRY_OPT_OUT", "1")
os.environ.setdefault("DEEPEVAL_DISABLE_DOTENV", "1")
os.environ.setdefault("DEEPEVAL_UPDATE_WARNING_OPT_IN", "0")
os.environ.setdefault("DEEPEVAL_NO_INSPECT_PROMPT", "1")

__version__ = "1.0.0"

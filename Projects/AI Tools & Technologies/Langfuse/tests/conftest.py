import sys
from pathlib import Path

# The demo package lives in demo/src; the tests import it from there (no install step, no Mindora code).
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "demo" / "src"))

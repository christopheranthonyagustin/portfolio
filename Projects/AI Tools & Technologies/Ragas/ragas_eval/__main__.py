import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))  # so `adapters` imports when run as -m

from ragas_eval.runner import main  # noqa: E402

main()

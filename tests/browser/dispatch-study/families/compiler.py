"""Share the production loop emitter with the differential tests and benchmarks."""

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[4] / "Podish.Browser/scripts"))
from dispatch_compiler import Compiler, leb, section, vec

__all__ = ["Compiler", "leb", "section", "vec"]

"""R2: a reader for Grasshopper 2 ``.ghz`` files.

Standard library only. Nothing is executed, nothing but the given source is
opened, and the outcome is a complete canonical result or a ``Refusal``.

    inspect(source, table, limits) -> bytes
    tree(source, limits) -> bytes
    extract_topology(source, table, limits) -> bytes
    Refusal(.code, .cause)
"""

from ._refusal import Refusal
from ._api import extract_topology, inspect, tree

__all__ = ["inspect", "tree", "extract_topology", "Refusal"]

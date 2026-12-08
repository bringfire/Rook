"""Pure-data transitive admission budget tracker and cycle stopper for referenced GH2 documents."""


def _require_non_negative_int(value, name: str) -> int:
    if isinstance(value, bool) or not isinstance(value, int) or value < 0:
        raise ValueError("%s must be a non-negative integer" % name)
    return value


def _normalize_key(path: str) -> str:
    if not isinstance(path, str) or not path.strip():
        raise ValueError("path must be a non-empty string")
    p = path.replace("/", "\\")
    if p.startswith("\\\\"):
        parts = [s for s in p[2:].split("\\") if s]
        if len(parts) >= 2:
            return ("\\\\" + parts[0] + "\\" + parts[1]).lower() + "".join("\\" + s for s in parts[2:])
        return p.rstrip("\\") or "\\\\"
    if len(p) >= 2 and p[1] == ":" and p[0].isascii() and p[0].isalpha():
        drive = p[:2].lower()
        rest = p[2:]
        if not rest or rest == "\\" * len(rest):
            return drive + "\\"
        segs = [s for s in rest.split("\\") if s]
        return drive + "\\" + "\\".join(segs)
    return p.rstrip("\\")


class AdmissionBudget:
    """Enforce max files, max cumulative bytes, max cumulative work, and cycle stopping by canonical real path."""

    def __init__(self, max_files: int, max_bytes: int, max_work: int) -> None:
        self.max_files = _require_non_negative_int(max_files, "max_files")
        self.max_bytes = _require_non_negative_int(max_bytes, "max_bytes")
        self.max_work = _require_non_negative_int(max_work, "max_work")
        self.files = 0
        self.bytes = 0
        self.work = 0
        self._visited: set[str] = set()

    @property
    def visited(self) -> frozenset[str]:
        return frozenset(self._visited)

    def admit(self, real_path: str, file_bytes: int = 0, work: int = 0) -> dict:
        """Attempt to admit one resolved/real path under the remaining transitive budget."""
        b = _require_non_negative_int(file_bytes, "file_bytes")
        w = _require_non_negative_int(work, "work")
        key = _normalize_key(real_path)
        if key in self._visited:
            return {
                "admitted": True,
                "already_visited": True,
                "reason": "already-visited",
                "files": self.files,
                "bytes": self.bytes,
                "work": self.work,
            }
        if self.files >= self.max_files:
            return {
                "admitted": False,
                "already_visited": False,
                "reason": "file-limit-exceeded",
                "files": self.files,
                "bytes": self.bytes,
                "work": self.work,
            }
        if self.bytes + b > self.max_bytes:
            return {
                "admitted": False,
                "already_visited": False,
                "reason": "byte-limit-exceeded",
                "files": self.files,
                "bytes": self.bytes,
                "work": self.work,
            }
        if self.work + w > self.max_work:
            return {
                "admitted": False,
                "already_visited": False,
                "reason": "work-limit-exceeded",
                "files": self.files,
                "bytes": self.bytes,
                "work": self.work,
            }
        self._visited.add(key)
        self.files += 1
        self.bytes += b
        self.work += w
        return {
            "admitted": True,
            "already_visited": False,
            "reason": "admitted",
            "files": self.files,
            "bytes": self.bytes,
            "work": self.work,
        }


def check_transitive_budget(entries, *, max_files: int, max_bytes: int, max_work: int) -> dict:
    """Evaluate a sequence of (real_path, file_bytes, work) items or dicts against a transitive admission budget."""
    budget = AdmissionBudget(max_files=max_files, max_bytes=max_bytes, max_work=max_work)
    decisions = []
    for entry in entries:
        if isinstance(entry, dict):
            path = entry["path"]
            file_bytes = entry.get("bytes", 0)
            work = entry.get("work", 0)
        else:
            path, file_bytes, work = entry
        res = budget.admit(path, file_bytes, work)
        decisions.append({"path": path, **res})
        if not res["admitted"]:
            return {
                "admitted": False,
                "reason": res["reason"],
                "stopped_at": path,
                "files": budget.files,
                "bytes": budget.bytes,
                "work": budget.work,
                "decisions": decisions,
            }
    return {
        "admitted": True,
        "reason": "admitted",
        "stopped_at": None,
        "files": budget.files,
        "bytes": budget.bytes,
        "work": budget.work,
        "decisions": decisions,
    }

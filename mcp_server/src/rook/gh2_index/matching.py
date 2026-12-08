"""Step 1a P-10 Listen -> Shout name matching engine.

Verified rules from Step 1a (`step1a-report.md` P-10):
- Matching is case-insensitive (`str.lower()` / case-insensitive regex).
- Surrounding whitespace and decomposed Unicode forms are preserved verbatim and do NOT match mismatches.
- A `Shout`'s `instance_id` matches with or without single surrounding `{...}` braces.
- `*` and `?` are the ONLY wildcards (unlike `fnmatch`, `[...]` is literal).
- An empty or missing (`None` / `""`) listener name matches nothing (`empty_listener_name`).
- When a pattern or name matches multiple `Shout` publishers in the provider, all matching publishers are returned.
"""
from __future__ import annotations

import re
from typing import Any

_GUID_RE = re.compile(r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")


def _compile_p10_pattern(pattern: str) -> re.Pattern[str]:
    parts: list[str] = [r"\A"]
    for ch in pattern:
        if ch == "*":
            parts.append(".*")
        elif ch == "?":
            parts.append(".")
        else:
            parts.append(re.escape(ch))
    parts.append(r"\Z")
    return re.compile("".join(parts), re.IGNORECASE | re.DOTALL)


def _normalize_guid_selector(text: str) -> str | None:
    candidate = text[1:-1] if (len(text) == 38 and text.startswith("{") and text.endswith("}")) else text
    lower = candidate.lower()
    return lower if _GUID_RE.match(lower) else None


def match_listen_to_shouts(listener_name: str | None, shouts: list[dict[str, Any]]) -> dict[str, Any]:
    """Match one `Listen` selector string against a list of `Shout` declarations under P-10 rules."""
    if listener_name is None or listener_name == "":
        return {
            "matched": [],
            "match_count": 0,
            "match_status": "empty_listener_name",
        }

    selector_guid = _normalize_guid_selector(listener_name)
    regex = _compile_p10_pattern(listener_name)

    matched_by_key: dict[tuple[str, int], dict[str, Any]] = {}
    for s in shouts:
        s_doc = s["doc_path"]
        s_idx = int(s["obj_index"])
        s_guid = str(s["instance_id"]).lower()
        s_name = s.get("user_name")

        hit_by: str | None = None
        if selector_guid is not None and selector_guid == s_guid:
            hit_by = "instance_id"
        elif isinstance(s_name, str) and s_name != "" and regex.match(s_name) is not None:
            hit_by = "user_name"
        elif ("*" in listener_name or "?" in listener_name) and regex.match(s_guid) is not None:
            hit_by = "instance_id_wildcard"

        if hit_by is not None:
            matched_by_key[(s_doc, s_idx)] = {
                "doc": s_doc,
                "index": s_idx,
                "instance_id": s["instance_id"],
                "user_name": s_name,
                "fallback_name": s.get("fallback_name"),
                "matched_by": hit_by,
            }

    matched = [matched_by_key[k] for k in sorted(matched_by_key)]
    count = len(matched)
    if count == 0:
        status = "no_matching_shout"
    elif count == 1:
        status = "matched"
    else:
        status = "multi_matched"
    return {
        "matched": matched,
        "match_count": count,
        "match_status": status,
    }

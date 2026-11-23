"""Canonical JSON: RFC 8785 restricted to what a result holds.

UTF-8, no whitespace, members sorted by UTF-16 code units, integers only.
"""

import re

_ESCAPED = re.compile(r'[\x00-\x1f"\\]')
_SHORT = {
    '"': '\\"',
    "\\": "\\\\",
    "\b": "\\b",
    "\t": "\\t",
    "\n": "\\n",
    "\f": "\\f",
    "\r": "\\r",
}
# Every character that is escaped, with its escape: one shared string each, so that a text
# full of them costs its own length and not a new string a character.
_ESCAPES = {chr(c): _SHORT.get(chr(c), "\\u%04x" % c) for c in list(range(0x20)) + [0x22, 0x5C]}


def _escape(match, escapes=_ESCAPES):
    return escapes[match.group()]


def escaped(text):
    """A string as it stands between the quotes of its canonical JSON text. The text of a
    long string is the texts of its parts, one after another."""
    return _ESCAPED.sub(_escape, text)


def jstr(text):
    """The canonical JSON text of one string (as a str, quotes included)."""
    return '"' + _ESCAPED.sub(_escape, text) + '"'


def _utf16_key(name):
    # Big-endian UTF-16 bytes compare exactly as sequences of code units.
    return name.encode("utf-16-be", "surrogatepass")


def _write(value, out):
    if value is None:
        out.append("null")
    elif value is True:
        out.append("true")
    elif value is False:
        out.append("false")
    elif isinstance(value, str):
        out.append(jstr(value))
    elif isinstance(value, int):
        out.append(str(value))
    elif isinstance(value, dict):
        out.append("{")
        first = True
        for name in sorted(value, key=_utf16_key):
            if not isinstance(name, str):
                raise TypeError("a member name must be a string")
            if not first:
                out.append(",")
            first = False
            out.append(jstr(name))
            out.append(":")
            _write(value[name], out)
        out.append("}")
    elif isinstance(value, (list, tuple)):
        out.append("[")
        first = True
        for element in value:
            if not first:
                out.append(",")
            first = False
            _write(element, out)
        out.append("]")
    else:
        raise TypeError("a result cannot hold a %s" % type(value).__name__)


def text(value):
    """The canonical JSON text of a value, as a str."""
    out = []
    _write(value, out)
    return "".join(out)


def dumps(value):
    """The canonical JSON bytes of a value."""
    return text(value).encode("utf-8")

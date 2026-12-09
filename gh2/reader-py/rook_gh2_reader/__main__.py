"""The command line (contract/cli.md).

    python -m rook_gh2_reader inspect <file> --table <table.json> --limits <limits.json>
    python -m rook_gh2_reader tree    <file> --limits <limits.json>

The arguments are accepted in the order shown, and in no other.

Exit 0: the file was read; stdout is the canonical JSON. Exit 3: the file was
read and refused; stdout is the refusal. Exit 2: the command could not run;
stdout is empty and stderr has one line. Nothing but the three files given is
opened, and nothing but stdout (and that one line) is written. Nothing of an
output is written before the whole of it has passed the limit `result_bytes`.
"""

import json
import sys

from . import _canon
from ._api import inspect, tree
from ._limits import Limits
from ._refusal import Refusal
from ._table import Table

USAGE = ("usage: inspect <file> --table <table.json> --limits <limits.json> | "
         "tree <file> --limits <limits.json>")


class _CannotRun(Exception):
    pass


def _no_constant(_name):
    raise ValueError("not a JSON value")


def _integer(literal):
    # `-0` is not an integer literal from 0 upwards: it is handed on as a value that no
    # limit accepts (a float), and is harmless anywhere a reader does not look.
    if literal.startswith("-") and literal.strip("-0") == "":
        return -0.0
    return int(literal)


def _no_member_twice(pairs):
    members = {}
    for name, value in pairs:
        if name in members:
            raise ValueError("a member name occurs twice in one object")
        members[name] = value
    return members


def _load(path, what):
    try:
        with open(path, "rb") as f:
            raw = f.read()
    except OSError:
        raise _CannotRun("the %s file cannot be opened" % what) from None
    try:
        return json.loads(raw.decode("utf-8"), parse_constant=_no_constant, parse_int=_integer,
                          object_pairs_hook=_no_member_twice)
    except (ValueError, RecursionError):
        raise _CannotRun("the %s file is not valid" % what) from None


def _arguments(argv):
    """(command, file, table path or None, limits path), or _CannotRun for any other shape."""
    if len(argv) == 6 and argv[0] == "inspect" and argv[2] == "--table" and argv[4] == "--limits":
        return "inspect", argv[1], argv[3], argv[5]
    if len(argv) == 4 and argv[0] == "tree" and argv[2] == "--limits":
        return "tree", argv[1], None, argv[3]
    raise _CannotRun(USAGE)


def main(argv=None):
    argv = sys.argv[1:] if argv is None else list(argv)
    try:
        command, file, table_path, limits_path = _arguments(argv)
        try:
            limits = Limits(_load(limits_path, "limits"))
        except ValueError:
            raise _CannotRun("the limits file is not valid") from None
        table = None
        if command == "inspect":
            try:
                table = Table(_load(table_path, "table"))
            except ValueError:
                raise _CannotRun("the table file is not valid") from None
        refusal = None
        try:
            if command == "inspect":
                output = inspect(file, table, limits)
            else:
                output = tree(file, limits)
            code = 0
        except OSError:
            raise _CannotRun("the file cannot be opened") from None
        except Refusal as refused:
            refusal = {"cause": refused.cause, "code": refused.code}
        if refusal is not None:
            # written only here, when the refusal and with it everything that was read to
            # reach it has been let go: a cause may name a text as long as a text may be
            output = _canon.dumps({"refused": refusal})
            code = 3
    except _CannotRun as problem:
        sys.stderr.write("rook_gh2_reader: %s\n" % problem)
        return 2
    sys.stdout.buffer.write(output)
    sys.stdout.buffer.flush()
    return code


if __name__ == "__main__":
    sys.exit(main())

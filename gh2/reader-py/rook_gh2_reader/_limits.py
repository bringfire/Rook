"""The limits a reader is given (cli.md: "A limits file")."""

NAMES = (
    "archive_bytes",
    "declared_entries",
    "actual_entries",
    "directory_bytes",
    "entry_uncompressed_bytes",
    "total_uncompressed_bytes",
    "node_depth",
    "total_nodes",
    "total_items",
    "string_bytes",
    "array_elements",
    "cluster_nesting",
    "shared_references",
    "expanded_documents",
    "expanded_objects",
    "expanded_bytes",
    "total_work",
    "result_bytes",
)

LARGEST = 9007199254740991      # 2**53 - 1: the largest value a limit may have


class InvalidLimits(ValueError):
    """The limits given are not a valid limits file."""


def _encodable(text):
    try:
        text.encode("utf-8")
    except UnicodeEncodeError:
        return False
    return True


class Limits:
    __slots__ = ("revision",) + NAMES

    def __init__(self, data):
        if not isinstance(data, dict):
            raise InvalidLimits("the limits are not a JSON object")
        revision = data.get("revision")
        if not isinstance(revision, str) or not _encodable(revision):
            raise InvalidLimits("the limits have no string revision")
        limits = data.get("limits")
        if not isinstance(limits, dict):
            raise InvalidLimits("the limits have no object named limits")
        self.revision = revision
        for name in limits:
            if name not in NAMES:
                raise InvalidLimits("the limits hold a name that is not a limit")
        for name in NAMES:
            entry = limits.get(name)
            if not isinstance(entry, dict):
                raise InvalidLimits("the limit %s is missing" % name)
            value = entry.get("value")
            if type(value) is not int or value < 0 or value > LARGEST:
                raise InvalidLimits("the limit %s is not an integer from 0 to %d" % (name, LARGEST))
            setattr(self, name, value)

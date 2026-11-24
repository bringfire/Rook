"""The refusal: the only exception a reader raises for input bytes.

The codes and cause templates are the closed list of the contract's
``refusal-codes.json`` (revision 3), copied here so that importing the package
opens no file.
"""

TEMPLATES = {
    "archive_too_large": "the file is larger than {limit} bytes",
    "not_a_zip": "no zip end record was found",
    "zip_directory_too_large": "the zip directory is {size} bytes; the limit is {limit}",
    "too_many_entries": "the zip declares {count} entries; the limit is {limit}",
    "zip_unsupported_feature": "entry {index} uses a zip feature Grasshopper 2 files do not use: {feature}",
    "entry_name_unsafe": "entry {index} has a name that is absolute or leaves the archive",
    "entry_name_duplicate": "entries {first} and {second} have the same name",
    "version_entry_missing": "the archive has no entry named version",
    "version_entry_malformed": "the version entry is {size} bytes; {expected} were expected",
    "format_version_unsupported": "format version {version} is not supported",
    "entry_too_large": "entry {index} expands past {limit} bytes",
    "archive_expands_too_much": "the entries expand past {limit} bytes in total",
    "zip_integrity_failure": "entry {index} does not match its recorded size or checksum",
    "node_entry_unlisted": "the archive holds a node entry that is not a known one: entry {index}",
    "document_entry_missing": "the archive has no Document.root entry",
    "array_too_long": "an array declares {count} elements; the limit is {limit}",
    "string_too_long": "a text declares {size} bytes; the limit is {limit}",
    "tree_too_many_nodes": "the file holds more than {limit} nodes",
    "tree_too_many_items": "the file holds more than {limit} items",
    "tree_too_deep": "nodes are nested deeper than {limit}",
    "count_out_of_range": "a count of {count} at offset {offset} cannot fit in the bytes that remain",
    "tree_truncated": "the entry ends inside a value at offset {offset}",
    "string_not_utf8": "a text at offset {offset} is not valid UTF-8",
    "value_type_unsupported": "value type {type} at offset {offset} is not supported",
    "duplicate_name_index": "a node holds two children or two items with the same name and index at offset {offset}",
    "tree_malformed": "the entry does not follow the node layout at offset {offset}",
    "tree_trailing_bytes": "{count} bytes follow the end of the tree",
    "object_malformed": "object {index} of document {doc} is not laid out as an object",
    "stored_path_form_unsupported": "object {index} of document {doc} stores a path in a form no known file shows",
    "examined_field_wrong_type": "object {index} of document {doc} stores {field} with an unexpected value type",
    "examined_field_unexpected": "object {index} of document {doc} stores a field its type is not known to store: {field}",
    "examined_field_missing": "object {index} of document {doc} lacks a field its type always stores: {field}",
    "cluster_nesting_too_deep": "clusters are nested deeper than {limit}",
    "shared_reference_form_unsupported": "object {index} of document {doc} refers to an inner document in an arrangement no known file shows",
    "shared_reference_unresolved": ("object {index} of document {doc} refers to an inner document that no earlier "
                                    "object of its list or of an enclosing list stores"),
    "shared_reference_ambiguous": ("object {index} of document {doc} stores an inner document under a hash that an "
                                   "earlier object of its list or of an enclosing list already stores one under"),
    "too_many_shared_references": "an inner document is referred to more than {limit} times",
    "manifest_malformed": "the plug-in manifest {entry} is not laid out as a manifest",
    "work_limit_exceeded": "the file exceeds the limit {limit_name} of {limit}",
}


class Refusal(Exception):
    """The file was read and refused.

    ``code`` is one of the contract's refusal codes; ``cause`` is that code's
    template with its parameters filled.
    """

    def __init__(self, code, cause):
        super().__init__(code, cause)
        self.code = code
        self.cause = cause

    def __str__(self):
        return "%s: %s" % (self.code, self.cause)


def refusal(code, **parameters):
    """Build the refusal for ``code`` with its template's parameters filled."""
    # One pass over the template: a value taken from the file is never
    # scanned for placeholders itself.
    parts = TEMPLATES[code].split("{")
    out = [parts[0]]
    for part in parts[1:]:
        name, _, rest = part.partition("}")
        out.append(str(parameters[name]))
        out.append(rest)
    return Refusal(code, "".join(out))

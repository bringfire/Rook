# Command-line contract of the GH2 readers

Both readers honour exactly this. `<reader>` is `Rook.Gh2.Reader.Cli.exe` (R1) or `python -m rook_gh2_reader` (R2).

```
<reader> inspect <file> --table <examined-types-table.json> --limits <limits.json>
<reader> tree    <file> --limits <limits.json>
```

| Outcome | Exit code | stdout | stderr |
|---|---|---|---|
| The file was read | 0 | the canonical JSON: UTF-8, no byte-order mark, no trailing newline | nothing |
| The file was read and refused | 3 | `{"refused":{"cause":"…","code":"…"}}` in canonical form (`cause` before `code`), no trailing newline | nothing |
| The command could not run: wrong arguments; the file cannot be opened; the table or the limits file is missing or not valid | 2 | nothing | one line saying which |

- `inspect` prints the inspection result (`inspection-result.schema.json`). `tree` prints the tree form (`canonical-form.md`).
- `inspect` applies every phase of `refusal-codes.json`. `tree` applies phases 1 to 7 (the archive, the `version`
  entry, expansion, entry names, node trees) and then the output limit `result_bytes`: it does not judge objects,
  manifests, `total_work` or the expanded limits.
- The arguments are accepted in the order shown, and in no other.
- A refusal's `code` is one of `refusal-codes.json`; its `cause` is that code's template with its parameters filled in.
- **A limits file** is a JSON object with a string `revision` and an object `limits` holding, for each of the eighteen
  names of `limits.json` and for no other name, an object whose `value` is an integer literal (no sign — `-0` is not
  one —, no fraction, no exponent, not `true`) from 0 to 9007199254740991. Other members of the file and of a limit's object (`rule`, `counting`,
  `corpus_maximum`, `headroom`, `tight`, `note`) are ignored. Not valid (exit 2): a missing name, a name that is not one
  of the eighteen, a `value` that is not such an integer, a member name that occurs twice in one object.
- **A table file** is valid when it is a JSON object with a string `revision` and an array `types`, each type having
  `type_id` (lower-case 8-4-4-4-12), `kind` (one of the seven of the result schema: `listen`, `shout`,
  `data_to_file`, `data_from_file`, `image`, `cluster`, `emap_shader`), `fields`, `children` and
  `traversed_children`; each field `name`, `indexed`, `channel` (`store` or `keyed-bag`), `value_types` (type names of
  the description's §3.4, with `[]` for an array) and `presence`, plus `path` (`blob` or `obj`) for a type's own field
  and `typ` for a keyed-bag field; each child `path` (`obj/<seg>/...`), `multiplicity` and `fields`; and each traversed
  child a path `obj/<seg>/...`. A child or traversed-child path begins with `obj/`, has one or more non-empty `/`
  segments, and each segment is either `<name>` or `<name>[*]` where `<name>` contains no `[*]` (so `obj/Label[*]suffix`
  is not valid). Not valid (exit 2): anything missing or of another shape, an unknown kind or value type, a type, child path or field listed
  twice, a member name that occurs twice in one object (any object of the file, also inside members a reader does
  not use; the same holds for a limits file), a child whose path ends in `[*]` without `multiplicity` `indexed` (or
  `indexed` without such a path), a keyed-bag field with `indexed` true, an empty `value_types`, an empty `typ` of a
  keyed-bag field, a value type listed twice in one `value_types`, a number listed twice in one `typ`, a path listed
  twice in `traversed_children`, a path that is both a child and a traversed child, a child or traversed path that lies below a
  traversed child (it begins with a traversed path followed by `/`). A `typ` member on a `store` field is ignored. Members a reader does not use (`rules`, `locations`, `left_out`, `variation`,
  `witness`, …) are ignored. (The programmatic entry points take a parsed table and parsed limits; what only the text
  of a file shows — a member name twice, the form of a number literal — is checked by the command line.)
- The output depends on the file's bytes, the table and the limits, and on nothing else: not on the file's name or
  location, the current directory, the time, or the machine.
- **One reading.** A result describes one reading of the file: `archive.sha256`, `archive.size` and everything else
  in it are computed from the same bytes. A reader takes the file's bytes once (at most `archive_bytes` + 1 of them)
  and never goes back to the file for a second look; a file that changes while it is being inspected must not give a
  result whose hash belongs to other bytes than the ones that were parsed.
- **Bounded.** Acceptance runs every command in a job with 268,435,456 bytes of memory, 20 seconds and 33,554,432
  bytes of output. Under the default limits no input may make a reader pass any of the three: it gives a result or a
  refusal. In particular a reader does not hold something that is larger than the bytes it was made from and that
  it will only digest or refuse — not the escaped texts of an array that is being digested, not an output that will
  be refused for its length, not a name that a cause will quote. (What a reader keeps of the file as stored — its
  expanded entries, its own table of nodes and items — is within this: it is bounded by the limits.) The ceiling is
  on the job: a runtime that keeps part of a job's memory for itself leaves the reader less, and staying under the
  ceiling with that runtime is the reader's to arrange. A refusal is short: its cause holds at most 512 bytes of the
  file's own text (the format description's §5).
- A reader writes nothing but its output and never opens any file other than the three it is given.
- A reader never starts another program and never uses the network.

## Programmatic entry points

**R1**

```csharp
namespace Rook.Gh2.Reader;
public static class GhzReader
{
    public static InspectionOutcome Inspect(System.IO.Stream archive, ExaminedTypesTable table, Limits limits);
    public static InspectionOutcome Tree(System.IO.Stream archive, Limits limits);
}
```

The stream is read from its current position to its end. It need not be seekable and is not disposed. At most
`archive_bytes + 1` bytes are taken from it. `InspectionOutcome` holds either `CanonicalJson` (the UTF-8 bytes)
or `Refusal` with `Code` and `Cause`. No exception leaves these methods for any input bytes.

**R2**

```python
rook_gh2_reader.inspect(source: bytes | os.PathLike, table: dict, limits: dict) -> bytes
rook_gh2_reader.tree(source: bytes | os.PathLike, limits: dict) -> bytes
class rook_gh2_reader.Refusal(Exception):   # .code: str, .cause: str
```

Both return the canonical JSON as bytes or raise `Refusal`. Nothing else is raised for any input bytes; a
`source` that cannot be opened raises `OSError` before any reading begins.

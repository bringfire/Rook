"""Grasshopper, Chirp, and GH2 project index MCP tool schemas."""

from __future__ import annotations

from mcp.types import Tool

from ..gh_edit_contract import GH_EDIT_TEMP_ID_PATTERN
from ._common import (
    _GH_SCRIPT_PIN_ARRAY_SCHEMA,
    _GH_SCRIPT_PIN_UPDATE_SCHEMA,
    _GH_SCRIPT_VALID_LANGUAGES,
)


GH_CORE_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="gh_status",
        description="Check if Grasshopper is available and get canvas info (version, active document, object count).",
        inputSchema={
            "type": "object",
            "properties": {},
            "required": []
        }
    ),
        Tool(
            name="gh_snapshot",
            description="""Get the complete Grasshopper canvas state as a structured document in a SINGLE call.

Returns ALL components, connections, groups, errors, and data previews.
Components use short IDs (C1, C2, ...) instead of full GUIDs.
Connections are flow strings: "C1.O0>C2.I1" (Output 0 of C1 → Input 1 of C2).

Response includes:
- components: All components with params, values, errors, warnings
- flows: All connections as compact flow strings
- groups: All groups with member short IDs
- diagnostics: Error/warning summary with component IDs
- epoch: Version number for short ID mappings (required for gh_edit)
- gh_edit_options: The optional gh_edit fields that the running plugin understands

Settings and values worth knowing:
- expression: On an Expression component, its formula and its input names in order
- slider_settings: On a slider, its decimals and accuracy (Float, Integer, Even or Odd)
- panel_output: On a panel with a wire and data, the text it shows. 'value' is only the text typed into it. Each text is cut after 200 characters and then ends in "…"; "truncated": true means more was left out because the canvas has too much panel text. Needs include_data
- {"error": "unreadable"} in one of these three means Rook could not read it, not that it is empty

Use gh_snapshot to understand the canvas, then gh_edit to apply ordered batch mutations and inspect partial-success results.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "include_data": {
                        "type": "boolean",
                        "description": "Include output data previews (default true)"
                    },
                    "max_preview_items": {
                        "type": "integer",
                        "description": "Max items per output data preview (default 3)"
                    },
                    "readiness_receipt_id": {
                        "type": "string",
                        "minLength": 1,
                        "description": (
                            "Optional solve-readiness receipt that fences this snapshot to the "
                            "admitted solved state. When present, include_data=true and "
                            "max_preview_items in 1..1000 are required."
                        )
                    }
                },
                "required": [],
                "allOf": [
                    {
                        "if": {"required": ["readiness_receipt_id"]},
                        "then": {
                            "required": ["include_data", "max_preview_items"],
                            "properties": {
                                "include_data": {"const": True},
                                "max_preview_items": {
                                    "minimum": 1,
                                    "maximum": 1000,
                                },
                            },
                        },
                    }
                ],
            }
        ),
        Tool(
            name="gh_edit",
            description="""Apply batch mutations to the Grasshopper canvas as one ordered batch in a single call. Earlier operations may commit before a later operation fails; inspect partial_success and per-operation results.

Execution order: create → disconnect → delete → set_values → connect → groups.
Returns the updated canvas snapshot with new short ID mappings.

REQUIRES 'epoch' from the most recent gh_snapshot to prevent stale edits.

Flow string format: "C1.O0>C2.I1" or "T1.O0>C3.I0"
- C prefix = existing component (from snapshot)
- T prefix = component created in this batch (via temp_id)
- O = output param index, I = input param index

Create entry types:
- By GUID: {"temp_id": "T1", "guid": "abc...", "pos": [300, 200]}
- By name: {"temp_id": "T1", "name": "Sphere", "pos": [300, 200]}
- Slider: {"temp_id": "T1", "type": "slider", "nick": "R", "min": 0, "max": 10, "value": 5, "pos": [100, 200]}
- Slider with exact decimals: {"temp_id": "T1", "type": "slider", "min": 0, "max": 100, "value": 80.125, "decimals": 3}. Or "whole": true for whole numbers. Without either, Grasshopper may round the value.
- Expression with named inputs: {"temp_id": "T1", "guid": "9df5e896-552d-4c8c-b9ca-4fc147ffa022", "expression": "w-a-r", "variables": ["w", "a", "r"]}. The inputs are I0, I1, I2 in that order.
- Panel: {"temp_id": "T1", "type": "panel", "content": "Output", "pos": [600, 200]}
- Toggle: {"temp_id": "T1", "type": "toggle", "value": true, "pos": [100, 300]}

Use 'require', 'expression', 'variables', 'decimals' or 'whole' only if gh_edit_options of gh_snapshot lists it: an older plugin ignores these fields without an error. All but 'require' work in 'create' only, not in 'set_values'. If one of them is wrong, the call is refused and nothing is changed.

The returned snapshot has no output data, because it is taken before the new solution. For computed values, such as panel_output, wait for the solve and call gh_snapshot again.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "epoch": {
                        "type": "integer",
                        "description": "epoch from most recent gh_snapshot (required)"
                    },
                    "require": {
                        "type": "object",
                        "description": (
                            "Optional checks on the open documents, made before the first change. If one "
                            "fails, the call returns gh_edit_requirement_failed with the expected and actual "
                            "values, and nothing is changed. Name at least one check."
                        ),
                        "minProperties": 1,
                        "properties": {
                            "empty_document": {"type": "boolean", "enum": [True], "description": "The definition has no objects, groups included"},
                            "rhino_document_serial": {"type": "integer", "minimum": 1, "maximum": 4294967295, "description": "Serial number of the active Rhino document"},
                            "rhino_units": {"type": "string", "description": "Units of the active Rhino document, by their exact Rhino name, e.g. Millimeters"}
                        },
                        "additionalProperties": False
                    },
                    "create": {
                        "type": "array",
                        "description": "Components to create. Each needs temp_id (T1, T2, ...) plus guid/name/type.",
                        "items": {
                            "type": "object",
                            "properties": {
                                "temp_id": {
                                    "type": "string",
                                    "pattern": GH_EDIT_TEMP_ID_PATTERN,
                                    "minLength": 2,
                                    "maxLength": 64,
                                    "description": "Temporary ID (T1, T2, ...) for referencing in connect/groups",
                                },
                                "guid": {"type": "string", "description": "Component type GUID"},
                                "name": {"type": "string", "description": "Component name (alternative to guid)"},
                                "type": {"type": "string", "description": "Special type: 'slider', 'panel', 'toggle'"},
                                "nick": {"type": "string", "description": "Nickname"},
                                "pos": {"type": "array", "items": {"type": "number"}, "description": "[x, y] canvas position"},
                                "value": {"description": "Initial value (slider/panel/toggle)"},
                                "min": {"type": "number", "description": "Min value (slider)"},
                                "max": {"type": "number", "description": "Max value (slider)"},
                                "content": {"type": "string", "description": "Text content (panel)"},
                                "expression": {"type": "string", "description": "Formula. Only for the Expression component, created by its guid, and only together with 'variables'"},
                                "variables": {
                                    "type": "array",
                                    "items": {"type": "string", "pattern": "^[A-Za-z][A-Za-z0-9]*$"},
                                    "minItems": 1,
                                    "maxItems": 3,
                                    "description": "The Expression's input names, in input order. Letters and digits only; names that differ only in case are refused"
                                },
                                "decimals": {"type": "integer", "minimum": 0, "maximum": 6, "description": "Decimals of a slider. Needs min, max and value; a number that does not fit these decimals is refused, not rounded"},
                                "whole": {"type": "boolean", "description": "true makes a whole-number slider. Needs min, max and value, and no decimals other than 0"}
                            },
                            "required": ["temp_id"]
                        }
                    },
                    "delete": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Short IDs of components to delete (e.g. ['C3', 'C5'])"
                    },
                    "set_values": {
                        "type": "array",
                        "description": "Value updates for sliders/panels/toggles",
                        "items": {
                            "type": "object",
                            "properties": {
                                "id": {"type": "string", "description": "Component short ID"},
                                "value": {"description": "New value"},
                                "min": {"type": "number"},
                                "max": {"type": "number"}
                            },
                            "required": ["id"]
                        }
                    },
                    "connect": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Flow strings to connect: 'C1.O0>C2.I1' or 'T1.O0>C3.I0'"
                    },
                    "disconnect": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Flow strings to disconnect: 'C1.O0>C2.I1'"
                    },
                    "groups": {
                        "type": "array",
                        "description": "Group operations: create/delete/add_members/remove_members",
                        "items": {
                            "type": "object",
                            "properties": {
                                "action": {"type": "string", "enum": ["create", "delete", "add_members", "remove_members"]},
                                "id": {"type": "string", "description": "Group ID (for delete/modify)"},
                                "nick": {"type": "string"},
                                "colour": {"type": "string"},
                                "members": {"type": "array", "items": {"type": "string"}}
                            },
                            "required": ["action"]
                        }
                    }
                },
                "required": ["epoch"]
            }
        ),
    Tool(
        name="gh_connect",
        description=(
            "Connect a Grasshopper source component/output to a target component/input. "
            "Uses the existing /gh/connect route and records knowledge/session telemetry. "
            "Provide sourceGuid and targetGuid as component instance GUIDs. Select each port "
            "by its parameter name or zero-based index. A selector may be omitted only for a "
            "component with one parameter on that side."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "sourceGuid": {"type": "string", "description": "Source component instance GUID."},
                "targetGuid": {"type": "string", "description": "Target component instance GUID."},
                "targetParam": {"type": "string", "description": "Optional target input parameter name, e.g. A or B."},
                "sourceParam": {"type": "string", "description": "Optional source output parameter name."},
                "targetIndex": {"type": "integer", "minimum": 0},
                "sourceIndex": {"type": "integer", "minimum": 0},
            },
            "required": ["sourceGuid", "targetGuid"],
        },
    ),
        Tool(
            name="gh_undo",
            description="""Undo the last operation on the Grasshopper canvas.

Reverses the most recent undo event. Each gh_edit batch and individual GH operation
(create, delete, connect, etc.) records undo events. Call multiple times to walk back
through operation history. Returns success/failure status.""",
            inputSchema={
                "type": "object",
                "properties": {},
                "required": []
            }
        ),
    Tool(
        name="gh_selection",
        description="Get currently selected objects on the Grasshopper canvas. Returns list of selected components with type, name, nickname, GUID, category, position, and size.",
        inputSchema={
            "type": "object",
            "properties": {},
            "required": []
        }
    ),
        Tool(
            name="gh_library",
            description="""Search the Grasshopper component library.

Returns matching components with name, nickname, description, category, and GUID.
Can filter by search term and/or category.

Use exact=true for precise name matching (e.g., "Point" returns only "Point", not "Construct Point").""",
            inputSchema={
                "type": "object",
                "properties": {
                    "search": {"type": "string", "description": "Search term to filter components by name/description"},
                    "category": {"type": "string", "description": "Filter by category or subcategory (e.g., 'Surface', 'Primitive', 'Kangaroo2')"},
                    "limit": {"type": "integer", "description": "Maximum results to return (default 50)"},
                    "exact": {"type": "boolean", "description": "If true, only return components whose name exactly matches the search term (case-insensitive)"}
                },
                "required": []
            }
        ),
        Tool(
            name="gh_categories",
            description="""List all available Grasshopper component categories.

Returns categories with component counts and subcategories.
Use this to discover installed plugins and available component types.""",
            inputSchema={
                "type": "object",
                "properties": {},
                "required": []
            }
        ),
        Tool(
            name="gh_set_script",
            description="""Advanced/raw exact source read/write for a Grasshopper script component.

`gh_update_script` is preferred for normal source edits on supported existing
script components. Use this tool when you need the raw source escape hatch:
it writes exactly the supplied source and does no wrapping.

To SET: pass guid + script (exact raw source for the target runtime).
To GET: pass only guid (omit script).

Accepts any script component: RhinoCode Python 3 Script, RhinoCode C# Script,
GH1-legacy GhPython, GH1-legacy C#/.NET Script. The handler duck-types on
capability (SetSource/TryGetSource for RhinoCode, ScriptSource property for
GH1-legacy) and infers language from the component's type.

RhinoCode C# raw writes require full Script_Instance/RunScript source.
After setting, automatically triggers ExpireSolution so outputs recompute.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guid": {"type": "string", "description": "Component instance GUID or short ID (C1, C2...) from gh_snapshot"},
                    "script": {"type": "string", "description": "exact raw source for the target runtime (omit to read current script)"}
                },
                "required": ["guid"]
            }
        ),
        Tool(
            name="gh_update_script",
            description="""Update source on an existing Grasshopper script component for normal source edits.

Use gh_set_script_pins first when changing the script signature, inputs, or
outputs. This tool reads the current component runtime and pins, prepares body
edits for RhinoCode Python 3 or RhinoCode C# when appropriate, writes the source,
and optionally summarizes Grasshopper errors.

`gh_set_script` remains the raw source escape hatch for advanced/manual cases
and for GH1 legacy C#/.NET Script source.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guid": {
                        "type": "string",
                        "description": "Component instance GUID or short ID (C1, C2...) from gh_snapshot",
                    },
                    "code": {
                        "type": "string",
                        "description": "New source code or body code, depending on mode and detected runtime",
                    },
                    "mode": {
                        "type": "string",
                        "enum": ["auto", "body", "full_source"],
                        "default": "auto",
                        "description": "auto detects full source where possible; body wraps for supported runtimes; full_source writes complete source",
                    },
                    "language": {
                        "type": "string",
                        "enum": ["auto", "python", "csharp"],
                        "default": "auto",
                        "description": "Optional runtime language assertion; auto accepts the detected component language",
                    },
                    "python_preamble": {
                        "type": "boolean",
                        "default": True,
                        "description": "For RhinoCode Python 3 body edits, add generated input/output coercion helpers when needed",
                    },
                    "check_errors": {
                        "type": "boolean",
                        "default": True,
                        "description": "After writing, wait briefly and summarize /gh/errors for this component and the canvas",
                    },
                },
                "required": ["guid", "code"],
            },
        ),
        Tool(
            name="gh_create_python_script",
            description="""Create a Python 3 Script component on the GH canvas with custom pins and code.

Convenience alias for `gh_create_script(language="python", ...)` — kept for
back-compat. New callers should prefer `gh_create_script` with an explicit
`language` argument; both paths share the same implementation and response
shape.

Single-shot tool: creates the component, configures input/output pins, writes the script,
and triggers recompilation — all in one call.

Pins may be provided either as legacy "Name:Type" strings or rich pin objects
with access/optional/description metadata. Type hints are used by the generated
Python coercion preamble.
Common types: string, int, float, double, bool, Point3d, Vector3d, Curve, Surface, Brep, Mesh, Line, Plane, Circle, Box.

The script receives inputs as variables matching pin names, and must assign outputs
to variables matching output pin names. The 'out' print stream is always available.

For geometry outputs, declare rich output pins with a concrete GH/Rhino geometry
type and the correct access mode, then assign RhinoCommon geometry values to the
matching output variables. A list-access geometry output should be a plain Python
list of RhinoCommon values:

{
  "code": "import Rhino.Geometry as rg\\nPoints = [rg.Point3d(0, 0, 0), rg.Point3d(1, 0, 0), rg.Point3d(2, 0, 0)]",
  "pins_in": [],
  "pins_out": [{"name": "Points", "type": "Point3d", "access": "list"}],
  "name": "Point List"
}

Other geometry output pin examples:
- {"name": "Curves", "type": "Curve", "access": "list"}
- {"name": "Breps", "type": "Brep", "access": "list"}
- {"name": "Meshes", "type": "Mesh", "access": "list"}

Do not assign coordinate dictionaries. Do not assign JSON strings.
Do not assign wrapper/debug objects. Do not assign arbitrary Python objects
when the intended output is GH/Rhino geometry.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "code": {"type": "string", "description": "Python 3 source code for the script component"},
                    "pins_in": {
                        **_GH_SCRIPT_PIN_ARRAY_SCHEMA,
                        "description": 'Input pin definitions as "Name:Type" strings or pin objects, e.g. ["x:float", {"name": "pts", "type": "Point3d", "access": "list"}]',
                    },
                    "pins_out": {
                        **_GH_SCRIPT_PIN_ARRAY_SCHEMA,
                        "description": 'Output pin definitions as "Name:Type" strings or pin objects, e.g. [{"name": "Points", "type": "Point3d", "access": "list"}]. For geometry outputs, prefer pin objects with explicit type/access and assign RhinoCommon values to matching output variables.',
                    },
                    "name": {"type": "string", "description": "Display name for the component (default: 'Python 3 Script')"},
                    "x": {"type": "number", "description": "Canvas X position (default: 200)"},
                    "y": {"type": "number", "description": "Canvas Y position (default: 200)"},
                },
                "required": ["code", "pins_in", "pins_out"],
            }
        ),
        Tool(
            name="gh_create_csharp_script",
            description="""Create a RhinoCode C# Script component on the GH canvas with custom pins and code.

Convenience alias for `gh_create_script(language="csharp", ...)` — kept for
back-compat. New callers should prefer `gh_create_script` with an explicit
`language` argument; both paths share the same implementation and response
shape.

Single-shot tool: creates the component, configures input/output pins, writes the script,
and triggers recompilation — all in one call.

Pins may be provided either as legacy "Name:Type" strings or rich pin objects
with access/optional/description metadata. The `type` field is used for wrapper
generation and documentation only.
Common types: string, int, float, double, bool, Point3d, Vector3d, Curve, Surface, Brep, Mesh, Line, Plane, Circle, Box.

IMPORTANT: RhinoCode enforces that ALL RunScript input parameters are typed as `object`.
Your code must cast inputs explicitly, e.g. `var r = Convert.ToDouble(R);` or
`var crv = (Curve)C;`. Outputs are `ref object` — assign directly by name.

You can provide EITHER:
- "Body code" — just the code inside RunScript. The tool wraps it in the required
  Script_Instance class with using directives and boilerplate automatically.
- "Full class code" — a complete Script_Instance : GH_ScriptInstance class. Detected
  when code contains 'class Script_Instance' or 'void RunScript'.

Print() is available for debug output.

Example (body code):
{
  "code": "var r = Convert.ToDouble(R);\\nvar n = Convert.ToInt32(N);\\nvar pts = new List<Point3d>();\\nfor (int i = 0; i < n; i++) {\\n  double angle = 2 * Math.PI * i / n;\\n  pts.Add(new Point3d(r * Math.Cos(angle), r * Math.Sin(angle), 0));\\n}\\nPoints = pts;",
  "pins_in": ["R:double", "N:int"],
  "pins_out": ["Points:Point3d"],
  "name": "Circle Points"
}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "code": {"type": "string", "description": "C# source code — either RunScript body or full Script_Instance class"},
                    "pins_in": {
                        **_GH_SCRIPT_PIN_ARRAY_SCHEMA,
                        "description": 'Input pin definitions as "Name:Type" strings or pin objects, e.g. ["x:double", {"name": "Pts", "type": "Point3d", "access": "list"}]',
                    },
                    "pins_out": {
                        **_GH_SCRIPT_PIN_ARRAY_SCHEMA,
                        "description": 'Output pin definitions as "Name:Type" strings or pin objects, e.g. ["a:Point3d"]',
                    },
                    "name": {"type": "string", "description": "Display name for the component (default: 'C# Script')"},
                    "x": {"type": "number", "description": "Canvas X position (default: 200)"},
                    "y": {"type": "number", "description": "Canvas Y position (default: 200)"},
                },
                "required": ["code", "pins_in", "pins_out"],
            }
        ),
        Tool(
            name="gh_create_script",
            description="""Create a Grasshopper script component (Python 3 or C#) on the canvas with custom pins and code.

Unified single-shot tool: creates the component by its fixed RhinoCode GUID,
configures input/output pins, writes the script, and triggers recompilation —
all in one call. Replaces the sibling tools `gh_create_python_script` /
`gh_create_csharp_script`, which remain as back-compat aliases that delegate
to this tool.

The `language` argument is REQUIRED — no default. If omitted or invalid, the
tool returns a structured invalid_input error naming both valid choices.
This enforces the language-disambiguation policy at the API boundary, not
just in persona prompts.

Language selection:
- `language: "python"` — RhinoCode Python 3 Script component. Pins use a
  generated coercion preamble so geometry references resolve to native types.
- `language: "csharp"` — RhinoCode C# Script component. Pin types always
  arrive as `object`; user code must cast (e.g. `Convert.ToDouble(R)`).
  Body-only code is auto-wrapped in a Script_Instance class; full classes
  containing `class Script_Instance` or `void RunScript` pass through.

Pins may be provided either as legacy "Name:Type" strings or rich pin objects
with access/optional/description metadata.
Common types: string, int, float, double, bool, Point3d, Vector3d, Curve, Surface, Brep, Mesh, Line, Plane, Circle, Box.

Python geometry output rule:
When the semantic output is geometry, declare rich output pins with concrete
GH/Rhino geometry types and assign real RhinoCommon values. For example:

{
  "language": "python",
  "code": "import Rhino.Geometry as rg\\nPoints = [rg.Point3d(0, 0, 0), rg.Point3d(1, 0, 0), rg.Point3d(2, 0, 0)]",
  "pins_in": [],
  "pins_out": [{"name": "Points", "type": "Point3d", "access": "list"}],
  "name": "Point List"
}

Do not assign coordinate dictionaries. Do not assign JSON strings.
Do not assign wrapper/debug objects. Do not assign arbitrary Python objects
when the intended output is GH/Rhino geometry.

Example (Python):
{
  "language": "python",
  "code": "import Rhino.Geometry as rg\\nPoints = [rg.Point3d(0, 0, 0), rg.Point3d(1, 0, 0), rg.Point3d(2, 0, 0)]",
  "pins_in": [],
  "pins_out": [{"name": "Points", "type": "Point3d", "access": "list"}],
  "name": "Point List"
}

Example (C#):
{
  "language": "csharp",
  "code": "var r = Convert.ToDouble(R);\\nA = new Rhino.Geometry.Circle(Rhino.Geometry.Plane.WorldXY, r);",
  "pins_in": ["R:double"],
  "pins_out": ["A:Circle"],
  "name": "Parametric Circle"
}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "language": {
                        "type": "string",
                        "enum": list(_GH_SCRIPT_VALID_LANGUAGES),
                        "description": "Script language — 'python' (RhinoCode Python 3) or 'csharp' (RhinoCode C#). Required; no default.",
                    },
                    "code": {"type": "string", "description": "Script source code — Python 3 or C# per the chosen language"},
                    "pins_in": {
                        **_GH_SCRIPT_PIN_ARRAY_SCHEMA,
                        "description": 'Input pin definitions as "Name:Type" strings or pin objects, e.g. ["x:float", {"name": "pts", "type": "Point3d", "access": "list"}]',
                    },
                    "pins_out": {
                        **_GH_SCRIPT_PIN_ARRAY_SCHEMA,
                        "description": 'Output pin definitions as "Name:Type" strings or pin objects, e.g. [{"name": "Points", "type": "Point3d", "access": "list"}]. For Python geometry outputs, prefer pin objects with explicit type/access and assign RhinoCommon values to matching output variables.',
                    },
                    "name": {"type": "string", "description": "Display name for the component (default: language-appropriate — 'Python 3 Script' or 'C# Script')"},
                    "x": {"type": "number", "description": "Canvas X position (default: 200)"},
                    "y": {"type": "number", "description": "Canvas Y position (default: 200)"},
                },
                "required": ["language", "code"],
            }
        ),
        Tool(
            name="gh_set_script_pins",
            description="""Edit the pin configuration of an existing Python or C# script component.

Supports either full replacement (`pins_in` / `pins_out`) or targeted patch updates
(`input_updates` / `output_updates`) matched by zero-based index or current pin name.
This can change pin access mode, optional state, descriptions, nicknames, hidden state,
and names without rewriting the script source.

Patch example:
{
  "guid": "C12",
  "input_updates": [{"index": 0, "access": "list", "optional": false, "description": "All input curves"}]
}

Full replacement example:
{
  "guid": "C12",
  "pins_in": [{"name": "Curves", "type": "Curve", "access": "list"}],
  "pins_out": [{"name": "Result", "type": "Brep"}]
}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guid": {
                        "type": "string",
                        "description": "Component instance GUID or short ID (C1, C2...) from gh_snapshot",
                    },
                    "pins_in": {
                        **_GH_SCRIPT_PIN_ARRAY_SCHEMA,
                        "description": "Optional full replacement input pin list",
                    },
                    "pins_out": {
                        **_GH_SCRIPT_PIN_ARRAY_SCHEMA,
                        "description": "Optional full replacement output pin list",
                    },
                    "input_updates": {
                        "type": "array",
                        "items": _GH_SCRIPT_PIN_UPDATE_SCHEMA,
                        "description": "Targeted updates for existing input pins",
                    },
                    "output_updates": {
                        "type": "array",
                        "items": _GH_SCRIPT_PIN_UPDATE_SCHEMA,
                        "description": "Targeted updates for existing output pins",
                    },
                    "name": {
                        "type": "string",
                        "description": "Optional new component display name / nickname",
                    },
                    "description": {
                        "type": "string",
                        "description": "Optional component description",
                    },
                },
                "required": ["guid"],
            }
        ),
        Tool(
            name="chirp_create",
            description="""Create an intelligent LLM-powered C# Script component on the GH canvas.

Takes pin definitions, a DSPy signature, and a REQUIRED category. Generates a
complete C# script that calls the Chirp adapter service, and places a configured
component on the canvas.

CATEGORY is required. Must be one of:
  planner     — Brief → structured parameters (ChainOfThought)
  interpreter — Upstream Reasoning → domain-specific parameters (ChainOfThought)
  critic      — Multiple Reasonings → conflict detection (ChainOfThought)
  narrator    — Multiple Reasonings → design narrative (ChainOfThought)
  classifier  — Data → categorical decision (Predict)
  gate        — Reasoning → boolean/enum rule activations (Predict)
  editor      — Reasoning + Correction → reconciled Reasoning (ChainOfThought)

Auto-added pins (do NOT include these in pins_in/pins_out):
  Input:  "Correction" (string, optional) — human override per-node
  Output: "Reasoning" (string) — LLM chain-of-thought

Pin type format: "Name:Type" where Type is one of:
  Primitives: string, int, float, double, bool
  Geometry:   Point3d, Vector3d, Plane, Line, Curve, Surface, Brep, Mesh, Box, Circle, Arc, Polyline

Requires: Chirp adapter running (`python -m chirp` from the Chirp repo).""",
            inputSchema={
                "type": "object",
                "properties": {
                    "pins_in": {
                        **_GH_SCRIPT_PIN_ARRAY_SCHEMA,
                        "description": "Input pin definitions (do NOT include Correction — auto-added), as strings or pin objects"
                    },
                    "pins_out": {
                        **_GH_SCRIPT_PIN_ARRAY_SCHEMA,
                        "description": "Output pin definitions (do NOT include Reasoning — auto-added), as strings or pin objects"
                    },
                    "signature": {
                        "type": "string",
                        "description": "DSPy signature string, e.g. \"brief -> span, material\""
                    },
                    "category": {
                        "type": "string",
                        "enum": ["planner", "interpreter", "critic", "narrator", "classifier", "gate", "editor"],
                        "description": "Component category — determines DSPy module, prompt strategy, and visual treatment"
                    },
                    "name": {
                        "type": "string",
                        "description": "Display name / NickName for the component (default: 'Chirp <Category>')"
                    },
                    "model": {
                        "type": "string",
                        "description": "Optional explicit LiteLLM model identifier for this Chirp"
                    },
                    "deterministic_code": {
                        "type": "string",
                        "description": "Optional C# code to run after LLM outputs are assigned (post-processing)"
                    },
                    "deterministic_only": {
                        "type": "boolean",
                        "description": "When true, deterministic_code runs without calling the Chirp LLM endpoint. Intended for deterministic validation paths."
                    },
                    "x": {"type": "number", "description": "Canvas X position (default 200)"},
                    "y": {"type": "number", "description": "Canvas Y position (default 200)"},
                },
                "required": ["pins_in", "pins_out", "signature", "category"]
            }
        ),
        Tool(
            name="gh_errors",
            description="""Get all components with runtime errors or warnings on the canvas.

Returns a diagnostic report with:
- Total component count
- Components with errors (red) - with error messages and input states
- Components with warnings (orange) - with warning messages and input states

Each component includes:
- GUID, name, nickname for identification
- Input connection states (which inputs are connected/disconnected)
- Actual error/warning messages

Use this to:
1. Diagnose why a definition isn't working
2. Find disconnected required inputs
3. Identify type mismatches or invalid data
4. Debug complex definitions systematically""",
            inputSchema={
                "type": "object",
                "properties": {},
                "required": []
            }
        ),
        Tool(
            name="gh_set_reference",
            description="""Set a Rhino geometry object as persistent data on a GH parameter component.

Use this to reference existing Rhino geometry (curves, points, surfaces, breps, meshes) into Grasshopper.
The parameter will then output that referenced geometry for use in the GH definition.

Supported parameter types: Param_Curve, Param_Point, Param_Surface, Param_Brep, Param_Geometry, Param_Mesh.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "paramGuid": {"type": "string", "description": "GH parameter instance GUID or short ID (C1, C2...) from gh_snapshot"},
                    "rhinoObjectId": {"type": "string", "description": "GUID of the Rhino object to reference"}
                },
                "required": ["paramGuid", "rhinoObjectId"]
            }
        ),
    Tool(
        name="gh_get_reference",
        description="Get persistent geometry references from a GH parameter component.",
        inputSchema={
            "type": "object",
            "properties": {
                "guid": {"type": "string", "description": "GH parameter instance GUID or short ID (C1, C2...) from gh_snapshot"}
            },
            "required": ["guid"]
        }
    ),
    Tool(
        name="gh_clear_reference",
        description="Clear all persistent references from a GH parameter component.",
        inputSchema={
            "type": "object",
            "properties": {
                "guid": {"type": "string", "description": "GH parameter instance GUID or short ID (C1, C2...) from gh_snapshot"}
            },
            "required": ["guid"]
        }
    ),
        Tool(
            name="gh_preview",
            description="""Set preview visibility for Grasshopper components.

Controls whether components display their geometry in the Rhino viewport.
Use this to hide construction geometry and show only final results.

Examples:
- Hide specific components: {"guids": ["abc...", "def..."], "hidden": true}
- Show specific components: {"guids": ["abc..."], "hidden": false}
- Hide ALL components: {"hidden": true}
- Show ALL components: {"hidden": false}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Component instance GUIDs or short IDs (C1, C2...) from gh_snapshot. If empty/omitted, applies to ALL components."
                    },
                    "hidden": {
                        "type": "boolean",
                        "description": "True to hide preview, False to show preview"
                    }
                },
                "required": ["hidden"]
            }
        ),
    Tool(
        name="gh_clear",
        description="Clear all objects from the Grasshopper canvas.",
        inputSchema={
            "type": "object",
            "properties": {},
            "required": []
        }
    ),
        Tool(
            name="gh_document_open",
            description="""Open a GH or GHX file in Grasshopper.

Use this to load an existing Grasshopper definition for inspection or modification.
The current canvas will be replaced with the contents of the file.

Example: Open a file
{"path": "C:/path/to/definition.ghx"}

Returns:
- opened: bool
- path: Full path to the file
- fileName: Just the filename
- objectCount: Number of objects loaded""",
            inputSchema={
                "type": "object",
                "properties": {
                    "path": {
                        "type": "string",
                        "description": "Full path to the GH or GHX file"
                    }
                },
                "required": ["path"]
            }
        ),
        Tool(
            name="gh_document_new",
            description="""Create a new empty Grasshopper document.

Clears the current canvas and creates a fresh document. Use this between
processing files to ensure a clean slate.""",
            inputSchema={
                "type": "object",
                "properties": {},
                "required": []
            }
        ),
        Tool(
            name="gh_learn_directory",
            description="""Batch learn recipes from all GH/GHX files in a directory.

Opens each file, extracts the full recipe (components, wiring, inputs),
saves it to the unified knowledge store, then moves to the next file.

This is the automated workflow for building the recipe knowledge base
from example files like GrasshopperHowtos.

Example: Learn all files in a directory
{"directory": "C:/GrasshopperHowtos", "recursive": true}

Returns:
- processed: Number of files processed
- succeeded: Number of recipes extracted
- failed: Number of failures
- recipes: List of recipe IDs created""",
            inputSchema={
                "type": "object",
                "properties": {
                    "directory": {
                        "type": "string",
                        "description": "Path to directory containing GH/GHX files"
                    },
                    "recursive": {
                        "type": "boolean",
                        "default": True,
                        "description": "Search subdirectories (default: true)"
                    },
                    "limit": {
                        "type": "integer",
                        "description": "Max files to process (for testing)"
                    }
                },
                "required": ["directory"]
            }
        ),
        Tool(
            name="gh_move",
            description="""Move Grasshopper objects to new positions on the canvas.

Use this to organize/layout components. Positions are canvas coordinates (x increases right, y increases down).

Example: Organize components left-to-right:
{"positions": [
    {"guid": "abc...", "x": 50, "y": 100},
    {"guid": "def...", "x": 250, "y": 100},
    {"guid": "ghi...", "x": 450, "y": 100}
]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "positions": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "guid": {"type": "string", "description": "Instance GUID or short ID (C1, C2...) from gh_snapshot"},
                                "x": {"type": "number", "description": "New X position"},
                                "y": {"type": "number", "description": "New Y position"}
                            },
                            "required": ["guid", "x", "y"]
                        },
                        "description": "List of objects with new positions"
                    }
                },
                "required": ["positions"]
            }
        ),
        Tool(
            name="gh_canvas_cleanup",
            description="""Automatically organize Grasshopper canvas with collision-free layout.

Uses a 10-phase pipeline adapted from Engram's graph formatter:
- Sugiyama layering (left-to-right dependency order)
- Collision detection (iterative bounding-box resolution)
- Branch centering (fans of 3+ children centered on parent)
- Wire angle optimization (expands spacing when wires >45deg)
- Group-aware padding (keeps GH_Groups intact)

Example: A messy canvas reorganized into clean flow with no overlaps:
Inputs → Math → Geometry → Outputs""",
            inputSchema={
                "type": "object",
                "properties": {
                    "start_x": {
                        "type": "number",
                        "description": "Left edge X coordinate (default: 50)",
                        "default": 50
                    },
                    "start_y": {
                        "type": "number",
                        "description": "Top edge Y coordinate (default: 50)",
                        "default": 50
                    },
                    "horizontal_gap": {
                        "type": "number",
                        "description": "Gap between layers/columns in pixels (default: 30)",
                        "default": 30
                    },
                    "vertical_gap": {
                        "type": "number",
                        "description": "Gap between nodes in same layer (default: 20)",
                        "default": 20
                    },
                    "max_layer_width": {
                        "type": "integer",
                        "description": "Max components per layer/column (default: 4).",
                        "default": 4
                    },
                    "style": {
                        "type": "string",
                        "enum": ["expanded", "compact"],
                        "description": "Layout style: 'expanded' (default) spreads nodes, 'compact' minimizes space",
                        "default": "expanded"
                    },
                    "collision_detection": {
                        "type": "boolean",
                        "description": "Enable iterative collision detection (default: true)",
                        "default": True
                    },
                    "expand_by_height": {
                        "type": "boolean",
                        "description": "Push children right when wire angle >45deg (default: true)",
                        "default": True
                    },
                    "center_branches": {
                        "type": "boolean",
                        "description": "Center fans of 3+ children around parent (default: true)",
                        "default": True
                    },
                    "anchor_guid": {
                        "type": "string",
                        "description": "GUID of component to keep in place (others move relative to it)"
                    },
                    "snap_to_grid": {
                        "type": "boolean",
                        "description": "Snap positions to grid (default: false)",
                        "default": False
                    },
                    "grid_size": {
                        "type": "number",
                        "description": "Grid cell size when snap_to_grid is true (default: 8)",
                        "default": 8
                    },
                    "dry_run": {
                        "type": "boolean",
                        "description": "If true, calculate positions but don't move components",
                        "default": False
                    }
                }
            }
        ),
        Tool(
            name="gh_canvas_focus",
            description="""Focus the Grasshopper canvas viewport on specific components or all objects.

Navigates the canvas camera to frame the specified components (or everything if no IDs given).
Use before gh_canvas_image to control what's visible in the capture.

Examples:
- Focus on everything: {}
- Focus on specific components: {"ids": ["C1", "C5", "C12"]}
- Focus with extra padding: {"ids": ["C1"], "padding": 50}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Component short IDs or GUIDs to focus on. Omit to focus on all objects."
                    },
                    "padding": {
                        "type": "number",
                        "description": "Extra padding around focused area in canvas units (default: 20)",
                        "default": 20
                    }
                }
            }
        ),
        Tool(
            name="gh_canvas_zoom",
            description="""Set the Grasshopper canvas zoom level and/or center point.

Controls the canvas viewport directly. Zoom=1.0 is 100%, 0.5 is zoomed out, 2.0 is zoomed in.
Returns the final zoom and midpoint after changes.

Examples:
- Zoom out to see more: {"zoom": 0.3}
- Zoom in: {"zoom": 2.0}
- Pan to specific location: {"centerX": 500, "centerY": 300}
- Zoom and pan: {"zoom": 0.5, "centerX": 200, "centerY": 100}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "zoom": {
                        "type": "number",
                        "description": "Zoom level (1.0 = 100%, 0.5 = zoomed out, 2.0 = zoomed in)"
                    },
                    "centerX": {
                        "type": "number",
                        "description": "X coordinate to center the viewport on"
                    },
                    "centerY": {
                        "type": "number",
                        "description": "Y coordinate to center the viewport on"
                    }
                },
                "minProperties": 1
            }
        ),
        Tool(
            name="gh_canvas_image",
            description="""Capture the current Grasshopper canvas as a PNG image.

Renders the canvas at current zoom/position to a PNG file in the temp directory.
Returns the file path — use the Read tool to view the image visually.

Typical workflow:
1. gh_canvas_focus() to frame what you want to see
2. gh_canvas_image() to capture it
3. Read the returned file path to analyze the canvas visually

Returns: { filePath, width, height, format, visibleRegion, message }""",
            inputSchema={
                "type": "object",
                "properties": {}
            }
        ),
        Tool(
            name="gh_cluster",
            description="""Create a cluster from specified Grasshopper objects.

Clusters encapsulate components into a reusable sub-graph with exposed inputs/outputs.
Unlike groups, clusters hide internal complexity and can be reused.

Example: Cluster components into a reusable unit:
{"guids": ["abc...", "def..."], "nickname": "MyCluster"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Instance GUIDs or short IDs (C1, C2...) from gh_snapshot"
                    },
                    "nickname": {"type": "string", "description": "Display name for the cluster"},
                    "x": {"type": "number", "description": "X position for cluster"},
                    "y": {"type": "number", "description": "Y position for cluster"}
                },
                "required": ["guids"]
            }
        ),
        Tool(
            name="gh_align",
            description="""Align Grasshopper components along an axis.

Aligns selected components to a common edge or center:
- top/bottom/left/right: Align to the extreme edge
- center_h/center_v: Align to the horizontal/vertical center

The anchor determines the reference: first, last, median, min, or max.

Example: Align 3 sliders to the same left edge:
{"guids": ["a...", "b...", "c..."], "direction": "left"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "GUIDs of components to align"
                    },
                    "direction": {
                        "type": "string",
                        "enum": ["top", "bottom", "left", "right", "center_h", "center_v"],
                        "description": "Alignment direction"
                    },
                    "anchor": {
                        "type": "string",
                        "enum": ["first", "last", "median", "min", "max"],
                        "description": "Which component to align to (default: first)",
                        "default": "first"
                    }
                },
                "required": ["guids", "direction"]
            }
        ),
        Tool(
            name="gh_distribute",
            description="""Distribute Grasshopper components evenly along an axis.

Spaces components with equal gaps between them. If spacing is omitted,
components are distributed equally between the first and last positions.

Example: Space 5 components evenly horizontally:
{"guids": ["a...", "b...", "c...", "d...", "e..."], "axis": "horizontal"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "GUIDs of components to distribute"
                    },
                    "axis": {
                        "type": "string",
                        "enum": ["horizontal", "vertical"],
                        "description": "Distribution axis"
                    },
                    "spacing": {
                        "type": "number",
                        "description": "Fixed gap between components (omit for equal distribution)"
                    }
                },
                "required": ["guids", "axis"]
            }
        ),
        Tool(
            name="gh_straighten_wires",
            description="""Straighten wires between connected Grasshopper components.

Adjusts Y positions of downstream components to align wire endpoints,
producing clean horizontal wires. Optionally limit to specific components.

Example: Straighten all wires:
{}
Example: Straighten wires for specific components:
{"guids": ["a...", "b..."]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "GUIDs to straighten (omit for all connected components)"
                    }
                }
            }
        ),
        Tool(
            name="gh_knowledge_query",
            description="""Query the Grasshopper component knowledge system.

Returns component information at different depth levels:
- quick (~20 tokens): Essential syntax, critical gotcha
- context (~50 tokens): Mode-specific rules, params (DEFAULT)
- errors (~30 tokens): What fails and why
- raw (~300 tokens): Full component details

Example: Find components for creating a sphere:
{"intent": "sphere", "depth": "context"}

Example: Get error info for troubleshooting:
{"intent": "addition", "depth": "errors"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "intent": {
                        "type": "string",
                        "description": "What you want to create/do (e.g., 'sphere', 'slider', 'add numbers')"
                    },
                    "depth": {
                        "type": "string",
                        "enum": ["quick", "context", "errors", "raw"],
                        "description": "Knowledge depth: quick (minimal), context (default), errors (troubleshooting), raw (full)"
                    }
                },
                "required": ["intent"]
            }
        ),
        Tool(
            name="gh_knowledge_reload",
            description="""Reload Grasshopper knowledge from disk.

Call this after editing component knowledge files (knowledge/gh/notes/) or operations knowledge (knowledge/gh/operations_knowledge.json).

Component GUID resolution uses UnifiedStore (922 component notes). Gotcha data uses tiered_knowledge.json.
Returns component note count and gotcha entry count.""",
            inputSchema={
                "type": "object",
                "properties": {},
            }
        ),
        Tool(
            name="gh_query_observations",
            description="""Query past GH operation observations for pattern discovery.

Returns past observations filtered by operation type, component, outcome, or search query.
Useful for learning from past successes, failures, and corrections.

Filters (use one):
- operation: "wire", "connect", "set_value", "delete", "disconnect"
- component: Component name or GUID (partial match)
- outcome: "success", "failure", "correction"
- search: Full-text search across observations

Returns observation list with timestamps, actions, and outcomes.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "operation": {
                        "type": "string",
                        "description": "Filter by operation type (wire, set_value, delete, disconnect)"
                    },
                    "component": {
                        "type": "string",
                        "description": "Filter by component name or GUID"
                    },
                    "outcome": {
                        "type": "string",
                        "enum": ["success", "failure", "correction"],
                        "description": "Filter by outcome type"
                    },
                    "search": {
                        "type": "string",
                        "description": "Full-text search query"
                    },
                    "limit": {
                        "type": "integer",
                        "description": "Maximum results (default: 20)"
                    }
                }
            }
        ),
        Tool(
            name="gh_record_learning",
            description="""Record a learned pattern or correction for GH operations.

Use this when correction_detected is true in a tool response, or when you discover
a new gotcha or pattern about GH operations.

Records to operations_knowledge.json for future reference.

Example - Recording a discovered gotcha:
{
    "operation": "wire",
    "pattern": "Multiply component uses 'A' and 'B' not 'Factor A'",
    "correction": "Use exact param names from gh_snapshot"
}

Example - Recording from correction detection:
{
    "operation": "set_value",
    "pattern": "Setting slider value outside bounds",
    "correction": "Query slider bounds first with gh_snapshot"
}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "operation": {
                        "type": "string",
                        "description": "Operation type (wire, set_value, delete, disconnect)"
                    },
                    "pattern": {
                        "type": "string",
                        "description": "Description of the mistake pattern or gotcha"
                    },
                    "correction": {
                        "type": "string",
                        "description": "How to correct or avoid this pattern"
                    }
                },
                "required": ["operation", "pattern", "correction"]
            }
        ),
        Tool(
            name="gh_session_current",
            description="""Get current GH session info and statistics.

Returns the active session for the current document including:
- session_id: Unique session identifier
- document: GH document name
- status: active/paused/ended
- entry_count: Total recorded actions
- summary: Success/failure counts, components created, connections made

Sessions are automatically started when GH tools are used. Each document has its own session.
Switching documents pauses the current session and resumes/creates one for the new document.""",
            inputSchema={
                "type": "object",
                "properties": {},
            }
        ),
        Tool(
            name="gh_session_history",
            description="""Query session entries with pagination.

Returns chronological list of recorded GH actions for pattern analysis and reflection.

Args:
- offset: Start index. Use negative values for recent entries (e.g., -20 = last 20 entries)
- limit: Maximum entries to return (default: 50)
- outcome: Filter by "success", "partial", or "failure"

Each entry includes:
- entry_id: Unique ID for citation by patterns
- timestamp: When the action occurred
- action: Tool name (gh_edit, gh_connect, etc.)
- params: Tool parameters
- outcome: success/partial/failure
- components_created/affected/deleted: GUIDs
- connections_made/removed: Wire changes
- notes: Claude's observations (if added via gh_session_note)

Example - Get last 10 entries:
  gh_session_history(offset=-10, limit=10)

Example - Get all failures:
  gh_session_history(outcome="failure", limit=100)""",
            inputSchema={
                "type": "object",
                "properties": {
                    "offset": {
                        "type": "integer",
                        "description": "Start index. Negative = from end (-20 = last 20)"
                    },
                    "limit": {
                        "type": "integer",
                        "description": "Maximum entries to return (default: 50)"
                    },
                    "outcome": {
                        "type": "string",
                        "enum": ["success", "partial", "failure"],
                        "description": "Filter by outcome type"
                    }
                }
            }
        ),
        Tool(
            name="gh_session_note",
            description="""Add an observation note to the session.

Use when you:
- Observe unexpected behavior that might be a pattern
- Discover a gotcha or constraint
- Want to mark a breakthrough moment for later reflection
- Need to annotate why something worked/failed

The note is attached to an entry (default: most recent) and persisted with the session.
Notes are visible in gh_session_history and can inform pattern extraction.

Example:
  gh_session_note(note="Slider changes had no visible effect - domain mismatch suspected")
  gh_session_note(note="Fixed by scaling domain by radius", entry_id=15)""",
            inputSchema={
                "type": "object",
                "properties": {
                    "note": {
                        "type": "string",
                        "description": "The observation or insight to record"
                    },
                    "entry_id": {
                        "type": "integer",
                        "description": "Specific entry to annotate (default: most recent)"
                    }
                },
                "required": ["note"]
            }
        ),
        Tool(
            name="gh_session_end",
            description="""End the current session and compute final summary.

Ends the session for the current (or specified) document. The session file is saved
to knowledge/gh/sessions/ for later analysis and pattern extraction.

Returns:
- session_id: The ended session's ID
- duration_minutes: How long the session lasted
- summary: Final statistics (successes, failures, components created, etc.)
- file_path: Where the session file was saved

Sessions auto-end after 1 hour of inactivity. Use this to end explicitly when
you've completed a logical unit of work.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "document": {
                        "type": "string",
                        "description": "Specific document session to end (default: current)"
                    }
                }
            }
        ),
        Tool(
            name="gh_constraints",
            description="""Query geometric constraints for GH components.

Returns preconditions and postconditions for operations like Loft, Boolean, Sweep.
Use this to understand requirements before complex operations.

Args:
- component: Component name (e.g., "Loft", "Solid Difference")
- components: List of component names to check
- category: Filter by category (e.g., "surface_ops", "solid_ops")

Returns:
- Component-specific constraints with:
  - preconditions: What must be true before execution (severity: error/warning)
  - postconditions: What should be verified after
  - fix_suggestions: How to resolve violations

Example: Get Loft constraints
{"component": "Loft"}

Example: Get constraints for multiple components
{"components": ["Loft", "Solid Difference", "Extrude"]}

Example: Get all surface operation constraints
{"category": "surface_ops"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "component": {
                        "type": "string",
                        "description": "Single component name to query"
                    },
                    "components": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "List of component names to query"
                    },
                    "category": {
                        "type": "string",
                        "description": "Category filter (surface_ops, solid_ops, curve_ops)"
                    }
                }
            }
        ),
        Tool(
            name="gh_validate_scenarios",
            description="""Run validation scenarios against pattern memory.

Generates synthetic test scenarios and checks if patterns match them.
Use this to validate the pattern matching system is working.

NOTE: Low match rates indicate coverage gaps, not system failure.
An empty pattern store will have 0% match rate - this is expected.
The 'guidance' field explains what to do based on results.

Args:
- n_scenarios: Number of scenarios to generate (default: 50)
- categories: Categories to test (default: all)
- seed: Random seed for reproducibility (default: 42)

Returns:
- scenarios_run: Number of scenarios tested
- patterns_found: Count of scenarios that found matching patterns
- avg_confidence: Average confidence of matched patterns
- category_coverage: Scenarios per category
- guidance: Actionable advice based on match rate""",
            inputSchema={
                "type": "object",
                "properties": {
                    "n_scenarios": {
                        "type": "integer",
                        "description": "Number of scenarios to generate (default: 50)"
                    },
                    "categories": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Categories to test (default: all)"
                    },
                    "seed": {
                        "type": "integer",
                        "description": "Random seed for reproducibility (default: 42)"
                    }
                }
            }
        ),
        Tool(
            name="gh_validate_latency",
            description="""Benchmark knowledge query latency.

Runs performance benchmarks on pattern queries to ensure they meet targets:
- p50 (median) target: 10ms
- p99 (worst case) target: 50ms

Args:
- n_samples: Number of queries to benchmark (default: 100)
- p50_target_ms: Target for 50th percentile (default: 10)
- p99_target_ms: Target for 99th percentile (default: 50)

Returns:
- n_samples: Queries benchmarked
- p50_ms, p90_ms, p99_ms: Latency percentiles
- passes_targets: Whether targets were met
- message: Pass/fail details""",
            inputSchema={
                "type": "object",
                "properties": {
                    "n_samples": {
                        "type": "integer",
                        "description": "Number of queries to benchmark (default: 100)"
                    },
                    "p50_target_ms": {
                        "type": "number",
                        "description": "Target for 50th percentile (default: 10)"
                    },
                    "p99_target_ms": {
                        "type": "number",
                        "description": "Target for 99th percentile (default: 50)"
                    }
                }
            }
        ),
        Tool(
            name="gh_validate_regression",
            description="""Check for patterns with degraded performance using sliding window analysis.

Uses a sliding window approach to detect regressions even after they've dragged down
the overall rate. Compares historical (older citations) vs recent (newest 5 uses).

A pattern is considered regressed when:
- Has at least 8 citations with outcome data
- HISTORICAL success rate (older citations, excluding recent 5) was >= 70%
- RECENT success rate (last 5 uses) is < 50%

Returns:
- total_patterns: Total patterns in store
- degraded_count: Number of regressed patterns
- degraded_patterns: List with pattern_id, name, historical_success_rate, recent_success_rate, recommendation
- confidence_stats: Breakdown by confidence level""",
            inputSchema={
                "type": "object",
                "properties": {}
            }
        ),
        Tool(
            name="gh_reflect",
            description="""Analyze session for learnable patterns.

Scans the current (or specified) session history for struggle→success sequences
where you failed 2+ times before succeeding. These are learning opportunities.

Returns DRAFT patterns - patterns are NOT auto-saved. Human approval is required.
Use gh_save_pattern to approve and save drafts to permanent memory.

Args:
- session_id: Specific session to analyze (default: current session)
- min_failures: Minimum failures before success to count as struggle (default: 2)
- use_dspy: Use DSPy/LLM for deeper analysis (default: true, falls back to heuristics)

Returns:
- struggles_found: Number of struggle sequences detected
- drafts: Array of DraftPattern objects, each containing:
  - draft_id: Unique ID for this draft (use with gh_save_pattern)
  - session_id: Source session
  - from_entries: Entry IDs that produced this pattern
  - pattern: The draft PatternNote (solution, triggers, anti-patterns)
  - recommendation: "approve", "review", or "skip"
  - recommendation_reason: Why this recommendation was made

Example: Reflect on current session
{}

Example: Reflect on specific session with stricter threshold
{"session_id": "sess_abc123", "min_failures": 3}

Workflow:
1. Call gh_reflect to find learning opportunities
2. Review each draft's recommendation and pattern
3. For drafts you want to keep: gh_save_pattern(draft_id="...")
4. Saved patterns become available via gh_query_patterns""",
            inputSchema={
                "type": "object",
                "properties": {
                    "session_id": {
                        "type": "string",
                        "description": "Session to analyze (default: current session)"
                    },
                    "min_failures": {
                        "type": "integer",
                        "description": "Min failures before success to count as struggle (default: 2)",
                        "minimum": 1,
                        "default": 2
                    },
                    "use_dspy": {
                        "type": "boolean",
                        "description": "Use DSPy/LLM for analysis (default: true)",
                        "default": True
                    }
                }
            }
        ),
        Tool(
            name="gh_save_pattern",
            description="""Save a draft pattern to permanent memory.

Takes a draft_id from gh_reflect output and saves it to the pattern store.
The pattern becomes available for future sessions via gh_query_patterns.

Args:
- draft_id: The draft ID from gh_reflect output (required)
- modifications: Optional dict of fields to modify before saving:
  - name: Override pattern name
  - solution_brief: Override solution summary
  - tags: Override or add tags
  - trigger_intents: Override trigger intents
  - trigger_symptoms: Override trigger symptoms

Returns:
- success: Whether save succeeded
- pattern_id: The saved pattern's ID
- pattern: The saved pattern data

Example: Save a draft as-is
{"draft_id": "draft_abc12345"}

Example: Save with modifications
{
  "draft_id": "draft_abc12345",
  "modifications": {
    "tags": ["domain-math", "arc-length"],
    "name": "Scale domain by radius for concentric circles"
  }
}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "draft_id": {
                        "type": "string",
                        "description": "Draft ID from gh_reflect output (required)"
                    },
                    "modifications": {
                        "type": "object",
                        "description": "Optional modifications to apply before saving",
                        "properties": {
                            "name": {"type": "string"},
                            "solution_brief": {"type": "string"},
                            "tags": {"type": "array", "items": {"type": "string"}},
                            "trigger_intents": {"type": "array", "items": {"type": "string"}},
                            "trigger_symptoms": {"type": "array", "items": {"type": "string"}}
                        }
                    }
                },
                "required": ["draft_id"]
            }
        ),
        Tool(
            name="gh_extract_recipe",
            description="""Extract a recipe from the current canvas.

Analyzes all components and connections, classifies the pattern using DSPy,
and returns a draft for review.

Returns:
    draft_id: Unique ID for this draft (use with gh_save_recipe)
    suggested_name: DSPy-suggested name
    detected_tags: Pattern type tags
    suggested_intents: Phrases that should match this recipe
    component_count: Number of components
    connection_count: Number of connections
    input_structure: Sliders/panels with inferred roles
    output_type: What the recipe produces

Example: Extract recipe from current canvas
{}

Example: Extract with custom name
{"name": "my_custom_pattern"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "name": {
                        "type": "string",
                        "description": "Optional override for suggested name",
                    },
                    "description": {
                        "type": "string",
                        "description": "Optional override for description",
                    },
                    "use_dspy": {
                        "type": "boolean",
                        "description": "Use DSPy for classification (default: true)",
                        "default": True,
                    },
                },
            },
        ),
        Tool(
            name="gh_save_recipe",
            description="""Save an extracted recipe draft to the pattern store.

Takes a draft_id from gh_extract_recipe output and saves it as a permanent
recipe pattern. The recipe becomes searchable via gh_query_patterns.

Returns:
    success: bool
    pattern_id: Saved pattern ID
    pattern: The saved PatternNote data

Example: Save a draft as-is
{"draft_id": "draft_abc12345"}

Example: Save with modifications
{
  "draft_id": "draft_abc12345",
  "modifications": {
    "name": "trigonometric_helix_pipe",
    "tags": ["trigonometric", "parametric", "pipe-output"],
    "intents": ["create helix pipe", "sine wave tube"]
  }
}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "draft_id": {
                        "type": "string",
                        "description": "Draft ID from gh_extract_recipe output (required)",
                    },
                    "modifications": {
                        "type": "object",
                        "description": "Optional modifications to apply before saving",
                        "properties": {
                            "name": {"type": "string"},
                            "tags": {"type": "array", "items": {"type": "string"}},
                            "intents": {"type": "array", "items": {"type": "string"}},
                            "description": {"type": "string"},
                        },
                    },
                },
                "required": ["draft_id"],
            },
        ),
    Tool(
        name="gh_learn_canvas",
        description=(
            "Learn everything from the current GH canvas in one pass.\n\n"
            "Captures knowledge across ALL stores:\n"
            "1. Extracts and saves recipe to PatternStore\n"
            "2. Captures Scribble/Panel annotations as teaching patterns\n"
            "3. Ensures all components are registered in UnifiedStore + SparseIndex + TieredKnowledge (creates or backfills)\n\n"
            "Returns a comprehensive report of what was captured.\n"
            "Use this when studying example definitions or learning new plugin components.\n\n"
            "Example: Learn from current canvas\n"
            "{}\n\n"
            "Example: Learn with custom name and tags\n"
            '{"name": "wasp_basic_aggregation", "tags": ["wasp", "discrete-design"]}'
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "name": {
                    "type": "string",
                    "description": "Optional recipe name override",
                },
                "description": {
                    "type": "string",
                    "description": "Optional description override",
                },
                "tags": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Additional tags to apply to patterns",
                },
                "skip_recipe": {
                    "type": "boolean",
                    "description": "Skip recipe extraction (if already saved)",
                    "default": False,
                },
            },
        },
    ),
    Tool(
        name="gh_migration_status",
        description=(
            "Show recipe migration progress from v1 to v2 format.\n\n"
            "Returns counts of v1 vs v2 recipes and optionally lists remaining v1 patterns.\n"
            "Use this to track progress when upgrading recipes with gh_upgrade_recipe."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "show_remaining": {
                    "type": "boolean",
                    "description": "If true, include list of remaining v1 pattern IDs and names (default: false)",
                    "default": False,
                },
            },
        },
    ),
    Tool(
        name="gh_upgrade_recipe",
        description=(
            "Upgrade a v1 recipe pattern to v2 format using the currently-open GH canvas.\n\n"
            "Opens the source .gh file in Grasshopper first, then call this tool.\n"
            "Snapshots the canvas, extracts a v2 graph, and merges it into the existing\n"
            "pattern — preserving all A-MEM metadata (links, tags, confidence, evolution).\n\n"
            "Only updates the recipe section: graph, schema_version, wiring, input_structure,\n"
            "output_type, components_needed. Everything else is untouched.\n\n"
            "Use gh_migration_status to see which patterns still need upgrading."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "pattern_id": {
                    "type": "string",
                    "description": "Pattern ID of the v1 recipe to upgrade (e.g., '04081616')",
                },
            },
            "required": ["pattern_id"],
        },
    ),
        Tool(
            name="gh_query_patterns",
            description="""Query pattern memory for relevant solutions.

Use this when:
- Starting a complex GH task (get hints before diving in)
- Observing unexpected behavior (find patterns by symptoms)
- Looking for related patterns (by tags)

Returns patterns ranked by relevance and success rate.

Args:
- intent: What you're trying to do (e.g., "create wedge shape from circles")
- symptoms: What's going wrong (e.g., ["microscopic changes", "wrong angles"])
- tags: Classification tags to filter by (e.g., ["domain-math", "curves"])
- components: GH component names to filter by (e.g., ["Circle", "SubCurve"])
- depth: Detail level - "quick" (~30 tokens), "context" (~100 tokens), "full" (~300 tokens)
- limit: Max patterns to return (default 3)

Example: Find patterns for domain issues:
{"symptoms": ["microscopic slider changes", "arc angles wrong"], "depth": "context"}

Example: Find patterns by intent:
{"intent": "extract arc from circle", "limit": 5}

Example: Find patterns using specific components:
{"components": ["Circle", "Construct Domain"], "tags": ["parameterization"]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "intent": {
                        "type": "string",
                        "description": "What you're trying to do"
                    },
                    "symptoms": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Observable symptoms or issues"
                    },
                    "tags": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Classification tags to filter by"
                    },
                    "components": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "GH component names to filter by"
                    },
                    "depth": {
                        "type": "string",
                        "enum": ["quick", "context", "full"],
                        "description": "Detail level (default: context)"
                    },
                    "limit": {
                        "type": "integer",
                        "description": "Max patterns to return (default: 3)"
                    },
                    "pattern_type": {
                        "type": "string",
                        "description": "Filter by pattern type: 'struggle', 'recipe', 'teaching', or 'all' (default: 'all')",
                        "enum": ["struggle", "recipe", "teaching", "all"],
                        "default": "all",
                    },
                }
            }
        ),
        Tool(
            name="gh_add_pattern",
            description="""Add a new pattern to pattern memory.

Call this when you've discovered a reusable solution worth remembering.
Automatically extracts metadata (triggers, symptoms, tags) via DSPy
and links to related patterns (A-MEM style evolution).

Args:
- name: Short descriptive name for the pattern
- solution_description: What you learned and what to do (free-form text)
- session_id: Session where this was discovered (for citation)
- entry_range: [start, end] entry IDs in session (for citation)
- components: GH components involved
- skip_evolution: Skip neighbor linking (for bulk imports)

Example: Add a domain scaling pattern:
{
  "name": "Concentric Circle Arc Extraction",
  "solution_description": "When extracting arcs from concentric circles, scale the domain by each circle's radius. GH circles use arc-length parameterization (0 to 2πR), not angular (0 to 2π). Same domain value on different radii produces different angles.",
  "components": ["Circle", "Construct Domain", "SubCurve"],
  "session_id": "gh_session_20260131..."
}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "name": {
                        "type": "string",
                        "description": "Short descriptive name"
                    },
                    "solution_description": {
                        "type": "string",
                        "description": "What you learned and what to do"
                    },
                    "session_id": {
                        "type": "string",
                        "description": "Session this came from"
                    },
                    "entry_range": {
                        "type": "array",
                        "items": {"type": "integer"},
                        "description": "[start, end] entry IDs"
                    },
                    "components": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "GH components involved"
                    },
                    "skip_evolution": {
                        "type": "boolean",
                        "description": "Skip A-MEM evolution (default: false)"
                    }
                },
                "required": ["name", "solution_description"]
            }
        ),
        Tool(
            name="gh_pattern_links",
            description="""Explore the pattern knowledge graph.

Get a pattern and its linked neighbors to understand related knowledge.
Useful for discovering connected patterns and understanding the knowledge structure.

Args:
- pattern_id: Starting pattern ID
- depth: How many hops to traverse (1 = direct links, 2 = neighbors of neighbors)

Example: Get direct links:
{"pattern_id": "abc123", "depth": 1}

Example: Get extended neighborhood:
{"pattern_id": "abc123", "depth": 2}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "pattern_id": {
                        "type": "string",
                        "description": "Starting pattern ID"
                    },
                    "depth": {
                        "type": "integer",
                        "description": "Hops to traverse (default: 1)"
                    }
                },
                "required": ["pattern_id"]
            }
        ),
        Tool(
            name="gh_record_pattern_use",
            description="""Record that a pattern was used (updates confidence and verification).

Call this after applying a pattern to track what works. Patterns with higher
success rates rank higher in search results.

On successful use:
- Increments times_used and times_succeeded
- Refreshes last_verified timestamp (clears stale status)
- Adds citation linking pattern to this session

Args:
- pattern_id: Pattern that was used
- success: Whether it helped solve the problem
- session_id: Current session (for citation)
- notes: Optional observations

Example: Record successful use:
{"pattern_id": "abc123", "success": true, "session_id": "gh_session_...", "notes": "Worked perfectly for spiral staircase"}

Example: Record failure:
{"pattern_id": "abc123", "success": false, "notes": "Didn't work for 3D curves"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "pattern_id": {
                        "type": "string",
                        "description": "Pattern that was used"
                    },
                    "success": {
                        "type": "boolean",
                        "description": "Whether it helped"
                    },
                    "session_id": {
                        "type": "string",
                        "description": "Current session"
                    },
                    "notes": {
                        "type": "string",
                        "description": "Optional observations"
                    }
                },
                "required": ["pattern_id", "success"]
            }
        ),
        Tool(
            name="gh_pattern_stats",
            description="""Get statistics about the pattern memory store.

Returns counts of patterns, links, tags, and success metrics.
Useful for understanding the current state of pattern knowledge.""",
            inputSchema={
                "type": "object",
                "properties": {}
            }
        ),
)


GH_DISCOVERY_TOOLS: tuple[Tool, ...] = (
        Tool(
            name="gh_explore_component",
            description="""Explore a component and convert it to tiered knowledge.

This tool:
1. Creates the component on canvas (if guid provided) or uses existing (if instanceGuid provided)
2. Inspects its parameters via gh_snapshot
3. Builds tiered knowledge entry (quick, params)
4. Saves to tiered_knowledge.json and sparse_index.json

Use this to systematically convert catalog information into queryable knowledge.

Example: Explore Loft component:
{"guid": "45f19d16-1c9f-4a9a6-45a77f3d206c"}

Example: Explore existing component on canvas:
{"instanceGuid": "abc123..."}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guid": {
                        "type": "string",
                        "description": "Component GUID to create and explore"
                    },
                    "instanceGuid": {
                        "type": "string",
                        "description": "Instance GUID of existing component on canvas"
                    },
                    "save": {
                        "type": "boolean",
                        "description": "Save to knowledge files (default: true)"
                    }
                }
            }
        ),
        Tool(
            name="gh_explore_deep",
            description="""Deep exploration of a component - captures params, data structures, and behavior.

This tool performs thorough exploration:
1. Creates component on canvas
2. Inspects static params (inputs/outputs with types)
3. Wires appropriate test inputs (sliders for numbers, points for geometry)
4. Solves and inspects output data structures (single/list/tree)
5. Tests list input behavior (broadcasts vs aggregates)
6. Captures runtime messages and errors
7. Builds rich tiered knowledge with contexts

Use this for high-quality knowledge capture. Slower than gh_explore_component but much more informative.

Example: Deep explore Sphere:
{"guid": "dabc854d-f50e-408a-b001-d043c7de151d"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guid": {
                        "type": "string",
                        "description": "Component GUID to explore deeply"
                    },
                    "save": {
                        "type": "boolean",
                        "description": "Save to knowledge files (default: true)"
                    },
                    "cleanup": {
                        "type": "boolean",
                        "description": "Delete test components after exploration (default: true)"
                    }
                },
                "required": ["guid"]
            }
        ),
        Tool(
            name="gh_batch_component_info",
            description="""Get full metadata and I/O parameters for multiple components.

Provide exactly one nonempty selector family: names or guids. Grasshopper resolves
names against its complete live eligible component catalog and reports ambiguity
rather than selecting the first duplicate. GUIDs select component types directly.

Returns authoritative GH SDK metadata including:
- Description (from SDK proxy)
- Category / SubCategory
- Input parameters (name, nickname, type)
- Output parameters (name, nickname, type)

Returns richer data than gh_explore_component — specifically includes the SDK description
that explore_component drops.

Use this for bulk component enrichment or validation.

Example: Get info for Sphere and Loft:
{"names": ["Sphere", "Loft", "Divide Curve"]}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "names": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Component names to look up (e.g., ['Sphere', 'Loft'])"
                    },
                    "guids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Component type GUIDs to look up"
                    }
                },
                "required": []
            }
        ),
        Tool(
            name="gh_start_exploration",
            description="""Start a Grasshopper exploration session for knowledge capture.

All observations during the session are automatically recorded to the knowledge base.
Use this before experimenting with components, wiring patterns, or data structures.

Example: Start exploring data trees:
{"session_name": "data_tree_exploration"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "session_name": {
                        "type": "string",
                        "description": "Descriptive name for the session (e.g., 'data_tree_exploration', 'curve_operations')"
                    }
                },
                "required": ["session_name"]
            }
        ),
        Tool(
            name="gh_end_exploration",
            description="""End the current exploration session and get a summary.

Returns the session ID and count of observations recorded.""",
            inputSchema={
                "type": "object",
                "properties": {},
                "required": []
            }
        ),
        Tool(
            name="gh_inspect_output",
            description="""Inspect the output data structure of a component.

Returns detailed info about the output:
- Data type (number, point, curve, etc.)
- Structure (single value, list, tree)
- For trees: branch paths and item counts
- For lists: length and sample values

Essential for understanding data tree behavior.

Example: Inspect sphere output:
{"guid": "abc-123", "param": "S"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guid": {
                        "type": "string",
                        "description": "Component instance GUID or short ID (C1, C2...) from gh_snapshot"
                    },
                    "param": {
                        "type": "string",
                        "minLength": 1,
                        "description": "Output parameter name or index (default: first output)"
                    },
                    "outputIndex": {
                        "type": "integer",
                        "minimum": 0,
                        "description": "Zero-based output parameter index."
                    },
                    "readiness_receipt_id": {
                        "type": "string",
                        "minLength": 1,
                        "description": (
                            "Opaque solve readiness receipt ID returned by terminal "
                            "gh_set_value, gh_edit, or script-authoring mutations."
                        )
                    }
                },
                "required": ["guid"]
            }
        ),
    Tool(
        name="gh_solve_readiness",
        description="Read the current readiness status for a solve receipt.",
        inputSchema={
            "type": "object",
            "properties": {
                "readiness_receipt_id": {
                    "type": "string",
                    "minLength": 1,
                    "description": (
                        "Opaque solve readiness receipt ID returned by terminal "
                        "gh_set_value, gh_edit, or script-authoring mutations."
                    ),
                }
            },
            "required": ["readiness_receipt_id"],
        },
    ),
    Tool(
        name="gh_wait_for_solve_readiness",
        description="Wait for a solve receipt to reach a terminal readiness status.",
        inputSchema={
            "type": "object",
            "properties": {
                "readiness_receipt_id": {
                    "type": "string",
                    "minLength": 1,
                    "description": (
                        "Opaque solve readiness receipt ID returned by terminal "
                        "gh_set_value, gh_edit, or script-authoring mutations."
                    ),
                },
                "timeout_ms": {
                    "type": "integer",
                    "default": 10_000,
                    "minimum": 1,
                    "maximum": 300_000,
                    "description": "Maximum managed wait in milliseconds.",
                },
            },
            "required": ["readiness_receipt_id"],
        },
    ),
        Tool(
            name="gh_bake_output",
            description="""Bake Grasshopper output geometry into the Rhino document with layer control.

Materializes computed GH geometry as Rhino objects organized in deterministic layers.

Two modes:
- Explicit targets: specify instanceGuid + outputIndex for each output to bake
- Convenience: set bakeAll=true to bake all component outputs with bakeable geometry

Sublayer naming is deterministic: {layerName}::{nickname}_{guid8}::O{index}
This enables idempotent rebakes with clearExisting=true.

Clearing semantics:
- With sublayers (default): clearExisting replaces prior baked objects in place (preserving Rhino UUIDs for changed geometry and skipping unchanged items) while removing surplus tail objects on that sublayer
- Without sublayers: clearExisting requires clearMode="layer" (in-place whole-layer replacement) or clearMode="recreate" (hard delete-and-add)
- Set clearMode="recreate" with clearExisting=true at any time to force hard delete-and-add

Provenance tags are set on every baked object for traceability.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "targets": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "instanceGuid": {"type": "string", "description": "Component instance GUID"},
                                "outputIndex": {"type": "integer", "description": "Output parameter index"},
                                "outputName": {"type": "string", "description": "Output name for validation (or name-only resolution if outputIndex omitted)"}
                            },
                            "required": ["instanceGuid"]
                        },
                        "description": "Explicit list of outputs to bake. Mutually exclusive with bakeAll."
                    },
                    "bakeAll": {
                        "type": "boolean",
                        "description": "Bake all component outputs with bakeable geometry. Mutually exclusive with targets."
                    },
                    "layerName": {
                        "type": "string",
                        "description": "Parent layer name (default: RookBake)"
                    },
                    "createSublayers": {
                        "type": "boolean",
                        "description": "Create deterministic sublayers per output (default: true)"
                    },
                    "clearExisting": {
                        "type": "boolean",
                        "description": "Replace prior geometry in place by bake slot (default: false; use clearMode='recreate' to force hard delete-and-add)"
                    },
                    "clearMode": {
                        "type": "string",
                        "enum": ["layer", "recreate"],
                        "description": "Set to 'layer' for in-place whole-layer replacement when createSublayers=false, or 'recreate' to force hard delete-and-add."
                    }
                }
            }
        ),
        Tool(
            name="gh_investigate",
            description="""Investigate a component configuration with hypothesis-driven reasoning.

REQUIRES Claude to provide a hypothesis explaining WHY this configuration might work.
Records the attempt and result for knowledge building.

This tool:
1. Creates the component (or uses existing instance)
2. Wires inputs according to config
3. Solves and captures result (outputs, errors, warnings)
4. Records observation with hypothesis
5. Suggests next investigation step if failed

Use this after gh_explore_deep returns errors, to systematically find working configurations.

Example - Investigating Pipe cap types:
{
    "guid": "adeadd58-4e28-46ed-853a-b590507d892e",
    "hypothesis": "Error says only 0,1,2 allowed. E=0 might mean no caps.",
    "config": {"E": {"type": "integer", "value": 0}},
    "intent": "Find valid cap type for Pipe",
    "attempt": 2
}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guid": {
                        "type": "string",
                        "description": "Component type GUID to investigate"
                    },
                    "hypothesis": {
                        "type": "string",
                        "description": "REQUIRED - Claude's reasoning for why this config might work"
                    },
                    "config": {
                        "type": "object",
                        "description": "Input configuration to try. Keys are param names, values are {type, value} or {type, source, source_guid}"
                    },
                    "intent": {
                        "type": "string",
                        "description": "What we're trying to learn from this investigation"
                    },
                    "attempt": {
                        "type": "integer",
                        "description": "Attempt number in investigation sequence (default: 1)"
                    },
                    "previousObservationId": {
                        "type": "string",
                        "description": "ID of previous failed attempt (links investigation chain)"
                    },
                    "cleanup": {
                        "type": "boolean",
                        "description": "Delete test components after investigation (default: true)"
                    }
                },
                "required": ["guid", "hypothesis", "config", "intent"]
            }
        ),
        Tool(
            name="gh_record_investigation",
            description="""Record verified learnings from an investigation sequence.

Call this after successfully investigating a component to:
1. Promote observations to knowledge
2. Add working configs to tiered_knowledge.json
3. Extract and save gotchas
4. Update the errors tier with debugging info

ONLY call when you have:
- A successful configuration
- Understanding of what failed before
- A clear gotcha to document

Example - Recording Pipe cap type learning:
{
    "component_guid": "adeadd58-4e28-46ed-853a-b590507d892e",
    "observation_ids": ["gh_obs_pipe_001", "gh_obs_pipe_002"],
    "working_config": {"id": "pipe_no_caps", "config": {"E": 0}, "description": "Open pipe"},
    "gotcha": "E must be 0, 1, or 2. 0=none, 1=flat, 2=round. Values >2 fail.",
    "context": "cap_types"
}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "component_guid": {
                        "type": "string",
                        "description": "Component type GUID"
                    },
                    "observation_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "IDs of observations in this investigation journey"
                    },
                    "working_config": {
                        "type": "object",
                        "description": "The configuration that works",
                        "properties": {
                            "id": {"type": "string", "description": "Short identifier (e.g., 'pipe_no_caps')"},
                            "description": {"type": "string", "description": "Human description"},
                            "config": {"type": "object", "description": "The actual config values"}
                        },
                        "required": ["id", "description", "config"]
                    },
                    "gotcha": {
                        "type": "string",
                        "description": "What we learned - the gotcha/warning for future use"
                    },
                    "context": {
                        "type": "string",
                        "description": "Context name for tiered knowledge (e.g., 'cap_types', 'data_flow')"
                    }
                },
                "required": ["component_guid", "observation_ids", "working_config", "gotcha"]
            }
        ),
        Tool(
            name="gh_consolidate",
            description="""Run structural consolidation on GH component knowledge using DSPy.

Discovers relationships between components:
- FAMILIES: Groups components by function (primitives, curves, surface_ops)
- SHARED BEHAVIORS: Gotchas that apply across multiple components (e.g., "enum params must be 0-2")
- SIMILAR PAIRS: Links semantically similar components (Pipe/Sweep1, Circle/Ellipse)
- IO PATTERNS: Common parameter patterns (curve_input, brep_output, enum_type)

Modes:
- full: Complete 4-stage consolidation (default, ~10-20 DSPy calls)
- incremental: Place new components into existing structure
- query: Just return current structure without modification

Output saved to knowledge/gh/component_structure.json

Example:
{
    "mode": "full"
}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "mode": {
                        "type": "string",
                        "enum": ["full", "incremental", "query"],
                        "description": "Consolidation mode (default: full)"
                    },
                    "orphan_mode": {
                        "type": "string",
                        "enum": ["legacy-include", "strict", "repair"],
                        "description": "How to handle GUIDs in tiered_knowledge but not in UnifiedStore. 'legacy-include' (default): retain with warning. 'strict': reject. 'repair': create minimal notes."
                    }
                },
                "required": []
            }
        ),
        Tool(
            name="gh_structure_query",
            description="""Query the GH component structure (families, similar pairs, behaviors).

Use this to understand relationships between components:
- What family does a component belong to?
- What components are similar to this one?
- What shared behaviors/gotchas apply?

Examples:
- Query by GUID: {"guid": "adeadd58-4e28-46ed-853a-b590507d892e"}
- Query by name: {"name": "Sphere"}
- Query by stable key: {"stable_key": "primitives|surfaces|sphere"}
- Query family: {"family": "surface_ops"}
- Overview of all structure: {} (no params)

Returns:
- families: Component groupings with shared traits
- similar_pairs: Related components that may share behaviors
- shared_behaviors: Gotchas that apply across components
- io_patterns: Common parameter patterns""",
            inputSchema={
                "type": "object",
                "properties": {
                    "guid": {
                        "type": "string",
                        "description": "Query structure info for a specific component GUID"
                    },
                    "family": {
                        "type": "string",
                        "description": "Query all components in a family (e.g., 'surface_ops', 'primitives')"
                    },
                    "name": {
                        "type": "string",
                        "description": "Query by component name (e.g., 'Sphere', 'Pipe'). Resolved to GUID via component metadata."
                    },
                    "stable_key": {
                        "type": "string",
                        "description": "Query by stable identity key (e.g., 'primitives|surfaces|sphere')"
                    }
                },
                "required": []
            }
        ),
)


GH2_TOOLS: tuple[Tool, ...] = (
        Tool(
            name="gh2_status",
            description="""Inspect Rhino 9 Grasshopper 2 bridge readiness, K1 component catalogue state, loaded GH2 plugins, trusted-roots configuration, active operations, and open GH2 documents.

Also looks up settled or timed-out operation receipts by operation_id. Read-only; safe to call when GH2 is not yet initialized to diagnose state.

Exclusions: requires a Rhino 9+ session; GH2 routes do not apply to Rhino 8.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "operation_id": {
                        "type": "string",
                        "description": "Optional operationId returned by a prior gh2_edit, gh2_undo, or gh2_create_script call (including timed-out 504 ops).",
                    },
                    "doc_identity": {
                        "type": "string",
                        "description": "Optional GH2 Document.Identity GUID filter.",
                    },
                },
            },
        ),
        Tool(
            name="gh2_document",
            description="""Create, open, save, save a copy of, or close a Grasshopper 2 (.ghz) document in Rhino 9.

Runs R1 pre-open inspection (surfaces Listen/Shout links, N1 missing-relative slots, scripts, AiComponent, and checks plugin manifests + obsolete placeholder IDs before DocumentIO.Open). Emits a structured receipt with doc_identity, epoch, custody mode, and dependencies.

Exclusions: requires Rhino 9+; strictly refuses legacy Grasshopper 1 (.gh/.ghx) files (use gh_document / gh_open_document); refuses overwriting existing targets without overwrite=true; refuses closing dirty documents without save_if_dirty=true; save_copy writes a separate copy without transferring its path onto an unsaved source document.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "action": {
                        "type": "string",
                        "enum": ["new", "open", "save", "save_copy", "close"],
                        "description": "Document lifecycle action to execute.",
                    },
                    "path": {
                        "type": "string",
                        "description": "Target .ghz file path for open, save, or save_copy.",
                    },
                    "doc_identity": {
                        "type": "string",
                        "description": "GH2 Document.Identity GUID for save, save_copy, or close.",
                    },
                    "expected_epoch": {
                        "type": "integer",
                        "minimum": 1,
                        "description": "Expected monotonic epoch for save, save_copy, or close.",
                    },
                    "overwrite": {
                        "type": "boolean",
                        "description": "Set true to overwrite an existing .ghz file on save or save_copy (default false).",
                    },
                    "save_if_dirty": {
                        "type": "boolean",
                        "description": "Set true on action='close' to automatically save dirty changes before closing (refuses if dirty unsaved doc has no path).",
                    },
                    "discard_unsaved": {
                        "type": "boolean",
                        "description": "Set true on action='close' to explicitly discard unsaved modifications and close cleanly (default false).",
                    },
                    "show_on_canvas": {
                        "type": "boolean",
                        "description": "Attach opened/created document to the visible GH2 Editor canvas when GH2 UI is open (default true; no-op when headless).",
                    },
                    "host_generation_id": {
                        "type": "string",
                        "description": "Optional host generation binding verified against live Rhino 9 host.",
                    },
                    "rhino_doc_serial": {
                        "type": "integer",
                        "description": "Optional active Rhino document serial binding verified before mutation.",
                    },
                },
                "required": ["action"],
            },
        ),
        Tool(
            name="gh2_library",
            description="""Search and inspect Grasshopper 2's loaded K1 component catalogue without instantiating components.

Returns io_id GUIDs, names, descriptions, chapters, sections, plugin attribution, and obsolete status, paged cleanly within a UTF-8 byte budget. Read-only.

Exclusions: requires Rhino 9+; searches currently loaded GH2 plugins in the targeted session.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "query": {
                        "type": "string",
                        "description": "Case-insensitive substring matching component name, section, or description.",
                    },
                    "chapter": {
                        "type": "string",
                        "description": "Optional chapter filter.",
                    },
                    "io_id": {
                        "type": "string",
                        "description": "Exact component IoId GUID filter.",
                    },
                    "include_obsolete": {
                        "type": "boolean",
                        "description": "Include obsolete GH2 components (default false).",
                    },
                    "cursor": {
                        "type": "string",
                        "description": "Opaque cursor returned by a previous page.",
                    },
                    "max_bytes": {
                        "type": "integer",
                        "minimum": 4096,
                        "maximum": 900000,
                        "description": "Serialized UTF-8 response budget in bytes (default 262144, range 4096..900000).",
                    },
                },
            },
        ),
        Tool(
            name="gh2_snapshot",
            description="""Read the live state of an open Grasshopper 2 document in Rhino 9, including objects, parameter IDs, modifiers, input states, persistent data summaries, Rhino reference checks, preview flags, groups, slider limits/values, wires, undo/redo depth, and monotonic epoch.

Use this to obtain exact doc_identity, expected_epoch, object instanceId, slider bounds, and parameter paramId values before mutating. Read-only, byte-budgeted, cursor-paged.

Exclusions: requires Rhino 9+; specify doc_identity if multiple GH2 documents are open.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "doc_identity": {
                        "type": "string",
                        "description": "Optional GH2 Document.Identity GUID (required when multiple documents are open).",
                    },
                    "include_wires": {
                        "type": "boolean",
                        "description": "Include wire endpoint pairs (default true on page 0).",
                    },
                    "wires_only": {
                        "type": "boolean",
                        "description": "Omit objects and parameters to return only wire pages when paging large canvases (default false).",
                    },
                    "include_layout": {
                        "type": "boolean",
                        "description": "Include canvas pivot (x, y) coordinates per object (default false).",
                    },
                    "include_script_source": {
                        "type": "boolean",
                        "description": "Include script component languageSpec and byte-bounded body source (default false).",
                    },
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Optional list of object instanceId GUIDs to filter snapshot output.",
                    },
                    "wire_offset": {
                        "type": "integer",
                        "minimum": 0,
                        "description": "Zero-based starting index for paging wire pairs within max_bytes (default 0; values > 0 require cursor=nextWireCursor).",
                    },
                    "cluster_id": {
                        "type": "string",
                        "description": "Optional single-level Cluster instanceId GUID to inspect read-only instead of the root canvas (mutually exclusive with cluster_path).",
                    },
                    "cluster_path": {
                        "type": "array",
                        "items": {"type": "string"},
                        "maxItems": 8,
                        "description": "Optional nested Cluster instanceId path from root (depth <= 8, no cycles; mutually exclusive with cluster_id).",
                    },
                    "cursor": {
                        "type": "string",
                        "description": "Opaque cursor (nextCursor or nextWireCursor) bound to host, doc_identity, epoch, cluster path, and query.",
                    },
                    "max_bytes": {
                        "type": "integer",
                        "minimum": 4096,
                        "maximum": 900000,
                        "description": "Serialized UTF-8 response budget in bytes (default 262144).",
                    },
                },
            },
        ),
        Tool(
            name="gh2_inspect_output",
            description="""Inspect a Grasshopper 2 component output or standalone parameter tree, distinguishing values, missing_data, null_items, empty_tree, unavailable_unsolved, and unreadable states.

Also reports parameter phase, staleness (phase != Completed), SolutionData messages, and GH2 MetaData (commonMeta, twigMeta, sparse itemMeta), paged by twig within UTF-8 byte limits. Read-only.

Exclusions: requires Rhino 9+; ambiguous output names return 400 ambiguous_parameter_selector with matching indices.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "object_id": {
                        "type": "string",
                        "description": "Object or parameter instanceId GUID from gh2_snapshot.",
                    },
                    "param_name_or_index": {
                        "type": ["string", "integer"],
                        "description": "Output parameter name, GUID, or 0-based output index (for C#/Python3 scripts, index 0 is Console).",
                    },
                    "doc_identity": {
                        "type": "string",
                        "description": "Optional GH2 Document.Identity GUID (required if multiple documents are open).",
                    },
                    "cluster_id": {
                        "type": "string",
                        "description": "Optional single-level Cluster instanceId GUID containing the target object (mutually exclusive with cluster_path).",
                    },
                    "cluster_path": {
                        "type": "array",
                        "items": {"type": "string"},
                        "maxItems": 8,
                        "description": "Optional nested Cluster instanceId path containing the target object (depth <= 8, no cycles; mutually exclusive with cluster_id).",
                    },
                    "max_items_per_twig": {
                        "type": "integer",
                        "minimum": 1,
                        "maximum": 2000,
                        "description": "Maximum serialized items per twig branch (default 100).",
                    },
                    "include_metadata": {
                        "type": "boolean",
                        "description": "Include GH2 MetaData on trees, twigs, and items (default true).",
                    },
                    "cursor": {
                        "type": "string",
                        "description": "Opaque cursor for subsequent twig pages.",
                    },
                    "max_bytes": {
                        "type": "integer",
                        "minimum": 4096,
                        "maximum": 900000,
                        "description": "Serialized UTF-8 response budget in bytes (default 262144).",
                    },
                },
                "required": ["object_id"],
            },
        ),
        Tool(
            name="gh2_errors",
            description="""List Grasshopper 2 component and parameter solution messages (errors, warnings, remarks) and FaultExceptions for an open document.

Read-only, severity-filterable, and byte-budgeted with cursor pagination.

Exclusions: requires Rhino 9+; reflects the latest completed or faulted solve state.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "doc_identity": {
                        "type": "string",
                        "description": "Optional GH2 Document.Identity GUID.",
                    },
                    "cluster_id": {
                        "type": "string",
                        "description": "Optional single-level Cluster instanceId GUID to list errors within (mutually exclusive with cluster_path).",
                    },
                    "cluster_path": {
                        "type": "array",
                        "items": {"type": "string"},
                        "maxItems": 8,
                        "description": "Optional nested Cluster instanceId path to list errors within (depth <= 8, no cycles; mutually exclusive with cluster_id).",
                    },
                    "severity": {
                        "type": "string",
                        "enum": ["all", "error", "warning", "remark"],
                        "description": "Message severity filter (default 'all').",
                    },
                    "cursor": {
                        "type": "string",
                        "description": "Opaque cursor for subsequent error pages.",
                    },
                    "max_bytes": {
                        "type": "integer",
                        "minimum": 4096,
                        "maximum": 900000,
                        "description": "Serialized UTF-8 response budget in bytes (default 262144).",
                    },
                },
            },
        ),
        Tool(
            name="gh2_edit",
            description="""Apply an atomic batch of edits to an open Grasshopper 2 document with explicit doc_identity + expected_epoch binding, compensating rollback on failure, Undo ActionList commit, and correlated async solve settlement.

Supported ops: add_object (io_id, temp_id?, x?, y?, user_name?), remove_object (object_id), connect (source_object_id, source_param?, target_object_id, target_param?), disconnect, set_slider (object_id, value?, min?, max?, decimals?), rename (object_id, user_name), move (object_id, x, y), set_enabled (object_id, enabled), configure_listen (object_id, user_name?, slot?, path?, origin_path?, omit_relative?, activate?), configure_shout (object_id, user_name?, stream_data?, stream_path?, stream_backup?), set_panel (object_id, text?, lines?, multiline?), set_toggle (object_id, value), set_colour (object_id, rgba?, hex?), set_value_picker (object_id, selected_index?, selected_label?), set_persistent_data (object_id, param_name_or_index?, mode?, values?, tree?, type_hint?, meta?, disconnect_wires?), set_modifiers (object_id, param_name_or_index?, side?, graft?, flatten?, simplify?, reverse?, remove_nulls?, remove_empty_twigs?, remove_invalid_items?, sort?, expression?, access?), set_preview (object_id, visible), create_group (object_ids, name?, colour?, temp_id?), update_group (group_id, name?, colour?, add_object_ids?, remove_object_ids?), remove_group (group_id).

Exclusions: requires Rhino 9+, explicit doc_identity, and matching expected_epoch; returns HTTP 504 with pollable operationId if solve exceeds timeout_ms.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "doc_identity": {
                        "type": "string",
                        "description": "GH2 Document.Identity GUID.",
                    },
                    "expected_epoch": {
                        "type": "integer",
                        "minimum": 1,
                        "description": "Current monotonic epoch from gh2_snapshot or prior mutation.",
                    },
                    "ops": {
                        "type": "array",
                        "items": {"type": "object"},
                        "description": "Ordered list of up to 256 edit operations.",
                    },
                    "solve": {
                        "type": "boolean",
                        "description": "Run headless async solve and wait for settlement after committing ops (default true).",
                    },
                    "timeout_ms": {
                        "type": "integer",
                        "minimum": 100,
                        "maximum": 105000,
                        "description": "Solve timeout in milliseconds (default 30000, range 100..105000).",
                    },
                    "host_generation_id": {
                        "type": "string",
                        "description": "Optional host generation binding verified against live Rhino 9 host.",
                    },
                    "rhino_doc_serial": {
                        "type": "integer",
                        "description": "Optional active Rhino document serial binding verified before mutation.",
                    },
                },
                "required": ["doc_identity", "expected_epoch", "ops"],
            },
        ),
        Tool(
            name="gh2_undo",
            description="""Undo or redo the top record on an open Grasshopper 2 document's undo history with epoch binding and optional post-undo solve settlement.

Reports recordName, associatedIds, pre/post stack depth, and mergedRecordDetected.

Exclusions: requires Rhino 9+, explicit doc_identity, and matching expected_epoch.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "doc_identity": {
                        "type": "string",
                        "description": "GH2 Document.Identity GUID.",
                    },
                    "expected_epoch": {
                        "type": "integer",
                        "minimum": 1,
                        "description": "Current monotonic epoch.",
                    },
                    "direction": {
                        "type": "string",
                        "enum": ["undo", "redo"],
                        "description": "Undo or redo one step on Document.Undo.",
                    },
                    "solve": {
                        "type": "boolean",
                        "description": "Wait for post-undo headless solve settlement (default true).",
                    },
                    "timeout_ms": {
                        "type": "integer",
                        "minimum": 100,
                        "maximum": 105000,
                        "description": "Optional solve timeout in ms (default 30000).",
                    },
                    "host_generation_id": {
                        "type": "string",
                        "description": "Optional host generation binding verified against live Rhino 9 host.",
                    },
                    "rhino_doc_serial": {
                        "type": "integer",
                        "description": "Optional active Rhino document serial binding verified before mutation.",
                    },
                },
                "required": ["doc_identity", "expected_epoch", "direction"],
            },
        ),
        Tool(
            name="gh2_create_script",
            description="""Create a Grasshopper 2 C# or Python 3 script component with explicit validated input/output pins, preserving Console output at physical output index 0 and mapping user outputs to physical indices 1..m.

IMPORTANT:
- For language='csharp' (default), body must contain ONLY the statements executed inside RunScript(...), NOT the enclosing method signature or class wrapper (e.g., 'Sum = Convert.ToDouble(A) + Convert.ToDouble(B);').
- For language='python3', body is a top-level Python 3 script reading input pin variables and assigning output pin variables directly (first Python 3 compile in a session can have cold-start overhead; pass timeout_ms=60000 if needed).
- Supports per-pin access ('item', 'list' -> GH2 Access.Twig, 'tree' -> Access.Tree) and allowlisted type_hint values.

Exclusions: requires Rhino 9+, explicit doc_identity, and matching expected_epoch.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "doc_identity": {
                        "type": "string",
                        "description": "GH2 Document.Identity GUID.",
                    },
                    "expected_epoch": {
                        "type": "integer",
                        "minimum": 1,
                        "description": "Current monotonic epoch.",
                    },
                    "language": {
                        "type": "string",
                        "enum": ["csharp", "python3"],
                        "description": "Script language ('csharp' default, or 'python3').",
                    },
                    "title": {
                        "type": "string",
                        "description": "Display name/title for the script component.",
                    },
                    "body": {
                        "type": "string",
                        "description": "C#: statements inside RunScript(...). Python 3: top-level script body reading input variables and assigning output variables.",
                    },
                    "inputs": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "name": {"type": "string"},
                                "access": {"type": "string", "enum": ["item", "list", "tree"]},
                                "type_hint": {
                                    "type": "string",
                                    "enum": [
                                        "auto", "object", "double", "int", "bool", "string",
                                        "Point3d", "Vector3d", "Plane", "Interval", "Line", "Circle",
                                        "Curve", "Surface", "Brep", "Mesh", "Box", "GeometryBase", "Color",
                                    ],
                                },
                            },
                            "required": ["name"],
                        },
                        "description": "Ordered input pin definitions.",
                    },
                    "outputs": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "name": {"type": "string"},
                                "access": {"type": "string", "enum": ["item", "list", "tree"]},
                                "type_hint": {
                                    "type": "string",
                                    "enum": [
                                        "auto", "object", "double", "int", "bool", "string",
                                        "Point3d", "Vector3d", "Plane", "Interval", "Line", "Circle",
                                        "Curve", "Surface", "Brep", "Mesh", "Box", "GeometryBase", "Color",
                                    ],
                                },
                            },
                            "required": ["name"],
                        },
                        "description": "Ordered user output pin definitions (mapped after read-only Console output at index 0).",
                    },
                    "x": {
                        "type": "number",
                        "description": "Canvas X coordinate (default 0).",
                    },
                    "y": {
                        "type": "number",
                        "description": "Canvas Y coordinate (default 0).",
                    },
                    "solve": {
                        "type": "boolean",
                        "description": "Compile and solve immediately after creation (default true).",
                    },
                    "timeout_ms": {
                        "type": "integer",
                        "minimum": 100,
                        "maximum": 105000,
                        "description": "Single shared end-to-end deadline in milliseconds (default 30000; recommend 60000 on first Python 3 compile).",
                    },
                    "host_generation_id": {
                        "type": "string",
                        "description": "Optional host generation binding verified against live Rhino 9 host.",
                    },
                    "rhino_doc_serial": {
                        "type": "integer",
                        "description": "Optional active Rhino document serial binding verified before mutation.",
                    },
                },
                "required": ["doc_identity", "expected_epoch", "title", "body"],
            },
        ),
        Tool(
            name="gh2_update_script",
            description="""Update an existing Grasshopper 2 C# or Python 3 script component in place while preserving upstream and downstream wires.

Supports updating title, body, or pin definitions without breaking connections:
- Pass declarative inputs[]/outputs[] (matched by param_id or exact existing name, never positionally; omitted side stays untouched), OR
- Pass imperative pin_ops[] (add, remove, rename, update) — never mix declarative inputs/outputs with pin_ops in one call.
- Removing a wired pin fails with 409 pin_has_active_wires unless disconnect_removed_pins=true.

Exclusions: requires Rhino 9+, explicit doc_identity, matching expected_epoch, and a target script object_id.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "doc_identity": {
                        "type": "string",
                        "description": "GH2 Document.Identity GUID.",
                    },
                    "expected_epoch": {
                        "type": "integer",
                        "minimum": 1,
                        "description": "Current monotonic epoch.",
                    },
                    "object_id": {
                        "type": "string",
                        "description": "Target script component InstanceId GUID.",
                    },
                    "title": {
                        "type": "string",
                        "description": "Optional new display title/UserName.",
                    },
                    "body": {
                        "type": "string",
                        "description": "Optional replacement script source body.",
                    },
                    "inputs": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "param_id": {"type": "string"},
                                "name": {"type": "string"},
                                "access": {"type": "string", "enum": ["item", "list", "tree"]},
                                "type_hint": {
                                    "type": "string",
                                    "enum": [
                                        "auto", "object", "double", "int", "bool", "string",
                                        "Point3d", "Vector3d", "Plane", "Interval", "Line", "Circle",
                                        "Curve", "Surface", "Brep", "Mesh", "Box", "GeometryBase", "Color",
                                    ],
                                },
                            },
                        },
                        "description": "Declarative input pin list (matched by param_id or unique existing name).",
                    },
                    "outputs": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "param_id": {"type": "string"},
                                "name": {"type": "string"},
                                "access": {"type": "string", "enum": ["item", "list", "tree"]},
                                "type_hint": {
                                    "type": "string",
                                    "enum": [
                                        "auto", "object", "double", "int", "bool", "string",
                                        "Point3d", "Vector3d", "Plane", "Interval", "Line", "Circle",
                                        "Curve", "Surface", "Brep", "Mesh", "Box", "GeometryBase", "Color",
                                    ],
                                },
                            },
                        },
                        "description": "Declarative logical output pin list (excluding Console output at index 0).",
                    },
                    "pin_ops": {
                        "type": "array",
                        "items": {
                            "type": "object",
                            "properties": {
                                "action": {"type": "string", "enum": ["add", "remove", "rename", "update"]},
                                "side": {"type": "string", "enum": ["input", "output"]},
                                "param_id": {"type": "string"},
                                "name": {"type": "string"},
                                "new_name": {"type": "string"},
                                "access": {"type": "string", "enum": ["item", "list", "tree"]},
                                "type_hint": {
                                    "type": "string",
                                    "enum": [
                                        "auto", "object", "double", "int", "bool", "string",
                                        "Point3d", "Vector3d", "Plane", "Interval", "Line", "Circle",
                                        "Curve", "Surface", "Brep", "Mesh", "Box", "GeometryBase", "Color",
                                    ],
                                },
                                "index": {"type": "integer", "minimum": 0},
                            },
                            "required": ["action", "side"],
                        },
                        "description": "Imperative pin operations (mutually exclusive with declarative inputs/outputs).",
                    },
                    "disconnect_removed_pins": {
                        "type": "boolean",
                        "description": "If true, explicitly disconnect active wires when removing a wired pin (default false).",
                    },
                    "solve": {
                        "type": "boolean",
                        "description": "Recompile and solve immediately after update (default true).",
                    },
                    "timeout_ms": {
                        "type": "integer",
                        "minimum": 100,
                        "maximum": 105000,
                        "description": "Single shared end-to-end deadline in milliseconds (default 30000).",
                    },
                    "host_generation_id": {
                        "type": "string",
                        "description": "Optional host generation binding verified against live Rhino 9 host.",
                    },
                    "rhino_doc_serial": {
                        "type": "integer",
                        "description": "Optional active Rhino document serial binding verified before mutation.",
                    },
                },
                "required": ["doc_identity", "expected_epoch", "object_id"],
            },
        ),
        Tool(
            name="gh2_bake",
            description="""Bake Grasshopper 2 geometry/parameter outputs into the active Rhino document in a single Rhino undo record without adding GH2 undo entries.

Supports idempotent replacement keyed by bake_key + source output parameter (deleting surplus Rhino objects when output trees shrink), GH2 MetaData attributes (Rhino.Layer, Rhino.Name, Rhino.Colour), and explicit layer/name overrides. Solves expired targets first if solve_if_expired=true and revalidates both documents before writing.

Exclusions: requires Rhino 9+, explicit doc_identity, and matching expected_epoch; refuses update_mode='replace' without bake_key or sharing one bake_key across multiple outputs in a single request.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "doc_identity": {
                        "type": "string",
                        "description": "GH2 Document.Identity GUID.",
                    },
                    "expected_epoch": {
                        "type": "integer",
                        "minimum": 1,
                        "description": "Current monotonic epoch from gh2_snapshot or prior mutation.",
                    },
                    "rhino_doc_serial": {
                        "type": "integer",
                        "description": "Optional active RhinoDoc RuntimeSerialNumber binding verified before solve and bake commit.",
                    },
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "minItems": 1,
                        "description": "One or more GH2 component or parameter instanceId GUIDs to bake.",
                    },
                    "param_selectors": {
                        "type": "object",
                        "description": "Optional map {<object_guid>: param_name_or_index} to disambiguate multi-output components.",
                    },
                    "bake_key": {
                        "type": "string",
                        "description": "Stable replacement key scoped per (RhinoDoc, output param, bake_key), not per GH2 document: use a different key in an independent copy of a definition, or it replaces the original's baked objects.",
                    },
                    "update_mode": {
                        "type": "string",
                        "enum": ["replace", "append"],
                        "description": "Defaults to 'replace' when bake_key is provided, otherwise 'append'.",
                    },
                    "layer": {
                        "type": "string",
                        "description": "Explicit Rhino layer path (e.g. 'Facade::Panels'); overrides item MetaData Rhino.Layer.",
                    },
                    "name": {
                        "type": "string",
                        "description": "Explicit Rhino object name override; overrides item MetaData Rhino.Name.",
                    },
                    "honor_metadata": {
                        "type": "boolean",
                        "description": "Apply GH2 item/twig MetaData (Rhino.Layer, Rhino.Name, Rhino.Colour, etc.) when baking (default true).",
                    },
                    "solve_if_expired": {
                        "type": "boolean",
                        "description": "Run bounded headless solve first if any targeted output is expired/unsolved (default true).",
                    },
                    "timeout_ms": {
                        "type": "integer",
                        "minimum": 100,
                        "maximum": 105000,
                        "description": "Pre-bake solve timeout in milliseconds (default 30000).",
                    },
                    "max_bytes": {
                        "type": "integer",
                        "minimum": 4096,
                        "maximum": 900000,
                        "description": "Serialized UTF-8 response budget in bytes (default 262144).",
                    },
                    "host_generation_id": {
                        "type": "string",
                        "description": "Optional host generation binding verified against live Rhino 9 host.",
                    },
                    "execution_id": {
                        "type": "string",
                        "description": "Optional caller-assigned UUIDv4 execution identifier for idempotent receipt tracking and recovery.",
                    },
                    "stamp_provenance": {
                        "type": "boolean",
                        "description": "Stamp bounded 'rook.provenance.v1' pointer user string onto baked Rhino objects (default true).",
                    },
                },
                "required": ["doc_identity", "expected_epoch", "object_ids"],
            },
        ),
        Tool(
            name="gh2_reference",
            description="""Bind or clear active Rhino document object references on a Grasshopper 2 geometry parameter with Undo support and wire safety.

Action 'set' resolves each Rhino object GUID from RhinoDoc.ActiveDoc, verifies geometry compatibility against the target GH2 parameter, attaches StandardNames.Rhino.Id metadata, and solves downstream unless solve=false. Action 'clear' clears persistent geometry cleanly and expires cached parameter state.

Exclusions: requires Rhino 9+, explicit doc_identity, matching expected_epoch, and unwired input parameter unless disconnect_wires=true.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "doc_identity": {
                        "type": "string",
                        "description": "GH2 Document.Identity GUID.",
                    },
                    "expected_epoch": {
                        "type": "integer",
                        "minimum": 1,
                        "description": "Current monotonic epoch from gh2_snapshot or prior mutation.",
                    },
                    "action": {
                        "type": "string",
                        "enum": ["set", "clear"],
                        "description": "Set Rhino object references or clear existing references.",
                    },
                    "object_id": {
                        "type": "string",
                        "description": "Target GH2 geometry parameter or component instanceId GUID.",
                    },
                    "param_name_or_index": {
                        "type": ["string", "integer"],
                        "description": "Optional input parameter name, GUID, or 0-based index when targeting a component.",
                    },
                    "rhino_doc_serial": {
                        "type": "integer",
                        "description": "Optional active RhinoDoc RuntimeSerialNumber binding.",
                    },
                    "rhino_object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Rhino object GUIDs to reference (required and non-empty when action='set').",
                    },
                    "disconnect_wires": {
                        "type": "boolean",
                        "description": "Allow disconnecting existing incoming wires before binding/clearing references (default false).",
                    },
                    "solve": {
                        "type": "boolean",
                        "description": "Run headless async solve and wait for settlement after committing (default true).",
                    },
                    "timeout_ms": {
                        "type": "integer",
                        "minimum": 100,
                        "maximum": 105000,
                        "description": "Solve timeout in milliseconds (default 30000).",
                    },
                    "host_generation_id": {
                        "type": "string",
                        "description": "Optional host generation binding verified against live Rhino 9 host.",
                    },
                },
                "required": ["doc_identity", "expected_epoch", "action", "object_id"],
            },
        ),
        Tool(
            name="gh2_cluster",
            description="""Create or explode a Grasshopper 2 Cluster on an open document's root canvas with Undo support and dangling cluster-wire cleanup.

Action 'create' wraps the specified top-level objects into a new Cluster and reports its instanceId, memberCount, and generated inputPins/outputPins within max_bytes. Action 'explode' expands an existing Cluster back onto the root canvas cleanly and removes any dangling cluster-pin wires within the same Undo record.

Exclusions: requires Rhino 9+, explicit doc_identity, and matching expected_epoch; mutates top-level canvas only (use gh2_snapshot/gh2_inspect_output/gh2_errors with cluster_id/cluster_path for read-only inner cluster inspection).""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "doc_identity": {
                        "type": "string",
                        "description": "GH2 Document.Identity GUID.",
                    },
                    "expected_epoch": {
                        "type": "integer",
                        "minimum": 1,
                        "description": "Current monotonic epoch from gh2_snapshot or prior mutation.",
                    },
                    "action": {
                        "type": "string",
                        "enum": ["create", "explode"],
                        "description": "Create a cluster from top-level object_ids or explode an existing cluster_id.",
                    },
                    "object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Top-level object instanceId GUIDs to group into a cluster (required when action='create').",
                    },
                    "name": {
                        "type": "string",
                        "description": "Optional user name assigned to the created cluster (action='create').",
                    },
                    "cluster_id": {
                        "type": "string",
                        "description": "Target Cluster instanceId GUID to explode (required when action='explode').",
                    },
                    "solve": {
                        "type": "boolean",
                        "description": "Run headless async solve and wait for settlement after committing (default true).",
                    },
                    "timeout_ms": {
                        "type": "integer",
                        "minimum": 100,
                        "maximum": 105000,
                        "description": "Solve timeout in milliseconds (default 30000).",
                    },
                    "max_bytes": {
                        "type": "integer",
                        "minimum": 4096,
                        "maximum": 900000,
                        "description": "Serialized UTF-8 receipt budget in bytes (default native server capacity).",
                    },
                    "host_generation_id": {
                        "type": "string",
                        "description": "Optional host generation binding verified against live Rhino 9 host.",
                    },
                    "rhino_doc_serial": {
                        "type": "integer",
                        "description": "Optional active RhinoDoc RuntimeSerialNumber binding.",
                    },
                },
                "required": ["doc_identity", "expected_epoch", "action"],
            },
        ),
        Tool(
            name="gh2_project_scan",
            description="""Scan a local folder of Grasshopper 2 (.ghz) files into Rook's offline SQLite project index (no Rhino required).

Stores cached R2 inspections, declared Shouts/Listens/slots, and recomputed predicted cross-file dependencies under %LOCALAPPDATA%\\Rook\\gh2\\ (writes nothing inside the project folder). Keeps declared facts, predicted links, and observed links strictly separated (observed links remain unavailable offline). Refused .ghz files and filesystem OSErrors are always recorded with their code/cause.

Exclusions: indexes only .ghz files within project_root up to max_files; does not inspect outside folders, does not open files in Rhino 9, and treats trusted-roots.json as read-only.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "project_root": {
                        "type": "string",
                        "description": "Absolute path to the project folder containing .ghz files.",
                    },
                    "project_id": {
                        "type": "string",
                        "description": "Optional explicit persistent project_id; must match any prior root binding.",
                    },
                    "force_reindex": {
                        "type": "boolean",
                        "description": "When true, bypass content_sha256 inspection cache and re-run R2 on every file.",
                    },
                    "max_files": {
                        "type": "integer",
                        "minimum": 1,
                        "description": "Maximum number of .ghz files to index in one scan (default 5000).",
                    },
                    "storage_root": {
                        "type": "string",
                        "description": "Optional override for Rook's GH2 data root (defaults to %LOCALAPPDATA%\\Rook\\gh2).",
                    },
                },
                "required": ["project_root"],
            },
        ),
        Tool(
            name="gh2_project_query",
            description="""Query Rook's offline GH2 project index for published Shout names, declared Listen slots, forward/reverse predicted dependencies, move/delete impact previews, and project health (no Rhino required).

Every answer includes explicit scope, scan freshness ('changes_since_scan: unknown unless re-checked'), and unlistedCount/unlistedByReason. Refuses unscanned projects with next_call='gh2_project_scan'.

Exclusions: operates only on the latest committed scan of the scanned folder; cannot know external consumers outside project_root; predicted links are P-3/P-10 offline predictions, never observed live solves.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "query": {
                        "type": "string",
                        "enum": [
                            "summary",
                            "files",
                            "published_names",
                            "declared_reads",
                            "dependencies",
                            "reverse_dependencies",
                            "impact_preview",
                            "health",
                        ],
                        "description": "Query mode to run against the project's latest committed scan.",
                    },
                    "project_root": {
                        "type": "string",
                        "description": "Registered project folder path (required unless project_id is provided).",
                    },
                    "project_id": {
                        "type": "string",
                        "description": "Persistent project_id from gh2_project_scan (required unless project_root is provided).",
                    },
                    "file": {
                        "type": "string",
                        "description": "Relative path (or unique basename) inside the scan for file-scoped queries, reverse_dependencies, or impact_preview.",
                    },
                    "name": {
                        "type": "string",
                        "description": "Published Shout user_name or instance_id filter for published_names or reverse_dependencies.",
                    },
                    "new_path": {
                        "type": "string",
                        "description": "Target relative or absolute path for impact_preview move simulation; omit to simulate removal.",
                    },
                    "status": {
                        "type": "string",
                        "enum": ["read", "refused", "error"],
                        "description": "Optional file status filter for query='files'.",
                    },
                    "limit": {
                        "type": "integer",
                        "minimum": 1,
                        "maximum": 1000,
                        "description": "Page size (1..1000, default 100).",
                    },
                    "offset": {
                        "type": "integer",
                        "minimum": 0,
                        "description": "Zero-based pagination offset (default 0).",
                    },
                    "storage_root": {
                        "type": "string",
                        "description": "Optional override for Rook's GH2 data root (defaults to %LOCALAPPDATA%\\Rook\\gh2).",
                    },
                },
                "required": ["query"],
            },
        ),
        Tool(
            name="gh2_graphroots_snapshot",
            description="""Export a strict GraphRoots Schema v2 ImportSnapshot from a live Rhino 9 GH2 document or an offline .ghz file (read-only).

Supports live Rhino 9 extraction (with byte-bounded paging across all 10 GraphRoots arrays and shared cluster carrier resolution) or offline .ghz extraction (Phase 3.3). Exclusions: provide exclusively one of 'doc_identity' or 'path'.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "doc_identity": {
                        "type": "string",
                        "description": "Live GH2 Document.Identity GUID (requires Rhino 9+).",
                    },
                    "path": {
                        "type": "string",
                        "description": "Absolute path to an offline .ghz file (no Rhino required).",
                    },
                    "include_extensions": {
                        "type": "boolean",
                        "description": "Include gh2.* extension properties (gh.clusterVersionId is always retained; default true).",
                    },
                    "version_basis": {
                        "type": "string",
                        "enum": ["auto", "file_bytes", "canonical_live_graph"],
                        "description": "Document VersionId hashing basis for live snapshots (default 'auto').",
                    },
                    "port": {
                        "type": "integer",
                        "description": "Optional explicit Rhino HTTP port (live mode only).",
                    },
                    "session": {
                        "type": "string",
                        "description": "Optional explicit Rhino session id 'rhino-<pid>' (live mode only).",
                    },
                },
            },
        ),
        Tool(
            name="gh2_graphroots_push",
            description="""Validate and export/push a GraphRoots Schema v2 ImportSnapshot to a local JSON file and/or a GraphRootsApi GraphQL endpoint, or recover pending bake receipts into SQLite.

Exclusions: blocked in 'readonly' profile; 'output_path', 'path', and 'snapshot_path' are checked against trusted-roots.json and Rook internal config write protection; remote GraphQL endpoints require HTTPS and ROOK_GRAPHROOTS_ALLOW_REMOTE=1.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "action": {
                        "type": "string",
                        "enum": ["export", "recover_receipt"],
                        "description": "Push/export a snapshot ('export', default) or flush unacknowledged bake receipts into SQLite ('recover_receipt').",
                    },
                    "doc_identity": {
                        "type": "string",
                        "description": "Live GH2 Document.Identity GUID to export (requires Rhino 9+).",
                    },
                    "path": {
                        "type": "string",
                        "description": "Offline .ghz file path to export.",
                    },
                    "snapshot": {
                        "type": "object",
                        "description": "Inline portable GraphRoots ImportSnapshot JSON object to validate and push.",
                    },
                    "snapshot_path": {
                        "type": "string",
                        "description": "Absolute path to a saved portable ImportSnapshot JSON file.",
                    },
                    "output_path": {
                        "type": "string",
                        "description": "Destination JSON file path for atomic export.",
                    },
                    "push_graphql": {
                        "type": "boolean",
                        "description": "Push snapshot to GraphRootsApi GraphQL importSnapshot mutation (default false unless graphql_url is set).",
                    },
                    "graphql_url": {
                        "type": "string",
                        "description": "Override GraphQL endpoint URL (defaults to ROOK_GRAPHROOTS_URL or http://127.0.0.1:5088/graphql).",
                    },
                    "include_extensions": {
                        "type": "boolean",
                        "description": "Include gh2.* extensions when capturing from doc_identity/path (default true).",
                    },
                    "version_basis": {
                        "type": "string",
                        "enum": ["auto", "file_bytes", "canonical_live_graph"],
                        "description": "Document VersionId basis when capturing live (default 'auto').",
                    },
                    "execution_id": {
                        "type": "string",
                        "description": "Optional specific execution_id for action='recover_receipt'.",
                    },
                    "recover_live": {
                        "type": "boolean",
                        "description": "Fetch missing pending receipts from live Rhino 9 when action='recover_receipt' (default false).",
                    },
                    "port": {
                        "type": "integer",
                        "description": "Optional explicit Rhino HTTP port (live mode only).",
                    },
                    "session": {
                        "type": "string",
                        "description": "Optional explicit Rhino session id 'rhino-<pid>' (live mode only).",
                    },
                },
            },
        ),
        Tool(
            name="gh2_provenance",
            description="""Query Rook's read-only GH2↔Rhino provenance ledger and check object/definition staleness without mutating SQLite or creating WAL/SHM sidecars.

Exclusions: strictly read-only; when verify_live=true and Rhino 9 is unavailable (or only Rhino 8 is running unselected), falls back explicitly to offline ledger/file verification with fallback metadata.""",
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "action": {
                        "type": "string",
                        "enum": ["check_staleness", "lookup_artifact", "history"],
                        "description": "Read-only provenance query mode (default 'check_staleness').",
                    },
                    "rhino_object_ids": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "RhinoDoc object GUIDs to inspect for rook.provenance.v1 / ledger freshness.",
                    },
                    "execution_id": {
                        "type": "string",
                        "description": "Optional bake execution_id to inspect.",
                    },
                    "artifact_id": {
                        "type": "string",
                        "description": "Optional artifact_id ('aid') from rook.provenance.v1.",
                    },
                    "doc_identity": {
                        "type": "string",
                        "description": "Optional GH2 Document.Identity GUID filter.",
                    },
                    "verify_live": {
                        "type": "boolean",
                        "description": "Compare against currently open Rhino 9 GH2/RhinoDoc state when true (default false).",
                    },
                    "port": {
                        "type": "integer",
                        "description": "Optional explicit Rhino HTTP port (when verify_live=true).",
                    },
                    "session": {
                        "type": "string",
                        "description": "Optional explicit Rhino session id 'rhino-<pid>' (when verify_live=true).",
                    },
                },
            },
        ),
        Tool(
            name="gh2_knowledge_query",
            description=(
                "Query Rook's Grasshopper 2 (Rhino 9 .ghz) knowledge base — curated tiered notes, user learnings, "
                "curriculum examples, and locally indexed Rhino 9 GH2 docs/examples/SDK types. "
                "Read-only, zero Rhino required, creates no SQLite sidecars. "
                "NOTE: For Grasshopper 2 (Rhino 9 .ghz) ONLY — for Grasshopper 1 (.gh/.ghx) use gh_knowledge_query."
            ),
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "required": ["query"],
                "properties": {
                    "query": {
                        "type": "string",
                        "description": "Search query (component name, GH2 concept, error symptom, SDK symbol, or example stem).",
                    },
                    "tier": {
                        "type": "string",
                        "enum": ["quick", "context", "errors", "raw"],
                        "description": "Response detail tier (default 'context').",
                    },
                    "types": {
                        "type": "array",
                        "items": {
                            "type": "string",
                            "enum": ["component", "recipe", "struggle", "topic", "term", "example", "sdk_type", "sdk_member"],
                        },
                        "description": "Optional filter by note_type.",
                    },
                    "source_kinds": {
                        "type": "array",
                        "items": {
                            "type": "string",
                            "enum": [
                                "curated_note",
                                "user_note",
                                "curriculum_ghz",
                                "rhino9_example_ghz",
                                "rhino9_spec",
                                "rhino9_term",
                                "rhino9_topic",
                                "sdk_xml",
                                "live_library",
                            ],
                        },
                        "description": "Optional filter by source_kind.",
                    },
                    "limit": {
                        "type": "integer",
                        "minimum": 1,
                        "maximum": 25,
                        "description": "Maximum results to return (1..25, default 8).",
                    },
                },
            },
        ),
        Tool(
            name="gh2_knowledge_index",
            description=(
                "Build or refresh Rook's local Grasshopper 2 SQLite FTS5 knowledge index (<data_dir>/gh2-knowledge.sqlite3) "
                "from bundled knowledge/gh2/, user notes, installed Rhino 9 GH2 documentation/examples/SDK XML, "
                "and optionally live Rhino 9 gh2_library (when include_live_library=true)."
            ),
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "properties": {
                    "rhino9_gh2_dir": {
                        "type": "string",
                        "description": "Optional explicit Rhino 9 Grasshopper2 directory override (checked against trusted-roots.json when configured).",
                    },
                    "include_live_library": {
                        "type": "boolean",
                        "description": "When true, fetch paginated live /gh2/library from Rhino 9 (default false).",
                    },
                    "session": {
                        "type": "string",
                        "description": "Optional explicit Rhino 9 session id 'rhino-<pid>' (valid only when include_live_library=true).",
                    },
                    "port": {
                        "type": "integer",
                        "minimum": 1,
                        "maximum": 65535,
                        "description": "Optional explicit Rhino 9 HTTP port (valid only when include_live_library=true).",
                    },
                    "include_sdk_xml": {
                        "type": "boolean",
                        "description": "Index scripting-relevant namespaces from Grasshopper2.xml / GrasshopperIO.xml (default true).",
                    },
                    "include_examples": {
                        "type": "boolean",
                        "description": "Index official Rhino 9 .ghz Example Files topology via rook_gh2_reader (default true).",
                    },
                    "force_rebuild": {
                        "type": "boolean",
                        "description": "Rebuild enabled scopes unconditionally and clear disabled scopes (default false).",
                    },
                },
            },
        ),
        Tool(
            name="gh2_record_learning",
            description=(
                "Persist a user-learned Grasshopper 2 (Rhino 9) component note, recipe, struggle, or topic "
                "into <data_dir>/gh2-user-notes/ and sync it into the local GH2 FTS5 index."
            ),
            inputSchema={
                "type": "object",
                "additionalProperties": False,
                "required": ["note_type", "title", "summary"],
                "properties": {
                    "note_type": {
                        "type": "string",
                        "enum": ["component", "recipe", "struggle", "topic"],
                        "description": "Kind of GH2 learning note.",
                    },
                    "title": {
                        "type": "string",
                        "description": "Short descriptive title of the note.",
                    },
                    "summary": {
                        "type": "string",
                        "description": "Concise quick-tier summary.",
                    },
                    "context": {
                        "type": "string",
                        "description": "Detailed context/steps (optional; defaults to summary).",
                    },
                    "errors": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Common pitfalls or error symptoms.",
                    },
                    "tags": {
                        "type": "array",
                        "items": {"type": "string"},
                        "description": "Searchable tags.",
                    },
                    "gh1_pitfall": {
                        "type": "string",
                        "description": "Optional contrasting Grasshopper 1 habit or pitfall.",
                    },
                    "raw": {
                        "type": "object",
                        "description": "Optional structured metadata (tools, component GUIDs, ports).",
                    },
                    "note_id": {
                        "type": "string",
                        "description": "Optional deterministic slug ID (2..80 lowercase [a-z0-9_-]) to create or update a note.",
                    },
                },
            },
        ),
)

"""OpenRouter, script library, knowledge, session, metrics, agent, and road intersection schemas."""

from __future__ import annotations

from mcp.types import Tool


OPENROUTER_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="openrouter_refresh_catalog",
        description=(
            "Refresh the cached OpenRouter model catalog (pricing, context length, "
            "supported_parameters) for curated favorites. Networked, explicit, safe to "
            "re-run; never required for routing. Returns counts, provenance, and any "
            "favorites missing from the catalog."
        ),
        inputSchema={"type": "object", "properties": {}, "required": []},
    ),
)


SCRIPT_LIBRARY_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="script_library_search",
        description=(
            "Search durable script artifacts across the repo library and project-local intake. "
            "Discovery is broad; results include executable and refusal_reason fields."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "query": {"type": "string", "description": "Optional search text."},
                "project_root": {
                    "type": "string",
                    "description": "Optional user project root for .rook/scripts discovery. Defaults to the MCP process working directory.",
                },
                "source": {
                    "type": "string",
                    "enum": ["repo", "project"],
                    "description": "Optional source filter.",
                },
            },
            "required": [],
        },
    ),
    Tool(
        name="capture_script_artifact",
        description=(
            "Capture a Rhino script as a project-local .rook/scripts artifact in captured state. "
            "Captured artifacts are searchable references and are not executable by run_library_script in v1."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "id": {"type": "string", "description": "Stable lowercase script id."},
                "script_source": {"type": "string", "description": "Python script body to capture."},
                "description": {"type": "string", "description": "Human-readable description."},
                "domain": {
                    "type": "string",
                    "enum": ["rhino", "grasshopper", "file", "mixed"],
                    "description": "Artifact domain. Defaults to rhino.",
                },
                "project_root": {
                    "type": "string",
                    "description": "Optional user project root for .rook/scripts capture. Defaults to the MCP process working directory.",
                },
                "observed_inputs": {"type": "object", "description": "Observed inputs from the session."},
                "observed_output": {"description": "Observed script output from the session."},
                "session_id": {"type": "string", "description": "Source session identifier."},
                "notes": {"type": "string", "description": "Agent notes and adaptation points."},
                "mutation": {
                    "type": "string",
                    "enum": ["read_only", "mutation"],
                    "description": "Observed mutation level. Defaults to read_only.",
                },
            },
            "required": ["id", "script_source", "description"],
        },
    ),
    Tool(
        name="run_library_script",
        description=(
            "Execute a validated repo-shipped durable script by stable id. "
            "V1 executes read-only repo artifacts only and refuses project-local, candidate, captured, or mutation scripts."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "id": {"type": "string", "description": "Stable script id."},
                "source": {
                    "type": "string",
                    "enum": ["repo", "project"],
                    "description": "Source to resolve. Required when an id exists in multiple sources.",
                },
                "parameters": {"type": "object", "description": "Script parameters. Defaults to empty object."},
                "project_root": {
                    "type": "string",
                    "description": "Optional user project root used only for project-source ambiguity checks.",
                },
                "expected_mutation": {
                    "type": "string",
                    "enum": ["read_only", "mutation"],
                    "description": "Caller mutation consent. Defaults to read_only. V1 refuses mutation.",
                },
            },
            "required": ["id"],
        },
    ),
)


KNOWLEDGE_PARSE_TOOLS: tuple[Tool, ...] = (
        Tool(
            name="knowledge_query",
            description="""Query the Rook knowledge graph for optional advisory context about Rhino operations.

Use this when a tool or operation is unfamiliar, when known patterns would help,
or when debugging a failure. It is not required before supported operations and
does not authorize mutation, replace live-state inspection, or prove success.

TIERS (you decide which depth you need):
- "quick" (~20 tokens): Essential facts, use when you know the tool
- "context" (~50 tokens): Specific rules for a usage context (default)
- "errors" (~30 tokens): What fails and why, use when debugging
- "raw" (~500+ tokens): Full patterns, use for deep investigation

Returns:
- tier: The tier that was returned
- source: "consolidated" or "raw" (whether tiered knowledge was available)
- data: The knowledge for your requested depth
- available_tiers: What tiers exist for this tool
- token_estimates: Approximate tokens for each tier
- available_contexts: For context tier, what contexts exist
- hint: Suggestion for what to try next if this doesn't help

Examples:
- Quick refresher: {"tool": "rhino_layer_create", "depth": "quick"}
- Specific context: {"tool": "rhino_layer_create", "intent": "create nested layer", "depth": "context"}
- Debug failure: {"tool": "rhino_layer_create", "depth": "errors"}
- Full details: {"tool": "rhino_layer_create", "depth": "raw"}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "intent": {
                        "type": "string",
                        "description": "Natural language description of what you want to accomplish"
                    },
                    "tool": {
                        "type": "string",
                        "description": "Specific MCP tool name to get patterns for"
                    },
                    "depth": {
                        "type": "string",
                        "enum": ["quick", "context", "errors", "raw"],
                        "description": "Knowledge tier to return. You decide based on your needs. Default: 'context'"
                    },
                    "context_name": {
                        "type": "string",
                        "description": "For 'context' depth, specific context to return (e.g., 'nested', 'colored')"
                    }
                },
                "required": []
            }
        ),
        Tool(
            name="knowledge_record",
            description="""Record a learning outcome to the knowledge graph AFTER performing Rhino operations.

Call this after:
- A successful operation (to reinforce patterns)
- A correction (to record what failed and what worked)

The knowledge graph persists across sessions and helps avoid repeating mistakes.

Example recording a correction:
{
    "intent": "create nested layer",
    "action": {"tool": "rhino_layer_create", "params": {"name": "child", "parent": "parent"}},
    "outcome": "success",
    "correction_of": {"params": {"name": "parent::child"}, "error": "Created literal name, not hierarchy"}
}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "intent": {
                        "type": "string",
                        "description": "What the user wanted to accomplish"
                    },
                    "action": {
                        "type": "object",
                        "description": "The action taken: {tool: string, params: object}"
                    },
                    "outcome": {
                        "type": "string",
                        "enum": ["success", "failure"],
                        "description": "Whether the action succeeded"
                    },
                    "correction_of": {
                        "type": "object",
                        "description": "If correcting a failure: {params: object, error: string}"
                    }
                },
                "required": ["intent", "action", "outcome"]
            }
        ),
        Tool(
            name="parse_command",
            description="""Parse a Rhino command string into structured parameters.

Uses the command knowledge store to match the command against known syntax patterns
and extract parameter names and values.

This is useful for:
- Understanding what a command does
- Converting raw command strings to structured data for session export
- Validating command syntax

Examples:
- parse_command(command_string="_-Box 0,0,0 10,10,0 5")
  -> {command: "-Box", mode: "default", parameters: {corner1: "0,0,0", corner2: "10,10,0", height: "5"}}

- parse_command(command_string="_-Sphere _Diameter 0,0,0 10,0,0")
  -> {command: "-Sphere", mode: "diameter", parameters: {point1: "0,0,0", point2: "10,0,0"}}""",
            inputSchema={
                "type": "object",
                "properties": {
                    "command_string": {
                        "type": "string",
                        "description": "The full command string to parse (e.g., '_-Box 0,0,0 10,10,0 5')"
                    },
                    "mode": {
                        "type": "string",
                        "description": "Optional mode hint if known (e.g., 'center', 'diameter')"
                    }
                },
                "required": ["command_string"]
            }
        ),
)


SESSION_TOOLS: tuple[Tool, ...] = (
        Tool(
            name="session_current",
            description="""Get current recording session info.

Returns:
- Session ID
- Document name and path
- Start time
- Command count
- Statistics (MCP commands, user commands, objects created)
- Git branch/commit if in a repo

Use this to check what's being recorded in the current session.""",
            inputSchema={
                "type": "object",
                "properties": {},
                "required": []
            }
        ),
        Tool(
            name="session_history",
            description="""Get command history from the current session.

Returns a list of commands with:
- Command name and source (mcp/user)
- Parameters
- Success/failure
- Objects created
- Timestamps

Use this to review what was done in the session.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "limit": {"type": "integer", "description": "Max commands to return (default 100)"},
                    "offset": {"type": "integer", "description": "Skip first N commands"},
                    "source": {
                        "type": "string",
                        "enum": ["mcp", "user", "all"],
                        "description": "Filter by command source"
                    }
                },
                "required": []
            }
        ),
        Tool(
            name="session_list",
            description="""List available sessions from disk.

Returns past sessions with:
- Session ID
- Document name
- Project folder
- Start/end times
- Command count

Use this to find previous sessions for replay or analysis.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "project": {"type": "string", "description": "Filter by project folder name"},
                    "limit": {"type": "integer", "description": "Max sessions to return (default 50)"}
                },
                "required": []
            }
        ),
        Tool(
            name="session_export",
            description="""Export session history.

Formats:
- json: Full session data (default)
- markdown: Human-readable summary""",
            inputSchema={
                "type": "object",
                "properties": {
                    "format": {
                        "type": "string",
                        "enum": ["json", "markdown"],
                        "description": "Export format (default: json)"
                    }
                },
                "required": []
            }
        ),
)


METRICS_TOOLS: tuple[Tool, ...] = (
        Tool(
            name="metrics_summary",
            description="""Get performance metrics summary.

Returns today's success rates, A/B comparison (with vs without knowledge injection),
top tools by usage, failing tools, average durations, corrections detected, and
first-attempt success rates. Use this to understand how well knowledge injection
is working and identify problem areas.""",
            inputSchema={
                "type": "object",
                "properties": {}
            }
        ),
        Tool(
            name="metrics_dashboard",
            description="""Open the metrics dashboard web UI.

Starts (or returns URL of) a web dashboard at localhost:8855 showing real-time
metrics: success rates, A/B knowledge comparison, tool performance table,
timing charts, DSPy confidence, and live observation feed.""",
            inputSchema={
                "type": "object",
                "properties": {}
            }
        ),
)


AGENT_TOOLS: tuple[Tool, ...] = (
    Tool(
        name="agent_status",
        description="Check the status of running or completed agents. Returns agent ID, state, turn count, cost, and active tools.",
        inputSchema={
            "type": "object",
            "properties": {
                "agent_id": {"type": "string", "description": "Specific agent ID to check. If omitted, returns all active agents."}
            },
            "required": []
        }
    ),
    Tool(
        name="agent_abort",
        description="Abort a running agent by ID. The agent will wrap up immediately.",
        inputSchema={
            "type": "object",
            "properties": {
                "agent_id": {"type": "string", "description": "Agent ID to abort"}
            },
            "required": ["agent_id"]
        }
    ),
    Tool(
        name="agent_answer",
        description=(
            "Answer a pending question from a running agent. "
            "The agent is blocked waiting for this response. "
            "Use agent_status to see if an agent has a pending_question."
        ),
        inputSchema={
            "type": "object",
            "properties": {
                "agent_id": {
                    "type": "string",
                    "description": "Agent ID that asked the question",
                },
                "answer": {
                    "type": "string",
                    "description": "Your response to the agent's question",
                },
            },
            "required": ["agent_id", "answer"],
        },
    ),
)


ROAD_INTERSECTION_TOOLS: tuple[Tool, ...] = (
        Tool(
            name="road_intersection_candidates",
            description="""Enumerate viable intersection candidates between two centerline curves.

Use this first when the pair may cross more than once. Returns candidate ids, points,
angles, and profile-aware clearance scoring when profiles are supplied.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "centerlineA": {"type": "string", "description": "GUID of the first centerline curve"},
                    "centerlineB": {"type": "string", "description": "GUID of the second centerline curve"},
                    "profileA": {"type": "string", "description": "Optional road profile name for road A"},
                    "profileB": {"type": "string", "description": "Optional road profile name for road B"},
                    "tolerance": {"type": "number", "description": "Optional intersection tolerance override"},
                    "overlapTolerance": {"type": "number", "description": "Optional overlap tolerance override"},
                },
                "required": ["centerlineA", "centerlineB"]
            }
        ),
        Tool(
            name="road_intersection_resolve",
            description="""Analyze and realize one or more road intersections between two centerline curves.

Uses the native /road/intersection/resolve contract. If multiple crossings exist, set
candidateMode='all' or supply candidateId for a single crossing. If a profile has unilateral
features, provide asymmetricSideA/B explicitly.""",
            inputSchema={
                "type": "object",
                "properties": {
                    "centerlineA": {"type": "string", "description": "GUID of the first centerline curve"},
                    "centerlineB": {"type": "string", "description": "GUID of the second centerline curve"},
                    "profileA": {"type": "string", "description": "Road profile name for road A"},
                    "profileB": {"type": "string", "description": "Road profile name for road B"},
                    "candidateMode": {
                        "type": "string",
                        "description": "Candidate resolution mode",
                        "enum": ["single", "all"]
                    },
                    "candidateId": {"type": "string", "description": "Explicit candidate id when resolving a single crossing"},
                    "asymmetricSideA": {
                        "type": "string",
                        "description": "Resolved side for unilateral features on road A",
                        "enum": ["left", "right"]
                    },
                    "asymmetricSideB": {
                        "type": "string",
                        "description": "Resolved side for unilateral features on road B",
                        "enum": ["left", "right"]
                    },
                    "targetLayerRoot": {"type": "string", "description": "Layer root for created boundary and surface output"},
                    "tolerance": {"type": "number", "description": "Optional intersection tolerance override"},
                    "overlapTolerance": {"type": "number", "description": "Optional overlap tolerance override"},
                    "filletRadii": {
                        "type": "array",
                        "items": {"type": "number"},
                        "description": "Optional per-corner fillet radii override"
                    },
                    "writeApproachEdges": {"type": "boolean", "description": "Preserve approach edges for debugging"},
                    "writeApproachPatches": {"type": "boolean", "description": "Preserve approach patches for debugging"},
                    "writeDebugDots": {"type": "boolean", "description": "Preserve debug dots for debugging"},
                },
                "required": ["centerlineA", "centerlineB", "profileA", "profileB", "targetLayerRoot"]
            }
        ),
)

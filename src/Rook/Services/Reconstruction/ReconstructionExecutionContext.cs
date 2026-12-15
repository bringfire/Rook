using System;
using System.Collections.Generic;
using Rook.Handlers;

namespace Rook.Services.Reconstruction;

/// <summary>
/// Per-dispatch attribution carrier for reconstruction submit/postprocess calls so 180s bridge
/// timeouts can emit a structured non-retryable <see cref="ReconstructionFailure"/> containing
/// the allocated <see cref="AllocatedJobId"/> and <c>disposition: "unknown"</c>.
/// </summary>
public sealed class ReconstructionExecutionContext
{
    private readonly object _gate = new();
    private Guid? _allocatedJobId;

    public Guid? AllocatedJobId
    {
        get { lock (_gate) return _allocatedJobId; }
    }

    public void SetAllocatedJobId(Guid jobId)
    {
        if (jobId == Guid.Empty) return;
        lock (_gate) _allocatedJobId = jobId;
    }

    internal static ApiResponse TimeoutResponse(string message, ReconstructionExecutionContext? context)
    {
        var details = new Dictionary<string, object?>
        {
            ["disposition"] = "unknown",
        };
        if (context?.AllocatedJobId is { } jobId)
            details["job_id"] = jobId.ToString("D");

        return new ApiResponse
        {
            Success = false,
            HttpStatus = 503,
            Data = new Dictionary<string, object?>
            {
                ["code"] = "provider_unavailable",
                ["message"] = message,
                ["retryable"] = false,
                ["field"] = null,
                ["details"] = details,
            },
        };
    }
}

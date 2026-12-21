using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper2.Doc;
using Grasshopper2.Framework;
using Grasshopper2.UI;
using Grasshopper2.Undo.Actions;
using Rhino;
using Rhino.PlugIns;

namespace Rook.Gh2
{
    public sealed record CatalogueEntryDto(
        string IoId,
        string Name,
        string Info,
        string Chapter,
        string Section,
        bool Obsolete,
        string PluginId,
        string PluginName,
        string PluginVersion,
        string TypeFullName);

    public sealed record TrackedDocumentSnapshot(
        string DocIdentity,
        long Epoch,
        int Modifications,
        string Hash,
        bool Modified,
        string? FilePath,
        string CustodyMode,
        bool RookCreatedUnsaved,
        string LastSolveState,
        int UndoDepth,
        int RedoDepth,
        string? FirstUndoName,
        string? FirstRedoName,
        bool IsActiveCanvas = false,
        bool IsInEditor = false);

    public sealed record SolveSettlementResult(
        string SolveState,
        string? SolutionId,
        string? Phase,
        string? SupersededBySolutionId,
        bool? ConcurrentEditDuringSolve,
        long? PostEpoch,
        bool TimedOut,
        string? ErrorMessage,
        int BlockedStatus = 0,
        string? BlockedCode = null,
        string? BlockedNextAction = null,
        long? PostSolveGeneration = null);

    public sealed class UiDispatchInProgressException : TimeoutException
    {
        public UiDispatchInProgressException(string message) : base(message)
        {
        }
    }

    public sealed class PreservedNullBindingUndoDelta
    {
        public Guid ParamId { get; }
        public Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)> BeforeEntries { get; set; }
        public Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)> AfterEntries { get; set; }

        public PreservedNullBindingUndoDelta(
            Guid paramId,
            Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)> beforeEntries,
            Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)> afterEntries)
        {
            ParamId = paramId;
            BeforeEntries = beforeEntries;
            AfterEntries = afterEntries;
        }
    }

    public sealed class TrackedDocRecord
    {
        public Guid Identity { get; }
        public long Epoch { get; set; } = 1;
        public long SolveGeneration { get; set; } = 1;
        public long LastSolveSeq { get; set; }
        public long LastSettledSolveSeq { get; set; }
        public int LastModifications { get; set; }
        public Guid LastHash { get; set; }
        public bool RookCreatedUnsaved { get; set; }
        public string LastKnownCustodyMode { get; set; } = "trusted_file";
        public string LastSolveState { get; set; } = "unsolved";
        public bool Subscribed { get; set; }
        public Func<bool>? UnsubscribeEvents { get; set; }
        public int RookMutationDepth { get; set; }
        public int RookSolveDepth { get; set; }
        public DateTimeOffset? LastExternalMutationUtc { get; set; }
        public Document? DocumentRef { get; set; }
        public Queue<Grasshopper2.Undo.Record> MergedUndoRecords { get; } = new();
        public Dictionary<Guid, int> LastKnownCanvasIndices { get; } = new();
        public Dictionary<Grasshopper2.Undo.Record, (List<Guid> PreOrder, List<Guid> PostOrder)> RecordCanvasOrders { get; } = new();
        public Queue<Grasshopper2.Undo.Record> RecordCanvasOrderKeys { get; } = new();
        public Dictionary<Grasshopper2.Undo.Record, List<PreservedNullBindingUndoDelta>> RecordPreservedNullBindingDeltas { get; } = new(ReferenceEqualityComparer.Instance);
        public Queue<Grasshopper2.Undo.Record> RecordPreservedNullBindingDeltaKeys { get; } = new();
        public Grasshopper2.Undo.Node? LastUndoCursor { get; set; }
        public bool RepairingReplaceOrder { get; set; }
        public bool ReferencesReconciled { get; set; }
        public string? LastKnownFileBytesSha256 { get; set; }
        public Guid? LastKnownFileVersionId { get; set; }
        public string? LastKnownFilePath { get; set; }

        public void ClearFileBytesBasis()
        {
            LastKnownFileBytesSha256 = null;
            LastKnownFileVersionId = null;
        }

        public TrackedDocRecord(Guid identity, Document doc)
        {
            Identity = identity;
            DocumentRef = doc;
            LastModifications = doc.Modifications;
            LastHash = doc.Hash;
        }
    }

}

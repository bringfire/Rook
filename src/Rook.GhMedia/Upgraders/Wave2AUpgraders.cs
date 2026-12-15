using System;
using System.Collections.Generic;
using System.Reflection;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using Rook.GhMedia.Components;

namespace Rook.GhMedia.Upgraders
{
    /// <summary>
    /// Copies legacy <see cref="GH_PersistentParam{T}.PersistentData"/> trees between matching
    /// V1 and V2 input parameters without calling <see cref="GH_UpgradeUtil.SwapComponents"/>.
    /// </summary>
    internal static class UpgradePersistentDataCopier
    {
        public static void CopyParameterSettings(IGH_Param sourceParam, IGH_Param targetParam)
        {
            if (sourceParam == null || targetParam == null)
                return;

            targetParam.DataMapping = sourceParam.DataMapping;
            targetParam.Reverse = sourceParam.Reverse;
            targetParam.Simplify = sourceParam.Simplify;
            targetParam.WireDisplay = sourceParam.WireDisplay;

            if (sourceParam is Grasshopper.Kernel.Parameters.IGH_ExpressionParameter srcExpr
                && targetParam is Grasshopper.Kernel.Parameters.IGH_ExpressionParameter dstExpr)
            {
                dstExpr.Expression = srcExpr.Expression;
            }
        }

        public static void CopyPersistentData(IGH_Param sourceParam, IGH_Param targetParam)
        {
            if (sourceParam == null || targetParam == null)
                return;

            var srcType = FindPersistentParamGenericBase(sourceParam.GetType());
            var dstType = FindPersistentParamGenericBase(targetParam.GetType());
            if (srcType == null || dstType == null)
                return;

            var srcProp = srcType.GetProperty("PersistentData", BindingFlags.Instance | BindingFlags.Public);
            var dstProp = dstType.GetProperty("PersistentData", BindingFlags.Instance | BindingFlags.Public);
            if (srcProp == null || dstProp == null)
                return;

            if (srcProp.GetValue(sourceParam) is not IGH_Structure srcTree
                || dstProp.GetValue(targetParam) is not IGH_Structure dstTree)
            {
                return;
            }

            var clearMethod = dstTree.GetType().GetMethod(
                "Clear",
                BindingFlags.Instance | BindingFlags.Public,
                null,
                Type.EmptyTypes,
                null);
            if (clearMethod != null)
                clearMethod.Invoke(dstTree, null);
            else
                dstTree.ClearData();

            if (srcTree.IsEmpty)
                return;

            var gooType = dstType.GetGenericArguments()[0];
            var appendMethod = dstTree.GetType().GetMethod(
                "Append",
                BindingFlags.Instance | BindingFlags.Public,
                null,
                new[] { gooType, typeof(GH_Path) },
                null);
            var ensurePathMethod = dstTree.GetType().GetMethod(
                "EnsurePath",
                BindingFlags.Instance | BindingFlags.Public,
                null,
                new[] { typeof(GH_Path) },
                null);

            if (appendMethod == null)
                return;

            foreach (var path in srcTree.Paths)
            {
                var branchCopy = new GH_Path(path);
                ensurePathMethod?.Invoke(dstTree, new object[] { branchCopy });
                var list = srcTree.get_Branch(path);
                if (list == null) continue;

                foreach (var item in list)
                {
                    if (item == null)
                    {
                        appendMethod.Invoke(dstTree, new object?[] { null, branchCopy });
                        continue;
                    }

                    object? duplicated = item is IGH_Goo goo ? goo.Duplicate() : item;
                    if (duplicated == null)
                    {
                        appendMethod.Invoke(dstTree, new object?[] { null, branchCopy });
                    }
                    else if (gooType.IsInstanceOfType(duplicated))
                    {
                        appendMethod.Invoke(dstTree, new[] { duplicated, branchCopy });
                    }
                }
            }
        }

        private static Type? FindPersistentParamGenericBase(Type type)
        {
            for (Type? cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                if (cur.IsGenericType && cur.GetGenericTypeDefinition() == typeof(GH_PersistentParam<>))
                    return cur;
            }
            return null;
        }
    }

    internal interface IUpgradeDocumentAdapter
    {
        int ObjectCount { get; }
        int IndexOf(IGH_DocumentObject obj);
        bool RemoveObject(IGH_DocumentObject obj, bool update);
        bool AddObject(IGH_DocumentObject obj, bool update, int index);
        IReadOnlyList<Guid> FindGroupIdsContaining(Guid objectId);
        void ReplaceGroupMembership(IReadOnlyList<Guid> groupIds, Guid oldObjectId, Guid newObjectId);
    }

    internal sealed class GhDocumentAdapter : IUpgradeDocumentAdapter
    {
        private readonly GH_Document _doc;
        public GhDocumentAdapter(GH_Document doc) => _doc = doc;
        public int ObjectCount => _doc.ObjectCount;
        public int IndexOf(IGH_DocumentObject obj) => _doc.Objects.IndexOf(obj);
        public bool RemoveObject(IGH_DocumentObject obj, bool update) => _doc.RemoveObject(obj, update);
        public bool AddObject(IGH_DocumentObject obj, bool update, int index) => _doc.AddObject(obj, update, index);

        public IReadOnlyList<Guid> FindGroupIdsContaining(Guid objectId)
        {
            var ids = new List<Guid>();
            foreach (var obj in _doc.Objects)
            {
                if (obj is GH_Group group && group.ObjectIDs.Contains(objectId))
                    ids.Add(group.InstanceGuid);
            }
            return ids;
        }

        public void ReplaceGroupMembership(IReadOnlyList<Guid> groupIds, Guid oldObjectId, Guid newObjectId)
        {
            if (groupIds.Count == 0)
                return;

            var idSet = new HashSet<Guid>(groupIds);
            foreach (var obj in _doc.Objects)
            {
                if (obj is GH_Group group && idSet.Contains(group.InstanceGuid))
                {
                    if (group.ObjectIDs.Contains(oldObjectId))
                        group.RemoveObject(oldObjectId);
                    if (!group.ObjectIDs.Contains(newObjectId))
                        group.AddObject(newObjectId);
                }
            }
        }
    }

    public sealed class ViewportCaptureUpgrader : IGH_UpgradeObject
    {
        public DateTime Version => new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        public Guid UpgradeFrom => new("3E7C8F92-45C4-4A84-9F1A-200000000001");
        public Guid UpgradeTo => new("3E7C8F92-45C4-4A84-9F1A-200000000011");

        public IGH_DocumentObject? Upgrade(IGH_DocumentObject target, GH_Document document)
            => document == null ? null : UpgradeWithAdapter(target, new GhDocumentAdapter(document));

        internal static IGH_DocumentObject? UpgradeWithAdapter(IGH_DocumentObject target, IUpgradeDocumentAdapter document)
        {
            if (target is not ViewportCaptureComponent legacy || document == null)
                return null;

            var v2 = UpgradeCore(legacy);
            int index = document.IndexOf(legacy);
            var groupIds = document.FindGroupIdsContaining(legacy.InstanceGuid);
            document.RemoveObject(legacy, false);
            document.AddObject(v2, false, index >= 0 ? index : document.ObjectCount);
            document.ReplaceGroupMembership(groupIds, legacy.InstanceGuid, v2.InstanceGuid);
            return v2;
        }

        internal static ViewportCaptureComponentV2 UpgradeCore(ViewportCaptureComponent legacy)
        {
            var v2 = new ViewportCaptureComponentV2();
            v2.CreateAttributes();
            v2.Attributes.Pivot = legacy.Attributes.Pivot;
            v2.NickName = legacy.NickName;
            v2.Locked = legacy.Locked;
            v2.Hidden = legacy.Hidden;
            v2.PrincipalParameterIndex = legacy.PrincipalParameterIndex >= 0
                && legacy.PrincipalParameterIndex < v2.Params.Input.Count
                ? legacy.PrincipalParameterIndex
                : -1;

            var snap = legacy.GetUpgradeSnapshot();
            v2.ApplyUpgradedState(
                snap.CaptureRevision,
                snap.IsFrozenButton,
                snap.FrozenPairs,
                snap.CardW,
                snap.CardH,
                snap.IsPreviewCollapsed);

            int inCount = Math.Min(legacy.Params.Input.Count, v2.Params.Input.Count);
            for (int i = 0; i < inCount; i++)
            {
                UpgradePersistentDataCopier.CopyParameterSettings(legacy.Params.Input[i], v2.Params.Input[i]);
                GH_UpgradeUtil.MigrateSources(legacy.Params.Input[i], v2.Params.Input[i]);
                UpgradePersistentDataCopier.CopyPersistentData(legacy.Params.Input[i], v2.Params.Input[i]);
            }

            int outCount = Math.Min(legacy.Params.Output.Count, v2.Params.Output.Count);
            for (int i = 0; i < outCount; i++)
            {
                UpgradePersistentDataCopier.CopyParameterSettings(legacy.Params.Output[i], v2.Params.Output[i]);
                GH_UpgradeUtil.MigrateRecipients(legacy.Params.Output[i], v2.Params.Output[i]);
            }

            return v2;
        }
    }

    public sealed class GeometricMaskUpgrader : IGH_UpgradeObject
    {
        public DateTime Version => new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        public Guid UpgradeFrom => new("3E7C8F92-45C4-4A84-9F1A-200000000002");
        public Guid UpgradeTo => new("3E7C8F92-45C4-4A84-9F1A-200000000012");

        public IGH_DocumentObject? Upgrade(IGH_DocumentObject target, GH_Document document)
            => document == null ? null : UpgradeWithAdapter(target, new GhDocumentAdapter(document));

        internal static IGH_DocumentObject? UpgradeWithAdapter(IGH_DocumentObject target, IUpgradeDocumentAdapter document)
        {
            if (target is not GeometricMaskComponent legacy || document == null)
                return null;

            var v2 = UpgradeCore(legacy);
            int index = document.IndexOf(legacy);
            var groupIds = document.FindGroupIdsContaining(legacy.InstanceGuid);
            document.RemoveObject(legacy, false);
            document.AddObject(v2, false, index >= 0 ? index : document.ObjectCount);
            document.ReplaceGroupMembership(groupIds, legacy.InstanceGuid, v2.InstanceGuid);
            return v2;
        }

        internal static GeometricMaskComponentV2 UpgradeCore(GeometricMaskComponent legacy)
        {
            var v2 = new GeometricMaskComponentV2();
            v2.CreateAttributes();
            v2.Attributes.Pivot = legacy.Attributes.Pivot;
            v2.NickName = legacy.NickName;
            v2.Locked = legacy.Locked;
            v2.Hidden = legacy.Hidden;
            v2.PrincipalParameterIndex = legacy.PrincipalParameterIndex >= 0
                && legacy.PrincipalParameterIndex < v2.Params.Input.Count
                ? legacy.PrincipalParameterIndex
                : -1;

            var snap = legacy.GetUpgradeSnapshot();
            v2.ApplyUpgradedState(
                snap.IsFrozenButton,
                snap.FrozenTokens,
                snap.CardW,
                snap.CardH,
                snap.IsPreviewCollapsed);

            int inCount = Math.Min(legacy.Params.Input.Count, v2.Params.Input.Count);
            for (int i = 0; i < inCount; i++)
            {
                UpgradePersistentDataCopier.CopyParameterSettings(legacy.Params.Input[i], v2.Params.Input[i]);
                GH_UpgradeUtil.MigrateSources(legacy.Params.Input[i], v2.Params.Input[i]);
                UpgradePersistentDataCopier.CopyPersistentData(legacy.Params.Input[i], v2.Params.Input[i]);
            }

            int outCount = Math.Min(legacy.Params.Output.Count, v2.Params.Output.Count);
            for (int i = 0; i < outCount; i++)
            {
                UpgradePersistentDataCopier.CopyParameterSettings(legacy.Params.Output[i], v2.Params.Output[i]);
                GH_UpgradeUtil.MigrateRecipients(legacy.Params.Output[i], v2.Params.Output[i]);
            }

            return v2;
        }
    }
}

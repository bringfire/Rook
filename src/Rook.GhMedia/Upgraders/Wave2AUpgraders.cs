using System;
using System.Reflection;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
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

            if (srcTree.IsEmpty)
            {
                dstTree.ClearData();
                return;
            }

            dstTree.ClearData();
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
                    object? duplicated = item is IGH_Goo goo ? goo.Duplicate() : item;
                    if (duplicated != null && gooType.IsInstanceOfType(duplicated))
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

    public sealed class ViewportCaptureUpgrader : IGH_UpgradeObject
    {
        public DateTime Version => new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        public Guid UpgradeFrom => new("3E7C8F92-45C4-4A84-9F1A-200000000001");
        public Guid UpgradeTo => new("3E7C8F92-45C4-4A84-9F1A-200000000011");

        public IGH_DocumentObject? Upgrade(IGH_DocumentObject target, GH_Document document)
        {
            if (target is not ViewportCaptureComponent legacy || document == null)
                return null;

            var v2 = new ViewportCaptureComponentV2();
            v2.CreateAttributes();
            v2.Attributes.Pivot = legacy.Attributes.Pivot;
            v2.NickName = legacy.NickName;
            v2.Locked = legacy.Locked;
            v2.Hidden = legacy.Hidden;

            var snap = legacy.GetUpgradeSnapshot();
            v2.ApplyUpgradedState(
                snap.CaptureRevision,
                snap.IsFrozenButton,
                snap.FrozenPairs,
                snap.CardW,
                snap.CardH);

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

            int index = document.Objects.IndexOf(legacy);
            document.RemoveObject(legacy, false);
            document.AddObject(v2, false, index >= 0 ? index : document.ObjectCount);
            return v2;
        }
    }

    public sealed class GeometricMaskUpgrader : IGH_UpgradeObject
    {
        public DateTime Version => new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        public Guid UpgradeFrom => new("3E7C8F92-45C4-4A84-9F1A-200000000002");
        public Guid UpgradeTo => new("3E7C8F92-45C4-4A84-9F1A-200000000012");

        public IGH_DocumentObject? Upgrade(IGH_DocumentObject target, GH_Document document)
        {
            if (target is not GeometricMaskComponent legacy || document == null)
                return null;

            var v2 = new GeometricMaskComponentV2();
            v2.CreateAttributes();
            v2.Attributes.Pivot = legacy.Attributes.Pivot;
            v2.NickName = legacy.NickName;
            v2.Locked = legacy.Locked;
            v2.Hidden = legacy.Hidden;

            var snap = legacy.GetUpgradeSnapshot();
            v2.ApplyUpgradedState(
                snap.IsFrozenButton,
                snap.FrozenTokens,
                snap.CardW,
                snap.CardH);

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

            int index = document.Objects.IndexOf(legacy);
            document.RemoveObject(legacy, false);
            document.AddObject(v2, false, index >= 0 ? index : document.ObjectCount);
            return v2;
        }
    }
}

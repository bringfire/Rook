using System;
using System.Collections.Generic;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Rook.Cad;
using AcadException = Autodesk.AutoCAD.Runtime.Exception;

namespace RookCad.AutoCad
{
    internal static class AutoCadXrefReloadHelper
    {
        public static CadRecoverXrefReloadInfo TryReloadReferencingXrefs(
            string publishedDestPath,
            bool skipUnloadedXrefs,
            List<string> warnings)
        {
            return TryReloadReferencingXrefs(
                new[] { publishedDestPath },
                skipUnloadedXrefs,
                warnings);
        }

        public static CadRecoverXrefReloadInfo TryReloadReferencingXrefs(
            IReadOnlyList<string> publishedDestPaths,
            bool skipUnloadedXrefs,
            List<string> warnings)
        {
            var docResults = new List<CadRecoverXrefReloadDocResult>();
            var reloadedDocCount = 0;
            var skippedCount = 0;
            var failedCount = 0;

            var docs = Application.DocumentManager;
            if (docs == null || docs.Count == 0 || publishedDestPaths == null || publishedDestPaths.Count == 0)
            {
                return new CadRecoverXrefReloadInfo
                {
                    Requested = true,
                    ReloadedDocumentCount = 0,
                    SkippedCount = 0,
                    FailedCount = 0,
                    Documents = docResults,
                };
            }

            var activeDoc = docs.MdiActiveDocument;
            foreach (Document doc in docs)
            {
                if (doc == null)
                {
                    continue;
                }

                var summary = AutoCadStatusService.BuildOpenDocumentSummary(doc, ReferenceEquals(doc, activeDoc));
                if (!ReferenceEquals(doc, activeDoc))
                {
                    skippedCount++;
                    docResults.Add(new CadRecoverXrefReloadDocResult
                    {
                        DocumentKey = summary.DocumentKey,
                        DocumentName = summary.Name,
                        Status = "skipped_inactive_doc",
                        Reason = "RookCAD only reloads xrefs in the active AutoCAD document without switching tabs.",
                    });
                    continue;
                }

                if (!AutoCadDocumentResolver.EnsureAutoCadIdle(out var busyErr) ||
                    !Equals(HostApplicationServices.WorkingDatabase, doc.Database))
                {
                    skippedCount++;
                    docResults.Add(new CadRecoverXrefReloadDocResult
                    {
                        DocumentKey = summary.DocumentKey,
                        DocumentName = summary.Name,
                        Status = "skipped_host_busy",
                        Reason = busyErr?.Message ?? "AutoCAD WorkingDatabase did not match active document.",
                    });
                    warnings.Add($"Post-write xref reload skipped on '{summary.Name}': AutoCAD busy or WorkingDatabase mismatch.");
                    continue;
                }

                try
                {
                    DocumentLock? docLock = null;
                    try
                    {
                        docLock = doc.LockDocument(DocumentLockMode.Write, null, null, false);
                    }
                    catch (AcadException)
                    {
                        docLock = null;
                    }

                    if (docLock == null)
                    {
                        skippedCount++;
                        docResults.Add(new CadRecoverXrefReloadDocResult
                        {
                            DocumentKey = summary.DocumentKey,
                            DocumentName = summary.Name,
                            Status = "skipped_host_busy",
                            Reason = "Active AutoCAD document lock could not be acquired non-interactively.",
                        });
                        warnings.Add($"Post-write xref reload skipped on '{summary.Name}': document lock unavailable.");
                        continue;
                    }

                    using var matchingIds = new ObjectIdCollection();
                    var matchingNames = new List<string>();
                    var seenIds = new HashSet<ObjectId>();
                    var docDir = doc.IsNamedDrawing && !string.IsNullOrWhiteSpace(doc.Name)
                        ? Path.GetDirectoryName(doc.Name) ?? string.Empty
                        : string.Empty;

                    using (docLock)
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        using var graph = doc.Database.GetHostDwgXrefGraph(true);
                        var hostNode = graph.HostDrawing;
                        for (var i = 0; i < graph.NumNodes; i++)
                        {
                            if (graph.GetXrefNode(i) is not XrefGraphNode node ||
                                i == 0 ||
                                ReferenceEquals(node, hostNode) ||
                                node.Equals(hostNode) ||
                                ReferenceEquals(node.Database, doc.Database) ||
                                node.IsNested ||
                                node.BlockTableRecordId.IsNull)
                            {
                                continue;
                            }

                            if (tr.GetObject(node.BlockTableRecordId, OpenMode.ForRead) is not BlockTableRecord btr ||
                                !btr.IsFromExternalReference)
                            {
                                continue;
                            }

                            var isMatch = false;
                            foreach (var publishedDestPath in publishedDestPaths)
                            {
                                if (string.IsNullOrWhiteSpace(publishedDestPath))
                                {
                                    continue;
                                }

                                if (node.XrefStatus == XrefStatus.Unloaded)
                                {
                                    if (skipUnloadedXrefs)
                                    {
                                        continue;
                                    }

                                    isMatch = MatchesTargetBySavedPath(doc.Database, docDir, btr.PathName, publishedDestPath);
                                }
                                else
                                {
                                    var liveOrigPath = node.Database?.Filename;
                                    if (!string.IsNullOrWhiteSpace(liveOrigPath))
                                    {
                                        isMatch = AutoCadFileIdentity.AreSameFile(liveOrigPath!, publishedDestPath);
                                    }
                                    else
                                    {
                                        isMatch = MatchesTargetBySavedPath(doc.Database, docDir, btr.PathName, publishedDestPath);
                                    }
                                }

                                if (isMatch)
                                {
                                    break;
                                }
                            }

                            if (isMatch && seenIds.Add(btr.ObjectId))
                            {
                                matchingIds.Add(btr.ObjectId);
                                matchingNames.Add(btr.Name ?? node.Name ?? string.Empty);
                            }
                        }

                        if (matchingIds.Count > 0)
                        {
                            doc.Database.ReloadXrefs(matchingIds);
                        }

                        tr.Commit();
                    }

                    if (matchingNames.Count > 0)
                    {
                        reloadedDocCount++;
                        docResults.Add(new CadRecoverXrefReloadDocResult
                        {
                            DocumentKey = summary.DocumentKey,
                            DocumentName = summary.Name,
                            Status = "reloaded",
                            ReloadedXrefs = matchingNames,
                        });
                    }
                    else
                    {
                        skippedCount++;
                        docResults.Add(new CadRecoverXrefReloadDocResult
                        {
                            DocumentKey = summary.DocumentKey,
                            DocumentName = summary.Name,
                            Status = "skipped_no_matching_xref",
                        });
                    }
                }
                catch (System.Exception ex)
                {
                    failedCount++;
                    warnings.Add($"Post-write xref reload failed on '{summary.Name}': {ex.Message}");
                    docResults.Add(new CadRecoverXrefReloadDocResult
                    {
                        DocumentKey = summary.DocumentKey,
                        DocumentName = summary.Name,
                        Status = "failed",
                        Reason = ex.Message,
                    });
                }
            }

            return new CadRecoverXrefReloadInfo
            {
                Requested = true,
                ReloadedDocumentCount = reloadedDocCount,
                SkippedCount = skippedCount,
                FailedCount = failedCount,
                Documents = docResults,
            };
        }

        private static bool MatchesTargetBySavedPath(
            Database hostDb,
            string hostDir,
            string? savedPath,
            string publishedDestPath)
        {
            if (string.IsNullOrWhiteSpace(savedPath))
            {
                return false;
            }

            try
            {
                var candidate = Path.IsPathRooted(savedPath)
                    ? savedPath!
                    : (!string.IsNullOrEmpty(hostDir) ? Path.GetFullPath(savedPath!, hostDir) : savedPath!);
                if (AutoCadFileIdentity.AreSameFile(candidate, publishedDestPath))
                {
                    return true;
                }
            }
            catch
            {
                // Fall back to FindFile.
            }

            try
            {
                var found = HostApplicationServices.Current.FindFile(savedPath, hostDb, FindFileHint.XRefDrawing);
                return !string.IsNullOrWhiteSpace(found) &&
                       AutoCadFileIdentity.AreSameFile(found, publishedDestPath);
            }
            catch
            {
                return false;
            }
        }
    }
}

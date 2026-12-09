using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Rook.Cad
{
    public static class RookCadModuleLoader
    {
        private const string ModuleFileName = "RookCad.dll";
        private static readonly object SyncRoot = new object();
        private static bool activationSucceeded;

        public static bool TryActivate(CadDiagnosticContext diagnostics)
        {
            return TryActivateCore(
                diagnostics,
                IsSupportedNet8Runtime,
                ResolveCandidateModulePaths,
                File.Exists,
                Assembly.LoadFrom,
                ActivateAssembly);
        }

        internal static bool TryActivateCore(
            CadDiagnosticContext diagnostics,
            Func<bool> supportedRuntimeCheck,
            Func<IReadOnlyList<string>> candidateResolver,
            Func<string, bool> fileExists,
            Func<string, Assembly> assemblyLoader,
            Action<Assembly> reflectedActivation,
            Action? onStateChanged = null)
        {
            var stateUpdated = false;
            var alreadyActive = false;
            try
            {
                lock (SyncRoot)
                {
                    if (activationSucceeded &&
                        !string.Equals(RookCadRuntimeRegistry.Source, "core-fallback", StringComparison.Ordinal))
                    {
                        alreadyActive = true;
                        return false;
                    }

                    if (!supportedRuntimeCheck())
                    {
                        RookCadRuntimeRegistry.Install(
                            new RookCadUnavailableRuntime(
                                "rookcad_unsupported_runtime",
                                "RookCAD requires the .NET 8+ companion runtime (AutoCAD 2025+).",
                                moduleSource: "module-loader",
                                moduleState: "unsupported_runtime",
                                rhinoInside: diagnostics?.ObservedRhinoInside),
                            source: "unsupported-runtime",
                            moduleState: "unsupported_runtime");
                        stateUpdated = true;
                        return false;
                    }

                    RookCadRuntimeRegistry.SetModuleState("loading");

                    IReadOnlyList<string> candidates;
                    string? modulePath;
                    try
                    {
                        candidates = candidateResolver();
                        modulePath = candidates.FirstOrDefault(fileExists);
                    }
                    catch (Exception ex)
                    {
                        RookCadRuntimeRegistry.Install(
                            new RookCadUnavailableRuntime(
                                "rookcad_module_load_failed",
                                $"RookCAD module path resolution failed: {ex.Message}",
                                moduleSource: "module-loader",
                                moduleState: "load_failed",
                                rhinoInside: diagnostics?.ObservedRhinoInside),
                            source: "module-load-failed",
                            moduleState: "load_failed");
                        stateUpdated = true;
                        return false;
                    }

                    if (modulePath == null)
                    {
                        RookCadRuntimeRegistry.Install(
                            new RookCadUnavailableRuntime(
                                "rookcad_module_not_found",
                                "RookCAD module was not found. Searched: " + string.Join("; ", candidates),
                                moduleSource: "module-loader",
                                moduleState: "missing_module",
                                rhinoInside: diagnostics?.ObservedRhinoInside),
                            source: "module-not-found",
                            moduleState: "missing_module");
                        stateUpdated = true;
                        return false;
                    }

                    Assembly assembly;
                    try
                    {
                        assembly = assemblyLoader(modulePath);
                    }
                    catch (Exception ex)
                    {
                        InstallLoadFailure(modulePath, ex, diagnostics);
                        stateUpdated = true;
                        return false;
                    }

                    try
                    {
                        reflectedActivation(assembly);
                    }
                    catch (Exception ex)
                    {
                        InstallLoadFailure(modulePath, ex, diagnostics);
                        stateUpdated = true;
                        return false;
                    }

                    activationSucceeded = true;
                    stateUpdated = true;
                    return true;
                }
            }
            finally
            {
                if (stateUpdated)
                {
                    (onStateChanged ?? RookPlugin.RefreshCompanionRuntimeStatus)();
                }
                else if (alreadyActive && onStateChanged == null)
                {
                    RookPlugin.RefreshCompanionRuntimeStatusIfDirty();
                }
            }
        }

        internal static void ResetForTests()
        {
            lock (SyncRoot)
            {
                activationSucceeded = false;
            }
        }

        private static bool IsSupportedNet8Runtime()
        {
            return Environment.Version.Major >= 8;
        }

        private static void ActivateAssembly(Assembly assembly)
        {
            var moduleType = assembly.GetType("RookCad.RookCadModule", throwOnError: true);
            var activate = moduleType.GetMethod(
                "Activate",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);

            if (activate == null)
            {
                throw new MissingMethodException("RookCad.RookCadModule", "Activate");
            }

            activate.Invoke(null, null);
        }

        private static void InstallLoadFailure(string modulePath, Exception exception, CadDiagnosticContext? diagnostics)
        {
            var root = UnwrapInvocationException(exception);
            RookCadRuntimeRegistry.Install(
                new RookCadUnavailableRuntime(
                    "rookcad_module_load_failed",
                    $"RookCAD module failed to activate from '{modulePath}': {root.GetType().Name}: {root.Message}",
                    moduleSource: "module-loader",
                    moduleState: "load_failed",
                    rhinoInside: diagnostics?.ObservedRhinoInside),
                source: "module-load-failed",
                moduleState: "load_failed");
        }

        private static Exception UnwrapInvocationException(Exception exception)
        {
            return exception is TargetInvocationException target && target.InnerException != null
                ? target.InnerException
                : exception;
        }

        internal static IReadOnlyList<string> ResolveCandidateModulePathsForTests()
        {
            return ResolveCandidateModulePaths();
        }

        private static IReadOnlyList<string> ResolveCandidateModulePaths()
        {
            var paths = new List<string>();
            AddCandidateFromAssemblyLocation(paths, typeof(RookCadModuleLoader).Assembly.Location);
            AddCandidateFromDirectory(paths, AppContext.BaseDirectory);
            AddCandidateFromDirectory(paths, AppDomain.CurrentDomain.BaseDirectory);
            return paths;
        }

        private static void AddCandidateFromAssemblyLocation(List<string> paths, string? assemblyLocation)
        {
            if (string.IsNullOrWhiteSpace(assemblyLocation))
            {
                return;
            }

            AddCandidateFromDirectory(paths, Path.GetDirectoryName(assemblyLocation));
        }

        private static void AddCandidateFromDirectory(List<string> paths, string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            var path = Path.Combine(directory!, ModuleFileName);
            if (!paths.Any(existing => string.Equals(existing, path, StringComparison.OrdinalIgnoreCase)))
            {
                paths.Add(path);
            }
        }
    }
}

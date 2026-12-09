using System;
using System.Linq;
using Rook.Cad;
using RookCad.AutoCad;

namespace RookCad
{
    public static class RookCadModule
    {
        public static void Activate()
        {
            if (!IsLoaded("accoremgd") || !IsLoaded("acdbmgd"))
            {
                RookCadRuntimeRegistry.Install(
                    new RookCadUnavailableRuntime(
                        "not_rhino_inside_autocad",
                        "RookCAD requires AutoCAD 2025+ (accoremgd and acdbmgd) to be loaded in-process.",
                        moduleSource: "RookCad.dll",
                        moduleState: "wrong_host"),
                    source: "RookCad.dll",
                    moduleState: "wrong_host");
                return;
            }

            RookCadRuntimeRegistry.Install(
                new AutoCadRookCadRuntime(),
                source: "RookCad.dll",
                moduleState: "ready");
        }

        private static bool IsLoaded(string assemblyName)
        {
            return AppDomain.CurrentDomain
                .GetAssemblies()
                .Any(assembly =>
                    string.Equals(
                        assembly.GetName().Name,
                        assemblyName,
                        StringComparison.OrdinalIgnoreCase));
        }
    }
}

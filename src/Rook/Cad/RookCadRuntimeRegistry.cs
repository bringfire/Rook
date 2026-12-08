using System;

namespace Rook.Cad
{
    public static class RookCadRuntimeRegistry
    {
        private static readonly object SyncRoot = new object();
        private static IRookCadRuntime current = CreateFallback();
        private static string source = "core-fallback";
        private static string moduleState = "not_attempted";

        public static IRookCadRuntime Current
        {
            get
            {
                lock (SyncRoot)
                {
                    return current;
                }
            }
        }

        public static string Source
        {
            get
            {
                lock (SyncRoot)
                {
                    return source;
                }
            }
        }

        public static string ModuleState
        {
            get
            {
                lock (SyncRoot)
                {
                    return moduleState;
                }
            }
        }

        public static void SetModuleState(string state)
        {
            if (string.IsNullOrWhiteSpace(state))
            {
                return;
            }

            lock (SyncRoot)
            {
                moduleState = state;
            }
        }

        public static void Install(
            IRookCadRuntime runtime,
            string source,
            string moduleState = "ready")
        {
            if (runtime == null)
            {
                throw new ArgumentNullException(nameof(runtime));
            }

            if (string.IsNullOrWhiteSpace(source))
            {
                throw new ArgumentException("Runtime source is required.", nameof(source));
            }

            lock (SyncRoot)
            {
                current = runtime;
                RookCadRuntimeRegistry.source = source;
                RookCadRuntimeRegistry.moduleState = string.IsNullOrWhiteSpace(moduleState)
                    ? "ready"
                    : moduleState;
            }
        }

        internal static void ResetForTests()
        {
            lock (SyncRoot)
            {
                current = CreateFallback();
                source = "core-fallback";
                moduleState = "not_attempted";
            }
        }

        private static IRookCadRuntime CreateFallback()
        {
            return new RookCadUnavailableRuntime(
                "rookcad_unavailable",
                "RookCAD runtime is unavailable.");
        }
    }
}

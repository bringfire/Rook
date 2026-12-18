using System;
using System.IO;
using System.Reflection;
using System.Text;
using Rhino.PlugIns;
using Rhino.Runtime.Code;
using Rhino.Runtime.Code.Execution;
using Rhino.Runtime.Code.Languages;

namespace RookBim.Revit
{
    /// <summary>
    /// Runs the script wrapper in Rhino's Python 3 engine by calling the
    /// engine directly, on the calling thread, and returning only after the
    /// engine call has returned or thrown.
    ///
    /// This is the point of the design: the host observes the end of the
    /// script itself. It does not start a Rhino command and wait for a file;
    /// it calls <c>Code.Run</c> and gets a return or an exception.
    ///
    /// Uses no Revit types and no Rook core types, so it can be exercised in
    /// a plain Rhino without Revit.
    /// </summary>
    public static class RevitPythonScriptRunner
    {
        public const string ChannelInputName = "__rook__";
        private const string WrapperResourceName = "RookBim.run_transaction_wrapper.py";
        private static readonly Guid RhinoCodePluginId = new Guid("c9cba87a-23ce-4f15-a918-97645c05cde7");

        /// <summary>
        /// Returns null when the host saw the engine return normally, otherwise
        /// the engine's error text (for a script exception this includes the
        /// Python traceback). Never throws for a script or engine failure.
        /// </summary>
        public static string? Run(RevitScriptChannel channel)
        {
            if (channel == null)
            {
                throw new ArgumentNullException(nameof(channel));
            }

            try
            {
                var language = RhinoCode.Languages.QueryLatest(LanguageSpec.Python3);
                string? warmupError = null;
                if (language == null)
                {
                    language = TryLoadPython3Language(out warmupError);
                }

                if (language == null)
                {
                    return string.IsNullOrWhiteSpace(warmupError)
                        ? "Rhino's Python 3 script engine is not available in this session."
                        : $"Rhino's Python 3 script engine is not available in this session ({warmupError}).";
                }

                var code = language.CreateCode(ReadWrapperBody());
                var context = new RunContext(false, false)
                {
                    // Makes each input a global of the script.
                    AutoApplyParams = true
                };
                context.Inputs.Set(ChannelInputName, channel, false, false);
                code.Run(context);
                return null;
            }
            catch (Exception ex)
            {
                // ExecuteException carries the Python traceback in its message.
                var text = ex.Message;
                return string.IsNullOrWhiteSpace(text) ? ex.GetType().Name : text;
            }
        }

        private static ILanguage? TryLoadPython3Language(out string? warmupError)
        {
            warmupError = null;
            try
            {
                PlugIn.LoadPlugIn(RhinoCodePluginId, loadQuietly: true, forceLoad: false);
            }
            catch (Exception ex)
            {
                warmupError = $"LoadPlugIn: {ex.GetType().Name}: {ex.Message}";
            }

            try
            {
                InvokeWaitLoadComplete(RhinoCode.Languages, LanguageSpec.Python3);
                RhinoCode.Languages.WaitStatusComplete(LanguageSpec.Python3);
            }
            catch (Exception ex)
            {
                var detail = $"WaitLoadComplete: {ex.GetType().Name}: {ex.Message}";
                warmupError = string.IsNullOrWhiteSpace(warmupError) ? detail : warmupError + "; " + detail;
            }

            return RhinoCode.Languages.QueryLatest(LanguageSpec.Python3);
        }

#if NET8_0_OR_GREATER
        internal static void InvokeWaitLoadComplete(object languagesRegistry, LanguageSpec spec)
        {
            if (languagesRegistry == null)
            {
                throw new ArgumentNullException(nameof(languagesRegistry));
            }

            var registryType = languagesRegistry.GetType();
            var oneArg = registryType.GetMethod("WaitLoadComplete", new[] { typeof(LanguageSpec) });
            if (oneArg != null)
            {
                try
                {
                    oneArg.Invoke(languagesRegistry, new object[] { spec });
                    return;
                }
                catch (TargetInvocationException tie) when (tie.InnerException != null)
                {
                    throw tie.InnerException;
                }
            }

            var twoArg = Array.Find(
                registryType.GetMethods(BindingFlags.Instance | BindingFlags.Public),
                method =>
                {
                    if (!string.Equals(method.Name, "WaitLoadComplete", StringComparison.Ordinal))
                    {
                        return false;
                    }

                    var parameters = method.GetParameters();
                    return parameters.Length == 2
                        && parameters[0].ParameterType == typeof(LanguageSpec)
                        && parameters[1].ParameterType.IsInterface;
                });
            if (twoArg == null)
            {
                throw new MissingMethodException(registryType.FullName, "WaitLoadComplete");
            }

            var reporterInterface = twoArg.GetParameters()[1].ParameterType;
            var proxyCreate = typeof(DispatchProxy)
                .GetMethod(nameof(DispatchProxy.Create), Type.EmptyTypes)!
                .MakeGenericMethod(reporterInterface, typeof(SilentDispatchProxy));
            var proxy = proxyCreate.Invoke(null, null);

            try
            {
                twoArg.Invoke(languagesRegistry, new object?[] { spec, proxy });
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                throw tie.InnerException;
            }
        }

        private class SilentDispatchProxy : DispatchProxy
        {
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                return null;
            }
        }
#else
        internal static void InvokeWaitLoadComplete(LanguageRegistry languagesRegistry, LanguageSpec spec)
        {
            if (languagesRegistry == null)
            {
                throw new ArgumentNullException(nameof(languagesRegistry));
            }

            languagesRegistry.WaitLoadComplete(spec, new SilentLanguageLoadReporter());
        }

        private sealed class SilentLanguageLoadReporter : LanguageRegistry.ILanguageLoadReporter
        {
            public void LoadProgressChanged(LanguageLoadProgressReport report)
            {
            }
        }
#endif

        internal static string ReadWrapperBody()
        {
            using (var stream = typeof(RevitPythonScriptRunner).Assembly
                .GetManifestResourceStream(WrapperResourceName))
            {
                if (stream == null)
                {
                    throw new InvalidOperationException(
                        "RookBim.dll is missing its embedded resource " + WrapperResourceName + ".");
                }

                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace RookBim.Tests
{
    public class RookBimModuleSourceTests
    {
        private const string ModuleType =
            "public static class RookBimModule";
        private const string DispatcherType =
            "public sealed class RevitApiDispatcher";
        private const string WorkItemType =
            "private sealed class RevitApiWorkItem<T>";
        private const string RuntimeType =
            "public sealed class RevitRookBimRuntime : IRookBimRuntime";
        private const string CategoryResolverType =
            "internal sealed class RevitCategoryResolver";
        private const string QueryServiceType =
            "internal sealed class RevitQueryService";
        private static readonly string RepoRoot = FindRepoRoot();

        [Fact]
        public void SourceExtractor_IgnoresCommentedOutDeclarationsAndCalls()
        {
            var source = @"
internal sealed class Fixture
{
    // public void Target(string value) { CommentOnly(); }
    public void Target(string value)
    {
        ActualCall();
    }
}";

            var target = ExtractExecutableMember(
                source,
                "internal sealed class Fixture",
                "public void Target(string value)");

            Assert.Contains("ActualCall();", target);
            Assert.DoesNotContain("CommentOnly();", target);
        }

        [Fact]
        public void SourceExtractor_BindsTheRequestedOverloadAndExcludesSiblingBodies()
        {
            var source = @"
internal sealed class Fixture
{
    public void Target(int value)
    {
        InertSiblingCall();
    }

    public void Target(string value)
    {
        RequestedOverloadCall();
    }
}";

            var target = ExtractExecutableMember(
                source,
                "internal sealed class Fixture",
                "public void Target(string value)");

            Assert.Contains("RequestedOverloadCall();", target);
            Assert.DoesNotContain("InertSiblingCall();", target);
        }

        [Fact]
        public void SourceExtractor_LiteralsDoNotCorruptExecutableMemberBoundaries()
        {
            var source = @"
internal sealed class Fixture
{
    public void Target(string value)
    {
        var text = ""} // not a comment /* still text {"";
        var close = '}';
        var slash = '/';
        ActualCall();
    }
}";

            var target = ExtractExecutableMember(
                source,
                "internal sealed class Fixture",
                "public void Target(string value)");

            Assert.DoesNotContain("// not a comment /* still text", target);
            Assert.DoesNotContain("var close = '}';", target);
            Assert.Contains("ActualCall();", target);
        }

        [Fact]
        public void SourceExtractor_CodeMaskDoesNotTreatStringContentAsAnExecutableCall()
        {
            var source = @"
internal sealed class Fixture
{
    public void Target()
    {
        var decoy = ""RequiredCall();"";
        ActualCall();
    }
}";

            var executableCode = ExtractExecutableMember(
                source,
                "internal sealed class Fixture",
                "public void Target()");

            Assert.Contains("ActualCall();", executableCode);
            Assert.DoesNotContain("RequiredCall();", executableCode);
        }

        [Fact]
        public void SourceExtractor_TargetMethodStringCannotSatisfyPositiveCallContract()
        {
            var source = @"
internal sealed class Fixture
{
    public void Target()
    {
        var decoy = ""RequiredCall();"";
        ActualCall();
    }
}";

            var target = ExtractExecutableMember(
                source,
                "internal sealed class Fixture",
                "public void Target()");

            Assert.DoesNotContain("RequiredCall();", target);
            Assert.Contains("ActualCall();", target);
        }

        [Fact]
        public void SourceExtractor_InertOverloadCannotSatisfyTargetOverloadContract()
        {
            var source = @"
internal sealed class Fixture
{
    public void Target(int value)
    {
        RequiredCall();
    }

    public void Target(string value)
    {
        ActualCall();
    }
}";

            var target = ExtractExecutableMember(
                source,
                "internal sealed class Fixture",
                "public void Target(string value)");

            Assert.DoesNotContain("RequiredCall();", target);
            Assert.Contains("ActualCall();", target);
        }

        [Fact]
        public void SourceExtractor_SiblingTypeCannotSatisfyTargetTypeContract()
        {
            var source = @"
internal sealed class SiblingFixture
{
    public void Target(string value)
    {
        RequiredCall();
    }
}

internal sealed class Fixture
{
    public void Target(string value)
    {
        ActualCall();
    }
}";

            var target = ExtractExecutableMember(
                source,
                "internal sealed class Fixture",
                "public void Target(string value)");

            Assert.DoesNotContain("RequiredCall();", target);
            Assert.Contains("ActualCall();", target);
        }

        [Fact]
        public void SourceExtractor_DuplicateMatchingDeclarationsFailClosed()
        {
            var source = @"
internal sealed class Fixture
{
    public void Target(string value)
    {
        FirstCall();
    }

    public void Target(string value)
    {
        SecondCall();
    }
}";

            Assert.Throws<InvalidOperationException>(() =>
                ExtractExecutableMember(
                    source,
                    "internal sealed class Fixture",
                    "public void Target(string value)"));
        }

        [Fact]
        public void SourceContracts_HaveNoLegacyPrefixExtractor()
        {
            var source = Read(
                "src/RookBim.Tests/RookBimModuleSourceTests.cs");

            AssertNoLegacySourceMatchingIdentifiers(source);
        }

        [Fact]
        public void SourceIdentifierAudit_RejectsWhitespaceSeparatedLegacyDeclarationsAndReferences()
        {
            var declaration = @"
internal sealed class Fixture
{
    private static string ExtractMethod
    /* layout */
    (
        string source)
    {
        return source;
    }
}";
            var reference = @"
internal sealed class Fixture
{

    public void Target()
    {
        var reference = FindIgnoringWhitespace;
    }
}";

            Assert.ThrowsAny<Exception>(() =>
                AssertNoLegacySourceMatchingIdentifiers(declaration));
            Assert.ThrowsAny<Exception>(() =>
                AssertNoLegacySourceMatchingIdentifiers(reference));
        }

        [Fact]
        public void SourceIdentifierAudit_IgnoresLegacyNamesInCommentsAndLiterals()
        {
            var source = @"
internal sealed class Fixture
{
    // ExtractMethod (source)
    /* FindIgnoringWhitespace */
    public void Target()
    {
        var call = ""ExtractMethod (source)"";
        var reference = @""FindIgnoringWhitespace"";
        var longerNames = ExtractMethodology + FindIgnoringWhitespaceSuffix;
    }
}";

            AssertNoLegacySourceMatchingIdentifiers(source);
        }

        [Theory]
        [InlineData("var value = $\"{ExtractMethod (source)}\";")]
        [InlineData("var value = $@\"{FindIgnoringWhitespace}\";")]
        [InlineData("var value = @$\"{FindIgnoringWhitespace}\";")]
        [InlineData("var value = $\"\"\"{ExtractMethod(source)}\"\"\";")]
        [InlineData("var value = $$\"\"\"{{FindIgnoringWhitespace}}\"\"\";")]
        public void SourceIdentifierAudit_RejectsLegacyNamesInInterpolatedExpressions(
            string source)
        {
            Assert.ThrowsAny<Exception>(() =>
                AssertNoLegacySourceMatchingIdentifiers(source));
        }

        [Fact]
        public void SourceIdentifierAudit_IgnoresLegacyNamesInInterpolatedLiteralText()
        {
            var source =
                "var ordinary = $\"ExtractMethod {actual}\";\n" +
                "var verbatim = $@\"FindIgnoringWhitespace {actual}\";\n" +
                "var raw = $\"\"\"ExtractMethod FindIgnoringWhitespace {actual}\"\"\";";

            AssertNoLegacySourceMatchingIdentifiers(source);
        }

        [Fact]
        public void SourceContractAudit_DistinguishesWholeSourcePositivesFromNegativesAndLiterals()
        {
            var source = @"
Assert.Contains(
    ""required"",
    runtime);
Assert.DoesNotContain(""forbidden"", runtime);
var decoy = ""Assert.Contains(\""required\"", runtime);"";
Assert.Contains(""required"", member);";

            Assert.ThrowsAny<Exception>(() =>
                AssertNoWholeSourcePositiveContains(source, "runtime"));
            AssertNoWholeSourcePositiveContains(source, "dispatcher");

            var moduleSource = "Assert.Contains(\"required\", module);";
            Assert.ThrowsAny<Exception>(() =>
                AssertNoWholeSourcePositiveContains(moduleSource, "module"));
        }

        [Theory]
        [InlineData("Assert.Contains(\"required\", (runtime));")]
        [InlineData("Assert.Contains(\"required\", NormalizeLineEndings(runtime));")]
        public void SourceContractAudit_RejectsWrappedWholeSourceActualArguments(
            string source)
        {
            Assert.ThrowsAny<Exception>(() =>
                AssertNoWholeSourcePositiveContains(source, "runtime"));
        }

        [Theory]
        [InlineData(
            "var alias = runtime;\n" +
            "Assert.Contains(\"required\", alias);")]
        [InlineData(
            "var first = (runtime);\n" +
            "var alias = first;\n" +
            "Assert.Contains(\"required\", NormalizeLineEndings((alias)));")]
        [InlineData(
            "var alias = (NormalizeLineEndings(runtime));\n" +
            "Assert.Contains(\"required\", alias);")]
        public void SourceContractAudit_RejectsDirectWholeSourceAliasChains(
            string source)
        {
            Assert.ThrowsAny<Exception>(() =>
                AssertNoWholeSourcePositiveContains(source, "runtime"));
        }

        [Theory]
        [InlineData(
            "var sourceText = Read(\"src/RookBim/Revit/RevitRookBimRuntime.cs\");\n" +
            "Assert.Contains(\"required\", sourceText);")]
        [InlineData(
            "var sourceText = Read(\"src/RookBim/Revit/RevitRookBimRuntime.cs\");\n" +
            "var alias = (sourceText);\n" +
            "Assert.Contains(\"required\", NormalizeLineEndings((alias)));")]
        [InlineData(
            "var sourceText = (Read(\"src/RookBim/Revit/RevitRookBimRuntime.cs\"));\n" +
            "Assert.Contains(\"required\", sourceText);")]
        public void SourceContractAudit_RejectsRenamedProductionSourceReads(
            string source)
        {
            Assert.ThrowsAny<Exception>(() =>
                AssertNoWholeSourcePositiveContains(source));
        }

        [Fact]
        public void SourceContractAudit_IgnoresAliasAndReadOriginsInCommentsAndLiterals()
        {
            var source =
                "var literal = \"var sourceText = Read(" +
                "\\\"src/RookBim/Revit/RevitRookBimRuntime.cs\\\");\";\n" +
                "// var alias = runtime;\n" +
                "var interpolation = $\"var alias = runtime; {member}\";\n" +
                "Assert.Contains(\"required\", member);";

            AssertNoWholeSourcePositiveContains(source, "runtime");
        }

        [Fact]
        public void SourceContracts_Task8PositivesBindExactMembers()
        {
            var source = Read(
                "src/RookBim.Tests/RookBimModuleSourceTests.cs");

            AssertNoWholeSourcePositiveContains(
                ExtractSourceMember(
                    source,
                    "public class RookBimModuleSourceTests",
                    "public void RookBimModuleActivate_InstallsRevitRuntimeFromOptionalAssembly()"),
                "module");
            AssertNoWholeSourcePositiveContains(
                ExtractSourceMember(
                    source,
                    "public class RookBimModuleSourceTests",
                    "public void RevitTask7_UsesRhinoInsideHostContextDispatcherWithoutTransactions()"),
                "dispatcher");
            AssertNoWholeSourcePositiveContains(
                ExtractSourceMember(
                    source,
                    "public class RookBimModuleSourceTests",
                    "public void RevitTask7_DispatchDoesNotMaskFaultedTasksWithAggregateException()"),
                "runtime");
            AssertNoWholeSourcePositiveContains(
                ExtractSourceMember(
                    source,
                    "public class RookBimModuleSourceTests",
                    "public void RevitTask7_StatusDispatchFailureKeepsRookBimRuntime()"),
                "runtime");
        }

        [Fact]
        public void SourceContracts_Task9PresetDiagnosticsBindExactExecutableMembers()
        {
            var source = Read(
                "src/RookBim.Tests/RookBimExportPresetSourceTests.cs");

            AssertNoWholeSourceAssertions(
                ExtractSourceMember(
                    source,
                    "public class RookBimExportPresetSourceTests",
                    "public void PresetResolver_ThreadsTheRequestDiagnosticContextThroughEveryCategoryQuery()"));
            AssertNoWholeSourceAssertions(
                ExtractSourceMember(
                    source,
                    "public class RookBimExportPresetSourceTests",
                    "public void Runtime_WiresExportPresetThroughResolverAndExportTimeout()"));
        }

        [Fact]
        public void SourceContracts_ActiveDocumentResultDoesNotSearchWholeRuntime()
        {
            var source = Read(
                "src/RookBim.Tests/RookBimModuleSourceTests.cs");
            var contract = ExtractExecutableMember(
                source,
                "public class RookBimModuleSourceTests",
                "public void RevitTask7_ActiveDocumentResultUsesViewPropertyForCamelCaseContract()");

            Assert.DoesNotContain(", runtime);", contract);
        }

        [Fact]
        public void SourceContracts_DispatchTimeoutDoesNotSearchWholeSourceFiles()
        {
            var source = Read(
                "src/RookBim.Tests/RookBimModuleSourceTests.cs");
            var contract = ExtractExecutableMember(
                source,
                "public class RookBimModuleSourceTests",
                "public void RevitTask7_DispatchTimeoutAbandonsPendingWork()");

            Assert.DoesNotContain(", dispatcher);", contract);
            Assert.DoesNotContain(", runtime);", contract);
        }

        [Fact]
        public void SourceContracts_SelectionWiringDoesNotUsePrefixExtraction()
        {
            var source = Read(
                "src/RookBim.Tests/RookBimModuleSourceTests.cs");
            var contract = ExtractExecutableMember(
                source,
                "public class RookBimModuleSourceTests",
                "public void RevitTask10_RuntimeWiresSelectionThroughDispatcher()");

            Assert.DoesNotContain("ExtractMethod(", contract);
        }

        [Fact]
        public void SourceContracts_ElementWiringDoesNotUsePrefixExtraction()
        {
            var source = Read(
                "src/RookBim.Tests/RookBimModuleSourceTests.cs");
            var contract = ExtractExecutableMember(
                source,
                "public class RookBimModuleSourceTests",
                "public void RevitTask9_RuntimeWiresElementInfoAndParametersThroughDispatcher()");

            Assert.DoesNotContain("ExtractMethod(", contract);
        }

        [Fact]
        public void RookBimProject_TargetsNet48AndNet8AndReferencesRevitApisWithoutCopyingRuntimeDlls()
        {
            var project = LoadProject("src/RookBim/RookBim.csproj");
            var rookProject = LoadProject("src/Rook/Rook.csproj");
            var text = Read("src/RookBim/RookBim.csproj");

            Assert.Equal("net48;net8.0-windows", ValueOf(project, "TargetFrameworks"));
            Assert.Equal("x64", ValueOf(project, "PlatformTarget"));
            Assert.Equal("enable", ValueOf(project, "Nullable"));
            Assert.Equal("latest", ValueOf(project, "LangVersion"));
            Assert.Equal(ValueOf(rookProject, "Version"), ValueOf(project, "Version"));
            Assert.Equal("RookBIM", ValueOf(project, "Title"));
            Assert.DoesNotContain("EnableDynamicLoading", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("RhinoInside.Revit", text, StringComparison.OrdinalIgnoreCase);

            var projectReference = project.Descendants("ProjectReference").Single();
            Assert.Equal("../Rook/Rook.csproj", NormalizeProjectPath(AttributeValue(projectReference, "Include")));
            Assert.Equal("false", ValueOf(projectReference, "Private"));
            Assert.Contains(
                rookProject.Descendants("InternalsVisibleTo"),
                element => string.Equals(AttributeValue(element, "Include"), "RookBim.Tests", StringComparison.Ordinal));

            AssertRevitReference(project, "RevitAPI", "$(RevitInstallDir)");
            AssertRevitReference(project, "RevitAPIUI", "$(RevitInstallDir)");
            AssertRevitReference(project, "RevitAPI", "$(RevitNet8InstallDir)");
            AssertRevitReference(project, "RevitAPIUI", "$(RevitNet8InstallDir)");
            AssertCompileTimeNuGetReference(project, "Nice3point.Revit.Api.RevitAPI", "2025.4.60");
            AssertCompileTimeNuGetReference(project, "Nice3point.Revit.Api.RevitAPIUI", "2025.4.60");
        }

        [Fact]
        public void RookProject_DoesNotReferenceRookBimProjectOrRevitApi()
        {
            var text = Read("src/Rook/Rook.csproj");
            var project = XDocument.Parse(text);
            var sourceFiles = Directory
                .GetFiles(Path.Combine(RepoRoot, "src", "Rook"), "*.cs", SearchOption.AllDirectories)
                .Where(path =>
                {
                    var normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
                    return normalized.IndexOf(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) < 0
                        && normalized.IndexOf(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) < 0;
                })
                .ToArray();
            var source = string.Join(Environment.NewLine, sourceFiles.Select(File.ReadAllText));

            Assert.DoesNotContain("RookBim.csproj", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<Reference Include=\"Autodesk.Revit", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<Reference Include=\"RevitAPI", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(
                project.Descendants("ProjectReference"),
                reference => AttributeValue(reference, "Include").IndexOf("RookBim", StringComparison.OrdinalIgnoreCase) >= 0);
            Assert.DoesNotContain("using Autodesk.", source, StringComparison.Ordinal);
            Assert.DoesNotContain("Autodesk.Revit.", source, StringComparison.Ordinal);
            Assert.DoesNotContain("Type.GetType(\"RhinoInside.Revit", source, StringComparison.Ordinal);
            Assert.DoesNotContain("Assembly.Load(\"RhinoInside.Revit", source, StringComparison.Ordinal);
        }

        [Fact]
        public void RookSolution_DoesNotIncludeOptionalRookBimProjects()
        {
            var text = Read("Rook.sln");

            Assert.DoesNotContain("RookBim.csproj", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("RookBim.Tests.csproj", text, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void RookBimModuleActivate_InstallsRevitRuntimeFromOptionalAssembly()
        {
            var module = Read("src/RookBim/RookBimModule.cs");
            var activate = ExtractExecutableMember(
                module,
                ModuleType,
                "public static void Activate()");
            var activateSource = ExtractSourceMember(
                module,
                ModuleType,
                "public static void Activate()");
            var installRevit = ExtractExecutableMember(
                module,
                ModuleType,
                "private static void InstallRevitRuntime()");
            var installRevitSource = ExtractSourceMember(
                module,
                ModuleType,
                "private static void InstallRevitRuntime()");

            Assert.Equal(2, CountOccurrences(activate, "IsLoaded("));
            Assert.Contains("IsLoaded(\"RevitAPIUI\")", activateSource);
            Assert.Contains("IsLoaded(\"RhinoInside.Revit\")", activateSource);
            Assert.Contains("new RookBimUnavailableRuntime", activate);
            Assert.Contains("\"not_rhino_inside\"", activateSource);
            Assert.Contains("InstallRevitRuntime();", activate);
            Assert.Matches(
                @"\[MethodImpl\(MethodImplOptions\.NoInlining\)\]\s*private static void InstallRevitRuntime\(\)",
                module);
            Assert.Contains("RookBimRuntimeRegistry.Install", installRevit);
            Assert.Contains("new RevitRookBimRuntime()", installRevit);
            Assert.Contains("\"RookBim.dll\"", activateSource);
            Assert.Contains("\"RookBim.dll\"", installRevitSource);
        }

        [Fact]
        public void RookBimModuleActivate_RegistersModuleMetadataBeforeAnyLoadCheck()
        {
            var module = Read("src/RookBim/RookBimModule.cs");
            var activate = ExtractExecutableMember(
                module,
                ModuleType,
                "public static void Activate()");

            Assert.Equal(
                RemoveWhitespace(
                    "BimDiagnostics.RegisterModuleMetadata(typeof(RookBimModule).Assembly);"),
                RemoveWhitespace(FirstExecutableStatement(activate)));
            Assert.DoesNotContain("InitializeFromEnvironment", activate);
            Assert.DoesNotContain("GetEnvironmentVariable", activate);
        }

        [Fact]
        public void RevitDispatcher_CarriesExplicitContextThroughQueuedWorkItem()
        {
            var dispatcher = Read("src/RookBim/Revit/RevitApiDispatcher.cs");
            var invoke = ExtractExecutableMember(
                dispatcher,
                DispatcherType,
                "public Task<T> Invoke<T>(BimDiagnosticContext diagnostics, Func<UIApplication, T> work)");
            var invokeAbandonable = ExtractExecutableMember(
                dispatcher,
                DispatcherType,
                "internal RevitApiDispatch<T> InvokeAbandonable<T>(BimDiagnosticContext diagnostics, Func<UIApplication, T> work)");
            var workItemConstructor = ExtractExecutableMember(
                dispatcher,
                WorkItemType,
                "public RevitApiWorkItem(BimDiagnosticContext diagnostics, Func<UIApplication, T> work)");
            var execute = ExtractExecutableMember(
                dispatcher,
                WorkItemType,
                "public void Execute()");

            Assert.Contains("InvokeAbandonable(diagnostics, work).Task", invoke);
            Assert.Contains("new RevitApiWorkItem<T>(diagnostics, work)", invokeAbandonable);
            Assert.Contains("this.diagnostics = diagnostics", workItemConstructor);
            Assert.Contains("this.work = work", workItemConstructor);
            Assert.Contains("BimDiagnosticStage.RevitDispatchExecute", execute);
            Assert.Contains("work(ActiveUIApplication())", execute);
            Assert.Contains("BimDiagnostics.ObserveException(", execute);
            Assert.True(
                execute.IndexOf("BimDiagnosticOutcome.Start", StringComparison.Ordinal) <
                execute.IndexOf("work(ActiveUIApplication())", StringComparison.Ordinal));
            Assert.True(
                execute.IndexOf("work(ActiveUIApplication())", StringComparison.Ordinal) <
                execute.IndexOf("BimDiagnosticOutcome.Success", StringComparison.Ordinal));

            var executableDispatcher = ExecutableCode(dispatcher);
            Assert.DoesNotContain("AsyncLocal", executableDispatcher);
            Assert.DoesNotContain("[ThreadStatic]", executableDispatcher);
            Assert.DoesNotContain("ThreadLocal", executableDispatcher);
            Assert.DoesNotContain("CurrentCorrelation", executableDispatcher);
            Assert.DoesNotContain("CurrentDiagnostics", executableDispatcher);
            Assert.DoesNotContain("CurrentContext", executableDispatcher);
            Assert.DoesNotContain("GlobalCorrelation", executableDispatcher);
        }

        [Fact]
        public void RevitDispatcher_ObservesEnqueueAtTheExistingBoundaries()
        {
            var dispatcher = Read("src/RookBim/Revit/RevitApiDispatcher.cs");
            var invoke = ExtractExecutableMember(
                dispatcher,
                DispatcherType,
                "internal RevitApiDispatch<T> InvokeAbandonable<T>(BimDiagnosticContext diagnostics, Func<UIApplication, T> work)");

            var startIndex = invoke.IndexOf("BimDiagnosticOutcome.Start", StringComparison.Ordinal);
            var enqueueIndex = invoke.IndexOf("EnqueueIdlingAction", StringComparison.Ordinal);
            var successIndex = invoke.IndexOf("BimDiagnosticOutcome.Success", StringComparison.Ordinal);
            var catchIndex = invoke.IndexOf("catch (Exception ex)", StringComparison.Ordinal);
            var failureIndex = invoke.IndexOf("BimDiagnostics.ObserveException(", StringComparison.Ordinal);
            var completionIndex = invoke.IndexOf("item.TrySetException(ex);", StringComparison.Ordinal);

            Assert.Contains("BimDiagnosticStage.RevitDispatchEnqueue", invoke);
            Assert.True(startIndex >= 0 && enqueueIndex > startIndex);
            Assert.True(successIndex > enqueueIndex && catchIndex > successIndex);
            Assert.True(failureIndex > catchIndex && completionIndex > failureIndex);
        }

        [Fact]
        public void RevitTask7_UsesRhinoInsideHostContextDispatcherWithoutTransactions()
        {
            var dispatcher = Read("src/RookBim/Revit/RevitApiDispatcher.cs");
            var revitTypeName = ExtractSourceDirectMember(
                dispatcher,
                DispatcherType,
                "private const string RevitTypeName = \"RhinoInside.Revit.Revit\";");
            var invokeAbandonable = ExtractExecutableMember(
                dispatcher,
                DispatcherType,
                "internal RevitApiDispatch<T> InvokeAbandonable<T>(BimDiagnosticContext diagnostics, Func<UIApplication, T> work)");
            var enqueue = ExtractExecutableMember(
                dispatcher,
                DispatcherType,
                "private static void EnqueueIdlingAction(Action action)");
            var activeApplication = ExtractExecutableMember(
                dispatcher,
                DispatcherType,
                "private static UIApplication ActiveUIApplication()");
            var resolveType = ExtractExecutableMember(
                dispatcher,
                DispatcherType,
                "private static Type ResolveRhinoInsideType(string typeName)");
            var completion = ExtractExecutableDirectMember(
                dispatcher,
                WorkItemType,
                "private readonly TaskCompletionSource<T> completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);");
            var revitFiles = Directory
                .GetFiles(Path.Combine(RepoRoot, "src", "RookBim", "Revit"), "*.cs")
                .Select(File.ReadAllText);
            var combined = string.Join(Environment.NewLine, revitFiles);

            Assert.Equal(
                "private const string RevitTypeName = \"RhinoInside.Revit.Revit\";",
                revitTypeName.Trim());
            Assert.Contains("EnqueueIdlingAction(new Action(item.Execute))", invokeAbandonable);
            Assert.Contains("ResolveRhinoInsideType(RevitTypeName)", enqueue);
            Assert.Contains("ResolveRhinoInsideType(RevitTypeName)", activeApplication);
            Assert.Contains("Type.GetType", resolveType);
            Assert.Contains("AppDomain.CurrentDomain", resolveType);
            Assert.Contains("TargetInvocationException", enqueue);
            Assert.Contains("TargetInvocationException", activeApplication);
            Assert.Equal(
                RemoveWhitespace(
                    "private readonly TaskCompletionSource<T> completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);"),
                RemoveWhitespace(completion));
            Assert.DoesNotContain("Task.Run", dispatcher);
            Assert.DoesNotContain("ExternalEvent.Create", dispatcher);
            Assert.DoesNotContain("IExternalEventHandler", dispatcher);
            Assert.DoesNotContain("Transaction", dispatcher);
            Assert.NotEmpty(combined);
            RookBimRunTransactionSourceTests.AssertRevitWritesStayInTransactionService();
        }

        [Fact]
        public void RevitTask7_ActiveDocumentResultUsesViewPropertyForCamelCaseContract()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var activeDocument = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse ActiveDocument(BimDiagnosticContext diagnostics)");
            var viewProperty = ExtractExecutableDirectMember(
                runtime,
                "private sealed class ActiveDocumentResult",
                "public BimViewIdentity? View { get; set; }");

            Assert.Contains(
                "View = SerializeActiveView(uidoc, diagnostics)",
                activeDocument);
            Assert.Equal(
                RemoveWhitespace("public BimViewIdentity? View { get; set; }"),
                RemoveWhitespace(viewProperty));
            Assert.DoesNotContain(
                "ActiveView = SerializeActiveView(uidoc)",
                activeDocument);
            Assert.DoesNotContain(
                "public BimViewIdentity? ActiveView { get; set; }",
                ExecutableCode(runtime));
        }

        [Fact]
        public void RevitRuntime_UsesOnlyActiveGraphicalViewForViewResolution()
        {
            var runtime = NormalizeLineEndings(
                Read("src/RookBim/Revit/RevitRookBimRuntime.cs"));
            var resolve = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "private static View? ResolveActiveGraphicalView(UIDocument uidoc, BimQueryScope scope, BimDiagnosticContext diagnostics)");

            Assert.Contains("uidoc.ActiveGraphicalView", resolve);
            Assert.DoesNotContain("uidoc.ActiveView", ExecutableCode(runtime));
            Assert.DoesNotContain("document.ActiveView", ExecutableCode(runtime));
        }

        [Fact]
        public void RevitRuntime_ActiveViewProbeHasDisabledFastPathAndNoDocumentScopeViewRead()
        {
            var runtime = NormalizeLineEndings(
                Read("src/RookBim/Revit/RevitRookBimRuntime.cs"));
            var resolve = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "private static View? ResolveActiveGraphicalView(UIDocument uidoc, BimQueryScope scope, BimDiagnosticContext diagnostics)");

            var documentReturnIndex = resolve.IndexOf(
                "if (scope != BimQueryScope.ActiveView)", StringComparison.Ordinal);
            var viewReadIndex = resolve.IndexOf("uidoc.ActiveGraphicalView", StringComparison.Ordinal);

            Assert.True(documentReturnIndex >= 0 && viewReadIndex > documentReturnIndex);
            Assert.Contains("return null;", resolve);
            Assert.Contains("return diagnostics.Enabled", resolve);
            Assert.Contains("BimDiagnosticProbe.Production(", resolve);
            Assert.Contains("BimDiagnosticStage.RevitViewActiveGraphical", resolve);
            Assert.Contains("() => uidoc.ActiveGraphicalView", resolve);
            Assert.Contains(": uidoc.ActiveGraphicalView;", resolve);
            Assert.Contains("BimDiagnosticDetailCode.NoActiveView", resolve);
            Assert.Equal(2, CountOccurrences(resolve, "uidoc.ActiveGraphicalView"));
            Assert.Equal(1, CountOccurrences(resolve, "() => uidoc.ActiveGraphicalView"));
            Assert.DoesNotContain("uidoc.ActiveView", resolve);
            Assert.DoesNotContain("document.ActiveView", resolve);
        }

        [Fact]
        public void RevitRuntime_ResolvesGraphicalViewOnlyWhenTheOperationRequiresIt()
        {
            var runtime = NormalizeLineEndings(
                Read("src/RookBim/Revit/RevitRookBimRuntime.cs"));
            var queryElements = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse QueryElements(BimDiagnosticContext diagnostics, BimQueryElementsRequest request)");
            var exportPreset = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse ExportPreset(BimDiagnosticContext diagnostics, BimExportPresetRequest request)");
            var exportElements = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse ExportElements(BimDiagnosticContext diagnostics, BimExportElementsRequest request)");
            var resolveView = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "private static View? ResolveActiveGraphicalView(UIDocument uidoc, BimQueryScope scope, BimDiagnosticContext diagnostics)");

            var scopeGateIndex = resolveView.IndexOf(
                "scope != BimQueryScope.ActiveView",
                StringComparison.Ordinal);
            var noViewIndex = resolveView.IndexOf(
                "return null;",
                scopeGateIndex,
                StringComparison.Ordinal);
            var activeViewIndex = resolveView.IndexOf("uidoc.ActiveGraphicalView", StringComparison.Ordinal);
            Assert.True(
                scopeGateIndex >= 0 &&
                noViewIndex > scopeGateIndex &&
                activeViewIndex > noViewIndex);

            Assert.Contains(
                "effectiveRequest.EffectiveScope, diagnostics",
                queryElements);
            Assert.Contains(
                "request.EffectiveScope, diagnostics",
                exportPreset);
            Assert.Contains(
                "request.Selector!.EffectiveScope, diagnostics",
                exportElements);

            Assert.Contains("ResolveActiveGraphicalView", exportPreset);
            Assert.Contains("presetResolver.Resolve", exportPreset);
            Assert.Contains("BimErrorCode.ExportFailed", exportPreset);
            Assert.Contains("ResolveActiveGraphicalView", exportElements);
            Assert.Contains("export.Export(", exportElements);
            Assert.Contains("BimErrorCode.ExportFailed", exportElements);
        }

        [Fact]
        public void RevitRuntime_QueryElementsNormalizesNullBeforeResolvingViewScope()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var queryElements = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse QueryElements(BimDiagnosticContext diagnostics, BimQueryElementsRequest request)");

            var defaultIndex = queryElements.IndexOf(
                "var effectiveRequest = request ?? new BimQueryElementsRequest();",
                StringComparison.Ordinal);
            var viewIndex = queryElements.IndexOf(
                "effectiveRequest.EffectiveScope, diagnostics",
                StringComparison.Ordinal);
            var queryIndex = queryElements.IndexOf(
                "query.Execute(",
                StringComparison.Ordinal);

            Assert.True(defaultIndex >= 0 && defaultIndex < viewIndex && viewIndex < queryIndex);
        }

        [Fact]
        public void RevitRuntime_ActiveDocumentSerializesItsViewInsideTheOperationBoundary()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var activeDocument = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse ActiveDocument(BimDiagnosticContext diagnostics)");

            Assert.Contains("return ExecuteInDocumentContext", activeDocument);
            Assert.Contains("View = SerializeActiveView(uidoc, diagnostics)", activeDocument);
        }

        [Fact]
        public void RevitTask7_DispatchTimeoutAbandonsPendingWork()
        {
            var dispatcher = Read("src/RookBim/Revit/RevitApiDispatcher.cs");
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var invokeAbandonable = ExtractExecutableMember(
                dispatcher,
                DispatcherType,
                "internal RevitApiDispatch<T> InvokeAbandonable<T>(BimDiagnosticContext diagnostics, Func<UIApplication, T> work)");
            var abandon = ExtractExecutableMember(
                dispatcher,
                "internal sealed class RevitApiDispatch<T>",
                "public bool Abandon()");
            var execute = ExtractExecutableMember(
                dispatcher,
                WorkItemType,
                "public void Execute()");
            var tryAbandon = ExtractExecutableMember(
                dispatcher,
                WorkItemType,
                "public bool TryAbandon()");
            var dispatchWithTimeout = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "private T DispatchWithTimeout<T>(BimDiagnosticContext diagnostics, Func<UIApplication, T> work, TimeSpan timeout)");

            Assert.Contains(
                "var dispatch = dispatcher.InvokeAbandonable(capturedDiagnostics, work);",
                dispatchWithTimeout);
            Assert.Contains("new RevitApiWorkItem<T>(diagnostics, work)", invokeAbandonable);
            Assert.Contains("item.TryAbandon", invokeAbandonable);
            Assert.Contains("return abandon();", abandon);
            Assert.Contains("CompareExchange(ref state, Running, Pending)", execute);
            Assert.Contains("CompareExchange(ref state, Abandoned, Pending)", tryAbandon);
            Assert.Contains("completion.TrySetCanceled();", tryAbandon);
            // The queue has its own deadline; only work that was still queued is abandoned.
            Assert.Contains("if (first < 0 && dispatch.Abandon())", dispatchWithTimeout);
            Assert.Contains("throw new RevitDispatchTimeoutException(false, pickup);", dispatchWithTimeout);
            Assert.Contains("throw new RevitDispatchTimeoutException(true, timeout);", dispatchWithTimeout);
            Assert.DoesNotContain("throw new TimeoutException(", dispatchWithTimeout);
            Assert.DoesNotContain("ExternalEvent", ExecutableCode(runtime));
        }

        [Fact]
        public void RevitTask7_DispatchDoesNotMaskFaultedTasksWithAggregateException()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var dispatch = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "private T Dispatch<T>(BimDiagnosticContext diagnostics, Func<UIApplication, T> work)");
            var describeException = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "private static string DescribeDispatchException(Exception ex)");

            Assert.DoesNotContain(".Wait(DispatchTimeout)", dispatch);
            Assert.Contains("Task.WaitAny", dispatch);
            Assert.Contains("dispatch.Task.GetAwaiter().GetResult();", dispatch);
            Assert.Contains("AggregateException", describeException);
            Assert.Contains("aggregate.Flatten()", describeException);
        }

        [Fact]
        public void RevitTask7_StatusDispatchFailureKeepsRookBimRuntime()
        {
            var runtime = NormalizeLineEndings(Read("src/RookBim/Revit/RevitRookBimRuntime.cs"));
            var status = ExtractSourceMember(
                runtime,
                RuntimeType,
                "public BimStatusResponse Status(BimDiagnosticContext diagnostics)");

            Assert.Contains(
                "catch (Exception ex)\n" +
                "            {\n" +
                "                return new BimStatusResponse\n" +
                "                {\n" +
                "                    Available = false,\n" +
                "                    Runtime = \"rookbim\",\n" +
                "                    ErrorCode = \"not_rhino_inside\",\n" +
                    "                    Message = $\"RookBIM could not enter the Revit API context: {DescribeDispatchException(ex)}\",\n" +
                "                    Host = \"unknown\",\n" +
                "                    Module = ModuleName\n" +
                "                };\n" +
                "            }",
                status);
            Assert.DoesNotContain("Runtime = \"unavailable\"", status);
        }

        [Fact]
        public void RevitTask10_RuntimeWiresSelectionThroughDispatcher()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var selectionField = ExtractExecutableDirectMember(
                runtime,
                RuntimeType,
                "private readonly RevitSelectionService selection;");
            var constructor = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "internal RevitRookBimRuntime(RevitApiDispatcher dispatcher)");
            var select = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse SelectElements(BimDiagnosticContext diagnostics, BimSelectElementsRequest request)");
            var clear = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse ClearSelection(BimDiagnosticContext diagnostics)");

            Assert.Equal(
                RemoveWhitespace("private readonly RevitSelectionService selection;"),
                RemoveWhitespace(selectionField));
            Assert.Contains("this.selection = new RevitSelectionService();", constructor);
            Assert.Contains("return ExecuteInDocumentContext", select);
            Assert.Contains("return ExecuteInDocumentContext", clear);
            Assert.Contains("selection.Select(uidoc, evidence, request, diagnostics)", select);
            Assert.Contains("selection.Clear(uidoc, evidence)", clear);
            Assert.DoesNotContain("LaterToolUnavailable", select);
            Assert.DoesNotContain("LaterToolUnavailable", clear);
        }

        [Fact]
        public void RevitCategoryResolver_UsesLiveDocumentCategoryTableAsAuthority()
        {
            var resolver = Read("src/RookBim/Revit/RevitCategoryResolver.cs");
            var liveCategories = ExtractExecutableMember(
                resolver,
                CategoryResolverType,
                "private static LiveCategoryTable LiveCategories(Document document, BimDiagnosticContext diagnostics)");

            Assert.Contains("BimDiagnosticEnumerator.ForEach<Category>", liveCategories);
            Assert.Contains("TryBuildCategoryEntry", liveCategories);
            Assert.Contains("SkippedCount", liveCategories);
            Assert.Contains("DegradedCount", liveCategories);
            Assert.Contains("BimCategoryResolution", resolver);
            Assert.Contains("BimCategoryResolutionStrategy.BuiltInExact", resolver);
            Assert.Contains("BimCategoryResolutionStrategy.CategoryIdExact", resolver);
            Assert.Contains("BimCategoryResolutionStrategy.DocumentDisplayNameExact", resolver);
            Assert.Contains("BimCategoryResolutionStrategy.DocumentDisplayNameNormalized", resolver);
            Assert.Contains("BimCategoryResolutionStrategy.BuiltInTolerant", resolver);
            Assert.Contains("BimCategoryResolutionStrategy.CuratedAlias", resolver);
            Assert.Contains("MaxSuggestions = 5", resolver);
            Assert.Contains("BimCategoryResolutionStatus.Ambiguous", resolver);
            Assert.Contains("Queryable = entry.Summary.Id.HasValue", resolver);
            Assert.Contains("TrimTrailingPluralS(entry.NormalizedName), singularInput", resolver);
            Assert.Contains("private static int SuggestionRank(", resolver);
            Assert.Contains("private static int EditDistance(", resolver);
            Assert.Contains("OrderBy(candidate => candidate.Rank)", resolver);
            Assert.Contains("TryGetBuiltInCategory", resolver);
            Assert.Contains("SafeCategoryId", resolver);
            Assert.Contains("SafeCategoryName", resolver);
            Assert.Contains("SafeCategoryType", resolver);
            Assert.Contains("catch (Autodesk.Revit.Exceptions.InternalException)", resolver);
            Assert.Contains("catch (Autodesk.Revit.Exceptions.InvalidOperationException)", resolver);
            Assert.Contains("Diagnostics", resolver);
            Assert.Contains("RecordSkip", liveCategories);
            Assert.Contains("RecordDegradation", liveCategories);
            Assert.Contains("SafeBuiltInCategory", resolver);
            Assert.Contains("ResolveBuiltIn(document, builtIn)", resolver);
            Assert.DoesNotContain("BuiltInsByCategoryId", resolver);
            Assert.DoesNotContain("SafeCategoryParent", resolver);
            Assert.DoesNotContain(".Where(entry => string.IsNullOrEmpty(normalizedInput)", resolver);
            Assert.DoesNotContain("knowledge", resolver, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void RevitCategoryResolver_ProbesCategoryMapAndDelegatesAllTraversal()
        {
            var resolver = NormalizeLineEndings(
                Read("src/RookBim/Revit/RevitCategoryResolver.cs"));
            var liveCategories = ExtractExecutableMember(
                resolver,
                CategoryResolverType,
                "private static LiveCategoryTable LiveCategories(Document document, BimDiagnosticContext diagnostics)");

            Assert.Contains("var settings = diagnostics.Enabled", liveCategories);
            Assert.Contains("BimDiagnosticStage.RevitCategoriesSettings", liveCategories);
            Assert.Contains("() => document.Settings", liveCategories);
            Assert.Contains(": document.Settings;", liveCategories);
            Assert.Equal(2, CountOccurrences(liveCategories, "document.Settings"));
            Assert.Equal(1, CountOccurrences(liveCategories, "() => document.Settings"));

            Assert.Contains("var categoryMap = diagnostics.Enabled", liveCategories);
            Assert.Contains("BimDiagnosticStage.RevitCategoriesCollection", liveCategories);
            Assert.Contains("() => settings.Categories", liveCategories);
            Assert.Contains(": settings.Categories;", liveCategories);
            Assert.Equal(2, CountOccurrences(liveCategories, "settings.Categories"));
            Assert.Equal(1, CountOccurrences(liveCategories, "() => settings.Categories"));
            Assert.Equal(2, CountOccurrences(liveCategories, "BimDiagnosticFields.None"));

            Assert.Contains(
                "BimDiagnosticEnumerator.ForEach<Category>(",
                liveCategories);
            Assert.Contains("diagnostics,", liveCategories);
            Assert.Contains("categoryMap,", liveCategories);
            Assert.Contains("(category, itemIndex) =>", liveCategories);
            Assert.Contains(
                "TryBuildCategoryEntry(category, diagnostics, itemIndex, out var entry)",
                liveCategories);
            Assert.DoesNotContain("foreach", liveCategories);
            Assert.DoesNotContain("GetEnumerator", liveCategories);
            Assert.DoesNotContain("MoveNext", liveCategories);
            Assert.DoesNotContain("Dispose", liveCategories);
            Assert.DoesNotContain("finally", liveCategories);
            Assert.DoesNotContain("catch", liveCategories);
        }

        [Fact]
        public void RevitCategoryResolver_IsolatesEachCategoryPropertyWithOnlyTheItemIndex()
        {
            var resolver = NormalizeLineEndings(
                Read("src/RookBim/Revit/RevitCategoryResolver.cs"));
            var buildEntry = ExtractExecutableMember(
                resolver,
                CategoryResolverType,
                "private static bool TryBuildCategoryEntry(Category category, BimDiagnosticContext diagnostics, long itemIndex, out CategoryEntry entry)");
            var safeId = ExtractExecutableMember(
                resolver,
                CategoryResolverType,
                "private static int? SafeCategoryId(Category category, BimDiagnosticContext diagnostics, long itemIndex)");
            var safeName = ExtractExecutableMember(
                resolver,
                CategoryResolverType,
                "private static string? SafeCategoryName(Category category, BimDiagnosticContext diagnostics, long itemIndex)");
            var safeBuiltIn = ExtractExecutableMember(
                resolver,
                CategoryResolverType,
                "private static string? SafeBuiltInCategory(Category category, BimDiagnosticContext diagnostics, long itemIndex)");
            var safeType = ExtractExecutableMember(
                resolver,
                CategoryResolverType,
                "private static string? SafeCategoryType(Category category, BimDiagnosticContext diagnostics, long itemIndex)");

            Assert.Contains("SafeCategoryId(category, diagnostics, itemIndex)", buildEntry);
            Assert.Contains("SafeCategoryName(category, diagnostics, itemIndex)", buildEntry);
            Assert.Contains("SafeBuiltInCategory(category, diagnostics, itemIndex)", buildEntry);
            Assert.Contains("SafeCategoryType(category, diagnostics, itemIndex)", buildEntry);

            AssertCategoryPropertyProbe(
                safeId,
                "BimDiagnosticStage.RevitCategoryId",
                "() => ToInt32OrNull(category.Id)",
                "ToInt32OrNull(category.Id)");
            AssertCategoryPropertyProbe(
                safeName,
                "BimDiagnosticStage.RevitCategoryName",
                "() => category.Name",
                "category.Name");
            AssertCategoryPropertyProbe(
                safeBuiltIn,
                "BimDiagnosticStage.RevitCategoryBuiltIn",
                "() => category.BuiltInCategory",
                "category.BuiltInCategory");
            AssertCategoryPropertyProbe(
                safeType,
                "BimDiagnosticStage.RevitCategoryType",
                "() => category.CategoryType.ToString()",
                "category.CategoryType.ToString()");
        }

        [Fact]
        public void RevitCategoryResolver_TreatsInvalidBuiltInAsUnavailable()
        {
            var resolver = Read("src/RookBim/Revit/RevitCategoryResolver.cs");
            var safeBuiltIn = ExtractExecutableMember(
                resolver,
                "internal sealed class RevitCategoryResolver",
                "private static string? SafeBuiltInCategory(Category category, BimDiagnosticContext diagnostics, long itemIndex)");

            Assert.Contains("builtIn == BuiltInCategory.INVALID", safeBuiltIn);
            Assert.Contains("return null;", safeBuiltIn);
        }

        [Fact]
        public void RevitCategoryResolver_CatchesRevitInvalidOperationDuringExplicitBuiltInLookup()
        {
            var resolver = Read("src/RookBim/Revit/RevitCategoryResolver.cs");
            var tryGetBuiltIn = ExtractExecutableMember(
                resolver,
                "internal sealed class RevitCategoryResolver",
                "private static bool TryGetBuiltInCategory(Document document, BuiltInCategory builtIn, out Category category)");

            Assert.Contains("catch (Autodesk.Revit.Exceptions.InvalidOperationException)", tryGetBuiltIn);
        }

        [Fact]
        public void RevitRuntime_WiresListCategoriesThroughDispatcher()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var categoriesField = ExtractExecutableDirectMember(
                runtime,
                RuntimeType,
                "private readonly RevitCategoryResolver categories;");
            var constructor = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "internal RevitRookBimRuntime(RevitApiDispatcher dispatcher)");
            var listCategories = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse ListCategories(BimDiagnosticContext diagnostics)");
            var documentContext = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "private BimApiResponse ExecuteInDocumentContext(BimDiagnosticContext diagnostics, string operation, Func<UIDocument, Document, RevitDocumentIdentityEvidence, BimApiResponse> work, TimeSpan? timeout = null, BimTransactionCall? transactionCall = null)");

            Assert.Equal(
                RemoveWhitespace("private readonly RevitCategoryResolver categories;"),
                RemoveWhitespace(categoriesField));
            Assert.Contains("this.categories = new RevitCategoryResolver();", constructor);
            Assert.Contains("return ExecuteInDocumentContext", listCategories);
            Assert.Contains("AcquireActiveUiDocument(uiapp, diagnostics)", documentContext);
            Assert.Contains("BimErrorCode.NoActiveDocument", documentContext);
            AssertSingleInvocationArguments(
                listCategories,
                "categories.List",
                "document",
                "evidence",
                "diagnostics");
            Assert.DoesNotContain("BimErrorCode.NotRhinoInside", listCategories);
            Assert.Contains("BimErrorCode.InternalError", documentContext);
        }

        [Fact]
        public void RevitRuntime_WiresDocumentCatalogAndSpatialSerializationThroughDispatcher()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var catalogOp = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse DocumentCatalog(BimDiagnosticContext diagnostics, BimDocumentCatalogRequest request)");
            var activeDocOp = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse ActiveDocument(BimDiagnosticContext diagnostics)");
            var elementInfoOp = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "private static object BuildElementInfo(Document document, RevitDocumentIdentityEvidence evidence, Element element)");

            Assert.Contains("return ExecuteInDocumentContext", catalogOp);
            Assert.Contains("catalog.Execute(", catalogOp);
            Assert.DoesNotContain("BimErrorCode.NotRhinoInside", catalogOp);
            Assert.Contains("RevitDocumentSpatialSerializer.SerializeCoordinates(document)", activeDocOp);
            Assert.Contains("RevitDocumentSpatialSerializer.SerializeUnits(document)", activeDocOp);
            Assert.Contains("RevitDocumentSpatialSerializer.ExtractIfcGuid(element)", elementInfoOp);
            Assert.Contains("RevitDocumentSpatialSerializer.SerializeBoundingBoxMeters(element)", elementInfoOp);
            Assert.Contains("RevitDocumentSpatialSerializer.SerializeLocationPointMeters(element)", elementInfoOp);
            Assert.Contains("RevitDocumentSpatialSerializer.SerializeLocationCurveMeters(element)", elementInfoOp);
        }

        [Fact]
        public void RevitQueryService_UsesCategoryResolverAndReturnsResolutionEvidence()
        {
            var service = Read("src/RookBim/Revit/RevitQueryService.cs");
            var query = ExtractExecutableMember(
                service,
                "internal sealed class RevitQueryService",
                "public RevitQueryExecutionResult Execute(Document document, View? activeView, BimQueryElementsRequest request, RevitDocumentIdentityEvidence evidence, BimDiagnosticContext diagnostics)");

            Assert.Contains("private readonly RevitCategoryResolver categories", service);
            AssertSingleInvocationArguments(
                query,
                "categories.Resolve",
                "document",
                "categoryName",
                "evidence",
                "diagnostics");
            Assert.Contains("BimErrorCode.AmbiguousCategory", query);
            Assert.Contains("BimErrorCode.CategoryNotQueryable", query);
            Assert.Contains("Data = new { resolution = resolution }", service);
            Assert.Contains("CategoryResolution = categoryResolution", service);
            Assert.Contains("TryResolvedCategoryFilter", service);
            Assert.Contains("new ElementCategoryFilter(new ElementId((long)id.Value))", service);
            Assert.Contains("collector.WherePasses(categoryFilter);", query);
            Assert.DoesNotContain("ResolveBuiltInCategory", service);
        }

        [Fact]
        public void RevitTask9_RuntimeWiresElementInfoAndParametersThroughDispatcher()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var elementInfo = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse ElementInfo(BimDiagnosticContext diagnostics, BimElementRequest request)");
            var elementParameters = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse ElementParameters(BimDiagnosticContext diagnostics, BimElementRequest request)");

            Assert.Contains("return ExecuteInDocumentContext", elementInfo);
            Assert.Contains("return ExecuteInDocumentContext", elementParameters);
            Assert.Contains("ResolveElementOrFailure(", elementInfo);
            Assert.Contains("ResolveElementOrFailure(", elementParameters);
            Assert.Contains("evidence", elementInfo);
            Assert.Contains("evidence", elementParameters);
            Assert.Contains("BuildElementInfo(document, evidence, resolved.Element!)", elementInfo);
            Assert.Contains("RevitParameterSerializer.Serialize(resolved.Element!)", elementParameters);
            Assert.DoesNotContain("LaterToolUnavailable", elementInfo);
            Assert.DoesNotContain("LaterToolUnavailable", elementParameters);
        }

        [Fact]
        public void RevitTask9_ParameterSerializerReturnsStorageAndValueEvidence()
        {
            var serializer = Read("src/RookBim/Revit/RevitParameterSerializer.cs");

            Assert.Contains("internal static class RevitParameterSerializer", serializer);
            Assert.Contains("public static IReadOnlyList<object> Serialize(Element element)", serializer);
            Assert.Contains("SerializeParameters(result, element, \"instance\")", serializer);
            Assert.Contains("SerializeParameters(result, type, \"type\")", serializer);
            Assert.Contains("source = source", serializer);
            Assert.Contains("ownerElementId = ToInt32OrNull(owner.Id)", serializer);
            Assert.Contains("ownerUniqueId = NullIfWhiteSpace(owner.UniqueId)", serializer);
            Assert.Contains("name = definition?.Name ?? string.Empty", serializer);
            Assert.Contains("storageType = parameter.StorageType.ToString()", serializer);
            Assert.Contains("displayValue = DisplayValue(parameter)", serializer);
            Assert.Contains("rawValue = RawValue(parameter)", serializer);
            Assert.Contains("isReadOnly = parameter.IsReadOnly", serializer);
            Assert.Contains("builtIn = TryBuiltInName(parameter)", serializer);
            Assert.Contains("guid = TryGuid(parameter)", serializer);
            Assert.Contains("canCompareNumeric = false", serializer);
            Assert.Contains("StorageType.String", serializer);
            Assert.Contains("StorageType.Integer", serializer);
            Assert.Contains("StorageType.Double", serializer);
            Assert.Contains("StorageType.ElementId", serializer);
            Assert.Contains("parameter.Definition as InternalDefinition", serializer);
        }

        [Fact]
        public void RevitTask8_RuntimeWiresOnlyQueryElementsThroughDispatcher()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var queryField = ExtractExecutableDirectMember(
                runtime,
                RuntimeType,
                "private readonly RevitQueryService query;");
            var constructor = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "internal RevitRookBimRuntime(RevitApiDispatcher dispatcher)");
            var queryElements = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimApiResponse QueryElements(BimDiagnosticContext diagnostics, BimQueryElementsRequest request)");
            var documentContext = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "private BimApiResponse ExecuteInDocumentContext(BimDiagnosticContext diagnostics, string operation, Func<UIDocument, Document, RevitDocumentIdentityEvidence, BimApiResponse> work, TimeSpan? timeout = null, BimTransactionCall? transactionCall = null)");

            Assert.Equal(
                RemoveWhitespace("private readonly RevitQueryService query;"),
                RemoveWhitespace(queryField));
            Assert.Contains("this.query = new RevitQueryService();", constructor);
            Assert.Contains("return ExecuteInDocumentContext", queryElements);
            Assert.Contains("AcquireActiveUiDocument(uiapp, diagnostics)", documentContext);
            Assert.Contains("BimErrorCode.NoActiveDocument", documentContext);
            AssertSingleInvocationArguments(
                queryElements,
                "query.Execute",
                "document",
                "view",
                "effectiveRequest",
                "evidence",
                "diagnostics");
            Assert.DoesNotContain("LaterToolUnavailable", queryElements);
        }

        [Fact]
        public void RevitTask8_QueryServiceUsesBoundedCollectorsAndEffectiveFilters()
        {
            var service = Read("src/RookBim/Revit/RevitQueryService.cs");
            var query = ExtractExecutableMember(
                service,
                "internal sealed class RevitQueryService",
                "public RevitQueryExecutionResult Execute(Document document, View? activeView, BimQueryElementsRequest request, RevitDocumentIdentityEvidence evidence, BimDiagnosticContext diagnostics)");
            var validationIndex = query.IndexOf("var validation = request.Validate();", StringComparison.Ordinal);
            var collectorIndex = query.IndexOf("new FilteredElementCollector", StringComparison.Ordinal);

            Assert.True(validationIndex >= 0);
            Assert.True(collectorIndex > validationIndex);
            Assert.Contains("request.EffectiveScope == BimQueryScope.ActiveView && activeView == null", query);
            Assert.Contains("BimErrorCode.NoActiveView", query);
            Assert.Contains("new FilteredElementCollector(document, activeView!.Id)", query);
            Assert.Contains("catch (Autodesk.Revit.Exceptions.ArgumentException)", query);
            Assert.Contains("catch (ArgumentException)", query);
            Assert.Contains("new FilteredElementCollector(document)", query);
            Assert.Contains("collector.WhereElementIsNotElementType();", query);
            Assert.Contains("collector.WherePasses(categoryFilter);", query);
            Assert.Contains("var filters = request.EffectiveFilters;", query);
            Assert.DoesNotContain("request.Filters", service);
        }

        [Fact]
        public void RevitTask8_QueryServicePreflightsAmbiguousParametersAcrossCandidateSet()
        {
            var service = Read("src/RookBim/Revit/RevitQueryService.cs");
            var query = ExtractExecutableMember(
                service,
                "internal sealed class RevitQueryService",
                "public RevitQueryExecutionResult Execute(Document document, View? activeView, BimQueryElementsRequest request, RevitDocumentIdentityEvidence evidence, BimDiagnosticContext diagnostics)");
            var preflightIndex = query.IndexOf("PreflightFilterParameterAmbiguity(document, candidates, filters)", StringComparison.Ordinal);
            var filterIndex = query.IndexOf("MatchesAllFilters(element, document, filters, missingCounts)", StringComparison.Ordinal);

            Assert.True(preflightIndex >= 0);
            Assert.True(filterIndex > preflightIndex);
            Assert.Contains("private static BimApiResponse? PreflightFilterParameterAmbiguity(", service);
            Assert.Contains("ICollection<Element> candidates", service);
            Assert.Contains("foreach (var element in candidates)", service);
            Assert.Contains("GetElementAndTypeParameters(document, element)", service);
            Assert.Contains("parameter.Definition as InternalDefinition", service);
            Assert.Contains("BimErrorCode.AmbiguousParameter", service);
            Assert.Contains("error = \"ambiguous_parameter\"", service);
            Assert.Contains("candidates = identities.Values.ToList()", service);
        }

        [Fact]
        public void RevitTask8_QueryServiceCapsUnfilteredCollectionBeforeFullMaterialization()
        {
            var service = Read("src/RookBim/Revit/RevitQueryService.cs");
            var query = ExtractExecutableMember(
                service,
                "internal sealed class RevitQueryService",
                "public RevitQueryExecutionResult Execute(Document document, View? activeView, BimQueryElementsRequest request, RevitDocumentIdentityEvidence evidence, BimDiagnosticContext diagnostics)");
            var collect = ExtractExecutableMember(
                service,
                "internal sealed class RevitQueryService",
                "private static CappedElementCollection CollectUnfilteredResults(FilteredElementCollector collector, int limit)");

            Assert.Contains("if (filters.Count == 0)", query);
            Assert.Contains("CollectUnfilteredResults(collector, request.EffectiveLimit)", query);
            Assert.Contains("return Success(", query);
            Assert.Contains("limit + 1", service);
            Assert.Contains("break;", collect);
        }

        [Fact]
        public void RevitTask8_QueryServiceAcceptsDisplayNamePluralCategories()
        {
            var service = Read("src/RookBim/Revit/RevitQueryService.cs");
            var query = ExtractExecutableMember(
                service,
                QueryServiceType,
                "public RevitQueryExecutionResult Execute(Document document, View? activeView, BimQueryElementsRequest request, RevitDocumentIdentityEvidence evidence, BimDiagnosticContext diagnostics)");

            AssertSingleInvocationArguments(
                query,
                "categories.Resolve",
                "document",
                "categoryName",
                "evidence",
                "diagnostics");
            Assert.DoesNotContain("NormalizeCategoryCandidate", service);
            Assert.DoesNotContain("TrimTrailingPluralS", service);
            Assert.DoesNotContain("ResolveBuiltInCategory", service);
        }

        [Fact]
        public void RevitTask10_DoesNotStartWritesGraphicsOrTemporaryViewIsolation()
        {
            var revitDirectory = Path.Combine(RepoRoot, "src", "RookBim", "Revit");
            var revitFiles = Directory.GetFiles(revitDirectory, "*.cs");
            var combined = string.Join(Environment.NewLine, revitFiles.Select(File.ReadAllText));

            Assert.DoesNotContain("ParameterFilterElement", combined);
            Assert.DoesNotContain("OverrideGraphicSettings", combined);
            Assert.DoesNotContain("TemporaryView", combined);
            // Writes are allowed in exactly one file since run_transaction exists.
            RookBimRunTransactionSourceTests.AssertRevitWritesStayInTransactionService();
        }

        [Fact]
        public void RookBimProject_CopiesBuiltModuleToExistingRookRuntimeDirectoryOnly()
        {
            var text = Read("src/RookBim/RookBim.csproj");

            Assert.Contains("CopyRookBimToRookRuntime", text);
            Assert.Contains("AfterTargets=\"Build\"", text);
            Assert.Contains("'$(TargetFramework)' != ''", text);
            Assert.Contains("../Rook/bin/$(Configuration)/net48", NormalizeProjectPath(text));
            Assert.Contains("../Rook/bin/$(Configuration)/net8.0", NormalizeProjectPath(text));
            Assert.Contains("Exists('$(RookRuntimeDir)')", text);
            Assert.Contains("$(TargetPath)", text);
            Assert.Contains("$(TargetDir)$(TargetName).pdb", text);
        }

        [Fact]
        public void RookProject_OptionallyIncludesAlreadyBuiltRookBimArtifacts()
        {
            var text = Read("src/Rook/Rook.csproj");

            Assert.Contains("../RookBim/bin/$(Configuration)/net48/RookBim.dll", NormalizeProjectPath(text));
            Assert.Contains("../RookBim/bin/$(Configuration)/net48/RookBim.pdb", NormalizeProjectPath(text));
            Assert.Contains("../RookBim/bin/$(Configuration)/net8.0-windows/RookBim.dll", NormalizeProjectPath(text));
            Assert.Contains("../RookBim/bin/$(Configuration)/net8.0-windows/RookBim.pdb", NormalizeProjectPath(text));
            Assert.Contains("'$(TargetFramework)' == 'net48' And Exists('../RookBim/bin/$(Configuration)/net48/RookBim.dll')", NormalizeProjectPath(text));
            Assert.Contains("'$(TargetFramework)' == 'net8.0' And Exists('../RookBim/bin/$(Configuration)/net8.0-windows/RookBim.dll')", NormalizeProjectPath(text));
            Assert.DoesNotContain("$(TargetFramework)/RookBim", NormalizeProjectPath(text));
            Assert.Contains("<Link>RookBim.dll</Link>", text);
            Assert.Contains("<Link>RookBim.pdb</Link>", text);
            Assert.Contains("<CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>", text);
        }

        [Fact]
        public void RevitIdentityCutover_HasOneAuthoritativeResolverAndNoObsoleteIdentityPath()
        {
            var revitDirectory = Path.Combine(RepoRoot, "src", "RookBim", "Revit");
            var productionFiles = Directory.GetFiles(revitDirectory, "*.cs", SearchOption.TopDirectoryOnly);
            var centralGuidOwners = productionFiles
                .Where(path => ExecutableIdentifierTokens(File.ReadAllText(path))
                    .Contains("WorksharingCentralGUID", StringComparer.Ordinal))
                .Select(Path.GetFileName)
                .ToArray();

            Assert.Equal(new[] { "RevitDocumentIdentityResolver.cs" }, centralGuidOwners);
            foreach (var path in productionFiles)
            {
                var tokens = ExecutableIdentifierTokens(File.ReadAllText(path));
                Assert.DoesNotContain("WorksharingProjectGUID", tokens);
                Assert.DoesNotContain("CloudModelGUID", tokens);
                Assert.DoesNotContain("DocumentMatches", tokens);
                Assert.DoesNotContain("GetWorksharingCentralGUID", tokens);
                Assert.DoesNotContain("RevitIdentitySerializer", tokens);
            }

            Assert.False(File.Exists(Path.Combine(revitDirectory, "RevitIdentitySerializer.cs")));
            var viewSerializer = ExecutableIdentifierTokens(
                Read("src/RookBim/Revit/RevitViewIdentitySerializer.cs"));
            Assert.DoesNotContain("CreationGUID", viewSerializer);
            Assert.DoesNotContain("WorksharingCentralGUID", viewSerializer);
            Assert.DoesNotContain("PathName", viewSerializer);

            var policy = ExecutableIdentifierTokens(
                Read("src/Rook/Bim/BimDocumentIdentityPolicy.cs"));
            Assert.DoesNotContain("Autodesk", policy);
            Assert.DoesNotContain("BimDiagnostic", policy);

            var contracts = ExecutableIdentifierTokens(Read("src/Rook/Bim/BimContracts.cs"));
            Assert.DoesNotContain("Evidence", contracts);
            Assert.DoesNotContain("Claim", contracts);
        }

        [Fact]
        public void RevitIdentityResolver_CapturesClosedReadsOnceAndKeepsRevitConcernsInTheAdapter()
        {
            var source = Read("src/RookBim/Revit/RevitDocumentIdentityResolver.cs");
            var capture = ExtractExecutableMember(
                source,
                "internal static class RevitDocumentIdentityResolver",
                "internal static RevitDocumentIdentityEvidence Capture(Document document, BimDiagnosticContext diagnostics)");
            var central = ExtractExecutableMember(
                source,
                "internal static class RevitDocumentIdentityResolver",
                "private static BimDocumentIdentityPolicy.ReadResult<BimDocumentIdentityPolicy.CentralPath> ReadCentralModelPath(Document document, BimDiagnosticContext diagnostics)");
            var serverGuid = ExtractExecutableMember(
                source,
                "internal static class RevitDocumentIdentityResolver",
                "private static BimDocumentIdentityPolicy.ReadResult<Guid> ReadServerCentralGuid(Document document, BimDiagnosticContext diagnostics)");
            var expected = ExtractExecutableMember(
                source,
                "internal static class RevitDocumentIdentityResolver",
                "private static bool IsExpectedIdentityException(Exception exception)");

            Assert.Equal(1, CountOccurrences(capture, "document.Title"));
            Assert.Equal(1, CountOccurrences(capture, "document.PathName"));
            Assert.Equal(1, CountOccurrences(capture, "document.IsDetached"));
            Assert.Equal(1, CountOccurrences(capture, "document.IsWorkshared"));
            Assert.Equal(1, CountOccurrences(capture, "document.IsModelInCloud"));
            Assert.Equal(1, CountOccurrences(capture, "document.IsFamilyDocument"));
            Assert.Contains("BimDocumentIdentityPolicy.Readers", capture);
            Assert.Contains("BimDocumentIdentityPolicy.Capture", capture);

            Assert.Equal(1, CountOccurrences(central, "document.GetWorksharingCentralModelPath"));
            Assert.Equal(1, CountOccurrences(central, "modelPath.Empty"));
            Assert.Equal(1, CountOccurrences(central, "modelPath.CloudPath"));
            Assert.Equal(1, CountOccurrences(central, "modelPath.ServerPath"));
            Assert.Equal(1, CountOccurrences(central, "ModelPathUtils.ConvertModelPathToUserVisiblePath"));
            Assert.True(
                central.IndexOf("modelPath.CloudPath", StringComparison.Ordinal) <
                central.IndexOf("modelPath.ServerPath", StringComparison.Ordinal));
            Assert.True(
                central.IndexOf("modelPath.ServerPath", StringComparison.Ordinal) <
                central.IndexOf("ModelPathUtils.ConvertModelPathToUserVisiblePath", StringComparison.Ordinal));

            Assert.Contains("document.WorksharingCentralGUID", serverGuid);
            Assert.Contains("InapplicableDataException", expected);
            Assert.Contains("InvalidOperationException", expected);
            Assert.Contains("InternalException", expected);
            Assert.Contains("InvalidObjectException", expected);
            Assert.Contains("ArgumentException", expected);
            Assert.Contains("ArgumentNullException", expected);
        }

        [Fact]
        public void RevitIdentityResolver_CachedReadsFeedPolicyAndProjectionWhileHostReadersStayDeferred()
        {
            var source = Read("src/RookBim/Revit/RevitDocumentIdentityResolver.cs");

            AssertIdentityCaptureFlow(source);
        }

        [Fact]
        public void RevitIdentityResolver_StructuralGuardRejectsEagerReadersAndWrongPathProjection()
        {
            var source = Read("src/RookBim/Revit/RevitDocumentIdentityResolver.cs");
            var capture = ExtractExecutableMember(
                source,
                "internal static class RevitDocumentIdentityResolver",
                "internal static RevitDocumentIdentityEvidence Capture(Document document, BimDiagnosticContext diagnostics)");
            var eagerServer = InsertBeforeFinalClosingBrace(
                capture,
                "ReadServerCentralGuid(document, diagnostics);");
            var eagerCentral = InsertBeforeFinalClosingBrace(
                capture,
                "ReadCentralModelPath(document, diagnostics);");
            var eagerCentralCallback = InsertBeforeFinalClosingBrace(
                capture,
                "ReadCentralPath();");
            var eagerServerCallback = InsertBeforeFinalClosingBrace(
                capture,
                "ReadServerGuid();");
            var wrongProjection = ReplaceSingle(
                capture,
                "path.Value",
                "title.Value");
            var wrongPolicyPath = ReplaceSingle(
                capture,
                "() => path",
                "() => title");
            var wrongFamilyProjection = ReplaceSingle(
                capture,
                "family.HasValue && family.Value.Available && family.Value.Value",
                "workshared.HasValue && workshared.Value.Available && workshared.Value.Value");

            Assert.ThrowsAny<Exception>(() => AssertIdentityCaptureMember(eagerServer));
            Assert.ThrowsAny<Exception>(() => AssertIdentityCaptureMember(eagerCentral));
            Assert.ThrowsAny<Exception>(() => AssertIdentityCaptureMember(eagerCentralCallback));
            Assert.ThrowsAny<Exception>(() => AssertIdentityCaptureMember(eagerServerCallback));
            Assert.ThrowsAny<Exception>(() => AssertIdentityCaptureMember(wrongProjection));
            Assert.ThrowsAny<Exception>(() => AssertIdentityCaptureMember(wrongPolicyPath));
            Assert.ThrowsAny<Exception>(() => AssertIdentityCaptureMember(wrongFamilyProjection));
        }

        [Fact]
        public void RevitIdentityResolver_StructuralGuardIgnoresReaderDecoysInCommentsAndStrings()
        {
            var source = Read("src/RookBim/Revit/RevitDocumentIdentityResolver.cs");
            var capture = ExtractExecutableMember(
                source,
                "internal static class RevitDocumentIdentityResolver",
                "internal static RevitDocumentIdentityEvidence Capture(Document document, BimDiagnosticContext diagnostics)");
            var decoys = InsertBeforeFinalClosingBrace(
                capture,
                "var decoy = \"ReadServerCentralGuid(document, diagnostics) ReadCentralModelPath(document, diagnostics) ReadCentralPath() ReadServerGuid()\";\n" +
                "// ReadServerCentralGuid(document, diagnostics); ReadCentralModelPath(document, diagnostics); ReadCentralPath(); ReadServerGuid();");

            AssertIdentityCaptureMember(decoys);
        }

        [Fact]
        public void RevitDocumentOwnership_UsesOneClosedEqualsHelperAtTenAuditedSites()
        {
            const string helperTarget =
                "RevitDocumentIdentityResolver.IsSameDocument";
            var sources = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["RevitDocumentIdentityResolver.cs"] = Read("src/RookBim/Revit/RevitDocumentIdentityResolver.cs"),
                ["RevitExportService.cs"] = Read("src/RookBim/Revit/RevitExportService.cs"),
                ["RevitPresetResolver.cs"] = Read("src/RookBim/Revit/RevitPresetResolver.cs"),
                ["RevitQueryService.cs"] = Read("src/RookBim/Revit/RevitQueryService.cs"),
                ["RevitSelectionService.cs"] = Read("src/RookBim/Revit/RevitSelectionService.cs"),
            };
            var helper = ExtractExecutableMember(
                sources["RevitDocumentIdentityResolver.cs"],
                "internal static class RevitDocumentIdentityResolver",
                "internal static bool IsSameDocument(Document? left, Document? right)");

            Assert.Equal(
                RemoveWhitespace(
                    "internal static bool IsSameDocument(Document? left, Document? right) " +
                    "{ if (left is null || right is null) { return false; } " +
                    "return left.Equals(right); }"),
                RemoveWhitespace(helper));
            AssertSingleInvocationArguments(helper, "left.Equals", "right");

            AssertInvocationArgumentSets(
                sources["RevitDocumentIdentityResolver.cs"],
                helperTarget,
                new[] { "element.Document", "evidence.Owner" },
                new[] { "byUniqueId.Document", "evidence.Owner" },
                new[] { "byElementId.Document", "evidence.Owner" });
            AssertInvocationArgumentSets(
                sources["RevitExportService.cs"],
                helperTarget,
                new[] { "document", "evidence.Owner" },
                new[] { "element.Document", "evidence.Owner" });
            AssertInvocationArgumentSets(
                sources["RevitPresetResolver.cs"],
                helperTarget,
                new[] { "element.Document", "evidence.Owner" });
            AssertInvocationArgumentSets(
                sources["RevitQueryService.cs"],
                helperTarget,
                new[] { "document", "evidence.Owner" },
                new[] { "element.Document", "evidence.Owner" });
            AssertInvocationArgumentSets(
                sources["RevitSelectionService.cs"],
                helperTarget,
                new[] { "uiDocument.Document", "evidence.Owner" },
                new[] { "uiDocument.Document", "evidence.Owner" });

            Assert.Equal(
                11,
                sources.Values.Sum(source =>
                    ExecutableIdentifierTokens(source).Count(identifier =>
                        string.Equals(
                            identifier,
                            "IsSameDocument",
                            StringComparison.Ordinal))));
            foreach (var source in sources.Values)
            {
                AssertNoInvocation(source, "ReferenceEquals");
            }
        }

        [Fact]
        public void RevitIdentityResolver_ProjectsSnapshotsAndSeparatesPreflightFromLookup()
        {
            var source = Read("src/RookBim/Revit/RevitDocumentIdentityResolver.cs");
            var projectElement = ExtractExecutableMember(
                source,
                "internal static class RevitDocumentIdentityResolver",
                "internal static BimElementIdentity ProjectElement(RevitDocumentIdentityEvidence evidence, Element element)");
            var createClaim = ExtractExecutableMember(
                source,
                "internal static class RevitDocumentIdentityResolver",
                "internal static BimDocumentIdentityPolicy.Claim CreateClaim(BimElementIdentity identity)");
            var preflight = ExtractExecutableMember(
                source,
                "internal static class RevitDocumentIdentityResolver",
                "internal static BimElementResolveResult PreflightBatch(RevitDocumentIdentityEvidence evidence, IReadOnlyList<BimElementIdentity?> identities, BimDiagnosticContext diagnostics)");
            var resolve = ExtractExecutableMember(
                source,
                "internal static class RevitDocumentIdentityResolver",
                "internal static BimElementResolveResult ResolveAfterPreflight(RevitDocumentIdentityEvidence evidence, BimElementIdentity identity)");

            AssertSingleInvocationArguments(
                projectElement,
                "RevitDocumentIdentityResolver.IsSameDocument",
                "element.Document",
                "evidence.Owner");
            Assert.Contains("var identity = evidence.Identity", projectElement);
            Assert.Contains("identity.DocumentKey", projectElement);
            Assert.Contains("identity.DocumentKeySource", projectElement);
            Assert.DoesNotContain("Capture", projectElement);

            Assert.DoesNotContain("Trim", createClaim);
            Assert.DoesNotContain("Normalize", createClaim);
            Assert.Contains("identity.DocumentKey", createClaim);
            Assert.Contains("identity.DocumentKeySource", createClaim);
            Assert.Contains("identity.LinkedElementUniqueId", createClaim);

            Assert.Contains("BimDocumentIdentityPolicy.PreflightBatch", preflight);
            Assert.Contains("DocumentIdentityUnavailable", preflight);
            Assert.Contains("DocumentIdentityInvalid", preflight);
            Assert.Contains("DocumentMismatch", preflight);
            Assert.Contains("LinkedElementUnsupported", preflight);
            Assert.Contains("ElementNotFound", preflight);

            Assert.DoesNotContain("PreflightBatch", resolve);
            Assert.DoesNotContain("Compare", resolve);
            Assert.DoesNotContain("Capture", resolve);
            Assert.Contains("GetElement", resolve);
            Assert.True(
                resolve.IndexOf("identity.UniqueId", StringComparison.Ordinal) <
                resolve.IndexOf("new ElementId", StringComparison.Ordinal));
        }

        [Fact]
        public void RevitIdentityRuntime_CapturesEvidenceAtTheOperationBoundaryAndBatchesBeforeSideEffects()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var selection = Read("src/RookBim/Revit/RevitSelectionService.cs");
            var export = Read("src/RookBim/Revit/RevitExportService.cs");
            var execute = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "private BimApiResponse ExecuteInDocumentContext(BimDiagnosticContext diagnostics, string operation, Func<UIDocument, Document, RevitDocumentIdentityEvidence, BimApiResponse> work, TimeSpan? timeout = null, BimTransactionCall? transactionCall = null)");
            var select = ExtractExecutableMember(
                selection,
                "internal sealed class RevitSelectionService",
                "public BimApiResponse Select(UIDocument uiDocument, RevitDocumentIdentityEvidence evidence, BimSelectElementsRequest? request, BimDiagnosticContext diagnostics)");
            var resolveElements = ExtractExecutableMember(
                export,
                "internal sealed class RevitExportService",
                "private ElementResolution ResolveElements(Document document, View? activeView, BimExportElementsRequest request, RevitDocumentIdentityEvidence evidence, BimDiagnosticContext diagnostics)");

            AssertSingleInvocationArguments(
                execute,
                "RevitDocumentIdentityResolver.Capture",
                "document",
                "diagnostics");
            Assert.Contains("work(uidoc, document, evidence)", execute);

            var selectPreflight = select.IndexOf("PreflightBatch", StringComparison.Ordinal);
            var selectResolve = select.IndexOf("ResolveAfterPreflight", StringComparison.Ordinal);
            var selectSideEffect = select.IndexOf("SetElementIds", StringComparison.Ordinal);
            Assert.True(selectPreflight >= 0 && selectPreflight < selectResolve);
            Assert.True(selectResolve < selectSideEffect);

            var exportPreflight = resolveElements.IndexOf("PreflightBatch", StringComparison.Ordinal);
            var exportResolve = resolveElements.IndexOf("ResolveAfterPreflight", StringComparison.Ordinal);
            Assert.True(exportPreflight >= 0 && exportPreflight < exportResolve);
            Assert.Contains("execution.Elements", resolveElements);
            Assert.DoesNotContain("summary.Identity", resolveElements);
        }

        [Fact]
        public void RevitIdentityRuntime_EveryDocumentOperationPassesTheBoundaryEvidenceWithoutRecapture()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var downstream = Directory
                .GetFiles(Path.Combine(RepoRoot, "src", "RookBim", "Revit"), "*.cs")
                .Where(path => !string.Equals(
                    Path.GetFileName(path),
                    "RevitRookBimRuntime.cs",
                    StringComparison.Ordinal))
                .ToDictionary(Path.GetFileName, File.ReadAllText, StringComparer.Ordinal);

            AssertRuntimeIdentityEvidenceFlow(runtime, downstream);
        }

        [Fact]
        public void RevitIdentityRuntime_EvidenceFlowGuardRejectsWrongEvidenceAndExecutableRecaptureButIgnoresDecoys()
        {
            const string wrongEvidence =
                "return ExecuteInDocumentContext(diagnostics, \"query\", " +
                "(uidoc, document, evidence) => query.Execute(document, view, request, otherEvidence, diagnostics).Response);";
            const string executableRecapture =
                "var copy = RevitDocumentIdentityResolver.Capture(document, diagnostics);";
            const string decoys =
                "var literal = \"RevitDocumentIdentityResolver.Capture(document, diagnostics)\";\n" +
                "// RevitDocumentIdentityResolver.Capture(document, diagnostics);";

            Assert.ThrowsAny<Exception>(() => AssertOperationPassesEvidence(
                wrongEvidence,
                "query.Execute",
                evidenceArgumentIndex: 3));
            Assert.ThrowsAny<Exception>(() => AssertNoInvocation(
                executableRecapture,
                "RevitDocumentIdentityResolver.Capture"));
            AssertNoInvocation(decoys, "RevitDocumentIdentityResolver.Capture");
        }

        [Fact]
        public void RevitIdentityRuntime_ResolverRecaptureGuardRejectsHelperMutationAndIgnoresDecoys()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var resolver = Read("src/RookBim/Revit/RevitDocumentIdentityResolver.cs");
            var projectDocument = ExtractSourceMember(
                resolver,
                "internal static class RevitDocumentIdentityResolver",
                "internal static BimDocumentIdentity ProjectDocument(RevitDocumentIdentityEvidence evidence)");
            var recapturingProjectDocument = InsertBeforeFinalClosingBrace(
                projectDocument,
                "RevitDocumentIdentityResolver.Capture(evidence.Owner, diagnostics);");
            var unqualifiedRecapturingProjectDocument = InsertBeforeFinalClosingBrace(
                projectDocument,
                "Capture(evidence.Owner, diagnostics);");
            var decoyProjectDocument = InsertBeforeFinalClosingBrace(
                projectDocument,
                "var decoy = \"RevitDocumentIdentityResolver.Capture(evidence.Owner, diagnostics) Capture(evidence.Owner, diagnostics)\";\n" +
                "// RevitDocumentIdentityResolver.Capture(evidence.Owner, diagnostics); Capture(evidence.Owner, diagnostics);");
            var recapturingResolver = ReplaceSingle(
                resolver,
                projectDocument,
                recapturingProjectDocument);
            var unqualifiedRecapturingResolver = ReplaceSingle(
                resolver,
                projectDocument,
                unqualifiedRecapturingProjectDocument);
            var decoyResolver = ReplaceSingle(
                resolver,
                projectDocument,
                decoyProjectDocument);
            var downstream = Directory
                .GetFiles(Path.Combine(RepoRoot, "src", "RookBim", "Revit"), "*.cs")
                .Where(path => !string.Equals(
                    Path.GetFileName(path),
                    "RevitRookBimRuntime.cs",
                    StringComparison.Ordinal))
                .ToDictionary(Path.GetFileName, File.ReadAllText, StringComparer.Ordinal);

            downstream["RevitDocumentIdentityResolver.cs"] = recapturingResolver;
            Assert.ThrowsAny<Exception>(() =>
                AssertRuntimeIdentityEvidenceFlow(runtime, downstream));

            downstream["RevitDocumentIdentityResolver.cs"] = unqualifiedRecapturingResolver;
            Assert.ThrowsAny<Exception>(() =>
                AssertRuntimeIdentityEvidenceFlow(runtime, downstream));

            downstream["RevitDocumentIdentityResolver.cs"] = decoyResolver;
            AssertRuntimeIdentityEvidenceFlow(runtime, downstream);
        }

        [Fact]
        public void RookProduction_IsFreeOfAutodeskRevitTypeReferences()
        {
            var sourceFiles = Directory
                .GetFiles(Path.Combine(RepoRoot, "src", "Rook"), "*.cs", SearchOption.AllDirectories)
                .Where(path => path.IndexOf(
                    Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) < 0)
                .Where(path => path.IndexOf(
                    Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) < 0);

            foreach (var path in sourceFiles)
            {
                AssertNoRevitTypeReferences(File.ReadAllText(path), path);
            }
        }

        [Theory]
        [InlineData("internal Element Resolve(Element element) { return element; }")]
        [InlineData("internal Document? Active(Document document) { return document; }")]
        [InlineData("internal IReadOnlyList<ModelPath> Paths(IReadOnlyList<ModelPath> paths) { return paths; }")]
        [InlineData("internal Autodesk.Revit.DB.Element Resolve(Autodesk.Revit.DB.Element element) { return element; }")]
        public void RookProduction_RevitTypeIsolationGuardRejectsBareTypeReferences(string source)
        {
            Assert.ThrowsAny<Exception>(() => AssertNoRevitTypeReferences(source));
        }

        [Fact]
        public void RookProduction_RevitTypeIsolationGuardIgnoresCommentsStringsAndNonTypeIdentifiers()
        {
            const string source =
                "var literal = \"Document document; Element element; ModelPath path;\";\n" +
                "// Document document; Element element; ModelPath path;\n" +
                "var Document = 1; var Element = 2; var ModelPath = 3;";

            AssertNoRevitTypeReferences(source);
        }

        private static void AssertRevitReference(XDocument project, string include, string expectedDirToken)
        {
            var reference = project
                .Descendants("Reference")
                .Single(element =>
                    string.Equals(AttributeValue(element, "Include"), include, StringComparison.OrdinalIgnoreCase) &&
                    ValueOf(element, "HintPath").IndexOf(expectedDirToken, StringComparison.Ordinal) >= 0);

            Assert.Equal("false", ValueOf(reference, "Private"));
        }

        private static void AssertCompileTimeNuGetReference(XDocument project, string packageId, string expectedVersion)
        {
            var reference = project
                .Descendants("PackageReference")
                .Single(element => string.Equals(AttributeValue(element, "Include"), packageId, StringComparison.Ordinal));

            Assert.Equal(expectedVersion, AttributeValue(reference, "Version"));
            Assert.Equal("runtime", AttributeValue(reference, "ExcludeAssets"));
            Assert.Equal("all", AttributeValue(reference, "PrivateAssets"));
        }

        private static XDocument LoadProject(string relativePath)
        {
            return XDocument.Load(Path.Combine(RepoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        }

        private static string Read(string relativePath)
        {
            return File.ReadAllText(Path.Combine(RepoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        }

        private static string ValueOf(XContainer container, string elementName)
        {
            return container.Descendants(elementName).Select(element => element.Value).FirstOrDefault() ?? string.Empty;
        }

        private static string AttributeValue(XElement element, string attributeName)
        {
            return element.Attribute(attributeName)?.Value ?? string.Empty;
        }

        private static string NormalizeProjectPath(string value)
        {
            return value.Replace('\\', '/');
        }

        private static string NormalizeLineEndings(string value)
        {
            return value.Replace("\r\n", "\n");
        }

        private static int CountOccurrences(string source, string value)
        {
            var count = 0;
            var index = 0;
            while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += value.Length;
            }

            return count;
        }

        private static void AssertAcquisitionCounts(
            string source,
            int expectedUiDocument,
            int expectedDocument)
        {
            Assert.Equal(
                expectedUiDocument,
                CountOccurrences(source, "AcquireActiveUiDocument(uiapp, diagnostics)"));
            Assert.Equal(
                expectedDocument,
                CountOccurrences(source, "AcquireDocument(uidoc, diagnostics)"));
        }

        private static void AssertDisabledProductionFastPath(
            string source,
            string enabledExpression,
            string directExpression)
        {
            Assert.Contains("return diagnostics.Enabled", source);
            Assert.Contains("BimDiagnosticProbe.Production(", source);
            Assert.Contains(enabledExpression, source);
            Assert.Contains(": " + directExpression + ";", source);
            Assert.Equal(2, CountOccurrences(source, directExpression));
            Assert.Equal(1, CountOccurrences(source, enabledExpression));
        }

        private static void AssertCategoryPropertyProbe(
            string source,
            string stage,
            string enabledExpression,
            string directExpression)
        {
            var compact = RemoveWhitespace(source);
            var fields = RemoveWhitespace(
                "new BimDiagnosticFields(BimDiagnosticDetailCode.None, itemIndex, " +
                "BimDiagnosticFailureImpact.Production)");

            Assert.Contains("diagnostics.Enabled", source);
            Assert.Contains("BimDiagnosticProbe.Production(", source);
            Assert.Contains(stage, source);
            Assert.Contains(enabledExpression, source);
            Assert.Contains(": " + directExpression + ";", source);
            Assert.Equal(2, CountOccurrences(source, directExpression));
            Assert.Equal(1, CountOccurrences(source, enabledExpression));
            Assert.Equal(1, CountOccurrences(compact, fields));
            Assert.Equal(1, CountOccurrences(compact, "newBimDiagnosticFields("));
            Assert.DoesNotContain("BimDiagnosticFields.None", source);
            Assert.DoesNotContain("Parent", source);
            Assert.Equal(2, CountOccurrences(source, "catch ("));
            Assert.Contains(
                "catch (Autodesk.Revit.Exceptions.InvalidOperationException)",
                source);
            Assert.Contains("catch (InvalidOperationException)", source);
        }

        private static void AssertNoLegacySourceMatchingIdentifiers(string source)
        {
            var identifiers = ExecutableIdentifierTokens(source);
            Assert.DoesNotContain("ExtractMethod", identifiers);
            Assert.DoesNotContain("FindIgnoringWhitespace", identifiers);
        }

        private static IReadOnlyList<string> ExecutableIdentifierTokens(
            string source)
        {
            var identifiers = new List<string>();
            AddIdentifierTokens(ExecutableCode(source), identifiers);
            foreach (var expression in InterpolatedExpressions(source))
            {
                identifiers.AddRange(ExecutableIdentifierTokens(expression));
            }

            return identifiers;
        }

        private static void AddIdentifierTokens(
            string code,
            ICollection<string> identifiers)
        {
            for (var index = 0; index < code.Length;)
            {
                var identifierStart = index;
                if (code[index] == '@' &&
                    index + 1 < code.Length &&
                    IsIdentifierStart(code[index + 1]))
                {
                    identifierStart = ++index;
                }
                else if (!IsIdentifierStart(code[index]))
                {
                    index++;
                    continue;
                }

                index++;
                while (index < code.Length &&
                       IsIdentifierCharacter(code[index]))
                {
                    index++;
                }

                identifiers.Add(code.Substring(
                    identifierStart,
                    index - identifierStart));
            }
        }

        private static IReadOnlyList<string> InterpolatedExpressions(
            string source)
        {
            var expressions = new List<string>();
            var outsideCode = ExecutableCode(source);
            for (var index = 0; index < source.Length;)
            {
                if (outsideCode[index] == '$' &&
                    TryCollectInterpolatedExpressions(
                        source,
                        outsideCode,
                        index,
                        expressions,
                        out var stringEnd))
                {
                    index = stringEnd;
                    continue;
                }

                index++;
            }

            return expressions;
        }

        private static bool TryCollectInterpolatedExpressions(
            string source,
            string outsideCode,
            int dollarStart,
            ICollection<string> expressions,
            out int stringEnd)
        {
            var dollarCount = CountRun(source, dollarStart, '$');
            var quoteIndex = dollarStart + dollarCount;
            var verbatim = false;
            if (quoteIndex < source.Length && source[quoteIndex] == '@')
            {
                verbatim = true;
                quoteIndex++;
            }
            else if (dollarStart > 0 &&
                     source[dollarStart - 1] == '@' &&
                     outsideCode[dollarStart - 1] == '@')
            {
                verbatim = true;
            }

            if (quoteIndex >= source.Length || source[quoteIndex] != '"')
            {
                stringEnd = dollarStart + 1;
                return false;
            }

            var quoteCount = CountRun(source, quoteIndex, '"');
            if (quoteCount >= 3 && !verbatim)
            {
                stringEnd = CollectRawInterpolatedExpressions(
                    source,
                    quoteIndex,
                    quoteCount,
                    dollarCount,
                    expressions);
                return true;
            }

            if (quoteCount != 1 || dollarCount != 1)
            {
                stringEnd = dollarStart + 1;
                return false;
            }

            stringEnd = CollectQuotedInterpolatedExpressions(
                source,
                quoteIndex,
                verbatim,
                expressions);
            return true;
        }

        private static int CollectQuotedInterpolatedExpressions(
            string source,
            int quoteIndex,
            bool verbatim,
            ICollection<string> expressions)
        {
            var index = quoteIndex + 1;
            while (index < source.Length)
            {
                if (source[index] == '"')
                {
                    if (verbatim &&
                        index + 1 < source.Length &&
                        source[index + 1] == '"')
                    {
                        index += 2;
                        continue;
                    }

                    return index + 1;
                }

                if (!verbatim && source[index] == '\\')
                {
                    index = Math.Min(index + 2, source.Length);
                    continue;
                }

                if (source[index] == '{')
                {
                    if (index + 1 < source.Length &&
                        source[index + 1] == '{')
                    {
                        index += 2;
                        continue;
                    }

                    var expressionStart = index + 1;
                    var expressionEnd = FindInterpolationExpressionEnd(
                        source,
                        expressionStart,
                        closingBraceCount: 1);
                    if (expressionEnd < 0)
                    {
                        return source.Length;
                    }

                    expressions.Add(source.Substring(
                        expressionStart,
                        expressionEnd - expressionStart));
                    index = expressionEnd + 1;
                    continue;
                }

                index++;
            }

            return source.Length;
        }

        private static int CollectRawInterpolatedExpressions(
            string source,
            int quoteIndex,
            int quoteCount,
            int dollarCount,
            ICollection<string> expressions)
        {
            var index = quoteIndex + quoteCount;
            while (index < source.Length)
            {
                if (source[index] == '"' &&
                    CountRun(source, index, '"') >= quoteCount)
                {
                    return index + quoteCount;
                }

                if (source[index] == '{' &&
                    CountRun(source, index, '{') >= dollarCount)
                {
                    var expressionStart = index + dollarCount;
                    var expressionEnd = FindInterpolationExpressionEnd(
                        source,
                        expressionStart,
                        dollarCount);
                    if (expressionEnd < 0)
                    {
                        return source.Length;
                    }

                    expressions.Add(source.Substring(
                        expressionStart,
                        expressionEnd - expressionStart));
                    index = expressionEnd + dollarCount;
                    continue;
                }

                index++;
            }

            return source.Length;
        }

        private static int FindInterpolationExpressionEnd(
            string source,
            int expressionStart,
            int closingBraceCount)
        {
            var remainder = source.Substring(expressionStart);
            var code = ExecutableCode(remainder);
            var braces = 0;
            for (var offset = 0; offset < code.Length; offset++)
            {
                if (code[offset] == '{')
                {
                    braces++;
                    continue;
                }

                if (code[offset] != '}')
                {
                    continue;
                }

                if (braces > 0)
                {
                    braces--;
                    continue;
                }

                if (CountRun(code, offset, '}') >= closingBraceCount)
                {
                    return expressionStart + offset;
                }
            }

            return -1;
        }

        private static void AssertNoWholeSourcePositiveContains(
            string source,
            params string[] wholeSourceIdentifiers)
        {
            AssertNoWholeSourceAssertion(
                source,
                "Contains",
                "Positive Assert.Contains",
                wholeSourceIdentifiers);
        }

        private static void AssertNoWholeSourceAssertions(
            string source,
            params string[] wholeSourceIdentifiers)
        {
            AssertNoWholeSourceAssertion(
                source,
                "Contains",
                "Positive Assert.Contains",
                wholeSourceIdentifiers);
            AssertNoWholeSourceAssertion(
                source,
                "DoesNotContain",
                "Negative Assert.DoesNotContain",
                wholeSourceIdentifiers);
        }

        private static void AssertNoWholeSourceAssertion(
            string source,
            string assertionName,
            string description,
            params string[] wholeSourceIdentifiers)
        {
            var lexed = Lex(source);
            var identifiers = new HashSet<string>(
                wholeSourceIdentifiers.Select(NormalizeIdentifier),
                StringComparer.Ordinal);
            AddProductionSourceOrigins(lexed, identifiers);

            foreach (var identifier in identifiers)
            {
                var pattern =
                    @"\bAssert\s*\.\s*" +
                    Regex.Escape(assertionName) +
                    @"\s*\([^;]*" +
                    @"(?<![A-Za-z0-9_])@?" +
                    Regex.Escape(identifier) +
                    @"(?![A-Za-z0-9_])[^;]*\)\s*;";
                Assert.False(
                    Regex.IsMatch(
                        lexed.CodeMask,
                        pattern,
                        RegexOptions.CultureInvariant |
                        RegexOptions.Singleline),
                    description + " references whole-source identifier '" +
                    identifier + "'.");
            }
        }

        private static void AddProductionSourceOrigins(
            LexedSource source,
            ISet<string> identifiers)
        {
            var assignments = Regex.Matches(
                source.CodeMask,
                @"(?<![A-Za-z0-9_])var\s+" +
                @"(?<target>@?[A-Za-z_][A-Za-z0-9_]*)\s*=(?!=)\s*" +
                @"(?<expression>[^;]*);",
                RegexOptions.CultureInvariant);

            foreach (Match assignment in assignments)
            {
                var expression = assignment.Groups["expression"];
                if (IsProductionSourceRead(
                        source.WithoutComments.Substring(
                            expression.Index,
                            expression.Length),
                        expression.Value))
                {
                    identifiers.Add(NormalizeIdentifier(
                        assignment.Groups["target"].Value));
                }
            }

            var addedAlias = true;
            while (addedAlias)
            {
                addedAlias = false;
                foreach (Match assignment in assignments)
                {
                    if (TryGetDirectSourceIdentifier(
                            assignment.Groups["expression"].Value,
                            out var sourceIdentifier) &&
                        identifiers.Contains(sourceIdentifier))
                    {
                        addedAlias |= identifiers.Add(NormalizeIdentifier(
                            assignment.Groups["target"].Value));
                    }
                }
            }
        }

        private static bool IsProductionSourceRead(
            string sourceExpression,
            string codeExpression)
        {
            var expression = StripOuterParentheses(
                RemoveWhitespace(codeExpression));
            const string normalizePrefix = "NormalizeLineEndings(";
            if (expression.StartsWith(
                    normalizePrefix,
                    StringComparison.Ordinal) &&
                expression.EndsWith(")", StringComparison.Ordinal))
            {
                expression = StripOuterParentheses(expression.Substring(
                    normalizePrefix.Length,
                    expression.Length - normalizePrefix.Length - 1));
            }

            if (expression != "Read()")
            {
                return false;
            }

            var paths = Regex.Matches(
                sourceExpression,
                "\"(?<path>[^\"]+)\"",
                RegexOptions.CultureInvariant);
            if (paths.Count != 1)
            {
                return false;
            }

            var path = paths[0]
                .Groups["path"]
                .Value
                .Replace('\\', '/');
            return path.StartsWith(
                    "src/RookBim/",
                    StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryGetDirectSourceIdentifier(
            string codeExpression,
            out string identifier)
        {
            var expression = StripOuterParentheses(
                RemoveWhitespace(codeExpression));
            const string normalizePrefix = "NormalizeLineEndings(";
            if (expression.StartsWith(
                    normalizePrefix,
                    StringComparison.Ordinal) &&
                expression.EndsWith(")", StringComparison.Ordinal))
            {
                expression = StripOuterParentheses(expression.Substring(
                    normalizePrefix.Length,
                    expression.Length - normalizePrefix.Length - 1));
            }

            if (!Regex.IsMatch(
                    expression,
                    @"^@?[A-Za-z_][A-Za-z0-9_]*$",
                    RegexOptions.CultureInvariant))
            {
                identifier = string.Empty;
                return false;
            }

            identifier = NormalizeIdentifier(expression);
            return true;
        }

        private static string StripOuterParentheses(string expression)
        {
            while (expression.Length >= 2 && expression[0] == '(')
            {
                var depth = 0;
                var closingParenthesis = -1;
                for (var index = 0; index < expression.Length; index++)
                {
                    if (expression[index] == '(')
                    {
                        depth++;
                    }
                    else if (expression[index] == ')' && --depth == 0)
                    {
                        closingParenthesis = index;
                        break;
                    }
                }

                if (closingParenthesis != expression.Length - 1)
                {
                    break;
                }

                expression = expression.Substring(
                    1,
                    expression.Length - 2);
            }

            return expression;
        }

        private static string NormalizeIdentifier(string identifier)
        {
            return identifier.Length > 0 && identifier[0] == '@'
                ? identifier.Substring(1)
                : identifier;
        }

        private static string ExtractSourceMember(
            string source,
            string typeDeclaration,
            string memberDeclaration)
        {
            var lexed = Lex(source);
            var type = FindUniqueBlockDeclaration(
                lexed.CodeMask,
                typeDeclaration,
                0,
                lexed.CodeMask.Length,
                containingBodyStart: null);
            var member = FindUniqueBlockDeclaration(
                lexed.CodeMask,
                memberDeclaration,
                type.BodyStart + 1,
                type.BodyEnd,
                type.BodyStart);

            return lexed.WithoutComments.Substring(
                member.DeclarationStart,
                member.BodyEnd - member.DeclarationStart + 1);
        }

        internal static string ExtractExecutableMember(
            string source,
            string typeDeclaration,
            string memberDeclaration)
        {
            var code = Lex(source).CodeMask;
            var type = FindUniqueBlockDeclaration(
                code,
                typeDeclaration,
                0,
                code.Length,
                containingBodyStart: null);
            var member = FindUniqueBlockDeclaration(
                code,
                memberDeclaration,
                type.BodyStart + 1,
                type.BodyEnd,
                type.BodyStart);

            return code.Substring(
                member.DeclarationStart,
                member.BodyEnd - member.DeclarationStart + 1);
        }

        private static string ExtractExecutableDirectMember(
            string source,
            string typeDeclaration,
            string memberDeclaration)
        {
            var code = Lex(source).CodeMask;
            var type = FindUniqueBlockDeclaration(
                code,
                typeDeclaration,
                0,
                code.Length,
                containingBodyStart: null);
            var member = FindUniqueDirectMemberDeclaration(
                code,
                code,
                type,
                memberDeclaration);

            return code.Substring(
                member.Start,
                member.End - member.Start);
        }

        private static string ExtractSourceDirectMember(
            string source,
            string typeDeclaration,
            string memberDeclaration)
        {
            var lexed = Lex(source);
            var type = FindUniqueBlockDeclaration(
                lexed.CodeMask,
                typeDeclaration,
                0,
                lexed.CodeMask.Length,
                containingBodyStart: null);
            var member = FindUniqueDirectMemberDeclaration(
                lexed.CodeMask,
                lexed.WithoutComments,
                type,
                memberDeclaration);

            return lexed.WithoutComments.Substring(
                member.Start,
                member.End - member.Start);
        }

        private static SourceSpan FindUniqueDirectMemberDeclaration(
            string code,
            string declarationSource,
            SourceBlock type,
            string memberDeclaration)
        {
            var significantDeclaration = new string(memberDeclaration
                .Where(character => !char.IsWhiteSpace(character))
                .ToArray());
            if (significantDeclaration.Length == 0)
            {
                throw new ArgumentException(
                    "Declaration must contain a non-whitespace character.",
                    nameof(memberDeclaration));
            }

            var matches = new List<SourceSpan>();
            for (var candidate = type.BodyStart + 1;
                 candidate < type.BodyEnd;
                 candidate++)
            {
                if (char.IsWhiteSpace(declarationSource[candidate]) ||
                    declarationSource[candidate] != significantDeclaration[0] ||
                    HasIdentifierPrefix(
                        declarationSource,
                        candidate,
                        significantDeclaration[0]) ||
                    BraceDepth(code, type.BodyStart + 1, candidate) != 0)
                {
                    continue;
                }

                if (TryMatchIgnoringWhitespace(
                        declarationSource,
                        candidate,
                        type.BodyEnd,
                        significantDeclaration,
                        out var declarationEnd))
                {
                    matches.Add(new SourceSpan(candidate, declarationEnd));
                }
            }

            if (matches.Count != 1)
            {
                throw new InvalidOperationException(
                    "Expected exactly one direct member declaration for '" +
                    memberDeclaration + "' but found " + matches.Count + ".");
            }

            return matches[0];
        }

        private static SourceBlock FindUniqueBlockDeclaration(
            string code,
            string declaration,
            int searchStart,
            int searchEnd,
            int? containingBodyStart)
        {
            var significantDeclaration = new string(declaration
                .Where(character => !char.IsWhiteSpace(character))
                .ToArray());
            if (significantDeclaration.Length == 0)
            {
                throw new ArgumentException(
                    "Declaration must contain a non-whitespace character.",
                    nameof(declaration));
            }

            var matches = new List<SourceBlock>();
            for (var candidate = searchStart; candidate < searchEnd; candidate++)
            {
                if (char.IsWhiteSpace(code[candidate]) ||
                    code[candidate] != significantDeclaration[0] ||
                    HasIdentifierPrefix(code, candidate, significantDeclaration[0]))
                {
                    continue;
                }

                if (!TryMatchIgnoringWhitespace(
                        code,
                        candidate,
                        searchEnd,
                        significantDeclaration,
                        out var declarationEnd))
                {
                    continue;
                }

                var bodyStart = NextNonWhitespace(code, declarationEnd, searchEnd);
                if (bodyStart < 0 || code[bodyStart] != '{')
                {
                    continue;
                }

                if (containingBodyStart.HasValue &&
                    BraceDepth(
                        code,
                        containingBodyStart.Value + 1,
                        candidate) != 0)
                {
                    continue;
                }

                var bodyEnd = FindClosingBrace(code, bodyStart, searchEnd);
                matches.Add(new SourceBlock(candidate, bodyStart, bodyEnd));
            }

            if (matches.Count != 1)
            {
                throw new InvalidOperationException(
                    "Expected exactly one declaration for '" + declaration +
                    "' but found " + matches.Count + ".");
            }

            return matches[0];
        }

        private static bool TryMatchIgnoringWhitespace(
            string source,
            int candidate,
            int searchEnd,
            string significantPattern,
            out int matchEnd)
        {
            var sourceIndex = candidate;
            var patternIndex = 0;
            while (sourceIndex < searchEnd &&
                   patternIndex < significantPattern.Length)
            {
                if (char.IsWhiteSpace(source[sourceIndex]))
                {
                    sourceIndex++;
                    continue;
                }

                if (source[sourceIndex] != significantPattern[patternIndex])
                {
                    matchEnd = -1;
                    return false;
                }

                sourceIndex++;
                patternIndex++;
            }

            matchEnd = sourceIndex;
            return patternIndex == significantPattern.Length;
        }

        private static bool HasIdentifierPrefix(
            string source,
            int candidate,
            char patternStart)
        {
            if (!IsIdentifierCharacter(patternStart))
            {
                return false;
            }

            for (var index = candidate - 1; index >= 0; index--)
            {
                if (char.IsWhiteSpace(source[index]))
                {
                    continue;
                }

                return IsIdentifierCharacter(source[index]);
            }

            return false;
        }

        private static bool IsIdentifierCharacter(char value)
        {
            return char.IsLetterOrDigit(value) || value == '_';
        }

        private static bool IsIdentifierStart(char value)
        {
            return char.IsLetter(value) || value == '_';
        }

        private static int NextNonWhitespace(
            string source,
            int start,
            int searchEnd)
        {
            for (var index = start; index < searchEnd; index++)
            {
                if (!char.IsWhiteSpace(source[index]))
                {
                    return index;
                }
            }

            return -1;
        }

        private static int BraceDepth(
            string source,
            int start,
            int end)
        {
            var depth = 0;
            for (var index = start; index < end; index++)
            {
                if (source[index] == '{')
                {
                    depth++;
                }
                else if (source[index] == '}')
                {
                    depth--;
                }
            }

            return depth;
        }

        private static int FindClosingBrace(
            string source,
            int bodyStart,
            int searchEnd)
        {
            var depth = 0;
            for (var index = bodyStart; index < searchEnd; index++)
            {
                if (source[index] == '{')
                {
                    depth++;
                }
                else if (source[index] == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return index;
                    }
                }
            }

            throw new InvalidOperationException(
                "Brace did not close at index " + bodyStart + ".");
        }

        private static Tuple<string, string> ExtractTryCatchAfter(string source, string precedingText)
        {
            var precedingIndex = source.IndexOf(precedingText, StringComparison.Ordinal);
            if (precedingIndex < 0)
                throw new InvalidOperationException("Preceding text not found: " + precedingText);

            var tryIndex = source.IndexOf("try", precedingIndex + precedingText.Length, StringComparison.Ordinal);
            if (tryIndex < 0)
                throw new InvalidOperationException("Inner try not found after: " + precedingText);

            var tryBodyStart = source.IndexOf('{', tryIndex);
            var tryBodyEnd = FindMatchingBrace(source, tryBodyStart);
            var catchIndex = source.IndexOf("catch", tryBodyEnd + 1, StringComparison.Ordinal);
            if (catchIndex < 0 || !string.IsNullOrWhiteSpace(source.Substring(tryBodyEnd + 1, catchIndex - tryBodyEnd - 1)))
                throw new InvalidOperationException("Paired catch not found after inner try.");

            var catchBodyStart = source.IndexOf('{', catchIndex);
            var catchBodyEnd = FindMatchingBrace(source, catchBodyStart);
            return Tuple.Create(
                source.Substring(tryBodyStart, tryBodyEnd - tryBodyStart + 1),
                source.Substring(catchBodyStart, catchBodyEnd - catchBodyStart + 1));
        }

        private static int FindMatchingBrace(string source, int bodyStart)
        {
            if (bodyStart < 0 || bodyStart >= source.Length || source[bodyStart] != '{')
                throw new InvalidOperationException("Block body not found.");

            var lexed = Lex(source);
            var depth = 0;
            for (var index = bodyStart; index < lexed.CodeMask.Length; index++)
            {
                if (lexed.CodeMask[index] == '{')
                {
                    depth++;
                }
                else if (lexed.CodeMask[index] == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return index;
                    }
                }
            }

            throw new InvalidOperationException("Brace did not close at index " + bodyStart);
        }
        private static string FirstExecutableStatement(string method)
        {
            var lexed = Lex(method);
            var bodyStart = lexed.CodeMask.IndexOf('{');
            if (bodyStart < 0)
            {
                throw new InvalidOperationException("Method body not found.");
            }

            var statementStart = bodyStart + 1;
            while (statementStart < lexed.CodeMask.Length &&
                   char.IsWhiteSpace(lexed.CodeMask[statementStart]))
            {
                statementStart++;
            }

            var parentheses = 0;
            var brackets = 0;
            var braces = 0;
            for (var index = statementStart; index < lexed.CodeMask.Length; index++)
            {
                switch (lexed.CodeMask[index])
                {
                    case '(':
                        parentheses++;
                        break;
                    case ')':
                        parentheses--;
                        break;
                    case '[':
                        brackets++;
                        break;
                    case ']':
                        brackets--;
                        break;
                    case '{':
                        braces++;
                        break;
                    case '}':
                        if (braces == 0)
                        {
                            throw new InvalidOperationException(
                                "Method has no executable statement.");
                        }

                        braces--;
                        break;
                    case ';':
                        if (parentheses == 0 && brackets == 0 && braces == 0)
                        {
                            return lexed.WithoutComments.Substring(
                                statementStart,
                                index - statementStart + 1).Trim();
                        }

                        break;
                }
            }

            throw new InvalidOperationException(
                "First executable statement did not terminate.");
        }

        internal static string RemoveWhitespace(string value)
        {
            return new string(value
                .Where(character => !char.IsWhiteSpace(character))
                .ToArray());
        }

        private static string InsertBeforeFinalClosingBrace(
            string source,
            string insertion)
        {
            var close = source.LastIndexOf('}');
            Assert.True(close >= 0, "Expected an extracted member body.");
            return source.Insert(close, insertion + Environment.NewLine);
        }

        internal static string ReplaceSingle(
            string source,
            string oldValue,
            string newValue)
        {
            Assert.Equal(1, CountOccurrences(source, oldValue));
            return source.Replace(oldValue, newValue);
        }

        internal static void AssertSingleInvocationArguments(
            string source,
            string invocationTarget,
            params string[] expectedArguments)
        {
            var code = Lex(source).CodeMask;
            var invocations = FindInvocationArguments(code, invocationTarget);

            var invocation = Assert.Single(invocations);
            var aliases = DirectLocalAliases(code, invocation.Start);
            Assert.Equal(expectedArguments.Length, invocation.Arguments.Count);
            for (var index = 0; index < expectedArguments.Length; index++)
            {
                Assert.Equal(
                    expectedArguments[index],
                    ResolveInvocationArgument(
                        invocation.Arguments[index],
                        aliases));
            }
        }

        internal static void AssertIdentityCaptureFlow(string resolverSource)
        {
            const string resolverType =
                "internal static class RevitDocumentIdentityResolver";
            var capture = ExtractExecutableMember(
                resolverSource,
                resolverType,
                "internal static RevitDocumentIdentityEvidence Capture(Document document, BimDiagnosticContext diagnostics)");
            var central = ExtractExecutableMember(
                resolverSource,
                resolverType,
                "private static BimDocumentIdentityPolicy.ReadResult<BimDocumentIdentityPolicy.CentralPath> ReadCentralModelPath(Document document, BimDiagnosticContext diagnostics)");
            var server = ExtractExecutableMember(
                resolverSource,
                resolverType,
                "private static BimDocumentIdentityPolicy.ReadResult<Guid> ReadServerCentralGuid(Document document, BimDiagnosticContext diagnostics)");

            AssertIdentityCaptureMember(capture);

            var resolverTokens = ExecutableIdentifierTokens(resolverSource);
            var centralTokens = ExecutableIdentifierTokens(central);
            var serverTokens = ExecutableIdentifierTokens(server);
            Assert.Equal(1, resolverTokens.Count(token =>
                string.Equals(token, "WorksharingCentralGUID", StringComparison.Ordinal)));
            Assert.Equal(1, serverTokens.Count(token =>
                string.Equals(token, "WorksharingCentralGUID", StringComparison.Ordinal)));
            Assert.DoesNotContain("WorksharingCentralGUID", centralTokens);

            Assert.Equal(1, resolverTokens.Count(token =>
                string.Equals(token, "GetWorksharingCentralModelPath", StringComparison.Ordinal)));
            Assert.Equal(1, centralTokens.Count(token =>
                string.Equals(token, "GetWorksharingCentralModelPath", StringComparison.Ordinal)));
            Assert.DoesNotContain("GetWorksharingCentralModelPath", serverTokens);
        }

        internal static void AssertIdentityCaptureMember(string capture)
        {
            var code = Lex(capture).CodeMask;
            var compact = RemoveWhitespace(code);

            Assert.Equal(1, CountExecutableMemberAccess(code, "document", "Title"));
            Assert.Equal(1, CountExecutableMemberAccess(code, "document", "PathName"));
            Assert.Contains(
                "varpath=ReadIdentityProperty<string?>(diagnostics," +
                "BimDiagnosticStage.RevitDocumentPath,()=>document.PathName," +
                "BimDocumentIdentityPolicy.UnavailableReason.KeyMaterialUnavailable);",
                compact);
            Assert.Contains(
                "vartitle=ReadIdentityProperty<string?>(diagnostics," +
                "BimDiagnosticStage.RevitDocumentTitle,()=>document.Title," +
                "BimDocumentIdentityPolicy.UnavailableReason.KeyMaterialUnavailable);",
                compact);

            AssertCachedIdentityReader(
                capture,
                "BimDocumentIdentityPolicy.ReadResult<bool> ReadIsDetached()",
                "detached",
                "document.IsDetached",
                "BimDiagnosticStage.RevitDocumentIsDetached",
                "BimDocumentIdentityPolicy.UnavailableReason.DiscriminatorUnavailable");
            AssertCachedIdentityReader(
                capture,
                "BimDocumentIdentityPolicy.ReadResult<bool> ReadIsWorkshared()",
                "workshared",
                "document.IsWorkshared",
                "BimDiagnosticStage.RevitDocumentCentralIsWorkshared",
                "BimDocumentIdentityPolicy.UnavailableReason.DiscriminatorUnavailable");
            AssertCachedIdentityReader(
                capture,
                "BimDocumentIdentityPolicy.ReadResult<bool> ReadIsModelInCloud()",
                "cloud",
                "document.IsModelInCloud",
                "BimDiagnosticStage.RevitDocumentIsModelInCloud",
                "BimDocumentIdentityPolicy.UnavailableReason.DiscriminatorUnavailable");
            AssertCachedIdentityReader(
                capture,
                "BimDocumentIdentityPolicy.ReadResult<bool> ReadIsFamilyDocument()",
                "family",
                "document.IsFamilyDocument",
                "BimDiagnosticStage.RevitDocumentIsFamily",
                "BimDocumentIdentityPolicy.UnavailableReason.DiscriminatorUnavailable");

            const string centralDeclaration =
                "BimDocumentIdentityPolicy.ReadResult<BimDocumentIdentityPolicy.CentralPath> ReadCentralPath()";
            const string serverDeclaration =
                "BimDocumentIdentityPolicy.ReadResult<Guid> ReadServerGuid()";
            var centralCallback = ExtractExecutableBlock(capture, centralDeclaration);
            var serverCallback = ExtractExecutableBlock(capture, serverDeclaration);
            AssertSingleInvocationArguments(
                centralCallback,
                "ReadCentralModelPath",
                "document",
                "diagnostics");
            AssertSingleInvocationArguments(
                serverCallback,
                "ReadServerCentralGuid",
                "document",
                "diagnostics");
            Assert.Contains("returncentral.Value;", RemoveWhitespace(centralCallback));
            Assert.Contains("returnserverCentralGuid.Value;", RemoveWhitespace(serverCallback));

            AssertNoInvocation(
                RemoveExecutableBlock(capture, centralDeclaration),
                "ReadCentralModelPath");
            AssertNoInvocation(
                RemoveExecutableBlock(capture, serverDeclaration),
                "ReadServerCentralGuid");
            AssertNoInvocation(
                RemoveExecutableBlock(capture, centralDeclaration),
                "ReadCentralPath");
            AssertNoInvocation(
                RemoveExecutableBlock(capture, serverDeclaration),
                "ReadServerGuid");

            AssertSingleInvocationArguments(
                capture,
                "BimDocumentIdentityPolicy.Readers",
                "ReadIsDetached",
                "ReadIsWorkshared",
                "ReadIsModelInCloud",
                "ReadIsFamilyDocument",
                "()=>path",
                "ReadCentralPath",
                "ReadCreationGuid",
                "ReadServerGuid");
            AssertSingleInvocationArguments(
                capture,
                "BimDocumentIdentityPolicy.Capture",
                "readers");
            AssertSingleInvocationArguments(
                capture,
                "RevitDocumentIdentityEvidence",
                "document",
                "identity",
                "title.Available?NullIfWhiteSpace(title.Value):null",
                "path.Available?NullIfWhiteSpace(path.Value):null",
                "family.HasValue&&family.Value.Available&&family.Value.Value",
                "workshared.HasValue&&workshared.Value.Available&&workshared.Value.Value");
        }

        internal static void AssertRuntimeIdentityEvidenceFlow(
            string runtime,
            IReadOnlyDictionary<string, string> downstream)
        {
            var execute = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "private BimApiResponse ExecuteInDocumentContext(BimDiagnosticContext diagnostics, string operation, Func<UIDocument, Document, RevitDocumentIdentityEvidence, BimApiResponse> work, TimeSpan? timeout = null, BimTransactionCall? transactionCall = null)");
            AssertSingleInvocationArguments(
                execute,
                "RevitDocumentIdentityResolver.Capture",
                "document",
                "diagnostics");
            AssertSingleInvocationArguments(
                execute,
                "work",
                "uidoc",
                "document",
                "evidence");

            AssertRuntimeOperationEvidence(
                runtime,
                "public BimApiResponse ActiveDocument(BimDiagnosticContext diagnostics)",
                new EvidenceConsumer("RevitDocumentIdentityResolver.ProjectDocument", 0));
            AssertRuntimeOperationEvidence(
                runtime,
                "public BimApiResponse QueryElements(BimDiagnosticContext diagnostics, BimQueryElementsRequest request)",
                new EvidenceConsumer("query.Execute", 3));
            AssertRuntimeOperationEvidence(
                runtime,
                "public BimApiResponse ListCategories(BimDiagnosticContext diagnostics)",
                new EvidenceConsumer("categories.List", 1));
            AssertRuntimeOperationEvidence(
                runtime,
                "public BimApiResponse ElementInfo(BimDiagnosticContext diagnostics, BimElementRequest request)",
                new EvidenceConsumer("ResolveElementOrFailure", 0),
                new EvidenceConsumer("BuildElementInfo", 1));
            AssertRuntimeOperationEvidence(
                runtime,
                "public BimApiResponse ElementParameters(BimDiagnosticContext diagnostics, BimElementRequest request)",
                new EvidenceConsumer("ResolveElementOrFailure", 0),
                new EvidenceConsumer("RevitDocumentIdentityResolver.ProjectElement", 0));
            AssertRuntimeOperationEvidence(
                runtime,
                "public BimApiResponse SelectElements(BimDiagnosticContext diagnostics, BimSelectElementsRequest request)",
                new EvidenceConsumer("selection.Select", 1));
            AssertRuntimeOperationEvidence(
                runtime,
                "public BimApiResponse ClearSelection(BimDiagnosticContext diagnostics)",
                new EvidenceConsumer("selection.Clear", 1));
            AssertRuntimeOperationEvidence(
                runtime,
                "public BimApiResponse ExportPreset(BimDiagnosticContext diagnostics, BimExportPresetRequest request)",
                new EvidenceConsumer("presetResolver.Resolve", 3),
                new EvidenceConsumer("export.ExportResolved", 1));
            AssertRuntimeOperationEvidence(
                runtime,
                "public BimApiResponse ExportElements(BimDiagnosticContext diagnostics, BimExportElementsRequest request)",
                new EvidenceConsumer("export.Export", 3));
            AssertRuntimeOperationEvidence(
                runtime,
                "public BimApiResponse RunTransaction(BimDiagnosticContext diagnostics, BimRunTransactionRequest request)",
                new EvidenceConsumer("transactions.Run", 2));

            var status = ExtractExecutableMember(
                runtime,
                RuntimeType,
                "public BimStatusResponse Status(BimDiagnosticContext diagnostics)");
            AssertSingleInvocationArguments(
                status,
                "RevitDocumentIdentityResolver.Capture",
                "document",
                "diagnostics");
            Assert.Equal(
                2,
                FindInvocationArguments(
                    Lex(runtime).CodeMask,
                    "RevitDocumentIdentityResolver.Capture").Count);

            foreach (var pair in downstream)
            {
                var downstreamSource = pair.Value;
                var isResolver = string.Equals(
                    pair.Key,
                    "RevitDocumentIdentityResolver.cs",
                    StringComparison.Ordinal);
                if (isResolver)
                {
                    downstreamSource = RemoveExecutableBlock(
                        downstreamSource,
                        "internal static RevitDocumentIdentityEvidence Capture(Document document, BimDiagnosticContext diagnostics)");
                }

                AssertNoInvocation(
                    downstreamSource,
                    "RevitDocumentIdentityResolver.Capture");
                if (isResolver)
                {
                    AssertNoInvocation(downstreamSource, "Capture");
                }
            }
        }

        internal static void AssertOperationPassesEvidence(
            string operation,
            string consumerTarget,
            int evidenceArgumentIndex)
        {
            var code = Lex(operation).CodeMask;
            AssertNoInvocation(code, "RevitDocumentIdentityResolver.Capture");

            var boundary = Assert.Single(FindInvocationArguments(
                code,
                "ExecuteInDocumentContext"));
            Assert.True(
                boundary.Arguments.Count >= 3,
                "ExecuteInDocumentContext must receive the document operation callback.");
            Assert.Matches(
                @"^\([^,]+,[^,]+,evidence\)=>",
                RemoveWhitespace(boundary.Arguments[2]));

            var consumer = Assert.Single(FindInvocationArguments(code, consumerTarget));
            Assert.True(
                evidenceArgumentIndex >= 0 &&
                evidenceArgumentIndex < consumer.Arguments.Count,
                "The evidence argument index must identify a consumer argument.");
            var aliases = DirectLocalAliases(code, consumer.Start);
            Assert.Equal(
                "evidence",
                ResolveInvocationArgument(
                    consumer.Arguments[evidenceArgumentIndex],
                    aliases));
        }

        internal static void AssertNoInvocation(
            string source,
            string invocationTarget)
        {
            Assert.Empty(FindInvocationArguments(
                Lex(source).CodeMask,
                invocationTarget));
        }

        internal static void AssertNoRevitTypeReferences(
            string source,
            string? context = null)
        {
            var code = Lex(source).CodeMask;
            var tokens = ExecutableIdentifierTokens(source);
            Assert.False(
                tokens.Contains("Autodesk", StringComparer.Ordinal),
                "Managed companion source must not reference Autodesk namespaces" +
                ContextSuffix(context) + ".");

            const string type = "(?:Element|Document|ModelPath)";
            var typePatterns = new[]
            {
                @"(?<![A-Za-z0-9_])" + type +
                @"\s*(?:\?(?!\?)|\[\s*\])?\s+(?!is\b|as\b|not\b|null\b)@?[A-Za-z_][A-Za-z0-9_]*",
                @"<\s*" + type + @"\s*(?:[>,?])",
                @"\b(?:new|as|is)\s+" + type + @"\b",
                @"\btypeof\s*\(\s*" + type + @"\b",
                @"\(\s*" + type + @"\s*\)"
            };
            foreach (var pattern in typePatterns)
            {
                var match = Regex.Match(
                    code,
                    pattern,
                    RegexOptions.CultureInvariant);
                Assert.False(
                    match.Success,
                    "Managed companion source must not reference Autodesk/Revit Element, Document, or ModelPath types" +
                    ContextSuffix(context) + "; matched '" + match.Value.Trim() + "'.");
            }
        }

        internal static void AssertExportIdentityResolutionFlow(string member)
        {
            var code = Lex(member).CodeMask;
            var preflight = Assert.Single(FindInvocationArguments(
                code,
                "RevitDocumentIdentityResolver.PreflightBatch"));
            var resolve = Assert.Single(FindInvocationArguments(
                code,
                "RevitDocumentIdentityResolver.ResolveAfterPreflight"));
            Assert.True(
                preflight.Start < resolve.Start,
                "The complete identity batch must be preflighted before element lookup.");
            AssertInvocationArguments(
                code,
                preflight,
                "evidence",
                "identities",
                "diagnostics");
            AssertInvocationArguments(
                code,
                resolve,
                "evidence",
                "identity!");

            var query = Assert.Single(FindInvocationArguments(code, "query.Execute"));
            AssertInvocationArguments(
                code,
                query,
                "document",
                "activeView",
                "request.Selector!",
                "evidence",
                "diagnostics");

            var success = FindInvocationArguments(code, "ElementResolution.Ok")
                .Single(invocation =>
                    string.Equals(
                        ResolveInvocationArgument(
                            invocation.Arguments[0],
                            DirectLocalAliases(code, invocation.Start)),
                        "execution.Elements.ToList()",
                        StringComparison.Ordinal));
            Assert.True(
                query.Start < success.Start,
                "Selector export must return the same-operation live elements from query execution.");
            Assert.DoesNotContain("summary.Identity", RemoveWhitespace(code));
        }

        internal static void AssertPresetTrustedElementFlow(string member)
        {
            var code = Lex(member).CodeMask;
            Assert.True(
                Regex.IsMatch(
                    code,
                    @"\bvar\s+seen\s*=\s*new\s+HashSet\s*<\s*long\s*>\s*\(\s*\)\s*;",
                    RegexOptions.CultureInvariant),
                "Preset resolution must deduplicate trusted live elements by ElementId.");
            AssertSingleInvocationArguments(
                code,
                "query.Execute",
                "document",
                "activeView",
                "selector",
                "evidence",
                "diagnostics");

            var loop = ExtractExecutableBlock(
                code,
                "foreach (var element in execution.Elements)");
            var ownerCheck = Assert.Single(FindInvocationArguments(
                loop,
                "RevitDocumentIdentityResolver.IsSameDocument"));
            AssertInvocationArguments(
                loop,
                ownerCheck,
                "element.Document",
                "evidence.Owner");
            Assert.Contains(
                "varelementId=element.Id.Value;",
                RemoveWhitespace(loop));
            var deduplicate = Assert.Single(FindInvocationArguments(loop, "seen.Add"));
            AssertInvocationArguments(loop, deduplicate, "element.Id.Value");
            Assert.True(
                ownerCheck.Start < deduplicate.Start,
                "Owner validation must happen before the live ElementId enters the deduplication set.");
            AssertSingleInvocationArguments(loop, "ordered.Add", "element");
        }

        private static void AssertRuntimeOperationEvidence(
            string runtime,
            string memberDeclaration,
            params EvidenceConsumer[] consumers)
        {
            var operation = ExtractExecutableMember(
                runtime,
                RuntimeType,
                memberDeclaration);
            foreach (var consumer in consumers)
            {
                AssertOperationPassesEvidence(
                    operation,
                    consumer.Target,
                    consumer.EvidenceArgumentIndex);
            }
        }

        private static void AssertCachedIdentityReader(
            string capture,
            string declaration,
            string cache,
            string property,
            string stage,
            string unavailableReason)
        {
            var callback = ExtractExecutableBlock(capture, declaration);
            AssertSingleInvocationArguments(
                callback,
                "ReadIdentityProperty",
                "diagnostics",
                stage,
                "()=>" + property,
                unavailableReason);
            Assert.Contains(
                "return" + cache + ".Value;",
                RemoveWhitespace(callback));
            Assert.Equal(
                1,
                CountExecutableMemberAccess(
                    callback,
                    property.Substring(0, property.IndexOf('.')),
                    property.Substring(property.IndexOf('.') + 1)));
        }

        private static void AssertInvocationArguments(
            string code,
            SourceInvocation invocation,
            params string[] expectedArguments)
        {
            Assert.Equal(expectedArguments.Length, invocation.Arguments.Count);
            var aliases = DirectLocalAliases(code, invocation.Start);
            for (var index = 0; index < expectedArguments.Length; index++)
            {
                Assert.Equal(
                    expectedArguments[index],
                    ResolveInvocationArgument(
                        invocation.Arguments[index],
                        aliases));
            }
        }

        private static void AssertInvocationArgumentSets(
            string source,
            string invocationTarget,
            params string[][] expectedArgumentSets)
        {
            var code = Lex(source).CodeMask;
            var invocations = FindInvocationArguments(code, invocationTarget);
            Assert.Equal(expectedArgumentSets.Length, invocations.Count);
            for (var index = 0; index < expectedArgumentSets.Length; index++)
            {
                AssertInvocationArguments(
                    code,
                    invocations[index],
                    expectedArgumentSets[index]);
            }
        }

        private static int CountExecutableMemberAccess(
            string source,
            string owner,
            string member)
        {
            return Regex.Matches(
                Lex(source).CodeMask,
                @"(?<![A-Za-z0-9_])" + Regex.Escape(owner) +
                @"\s*\.\s*" + Regex.Escape(member) + @"\b",
                RegexOptions.CultureInvariant).Count;
        }

        private static string ContextSuffix(string? context)
        {
            return string.IsNullOrWhiteSpace(context)
                ? string.Empty
                : " in '" + context + "'";
        }

        private static string ExtractExecutableBlock(
            string source,
            string declaration)
        {
            var code = Lex(source).CodeMask;
            var block = FindUniqueBlockDeclaration(
                code,
                declaration,
                0,
                code.Length,
                containingBodyStart: null);
            return code.Substring(
                block.DeclarationStart,
                block.BodyEnd - block.DeclarationStart + 1);
        }

        private static string RemoveExecutableBlock(
            string source,
            string declaration)
        {
            var code = Lex(source).CodeMask;
            var block = FindUniqueBlockDeclaration(
                code,
                declaration,
                0,
                code.Length,
                containingBodyStart: null);
            var characters = code.ToCharArray();
            for (var index = block.DeclarationStart; index <= block.BodyEnd; index++)
            {
                characters[index] = ' ';
            }

            return new string(characters);
        }

        private static IReadOnlyList<SourceInvocation> FindInvocationArguments(
            string code,
            string invocationTarget)
        {
            var targetParts = invocationTarget.Split('.');
            if (targetParts.Length == 0 ||
                targetParts.Any(part =>
                    part.Length == 0 ||
                    !IsIdentifierStart(part[0]) ||
                    part.Any(character => !IsIdentifierCharacter(character))))
            {
                throw new ArgumentException(
                    "Invocation target must be a dotted identifier.",
                    nameof(invocationTarget));
            }

            var invocations = new List<SourceInvocation>();
            for (var candidate = 0; candidate < code.Length; candidate++)
            {
                if (!IsIdentifierStart(code[candidate]))
                {
                    continue;
                }

                if ((candidate > 0 &&
                     IsIdentifierCharacter(code[candidate - 1])) ||
                    PreviousNonWhitespaceIsDot(code, candidate))
                {
                    continue;
                }

                var cursor = candidate;
                if (!TryReadIdentifier(code, ref cursor, out var identifier) ||
                    !string.Equals(identifier, targetParts[0], StringComparison.Ordinal))
                {
                    continue;
                }

                var matchesTarget = true;
                for (var partIndex = 1; partIndex < targetParts.Length; partIndex++)
                {
                    cursor = NextNonWhitespace(code, cursor, code.Length);
                    if (cursor < 0 || code[cursor] != '.')
                    {
                        matchesTarget = false;
                        break;
                    }

                    cursor = NextNonWhitespace(code, cursor + 1, code.Length);
                    if (cursor < 0 ||
                        !TryReadIdentifier(code, ref cursor, out identifier) ||
                        !string.Equals(identifier, targetParts[partIndex], StringComparison.Ordinal))
                    {
                        matchesTarget = false;
                        break;
                    }
                }

                if (!matchesTarget)
                {
                    continue;
                }

                cursor = NextNonWhitespace(code, cursor, code.Length);
                if (cursor < 0 || code[cursor] != '(')
                {
                    continue;
                }

                var close = FindClosingParenthesis(code, cursor);
                invocations.Add(new SourceInvocation(
                    candidate,
                    SplitTopLevelArguments(code, cursor + 1, close)));
            }

            return invocations;
        }

        private static bool PreviousNonWhitespaceIsDot(string code, int start)
        {
            for (var index = start - 1; index >= 0; index--)
            {
                if (!char.IsWhiteSpace(code[index]))
                {
                    return code[index] == '.';
                }
            }

            return false;
        }

        private static bool TryReadIdentifier(
            string code,
            ref int cursor,
            out string identifier)
        {
            if (cursor < 0 ||
                cursor >= code.Length ||
                !IsIdentifierStart(code[cursor]))
            {
                identifier = string.Empty;
                return false;
            }

            var start = cursor++;
            while (cursor < code.Length && IsIdentifierCharacter(code[cursor]))
            {
                cursor++;
            }

            identifier = code.Substring(start, cursor - start);
            return true;
        }

        private static int FindClosingParenthesis(string code, int open)
        {
            var depth = 0;
            for (var index = open; index < code.Length; index++)
            {
                if (code[index] == '(')
                {
                    depth++;
                }
                else if (code[index] == ')' && --depth == 0)
                {
                    return index;
                }
            }

            throw new InvalidOperationException(
                "Invocation parenthesis did not close at index " + open + ".");
        }

        private static IReadOnlyList<string> SplitTopLevelArguments(
            string code,
            int start,
            int end)
        {
            var arguments = new List<string>();
            var argumentStart = start;
            var parentheses = 0;
            var brackets = 0;
            var braces = 0;
            for (var index = start; index < end; index++)
            {
                switch (code[index])
                {
                    case '(':
                        parentheses++;
                        break;
                    case ')':
                        if (--parentheses < 0)
                        {
                            throw new InvalidOperationException(
                                "Unexpected closing parenthesis in invocation arguments.");
                        }

                        break;
                    case '[':
                        brackets++;
                        break;
                    case ']':
                        if (--brackets < 0)
                        {
                            throw new InvalidOperationException(
                                "Unexpected closing bracket in invocation arguments.");
                        }

                        break;
                    case '{':
                        braces++;
                        break;
                    case '}':
                        if (--braces < 0)
                        {
                            throw new InvalidOperationException(
                                "Unexpected closing brace in invocation arguments.");
                        }

                        break;
                    case ',':
                        if (parentheses == 0 && brackets == 0 && braces == 0)
                        {
                            arguments.Add(code.Substring(
                                argumentStart,
                                index - argumentStart));
                            argumentStart = index + 1;
                        }

                        break;
                }
            }

            if (parentheses != 0 || brackets != 0 || braces != 0)
            {
                throw new InvalidOperationException(
                    "Invocation arguments contain an unbalanced delimiter.");
            }

            var finalArgument = code.Substring(argumentStart, end - argumentStart);
            if (arguments.Count > 0 || !string.IsNullOrWhiteSpace(finalArgument))
            {
                arguments.Add(finalArgument);
            }

            return arguments;
        }

        private static IReadOnlyDictionary<string, string?> DirectLocalAliases(
            string code,
            int end)
        {
            var assignments = Regex.Matches(
                code.Substring(0, end),
                @"(?<![A-Za-z0-9_.])" +
                @"(?:(?<declaration>var|@?[A-Z][A-Za-z0-9_]*" +
                @"(?:\.@?[A-Za-z_][A-Za-z0-9_]*)*(?:\?)?(?:\[\])?)\s+)?" +
                @"(?<target>@?[A-Za-z_][A-Za-z0-9_]*)\s*=(?!=)\s*" +
                @"(?<expression>[^;]*);",
                RegexOptions.CultureInvariant);
            var aliases = new Dictionary<string, string?>(
                StringComparer.Ordinal);
            // Null is an opaque local origin: direct uses keep the local name,
            // while copies remain opaque instead of following later assignments.
            var declaredLocals = new HashSet<string>(
                assignments
                    .Cast<Match>()
                    .Where(assignment =>
                        assignment.Groups["declaration"].Success)
                    .Select(assignment => NormalizeIdentifier(
                        assignment.Groups["target"].Value)),
                StringComparer.Ordinal);
            foreach (Match assignment in assignments)
            {
                var target = NormalizeIdentifier(
                    assignment.Groups["target"].Value);
                var isDeclaration = assignment.Groups["declaration"].Success;
                if (!isDeclaration &&
                    !aliases.ContainsKey(target))
                {
                    continue;
                }

                var expression = StripOuterParentheses(RemoveWhitespace(
                    assignment.Groups["expression"].Value));
                aliases[target] = SnapshotDirectAliasOrigin(
                    expression,
                    aliases,
                    declaredLocals);
            }

            return aliases;
        }

        private static string? SnapshotDirectAliasOrigin(
            string expression,
            IReadOnlyDictionary<string, string?> aliases,
            ISet<string> declaredLocals)
        {
            if (!IsDirectAliasExpression(expression))
            {
                return null;
            }

            var memberSeparator = expression.IndexOf('.');
            if (memberSeparator >= 0)
            {
                var root = NormalizeIdentifier(expression.Substring(
                    0,
                    memberSeparator));
                return declaredLocals.Contains(root)
                    ? null
                    : expression;
            }

            var identifier = NormalizeIdentifier(expression);
            if (aliases.TryGetValue(identifier, out var origin))
            {
                return origin;
            }

            return declaredLocals.Contains(identifier)
                ? null
                : identifier;
        }

        private sealed class SourceInvocation
        {
            public SourceInvocation(
                int start,
                IReadOnlyList<string> arguments)
            {
                Start = start;
                Arguments = arguments;
            }

            public int Start { get; }

            public IReadOnlyList<string> Arguments { get; }
        }

        private sealed class EvidenceConsumer
        {
            public EvidenceConsumer(
                string target,
                int evidenceArgumentIndex)
            {
                Target = target;
                EvidenceArgumentIndex = evidenceArgumentIndex;
            }

            public string Target { get; }

            public int EvidenceArgumentIndex { get; }
        }

        private static bool IsDirectAliasExpression(string expression)
        {
            return Regex.IsMatch(
                expression,
                @"^@?[A-Za-z_][A-Za-z0-9_]*" +
                @"(?:\.@?[A-Za-z_][A-Za-z0-9_]*)*$",
                RegexOptions.CultureInvariant);
        }

        private static string ResolveInvocationArgument(
            string argument,
            IReadOnlyDictionary<string, string?> aliases)
        {
            var expression = StripOuterParentheses(RemoveWhitespace(argument));
            if (!Regex.IsMatch(
                    expression,
                    @"^@?[A-Za-z_][A-Za-z0-9_]*$",
                    RegexOptions.CultureInvariant))
            {
                return expression;
            }

            var identifier = NormalizeIdentifier(expression);
            if (!aliases.TryGetValue(identifier, out var origin))
            {
                return identifier;
            }

            if (origin == null)
            {
                return identifier;
            }

            return origin;
        }

        private static string ExecutableCode(string source)
        {
            return Lex(source).CodeMask;
        }

        private static LexedSource Lex(string source)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            var withoutComments = source.ToCharArray();
            var codeMask = source.ToCharArray();
            var index = 0;
            while (index < source.Length)
            {
                if (source[index] == '/' && index + 1 < source.Length &&
                    source[index + 1] == '/')
                {
                    Blank(withoutComments, index);
                    Blank(withoutComments, index + 1);
                    Blank(codeMask, index);
                    Blank(codeMask, index + 1);
                    index += 2;
                    while (index < source.Length &&
                           source[index] != '\r' &&
                           source[index] != '\n')
                    {
                        Blank(withoutComments, index);
                        Blank(codeMask, index);
                        index++;
                    }

                    continue;
                }

                if (source[index] == '/' && index + 1 < source.Length &&
                    source[index + 1] == '*')
                {
                    Blank(withoutComments, index);
                    Blank(withoutComments, index + 1);
                    Blank(codeMask, index);
                    Blank(codeMask, index + 1);
                    index += 2;
                    while (index < source.Length)
                    {
                        if (source[index] == '*' && index + 1 < source.Length &&
                            source[index + 1] == '/')
                        {
                            Blank(withoutComments, index);
                            Blank(withoutComments, index + 1);
                            Blank(codeMask, index);
                            Blank(codeMask, index + 1);
                            index += 2;
                            break;
                        }

                        Blank(withoutComments, index);
                        Blank(codeMask, index);
                        index++;
                    }

                    continue;
                }

                if (source[index] == '"')
                {
                    var quoteCount = CountRun(source, index, '"');
                    if (quoteCount >= 3)
                    {
                        index = MaskRawString(codeMask, source, index, quoteCount);
                    }
                    else
                    {
                        index = IsVerbatimString(source, index)
                            ? MaskVerbatimString(codeMask, source, index)
                            : MaskEscapedLiteral(codeMask, source, index, '"');
                    }

                    continue;
                }

                if (source[index] == '\'')
                {
                    index = MaskEscapedLiteral(codeMask, source, index, '\'');
                    continue;
                }

                index++;
            }

            return new LexedSource(
                new string(withoutComments),
                new string(codeMask));
        }

        private static int MaskEscapedLiteral(
            char[] codeMask,
            string source,
            int start,
            char terminator)
        {
            var index = start;
            Blank(codeMask, index++);
            while (index < source.Length)
            {
                var current = source[index];
                Blank(codeMask, index++);
                if (current == '\\' && index < source.Length)
                {
                    Blank(codeMask, index++);
                }
                else if (current == terminator)
                {
                    break;
                }
            }

            return index;
        }

        private static int MaskVerbatimString(
            char[] codeMask,
            string source,
            int start)
        {
            var index = start;
            Blank(codeMask, index++);
            while (index < source.Length)
            {
                if (source[index] == '"')
                {
                    Blank(codeMask, index++);
                    if (index < source.Length && source[index] == '"')
                    {
                        Blank(codeMask, index++);
                        continue;
                    }

                    break;
                }

                Blank(codeMask, index++);
            }

            return index;
        }

        private static int MaskRawString(
            char[] codeMask,
            string source,
            int start,
            int delimiterLength)
        {
            var index = start;
            for (var offset = 0; offset < delimiterLength; offset++)
            {
                Blank(codeMask, index++);
            }

            while (index < source.Length)
            {
                if (source[index] == '"' &&
                    CountRun(source, index, '"') >= delimiterLength)
                {
                    for (var offset = 0; offset < delimiterLength; offset++)
                    {
                        Blank(codeMask, index++);
                    }

                    break;
                }

                Blank(codeMask, index++);
            }

            return index;
        }

        private static bool IsVerbatimString(string source, int quoteIndex)
        {
            return quoteIndex > 0 && source[quoteIndex - 1] == '@' ||
                quoteIndex > 1 &&
                source[quoteIndex - 2] == '@' &&
                source[quoteIndex - 1] == '$';
        }

        private static int CountRun(
            string source,
            int start,
            char value)
        {
            var index = start;
            while (index < source.Length && source[index] == value)
            {
                index++;
            }

            return index - start;
        }

        private static void Blank(char[] value, int index)
        {
            if (value[index] != '\r' && value[index] != '\n')
            {
                value[index] = ' ';
            }
        }

        private sealed class LexedSource
        {
            public LexedSource(string withoutComments, string codeMask)
            {
                WithoutComments = withoutComments;
                CodeMask = codeMask;
            }

            public string WithoutComments { get; }

            public string CodeMask { get; }
        }

        private sealed class SourceBlock
        {
            public SourceBlock(
                int declarationStart,
                int bodyStart,
                int bodyEnd)
            {
                DeclarationStart = declarationStart;
                BodyStart = bodyStart;
                BodyEnd = bodyEnd;
            }

            public int DeclarationStart { get; }

            public int BodyStart { get; }

            public int BodyEnd { get; }
        }

        private sealed class SourceSpan
        {
            public SourceSpan(int start, int end)
            {
                Start = start;
                End = end;
            }

            public int Start { get; }

            public int End { get; }
        }

        private static string FindRepoRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Rook.sln")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }

            throw new InvalidOperationException("Could not find repository root.");
        }
    }
}

using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using Rook.Artifacts;
using Rook.Handlers;
using Rook.InternalBridge;
using Rook.Services.Reconstruction;
using Rook.Services.Reconstruction.Fal;
using Rook.Services.Reconstruction.Tripo;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Generation;
using Rook.UI.Vision;

namespace Rook.Vision.Qualification
{
    internal static class ReconstructionSmokeQualification
    {
        public static int Run()
        {
            RegisterRhinoAssemblyResolver();
            return RunCore();
        }

        private static void RegisterRhinoAssemblyResolver()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
            {
                var simpleName = new AssemblyName(args.Name).Name;
                if (string.IsNullOrWhiteSpace(simpleName)) return null;
                var rhinoRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "Rhino 8",
                    "System");
                foreach (var dir in new[] { Path.Combine(rhinoRoot, "netcore"), rhinoRoot })
                {
                    var candidate = Path.Combine(dir, simpleName + ".dll");
                    if (File.Exists(candidate))
                        return Assembly.LoadFrom(candidate);
                }
                return null;
            };
        }

        private static int RunCore()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"rook-recon-smoke-{Guid.NewGuid():N}");
            try
            {
                var store = new ArtifactStore(Path.Combine(tempRoot, "artifacts"));
                var catalog = LoadEmbeddedCatalog();
                var ledger = new JsonlReconstructionJobLedger(Path.Combine(tempRoot, "job-ledger.jsonl"));
                var secrets = new NullSecretStore();
                var falClient = new FalApiClient();
                var tripoClient = new TripoApiClient();
                var tripoProvider = new TripoReconstructionProvider(new TripoApiTransport(tripoClient, () => null));
                var tripoPublisher = new TripoSourceAssetPublisher(tripoClient, secrets);

                var registry = new ReconstructionProviderRegistry(new[]
                {
                    new ReconstructionProviderRegistration(
                        "fal",
                        new FalReconstructionProvider(new FalApiTransport(falClient, () => null)),
                        new FalReconstructionSourceImagePublisher(falClient, secrets),
                        FalReconstructionProvider.IsAllowedDownloadUri,
                        FalReconstructionProvider.SupportedExtensions),
                    new ReconstructionProviderRegistration(
                        "tripo",
                        tripoProvider,
                        tripoPublisher,
                        TripoReconstructionProvider.IsAllowedDownloadUri,
                        TripoReconstructionProvider.SupportedExtensions,
                        ModelAssetPublisher: tripoPublisher,
                        BalanceProvider: tripoProvider),
                });

                var downloader = new ReconstructionRemoteAssetDownloader(
                    new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }),
                    registry,
                    role => role.StartsWith("model_", StringComparison.Ordinal)
                        ? ReconstructionPackageMaterializer.MaxModelRoleBytes
                        : ReconstructionPackageMaterializer.MaxNonModelRoleBytes);
                var materializer = new ReconstructionPackageMaterializer(store, downloader);
                var preprocessMaterializer = new ReconstructionPreprocessMaterializer(store, downloader);

                using var manager = new ReconstructionJobManager(
                    store,
                    catalog,
                    ledger,
                    registry,
                    materializer,
                    preprocessMaterializer);

                store.ReconcileReconstructionArtifacts(manager.TryAcquireReconArtifactLease);
                manager.ReconcileInterruptedJobs();

                var opHandler = new ReconstructionOpHandler(
                    catalog,
                    manager,
                    store,
                    new ReconstructionViewSetAssembler(store),
                    importClient: null);

                var modelsResp = opHandler.DispatchOffUi("{\"op\":\"models\"}");
                if (!modelsResp.Success)
                    throw new InvalidOperationException("models op failed during smoke.");

                var jobsResp = opHandler.DispatchOffUi("{\"op\":\"list_jobs\",\"limit\":5}");
                if (!jobsResp.Success)
                    throw new InvalidOperationException("list_jobs op failed during smoke.");

                var reconContext = new ReconstructionExecutionContext();
                var smokeJobId = Guid.NewGuid();
                reconContext.SetAllocatedJobId(smokeJobId);
                using var surface = new VisionWebSurface(new VisionHandler(), store);
                var timeoutResp = VisionWebSurface.DispatchWithTimeoutAsync(
                    "submit_job",
                    TimeSpan.FromMilliseconds(5),
                    async ct => { await System.Threading.Tasks.Task.Delay(2000, ct).ConfigureAwait(false); return new ApiResponse { Success = true }; },
                    "Reconstruction",
                    reconContext: reconContext).GetAwaiter().GetResult();

                if (timeoutResp.Success)
                    throw new InvalidOperationException("Expected DispatchWithTimeoutAsync timeout envelope.");

                var nativeTimeoutResp = NativeGhBridgeRegistrar.RunVisionAsyncWithTimeout(
                    "{}",
                    async (_, token) =>
                    {
                        await System.Threading.Tasks.Task.Delay(2000, token).ConfigureAwait(false);
                        return new ApiResponse { Success = true };
                    },
                    TimeSpan.FromMilliseconds(5),
                    reconContext: reconContext);
                if (nativeTimeoutResp.Success)
                    throw new InvalidOperationException("Expected RunVisionAsyncWithTimeout timeout envelope.");

                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    status = "ok",
                    runtime = Environment.Version.ToString(),
                    registered_providers = registry.RegisteredProviderIds,
                    models_ok = modelsResp.Success,
                    list_jobs_ok = jobsResp.Success,
                    timeout_http_status = timeoutResp.HttpStatus,
                    native_timeout_http_status = nativeTimeoutResp.HttpStatus,
                    csp_ok = VisionWebSurface.VisionContentSecurityPolicy.Length > 0,
                }));
                return 0;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempRoot))
                        Directory.Delete(tempRoot, recursive: true);
                }
                catch
                {
                    // best-effort temp cleanup
                }
            }
        }

        private static ReconstructionModelCatalog LoadEmbeddedCatalog()
            => ReconstructionModelCatalog.LoadMerged(
                ReconstructionModelCatalog.ReadEmbeddedCatalogJsons(),
                registeredProviders: new[] { "fal", "tripo" });

        private sealed class NullSecretStore : IGenerationSecretStore
        {
            public string? GetSecret(string secretKey) => null;
            public void SetSecret(string secretKey, string value) { }
            public void RemoveSecret(string secretKey) { }
            public bool HasSecret(string secretKey) => false;
            public string? GetPreview(string secretKey) => null;
        }
    }
}

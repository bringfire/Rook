using Rook.Cad;
using Xunit;

namespace RookCad.Tests
{
    public class RookCadLoaderNet8Tests
    {
        [Fact]
        public void ModuleLoader_LoadsRealRookCadDllOnNet8_AndDetectsNonAcadHostCleanly()
        {
            RookCadRuntimeRegistry.ResetForTests();
            RookCadModuleLoader.ResetForTests();
            var prevAllowWrites = System.Environment.GetEnvironmentVariable("ROOK_CAD_ALLOW_HOST_WRITES");

            try
            {
                System.Environment.SetEnvironmentVariable("ROOK_CAD_ALLOW_HOST_WRITES", null);
                var ok = RookCadModuleLoader.TryActivate(new CadDiagnosticContext
                {
                    Operation = "status",
                });

                Assert.True(ok);
                Assert.Equal("RookCad.dll", RookCadRuntimeRegistry.Source);
                Assert.Equal("wrong_host", RookCadRuntimeRegistry.ModuleState);

                var status = RookCadRuntimeRegistry.Current.Status(new CadDiagnosticContext
                {
                    Operation = "status",
                });

                Assert.False(status.Available);
                Assert.Equal("wrong_host", status.ModuleState);
                Assert.Equal("not_rhino_inside_autocad", status.ReasonCode);
                Assert.Equal("read_only", status.WritePolicy);
            }
            finally
            {
                System.Environment.SetEnvironmentVariable("ROOK_CAD_ALLOW_HOST_WRITES", prevAllowWrites);
                RookCadRuntimeRegistry.ResetForTests();
                RookCadModuleLoader.ResetForTests();
            }
        }
    }
}

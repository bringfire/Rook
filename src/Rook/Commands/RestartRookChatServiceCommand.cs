using Rhino;
using Rhino.Commands;
using Rhino.Input.Custom;
using Rook.UI.Chat;

namespace Rook.Commands
{
    /// <summary>
    /// Restart the Rhino-owned local chat service used by the Rook Chat panel.
    /// </summary>
    public class RestartRookChatServiceCommand : Command
    {
        public override string EnglishName => "RestartRookChatService";

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            try
            {
                // Let Rhino process UI events and Escape while the service restarts.
                using var wait = new GetCancel();
                var restart = ChatServiceManager.Instance.RestartAsync(wait.Token);
                var result = wait.Wait(restart, doc);
                if (result != Result.Success)
                    return result;

                var health = restart.GetAwaiter().GetResult();
                if (!health.ServiceAvailable)
                {
                    RhinoApp.WriteLine("Rook chat service restart failed: " + health.ServiceMessage);
                    return Result.Failure;
                }

                RhinoApp.WriteLine("Rook chat service restarted.");
                return Result.Success;
            }
            catch (System.Exception ex)
            {
                RhinoApp.WriteLine("Rook chat service restart failed: " + ex.Message);
                return Result.Failure;
            }
        }
    }
}

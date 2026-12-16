using UnityEditor;

namespace Conduit
{
    static class RestartTool
    {
        internal static BridgeCommandResult RequestExit()
        {
            if (ConduitSceneCommandUtility.BuildDirtySceneDiagnostic(BridgeCommandTypes.Restart) is { Length: > 0 } diagnostic)
                return new() { outcome = ToolOutcome.DirtyScene, diagnostic = diagnostic };

            // a confirmed restart skips wantsToQuit but still runs Unity's quitting callbacks
            EditorApplication.Exit(0);
            return BridgeCommandResult.Success();
        }
    }
}

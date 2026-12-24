#nullable enable

#if UNITY_EDITOR
using System.IO;
using Conduit;
using UnityEditor;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

public sealed partial class ConduitMcpEndToEndTests
{
    /// <summary>
    /// Disconnects every MCP client, then runs this suite in the open Editor.
    /// Returns the path where the results appear once the run finishes.
    /// The filter is a regular expression for test names.
    /// </summary>
    public static string RunDetached(string filter = "")
    {
        var resultsPath = Path.GetFullPath("Temp/conduit-e2e-results.xml");
        File.Delete(resultsPath);

        // the caller needs its reply before its connection closes.
        int remainingUpdates = 30;
        EditorApplication.update += StartAfterReply;
        return resultsPath;

        void StartAfterReply()
        {
            if (--remainingUpdates > 0)
                return;

            EditorApplication.update -= StartAfterReply;
            ConduitConnection.DisconnectClients();
            EditorThrottle.BeforeTestRun();

            var testRunner = ScriptableObject.CreateInstance<TestRunnerApi>();
            testRunner.RegisterCallbacks(new DetachedRunCallbacks(testRunner, resultsPath));
            testRunner.Execute(new(new Filter
            {
                testMode = TestMode.EditMode,
                groupNames = new[] { $"^{nameof(ConduitMcpEndToEndTests)}\\..*({filter})" },
            }));
        }
    }

    sealed class DetachedRunCallbacks : ICallbacks
    {
        readonly TestRunnerApi testRunner;
        readonly string resultsPath;

        internal DetachedRunCallbacks(TestRunnerApi testRunner, string resultsPath)
            => (this.testRunner, this.resultsPath) = (testRunner, resultsPath);

        void ICallbacks.RunStarted(ITestAdaptor testsToRun) { }

        void ICallbacks.RunFinished(ITestResultAdaptor result)
        {
            testRunner.UnregisterCallbacks(this);

            // callers poll for the file, so it must appear complete.
            var pendingPath = resultsPath + ".tmp";
            TestRunnerApi.SaveResultToFile(result, pendingPath);
            File.Move(pendingPath, resultsPath);
        }

        void ICallbacks.TestStarted(ITestAdaptor test) { }

        void ICallbacks.TestFinished(ITestResultAdaptor result) { }
    }
}
#endif

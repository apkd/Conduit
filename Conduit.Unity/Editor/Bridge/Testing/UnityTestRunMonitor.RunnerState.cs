#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor.TestTools.TestRunner.Api;

namespace Conduit
{
    sealed partial class UnityTestRunMonitor
    {
        static readonly MethodInfo? testRunnerIsRunActiveMethod = typeof(TestRunnerApi).GetMethod(
            "IsRunActive",
            BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo? testRunnerIsRunningMethod = typeof(TestRunnerApi).GetMethod(
            "IsRunning",
            BindingFlags.Static | BindingFlags.NonPublic,
            null,
            new[] { typeof(string) },
            null);
        static readonly PropertyInfo? testRunnerJobDataHolderProperty = typeof(TestRunnerApi).GetProperty(
            "m_testJobDataHolder",
            BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo? testJobDataHolderGetAllRunnersMethod = typeof(TestRunnerApi).Assembly
            .GetType("UnityEditor.TestTools.TestRunner.TestRun.ITestJobDataHolder")
            ?.GetMethod("GetAllRunners", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly MethodInfo? testJobRunnerGetDataMethod = typeof(TestRunnerApi).Assembly
            .GetType("UnityEditor.TestTools.TestRunner.TestRun.ITestJobRunner")
            ?.GetMethod("GetData", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly FieldInfo? testJobDataIsRunningField = typeof(TestRunnerApi).Assembly
            .GetType("UnityEditor.TestTools.TestRunner.TestRun.TestJobData")
            ?.GetField("isRunning", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly FieldInfo? testJobDataGuidField = typeof(TestRunnerApi).Assembly
            .GetType("UnityEditor.TestTools.TestRunner.TestRun.TestJobData")
            ?.GetField("guid", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly FieldInfo? testJobDataResultsField = typeof(TestRunnerApi).Assembly
            .GetType("UnityEditor.TestTools.TestRunner.TestRun.TestJobData")
            ?.GetField("TestResults", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly FieldInfo? testJobDataExecutionSettingsField = typeof(TestRunnerApi).Assembly
            .GetType("UnityEditor.TestTools.TestRunner.TestRun.TestJobData")
            ?.GetField("executionSettings", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly MethodInfo? createResultAdaptorMethod = testJobDataResultsField == null ? null : typeof(TestRunnerApi).Assembly
            .GetType("UnityEditor.TestTools.TestRunner.Api.TestAdaptorFactory")
            ?.GetMethod("Create", new[] { testJobDataResultsField.FieldType });
        static readonly FieldInfo? executionSettingsHasTargetPlatformField = typeof(ExecutionSettings)
            .GetField("m_HasTargetPlatform", BindingFlags.Instance | BindingFlags.NonPublic);
        [ThreadStatic] static object?[]? reusableInvokeArguments;
        // a cancelled job can linger in the Test Runner without doing anything
        readonly HashSet<string> cancelledRuns = new();

        internal bool IsAnyTestRunActive()
            => TryInvokeTestRunnerBoolMethod(testRunnerIsRunActiveMethod, out var isRunActive) && isRunActive;

        bool CancelRun(string guid)
        {
            cancelledRuns.Add(guid);
            return TestRunnerApi.CancelTestRun(guid);
        }

        bool IsAnotherRunActive()
            => GetRunningJobs().Any(job => testJobDataGuidField?.GetValue(job) is string guid
                                           && guid != run?.TestRunGuid && !cancelledRuns.Contains(guid));

        bool MatchesRunMode(ITestAdaptor test)
            => test.TestMode == 0
               || IncludesTestMode(test.TestMode, run!.Kind == BridgeCommandKind.RunTestsEditMode ? TestMode.EditMode : TestMode.PlayMode);

        // Unity reports every run to every listener, and shares cached results of equally named tests between runs.
        // the job of an Edit Mode run holds its original result once it has finished.
        ITestResultAdaptor? GetOwnResult(ITestResultAdaptor reported)
        {
            if (!MatchesRunMode(reported.Test))
                return null;
            var jobs = GetRunningJobs();
            if (run!.Kind != BridgeCommandKind.RunTestsEditMode || jobs.Count == 0 || createResultAdaptorMethod == null)
                return reported;

            var own = jobs.Find(job => testJobDataGuidField?.GetValue(job) as string == run.TestRunGuid);
            return own != null && testJobDataResultsField!.GetValue(own) is { } result
                ? (ITestResultAdaptor?)createResultAdaptorMethod.Invoke(
                    Activator.CreateInstance(createResultAdaptorMethod.DeclaringType!), new[] { result })
                : null;
        }

        internal string? GetActiveTestRunMode()
        {
            if (TryGetActiveTestExecutionSettings() is not { } settings)
                return null;

            var filters = settings.filters ?? Array.Empty<Filter>();
            var hasEditMode = false;
            var hasPlayMode = false;
            foreach (var filter in filters)
            {
                hasEditMode |= IncludesTestMode(filter.testMode, TestMode.EditMode);
                hasPlayMode |= IncludesTestMode(filter.testMode, TestMode.PlayMode);
            }

            if (hasPlayMode)
                return HasTargetPlatform(settings) ? "player" : "play mode";

            return hasEditMode ? "edit mode" : null;
        }

        bool? GetOwnedRunActivity()
            => run?.TestRunGuid is { Length: > 0 } guid
               && TryInvokeTestRunnerBoolMethod(testRunnerIsRunningMethod, out var running, guid)
                ? running : null;

        bool IsTestRunStillActive() => GetOwnedRunActivity() ?? IsAnyTestRunActive();

        static ExecutionSettings? TryGetActiveTestExecutionSettings()
            => GetRunningJobs().Select(job => testJobDataExecutionSettingsField?.GetValue(job)).OfType<ExecutionSettings>().FirstOrDefault();

        static List<object> GetRunningJobs()
        {
            var jobs = new List<object>();
            try
            {
                var holder = testRunnerJobDataHolderProperty?.GetValue(null);
                if (holder == null || testJobDataHolderGetAllRunnersMethod == null)
                    return jobs;

                if (testJobDataHolderGetAllRunnersMethod.Invoke(holder, null) is not Array runners)
                    return jobs;

                foreach (var runner in runners)
                {
                    var data = testJobRunnerGetDataMethod?.Invoke(runner, null);
                    if (data != null && testJobDataIsRunningField?.GetValue(data) is true)
                        jobs.Add(data);
                }
            }
            catch (Exception)
            {
                // unity test runner internals vary by version; status can fall back to unknown mode
            }

            return jobs;
        }

        static bool IncludesTestMode(TestMode testMode, TestMode mode)
            => (testMode & mode) == mode;

        static bool HasTargetPlatform(ExecutionSettings settings)
            => executionSettingsHasTargetPlatformField?.GetValue(settings) is true;

        static bool TryInvokeTestRunnerBoolMethod(MethodInfo? method, out bool value)
            => TryInvokeTestRunnerBoolMethod(method, out value, null);

        static bool TryInvokeTestRunnerBoolMethod(
            MethodInfo? method,
            out bool value,
            object? argument)
        {
            value = false;
            if (method == null)
                return false;

            object?[]? arguments = null;
            try
            {
                if (argument != null)
                {
                    arguments = reusableInvokeArguments ?? new object?[1];
                    reusableInvokeArguments = null;
                    arguments[0] = argument;
                }

                if (method.Invoke(null, arguments) is bool result)
                {
                    value = result;
                    return true;
                }
            }
            catch (Exception)
            {
                // reflection failures are treated as unavailable test runner state
            }
            finally
            {
                if (arguments != null)
                {
                    arguments[0] = null;
                    reusableInvokeArguments ??= arguments;
                }
            }

            return false;
        }
    }
}

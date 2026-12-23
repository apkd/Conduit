#nullable enable

using System;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace Conduit
{
    /// <summary>
    /// Lets Unity update scripts that use obsolete APIs while an agent works. Unity would otherwise ask in a dialog, and
    /// does nothing until someone answers it. If no agent works, Unity asks the user.
    /// The patch is not a <see cref="MethodDetour"/>, because it stays when all detours are restored.
    /// </summary>
    static class ScriptUpdaterConsent
    {
        const int ConsentForRestOfCompilation = 1; // the first button of the dialog
        static Func<string[], int> askUser = null!;

        internal static void Initialize()
        {
            const BindingFlags anyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            if (Application.isBatchMode)
                return;

            try
            {
                var parameters = new[] { typeof(string[]) };
                var type = typeof(EditorApplication).Assembly.GetType("UnityEditor.ScriptUpdater.UnityScriptUpdaterConsentAPI", throwOnError: true);
                var target = type.GetMethod("AskFor", BindingFlags.Instance | BindingFlags.Public, null, parameters, null)
                    ?? throw new MissingMethodException(type.Name, "AskFor");
                var dialog = type.GetMethod("AskThroughDialog", anyStatic, null, parameters, null)
                    ?? throw new MissingMethodException(type.Name, "AskThroughDialog");
                askUser = (Func<string[], int>)dialog.CreateDelegate(typeof(Func<string[], int>));
                var replacement = typeof(ScriptUpdaterConsent).GetMethod(nameof(AskFor), anyStatic)!;
                var patch = NativePatch.Plan(MonoJit.GetCode(target), MonoJit.GetCode(replacement).Start);
                NativePatch.Install(new(patch.Address, patch.Original, patch.Original, patch.Kind), patch);
                // the replacement's code is gone after a reload
                AssemblyReloadEvents.beforeAssemblyReload += () => NativePatch.Restore(patch);
                EditorApplication.quitting += () => NativePatch.Restore(patch);
            }
            catch (Exception exception)
            {
                ConduitDiagnostics.Warn($"Unity's Script Updating Consent dialog cannot be answered automatically: {exception.Message}");
            }
        }

        // the return type is an internal enum of Unity
        static int AskFor(object self, string[] files)
        {
            // the original method would never ask in an Editor that `restart` launched, because of -skipUpgradeDialogs
            if (ConduitToolRunner.GetActiveCommandType() == null)
                return askUser(files);

            ReplyNotes.Add($"Unity replaced obsolete API calls in these files:\n- {string.Join("\n- ", files)}");
            return ConsentForRestOfCompilation;
        }
    }
}

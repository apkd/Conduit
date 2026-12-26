#nullable enable

using System;
using System.Globalization;
using System.Reflection;
using System.Threading;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static partial class DetourRuntime
    {
        static string Test(
            (Guid ModuleVersionId, int MetadataToken) key,
            MethodInfo target,
            string canonicalName,
            string declaration,
            MethodInfo replacement)
        {
            MethodDetourSupport.ValidateReplacement(target, replacement);
            // planning compiles both bodies and checks jump reach without writing into the target.
            var targetCode = JitCompiler.GetCode(target);
            var replacementCode = JitCompiler.GetCode(DetourForwarder.MatchTarget(target, replacement));
            var existing = GetActive(key);
            NativePatch.Plan(targetCode, replacementCode.Start, existing?.Patch.Original); // validates without changing the target
            var result = $"Method: {canonicalName}\n"
                   + $"Detourable: {(existing is { IsCallerOwned: true } ? "no; project code owns the active detour, so restore it first" : "yes")}\n"
                   + $"Generated replacement signature: {declaration}\n"
                   + $"Active detour: {(existing == null ? "no" : "yes (" + existing.DisplayName + ")")}";
            return result + GetInliningWarning(target);
        }

        static string Apply(
            (Guid ModuleVersionId, int MetadataToken) key,
            MethodInfo target,
            string signatureHash,
            string canonicalName,
            string declaration,
            MethodInfo replacement,
            byte[] assemblyBytes,
            byte[]? pdbBytes,
            string generatedTypeName,
            string displayName)
        {
            MethodDetourSupport.ValidateReplacement(target, replacement);
            lock (gate)
            {
                active.TryGetValue(key, out var existing);
                if (existing is { IsCallerOwned: true })
                    throw new InvalidOperationException($"Project code already detours `{canonicalName}`. Restore that detour before you apply another.");

                var snapshot = new DetourSnapshot
                {
                    ModuleVersionId = key.ModuleVersionId.ToString("N"),
                    MetadataToken = key.MetadataToken.ToString(CultureInfo.InvariantCulture),
                    SignatureHash = signatureHash,
                    CanonicalName = canonicalName,
                    Declaration = declaration,
                    AssemblyBytes = assemblyBytes,
                    PdbBytes = pdbBytes,
                    GeneratedTypeName = generatedTypeName,
                    DisplayName = displayName,
                };
                Install(target, replacement, canonicalName, displayName, existing, snapshot);
                var result = existing == null
                    ? $"Detoured `{canonicalName}` with `{displayName}`."
                    // the previous one can belong to another agent, who would not notice otherwise
                    : $"Detoured `{canonicalName}` with `{displayName}` instead of `{existing.DisplayName}`.";
                return result + GetInliningWarning(target);
            }
        }

        internal static ActiveDetour Apply(MethodInfo target, MethodInfo replacement)
        {
            if (target == null)
                throw new ArgumentNullException(nameof(target));
            MethodDetourSupport.Validate(target);
            MethodDetourSupport.ValidateReplacement(target, replacement);

            lock (gate)
            {
                var name = target.DeclaringType!.FullName + "." + target.Name;
                if (active.ContainsKey((target.Module.ModuleVersionId, target.MetadataToken)))
                    throw new InvalidOperationException($"`{name}` already has a detour. Restore it before you apply another.");
                return Install(target, replacement, name, replacement.DeclaringType!.FullName + "." + replacement.Name);
            }
        }

        // both entry points hold gate so native writes and ownership changes form one operation.
        static ActiveDetour Install(
            MethodInfo target,
            MethodInfo replacement,
            string canonicalName,
            string displayName,
            ActiveDetour? existing = null,
            DetourSnapshot? snapshot = null)
        {
            installer = SynchronizationContext.Current ?? installer;
            existing?.Follow();
            var destination = DetourForwarder.MatchTarget(target, replacement);
            var code = JitCompiler.GetCode(target);
            var patch = NativePatch.Install(code, destination, existing?.Patch);
            var key = (target.Module.ModuleVersionId, target.MetadataToken);
            var detour = new ActiveDetour(key, target, replacement, destination, patch, code.CanMove, canonicalName, displayName, snapshot);
            active[key] = detour;
            OnActiveChanged();
            return detour;
        }

        internal static void Restore(ActiveDetour detour)
        {
            lock (gate)
            {
                // an old handle can outlive global cleanup and a later replacement of the same target.
                if (!active.TryGetValue(detour.Key, out var current) || !ReferenceEquals(current, detour))
                    return;
                NativePatch.Restore(detour.Patch);
                active.Remove(detour.Key);
                OnActiveChanged();
            }
        }

        internal static string GetInliningWarning(MethodInfo target)
        {
            var implementation = target.GetMethodImplementationFlags();
            if ((implementation & MethodImplAttributes.NoInlining) != 0)
                return string.Empty;

            // the runtime inlines the original IL, so even callers compiled after the patch bypass the entry point.
            // the IL size is only a warning heuristic; the actual inlining decisions are not available here.
            bool aggressive = (implementation & MethodImplAttributes.AggressiveInlining) != 0;
            bool smallEnough = target.GetMethodBody()?.GetILAsByteArray() is { Length: <= JitCompiler.MaxInlinedSize };
            if (!aggressive && !smallEnough)
                return string.Empty;

            return "\nWarning: Unity may inline this method into direct callers, including code compiled after the detour. "
                   + "If callers ignore the detour, detour them instead.";
        }

        static string Restore(
            (Guid ModuleVersionId, int MetadataToken) key,
            string canonicalName)
        {
            lock (gate)
            {
                if (!active.TryGetValue(key, out var detour))
                    return $"`{canonicalName}` has no detour.";
                NativePatch.Restore(detour.Patch);
                active.Remove(key);
                OnActiveChanged();
                return $"Restored the original implementation of `{canonicalName}`. Removed `{detour.DisplayName}`.";
            }
        }
    }
}

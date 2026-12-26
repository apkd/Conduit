#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Conduit
{
    // Projects can put a static Conduit.RecordingProvider directly in Assembly-CSharp.
    // Bind once since game assemblies need not (and generally cannot) reference this Editor assembly.
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    sealed class RecordingHooks
    {
        const string ProviderName = "Conduit.RecordingProvider";
        internal delegate void AudioReader(Span<float> samples);

        internal static readonly RecordingHooks None = new(null);
        static readonly Lazy<RecordingHooks> project = new(() => Discover(
            ScriptAssemblies.Loaded.Select(assembly => assembly.GetType(ProviderName))));

        internal static RecordingHooks Project => project.Value;

        internal readonly Func<bool>? ShouldCaptureFrame;
        internal readonly AudioReader? ReadAudio;
        internal readonly Action<int, bool>? BeginAudio;
        internal readonly Action? EndAudio;

        internal static RecordingHooks Discover(IEnumerable<Type?> candidates)
        {
            Type? provider = null;
            foreach (var type in candidates)
            {
                if (type == null)
                    continue;
                if (provider != null)
                    throw new ToolInputException(
                        $"Multiple `{ProviderName}` classes in `{provider.Assembly.GetName().Name}` and `{type.Assembly.GetName().Name}`.");
                provider = type;
            }
            return provider == null ? None : new(provider);
        }

        RecordingHooks(Type? provider)
        {
            if (provider == null)
                return;
            if (!provider.IsAbstract || !provider.IsSealed || provider.ContainsGenericParameters)
                throw new ToolInputException($"`{ProviderName}` must be a non-generic static class.");

            ShouldCaptureFrame = Bind<Func<bool>>(nameof(ShouldCaptureFrame), "bool ShouldCaptureFrame()");
            ReadAudio = Bind<AudioReader>(nameof(ReadAudio), "void ReadAudio(Span<float> samples)");
            BeginAudio = Bind<Action<int, bool>>(nameof(BeginAudio), "void BeginAudio(int frameRate, bool fixedStep)");
            EndAudio = Bind<Action>(nameof(EndAudio), "void EndAudio()");
            if (ShouldCaptureFrame == null && ReadAudio == null)
                throw new ToolInputException($"`{ProviderName}` must define `ShouldCaptureFrame` or `ReadAudio`.");
            if ((BeginAudio == null) != (EndAudio == null) || BeginAudio != null && ReadAudio == null)
                throw new ToolInputException($"`{ProviderName}` needs `ReadAudio` and both `BeginAudio` and `EndAudio`, or neither of the last two.");

            T? Bind<T>(string name, string signature) where T : Delegate
            {
                try
                {
                    var method = provider.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    return (T?)method?.CreateDelegate(typeof(T));
                }
                catch (Exception exception) when (exception is AmbiguousMatchException or ArgumentException)
                {
                    throw new ToolInputException($"`{ProviderName}` must have exactly one static `{signature}`.", exception);
                }
            }
        }
    }
}

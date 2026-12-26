#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Conduit
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class ViewBurstAsmTool
    {
        static readonly Regex splitSourceFileDirective = new(@"^(?<prefix>\s*\.file\s+\d+\s+)""(?<directory>[^""]*)""\s+""(?<file>[^""]+)""(?<rest>.*)$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);
        static readonly Regex entryPointMethod = new(@"^(?<type>.+), (?<assembly>[^,\]]+), Version=[^\]]*?::(?<method>[^(]+)\(", RegexOptions.CultureInvariant);

        internal static BridgeCommandResult ViewBurstAsm(string targetName, string[]? args = null)
        {
            if (FindBurstType("Unity.Burst.BurstCompiler") == null)
                return BridgeCommandResult.Error("Burst is not available in this project. Install `com.unity.burst` to use `view_burst_asm`.");

            try
            {
                var query = new BurstQuery(args);
                if (targetName.StartsWith("b:", StringComparison.Ordinal))
                {
                    if (BurstListing.IsOpen(targetName) || FindReference(targetName) is not var (known, output))
                        return BridgeCommandResult.Success(BurstListing.Browse(targetName, query));

                    var compiled = Compile(known, output, new(null));
                    return !BurstListing.IsOpen(targetName) // failed, or too large to browse
                        ? compiled
                        : BridgeCommandResult.Success(
                            $"Compiled `{known.DisplayName}` again after a script reload. Its line numbers may have changed.\n{BurstListing.Browse(targetName, query)}");
                }

                var cpu = query.Cpu;
                if (!TryParseOutputTarget(cpu, out var outputTarget))
                    return BridgeCommandResult.Error($"Unknown Burst output target '{cpu}'. Expected x86, wasm32, armv8, armv9, cil, or llvmir.");

                var targets = LoadTargets();
                if (targets.Length == 0)
                    return BridgeCommandResult.Error("No Burst compile targets were found in the current editor domain.");

                var match = BurstTargetMatcher.MatchTarget(targetName, targets);
                return match.Kind switch
                {
                    BurstAsmTargetMatchKind.Matched   => Compile(targets[match.SelectedIndex], outputTarget, query),
                    BurstAsmTargetMatchKind.Ambiguous => BurstTargetMatcher.Ambiguous(targetName, targets, match),
                    _                                 => BurstTargetMatcher.NoMatch(targetName, targets, match),
                };
            }
            catch (Exception exception)
            {
                return BridgeCommandResult.Error(
                    $"Could not inspect Burst output: {BridgeExceptionFormatter.UnwrapTargetInvocationException(exception).Message}"
                );
            }
        }

        // discovery scans every candidate assembly; a domain reload invalidates this assembly-bound target set.
        static BurstTarget[]? cachedTargets;

        static BurstTarget[] LoadTargets()
            => cachedTargets ??= DiscoverTargets();

        // a script reload forgets all listings. an agent wants to see the same place in the new code then.
        static (BurstTarget, BurstOutputTarget)? FindReference(string selector)
        {
            foreach (var target in LoadTargets())
                foreach (var name in new[] { "x86", "wasm32", "armv8", "armv9", "cil", "llvmir" })
                    if (TryParseOutputTarget(name, out var output) && selector.StartsWith(BurstListing.GetReference(target, output), StringComparison.Ordinal))
                        return (target, output);
            return null;
        }

        // Unity 6000.7 moved Burst from its package into the Editor.
        static Type? FindBurstType(string name)
            => Type.GetType($"{name}, UnityEngine.BurstModule")
               ?? Type.GetType($"{name}, UnityEditor.BurstModule")
               ?? Type.GetType($"{name}, Unity.Burst")
               ?? Type.GetType($"{name}, Unity.Burst.Editor");

        static BurstTarget[] DiscoverTargets()
        {
            var compiler = FindBurstType("Unity.Burst.BurstCompiler")!;
            var targets = compiler.GetMethod("GetInspectorEntryPoints", BindingFlags.NonPublic | BindingFlags.Static) is { } getEntryPoints
                ? ReadEntryPoints(getEntryPoints, compiler.GetMethod("GetInspectorDisassembly", BindingFlags.NonPublic | BindingFlags.Static)!)
                : FindExecuteMethods();
            targets.Sort((left, right) => string.Compare(left.DisplayName, right.DisplayName, StringComparison.Ordinal));
            return targets.ToArray();
        }

        static List<BurstTarget> ReadEntryPoints(MethodInfo getEntryPoints, MethodInfo getDisassembly)
        {
            var targets = new List<BurstTarget>();
            foreach (var entryPoint in (IEnumerable)getEntryPoints.Invoke(null, null)!)
            {
                var type = entryPoint.GetType();
                var method = Read("MethodName");
                var options = Read("DefaultOptions");
                var (methodName, declaringTypeName, assemblyName) = ParseEntryPointMethod(method);
                targets.Add(new(
                    displayName: Read("FullName"),
                    methodName: methodName,
                    declaringTypeName: declaringTypeName,
                    jobTypeName: type.GetField("IsStaticMethod")!.GetValue(entryPoint) is true
                        ? declaringTypeName
                        : (string)type.GetProperty("SearchText")!.GetValue(entryPoint)!,
                    assemblyName: assemblyName,
                    getOptions: () => options.Trim() + "\n--disable-safety-checks",
                    getDisassembly: request => (string?)getDisassembly.Invoke(null, new object[] { method, request }) ?? string.Empty
                ));

                string Read(string field) => (string)type.GetField(field)!.GetValue(entryPoint)!;
            }

            return targets;
        }

        /// <summary>Reads text such as "Game.Tools, Assembly-CSharp, Version=0.0.0.0::Square(...)".</summary>
        internal static (string Method, string DeclaringType, string Assembly) ParseEntryPointMethod(string method)
        {
            var match = entryPointMethod.Match(method);
            return (match.Groups["method"].Value, match.Groups["type"].Value, match.Groups["assembly"].Value);
        }

        static List<BurstTarget> FindExecuteMethods()
        {
            var reflectionType = FindBurstType("Unity.Burst.Editor.BurstReflection")!;
            reflectionType.GetMethod("EnsureInitialized", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);

            var assemblies = reflectionType
                .GetField("EditorAssembliesThatCanPossiblyContainJobs", BindingFlags.Public | BindingFlags.Static)!
                .GetValue(null);
            var optionsType = FindBurstType("Unity.Burst.Editor.BurstReflectionAssemblyOptions")!;
            var result = reflectionType
                .GetMethod("FindExecuteMethods", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, new[] { assemblies, Enum.ToObject(optionsType, 0) });
            var compileTargets = (IEnumerable)result!
                .GetType()
                .GetField("CompileTargets", BindingFlags.Public | BindingFlags.Instance)!
                .GetValue(result)!;

            var targets = new List<BurstTarget>();
            foreach (var target in compileTargets)
                if (target.GetType().GetProperty("HasRequiredBurstCompileAttributes")?.GetValue(target) is true)
                    targets.Add(ReadTarget(target));

            return targets;
        }

        static BurstTarget ReadTarget(object target)
        {
            var type = target.GetType();
            var method = (MethodInfo)type.GetField("Method")!.GetValue(target)!;
            var jobType = (Type)type.GetField("JobType")!.GetValue(target)!;
            var options = type.GetField("Options")!.GetValue(target)!;
            var isStaticMethod = type.GetField("IsStaticMethod")!.GetValue(target) is true;
            var displayName = (string)type.GetMethod("GetDisplayName")!.Invoke(target, null)!;
            return new(
                displayName: displayName,
                methodName: method.Name,
                declaringTypeName: method.DeclaringType?.FullName ?? string.Empty,
                jobTypeName: jobType.FullName ?? jobType.Name,
                assemblyName: method.DeclaringType?.Assembly.GetName().Name,
                getOptions: () => GetDefaultOptions(options, isStaticMethod ? method : jobType, displayName),
                getDisassembly: request => GetInspectorDisassembly(method, request),
                canCombineDumps: true
            );
        }

        static BridgeCommandResult Compile(BurstTarget target, BurstOutputTarget outputTarget, BurstQuery query)
        {
            DirtyBurstAssemblyCache();
            var (rawDump, rawListing, rawRemarks, context) = RequestDump(
                target.GetOptions!(), outputTarget, target.GetDisassembly!, target.CanCombineDumps);
            var listing = NormalizeInspectorOutput(rawListing);
            if (BurstOutputFormatter.IsBurstError(listing))
                return BridgeCommandResult.Error(listing.Trim());

            if (string.IsNullOrWhiteSpace(listing))
                return BridgeCommandResult.Error(
                    BurstOutputFormatter.BuildEmptyOutputDiagnostic(target, outputTarget.DisplayName)
                );

            // Preserve the original symbols until references and source evidence have been indexed.
            if (outputTarget.OutputKind == BurstOutputKind.Assembly)
                listing = RenderEnhancedDisassembly(listing, outputTarget.AsmKind);
            if (string.IsNullOrWhiteSpace(listing))
                return BridgeCommandResult.Error(BurstOutputFormatter.BuildEmptyDisassemblyDiagnostic(target));

            var result = new BurstListing(target, outputTarget, context, listing.Trim('\r', '\n'), rawDump, rawRemarks);
            return BridgeCommandResult.Success(result.Publish(query));
        }

        static string GetDefaultOptions(object options, MemberInfo member, string displayName)
        {
            ApplyInspectorOptionOverrides(options);
            var args = new object?[] { member, null, false, true, false };
            var tryGetOptions = options
                .GetType()
                .GetMethod(
                    "TryGetOptions",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(MemberInfo), typeof(string).MakeByRefType(), typeof(bool), typeof(bool), typeof(bool) },
                    null
                )!;

            if (tryGetOptions.Invoke(options, args) is not true)
                throw new InvalidOperationException($"Burst compiler options were not available for '{displayName}'.");

            return (string?)args[1] ?? string.Empty;
        }

        static string GetInspectorDisassembly(MethodInfo method, string options) =>
            (string?)Type.GetType("Unity.Burst.LowLevel.BurstCompilerService, UnityEngine.CoreModule", true)!
                .GetMethod("GetDisassembly", BindingFlags.Static | BindingFlags.Public)!
                .Invoke(null, new object[] { method, options })
            ?? string.Empty;

        static void DirtyBurstAssemblyCache()
        {
            try
            {
                var command = (string?)FindBurstType("Unity.Burst.BurstCompilerOptions")
                    ?.GetField("CompilerCommandDirtyAllAssemblies", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                    ?.GetValue(null);
                if (string.IsNullOrWhiteSpace(command))
                    return;

                FindBurstType("Unity.Burst.BurstCompiler")
                    ?.GetMethod("SendCommandToCompiler", BindingFlags.Static | BindingFlags.NonPublic)
                    ?.Invoke(null, new object?[] { command, null });
            }
            catch (Exception)
            {
                // older Burst versions may not expose this command; the Inspector disassembly call still works without it.
            }
        }

        static string RenderEnhancedDisassembly(string disassembly, string asmKindName)
        {
            disassembly = NormalizeSourceFileDirectives(disassembly);
            var disassemblerType = FindBurstType("Unity.Burst.Editor.BurstDisassembler")!;
            var asmKindType = FindBurstType("Unity.Burst.Editor.BurstDisassembler+AsmKind")!;
            var asmKind = Enum.Parse(asmKindType, asmKindName);
            var disassembler = Activator.CreateInstance(disassemblerType)!;

            disassemblerType
                .GetMethod("Initialize", new[] { typeof(string), asmKindType, typeof(bool), typeof(bool), typeof(bool) })!
                .Invoke(disassembler, new[] { disassembly, asmKind, true, false, false });

            return (string?)disassemblerType.GetMethod("RenderFullText")!.Invoke(disassembler, null)
                   ?? disassembly;
        }

        internal static (string RawDump, string RawListing, string RawRemarks, BurstCompilationContext Context) RequestDump(
            string defaultOptions,
            BurstOutputTarget target,
            Func<string, string> getDisassembly,
            bool canCombineDumps = true)
        {
            var output = BuildInspectorOptions(defaultOptions, target.CompilerTarget, target.DebugLevel, target.Dump);
            var context = BurstCompilationParser.ParseCompilationContext(output, target.Name);
            if (target.OutputKind == BurstOutputKind.Cil)
            {
                var cil = Read(output);
                return (cil, cil, string.Empty, context);
            }

            string listing, remarks;
            // Unity 6000.7 throws when a request has two results, and has crashed while it logged that exception.
            if (canCombineDumps)
            {
                var dump = Read(output + ",IRPassAnalysis");
                if (TrySplitDump(dump, target, out listing, out remarks))
                    return (dump, listing, remarks, context);
            }

            // Older Burst versions may reject combined flags or omit the requested listing.
            listing = Read(output);
            if (string.IsNullOrWhiteSpace(listing) || BurstOutputFormatter.IsBurstError(listing))
                return (listing, listing, string.Empty, context);

            remarks = Read(BuildInspectorOptions(defaultOptions, target.CompilerTarget, "1", "IRPassAnalysis"));
            return (remarks + listing, listing, remarks, context);

            string Read(string options)
            {
                try
                {
                    return getDisassembly(options);
                }
                catch (Exception exception)
                {
                    return "Failed to compile: " + BridgeExceptionFormatter.UnwrapTargetInvocationException(exception);
                }
            }
        }

        static bool TrySplitDump(string dump, BurstOutputTarget target, out string listing, out string remarks)
        {
            listing = dump;
            remarks = string.Empty;
            var readingRemarks = false;
            for (int start = 0, end; start < dump.Length; start = end + 1)
            {
                end = dump.IndexOf('\n', start);
                if (end < 0)
                    end = dump.Length;
                var line = dump.AsSpan(start, end - start).Trim();
                if (!readingRemarks)
                {
                    if (line.IsEmpty || line.StartsWith("---", StringComparison.Ordinal))
                        continue;
                    if (line.StartsWith("Failed to compile:", StringComparison.Ordinal)
                        || line.StartsWith("Invalid value ", StringComparison.Ordinal))
                        return !dump.Contains($"Invalid value `{target.Dump},IRPassAnalysis` for option `dump=`", StringComparison.Ordinal);

                    // A listing without any optimization remarks is normal.
                    if (!line.StartsWith("Remark Type:", StringComparison.Ordinal))
                        return true;
                    readingRemarks = true;
                }

                // There is no closing separator. Match the directive, not text inside a remark.
                if (target.OutputKind == BurstOutputKind.Assembly
                        ? line.SequenceEqual(".text".AsSpan())
                        : line.StartsWith("; ModuleID = ", StringComparison.Ordinal))
                {
                    listing = dump[start..];
                    remarks = dump[..start];
                    return true;
                }
            }

            return dump.Contains("Failed to compile:", StringComparison.Ordinal)
                   || BurstOutputFormatter.IsBurstDiagnostic(dump);
        }

        internal static void ReadOptimizationRemarks(string rawRemarks, BurstAsmStats stats)
        {
            var remarks = NormalizeInspectorOutput(rawRemarks);
            if (BurstOutputFormatter.IsBurstError(remarks))
                stats.RemarksError = BurstOutputFormatter.FirstLine(BurstOutputFormatter.SimplifyBurstDiagnostic(remarks));
            else
                BurstCompilationParser.ParseOptimizationRemarks(remarks, stats.OptimizationRemarks);
        }

        static string NormalizeInspectorOutput(string raw)
        {
            if (raw.Contains("Burst timings"))
            {
                var start = raw.IndexOf("While compiling", StringComparison.Ordinal);
                if (start > 0)
                    raw = raw[start..];
            }
            return raw.IndexOf('\t') < 0 ? raw : raw.Replace("\t", "        ");
        }

        // Burst's renderer expects one quoted path and otherwise mistakes the directory for the filename.
        internal static string NormalizeSourceFileDirectives(string disassembly) =>
            splitSourceFileDirective.Replace(disassembly, static match =>
            {
                var directory = match.Groups["directory"].Value.TrimEnd('/', '\\');
                var file = match.Groups["file"].Value.TrimStart('/', '\\');
                var path = directory.Length == 0 ? file : directory + "/" + file;
                return $"{match.Groups["prefix"].Value}\"{path}\"{match.Groups["rest"].Value}";
            });

        internal static void ApplyInspectorOptionOverrides(object options)
        {
            SetBool(options, "EnableBurstSafetyChecks", false);
            SetBool(options, "ForceEnableBurstSafetyChecks", false);
            SetBool(options, "EnableBurstDebug", false);
        }

        static void SetBool(object target, string name, bool value)
        {
            var property = target.GetType()
                .GetProperty(
                    name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                );
            if (property?.CanWrite == true)
                property.SetValue(target, value);
        }

        internal static bool TryParseOutputTarget(string? selector, out BurstOutputTarget target)
        {
            // explicit targets keep reports reproducible when the same project is inspected from different editor hosts.
            switch (selector?.Trim().ToLowerInvariant())
            {
                case null or "" or "x86":
                    target = new("x86", "AVX2", "Intel");
                    return true;
                case "wasm32":
                    target = new("wasm32", "WASM32", "Wasm");
                    return true;
                case "armv8":
                    target = new("armv8", "ARMV8A_AARCH64_HALFFP", "ARM");
                    return true;
                case "armv9":
                    target = new("armv9", "ARMV9A", "ARM");
                    return true;
                case "cil":
                    target = new("cil", "Auto", BurstOutputKind.Cil);
                    return true;
                case "llvmir":
                    target = new("llvmir", "Auto", BurstOutputKind.OptimizedLlvmIr);
                    return true;
                default:
                    target = default;
                    return false;
            }
        }

        internal static string BuildInspectorOptions(string defaultOptions, string compilerTarget = "AVX2")
            => BuildInspectorOptions(defaultOptions, compilerTarget, "2", "Asm");

        static string BuildInspectorOptions(string defaultOptions, string compilerTarget, string debugLevel, string dump)
        {
            using var pooledBuilder = ConduitPool.GetStringBuilder(out var builder);
            builder.Append(defaultOptions.Trim());
            Append("--disable-warnings=BC1370;BC1322");
            AppendValue("--target=", compilerTarget);
            AppendValue("--debug=", debugLevel);
            AppendValue("--dump=", dump);
            return builder.ToString();

            void Append(string option)
            {
                if (builder.Length > 0)
                    builder.Append('\n');

                builder.Append(option);
            }

            void AppendValue(string prefix, string value)
            {
                if (builder.Length > 0)
                    builder.Append('\n');

                builder.Append(prefix).Append(value);
            }
        }

    }
}

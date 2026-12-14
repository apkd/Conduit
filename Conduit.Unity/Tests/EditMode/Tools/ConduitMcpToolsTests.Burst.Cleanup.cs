#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NUnit.Framework;
using Conduit;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

public sealed partial class ConduitMcpToolsTests
{
    [Test]
    public void ViewBurstAsmOutput_EmptyDisassemblyReportsCompileFailure()
    {
        var target = new BurstTarget("Example.BrokenJob - (IJob)", "Execute", "Example", "Example.BrokenJob");

        var diagnostic = BurstOutputFormatter.BuildEmptyDisassemblyDiagnostic(target);

        Assert.That(diagnostic, Is.EqualTo("Failed to compile 'BrokenJob - (IJob)': Burst returned no assembly or diagnostic text."));
        Assert.That(diagnostic, Does.Not.Contain("Burst Inspector"));
    }

    [Test]
    public void ViewBurstAsmCleanup_JoinsSplitSourceFileDirectives()
    {
        var input = string.Join("\n",
            ".file \"main\"",
            ".file 3 \"./Library/PackageCache/com.unity.collections/Unity.Collections\" \"AllocatorManager.cs\"",
            ".file 8 \"/build/Runtime/Jobs/Managed\" \"IJob.cs\" checksum 1");

        var result = ViewBurstAsmTool.NormalizeSourceFileDirectives(input);

        Assert.That(result, Is.EqualTo(string.Join("\n",
            ".file \"main\"",
            ".file 3 \"./Library/PackageCache/com.unity.collections/Unity.Collections/AllocatorManager.cs\"",
            ".file 8 \"/build/Runtime/Jobs/Managed/IJob.cs\" checksum 1")));
    }

    [Test]
    public void ViewBurstAsmCleanup_CompactsManagedSymbolsAndSourceLocations()
    {
        const string hash = "7435d70d723590c51e89202ae2f9be71";
        const string testAssembly = "BurstCanvasProject.Tests.RuntimeCommon, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null";
        const string runtimeAssembly = "BurstCanvas.Runtime, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null";
        var jumpSymbol =
            "BurstCanvas.BurstBrainRuntimeTraversal`2" +
            "[[BurstCanvas.TrackedGraphTestActionBlock+Wrapper, " + testAssembly + "]," +
            "[BurstCanvas.TrackedGraphTestConditionBlock+Wrapper, " + testAssembly + "]], " +
            runtimeAssembly +
            ".AbortFsmState(" +
            "BurstCanvas.NativeBurstBrainProgram&, " + runtimeAssembly + " program, " +
            "BurstCanvas.NativeBurstBrainInstance&, " + runtimeAssembly + " instance, " +
            "BurstCanvas.FsmStateRuntimeNode&, " + runtimeAssembly + " node, " +
            "BurstCanvas.RawExecutionContext&, " + runtimeAssembly + " context) -> " +
            "System.Boolean, mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089_" +
            hash +
            " from " +
            runtimeAssembly +
            "@@32";
        var stringReferenceSymbol =
            "BurstCanvas.BurstBrainRuntimeTraversal`2<" +
            "BurstCanvas.TrackedGraphTestActionBlock.Wrapper," +
            "BurstCanvas.TrackedGraphTestConditionBlock.Wrapper>" +
            ".ExecuteFsmEnterHook(" +
            "ref BurstCanvas.NativeBurstBrainProgram program, " +
            "ref BurstCanvas.NativeBurstBrainInstance instance, " +
            "ref BurstCanvas.FsmEnterHookRuntimeNode node, " +
            "ref BurstCanvas.RawExecutionContext context) -> " +
            "BurstCanvas.NodeResultValue_" +
            hash +
            " from " +
            runtimeAssembly +
            ".string.IL_0036";
        var input = string.Join("\n",
            "        # BurstString.cs(797, 1)                while (digPos < 0)",
            "        .globl        burst.initialize.statics.660453e77e7446c547511a17e62a4458",
            "        burst.initialize.statics.660453e77e7446c547511a17e62a4458:",
            "        .ascii        \" /EXPORT:660453e77e7446c547511a17e62a4458\"",
            "        jmp               \"" + jumpSymbol + "\"",
            "        lea               rcx, [rip + \"" + stringReferenceSymbol + "\"+2]");

        var result = string.Join("\n", input.Split('\n').Select(l => BurstSymbolFormatter.CleanLine(l.Trim())));

        Assert.That(result, Is.EqualTo(string.Join("\n",
            "# BurstString.cs:797                while (digPos < 0)",
            ".globl        burst.initialize.statics.660453e7",
            "burst.initialize.statics.660453e7:",
            ".ascii        \" /EXPORT:660453e7\"",
            "jmp               \"BurstBrainRuntimeTraversal<TrackedGraphTestActionBlock+Wrapper,TrackedGraphTestConditionBlock+Wrapper>.AbortFsmState(NativeBurstBrainProgram& program, NativeBurstBrainInstance& instance, FsmStateRuntimeNode& node, RawExecutionContext& context) -> bool\"",
            "lea               rcx, [rip + \"BurstBrainRuntimeTraversal<TrackedGraphTestActionBlock.Wrapper,TrackedGraphTestConditionBlock.Wrapper>.ExecuteFsmEnterHook(ref NativeBurstBrainProgram program, ref NativeBurstBrainInstance instance, ref FsmEnterHookRuntimeNode node, ref RawExecutionContext context) -> NodeResultValue.string.IL_0036\"+2]")));
    }

    [Test]
    public void ViewBurstAsmOutput_SimplifiesHeaderLine()
    {
        var target = new BurstTarget(
            "UnityEngine.Rendering.Universal.ShadowUtility.GenerateInteriorMesh(Unity.Collections.NativeArray`1[UnityEngine.Rendering.Universal.ShadowUtility.ShadowMeshVertex]&, Unity.Collections.NativeArray`1[System.Int32]&, UnityEngine.Rendering.Universal.ShadowEdge&, System.Int32&)",
            "GenerateInteriorMesh",
            "",
            ""
        );

        var output = BurstDetails(target, "ret");
        Assert.That(output, Does.Contain("GenerateInteriorMesh(NativeArray<ShadowMeshVertex>&, NativeArray<int>&, ShadowEdge&, int&)"));
    }
}

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
#if ENABLE_CORECLR
using System.Runtime.Loader;
#endif
using System.Threading;
using System.Threading.Tasks;
using Conduit;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

public sealed partial class DetourRuntimeTests
{
    [Test]
    public void MethodDetour_RestoresOnlyItsOwnRegistration()
    {
        var original = Target(7);
        var count = DetourRuntime.ActiveCount;
        using var first = new MethodDetour(Method(nameof(Target)), Method(nameof(Replacement)));
        Assert.That(Target(7), Is.EqualTo(Replacement(7)));
        Assert.That(DetourRuntime.ActiveCount, Is.EqualTo(count + 1));
        Assert.That(DetourRuntime.ActiveMethodNames, Does.Contain(typeof(DetourRuntimeTests).FullName + "." + nameof(Target)));
        first.Dispose();
        first.Dispose();
        Assert.That(Target(7), Is.EqualTo(original));

        using var second = new MethodDetour(Method(nameof(Target)), Method(nameof(Replacement)));
        first.Dispose();
        Assert.That(Target(7), Is.EqualTo(Replacement(7)));
        Assert.That(DetourRuntime.ActiveCount, Is.EqualTo(count + 1));
        second.Dispose();
        Assert.That(DetourRuntime.ActiveCount, Is.EqualTo(count));
    }

    [Test]
    public void MethodDetour_RejectsConflictsAndSurvivesExternalRestoration()
    {
        var original = Target(7);
        var snapshots = DetourRuntime.GetSnapshots().Length;
        using var first = new MethodDetour(Method(nameof(Target)), Method(nameof(Replacement)));
        Assert.Throws<InvalidOperationException>(() => new MethodDetour(Method(nameof(Target)), Method(nameof(Replacement))));
        Assert.That(Target(7), Is.EqualTo(Replacement(7)));
        Assert.That(DetourRuntime.GetSnapshots(), Has.Length.EqualTo(snapshots));

        DetourRuntime.RestoreAll();
        Assert.That(Target(7), Is.EqualTo(original));
        using var second = new MethodDetour(Method(nameof(Target)), Method(nameof(Replacement)));
        first.Dispose();
        Assert.That(Target(7), Is.EqualTo(Replacement(7)));
    }

    [Test]
    public void MethodDetour_ResolvesPrivateMethodsAndOverloadsByName()
    {
        var type = typeof(DetourRuntimeTests);
        var original = OverloadedTarget(7);
        Assert.Throws<AmbiguousMatchException>(() => new MethodDetour(type, nameof(OverloadedTarget), type, nameof(Replacement)));
        using (new MethodDetour(type, nameof(OverloadedTarget), type, nameof(Replacement), new[] { typeof(int) }))
            Assert.That(OverloadedTarget(7), Is.EqualTo(Replacement(7)));
        Assert.That(OverloadedTarget(7), Is.EqualTo(original));

        using (new MethodDetour(type, nameof(OverloadedTarget), type, nameof(ParameterlessReplacement), Type.EmptyTypes))
            Assert.That(OverloadedTarget(), Is.EqualTo(ParameterlessReplacement()));

        using (new MethodDetour(type.FullName + "." + nameof(Target), type.FullName + "." + nameof(Replacement)))
            Assert.That(Target(7), Is.EqualTo(Replacement(7)));

        using (new MethodDetour(
                   typeof(ReferenceReceiver).FullName + "." + nameof(ReferenceReceiver.Target),
                   type.FullName + "." + nameof(ReferenceReceiverReplacement)))
        {
            var receiver = new ReferenceReceiver(4);
            Assert.That(receiver.Target(7), Is.EqualTo(ReferenceReceiverReplacement(receiver, 7)));
        }
    }

    // .NET compiles these methods again while the test calls them, because they are not part of a script or package
    [Test]
    public async Task MethodDetour_StaysWhenAMethodIsCompiledAgain()
    {
        object bounds = new Bounds(Vector3.one, Vector3.one);
        object content = new GUIContent("content");
        Func<long, string> format = EditorUtility.FormatBytes; // a direct call can be inlined
        var calls = new Func<string?>[] { bounds.ToString, content.ToString, () => format(5000L) };
        var originals = calls.Select(static call => call()).ToArray();
        using (new MethodDetour(typeof(Bounds).GetMethod(nameof(ToString), Type.EmptyTypes)!, Method(nameof(BoundsReplacement))))
        using (new MethodDetour(typeof(GUIContent).GetMethod(nameof(ToString))!, Method(nameof(ContentReplacement))))
        using (new MethodDetour(typeof(EditorUtility).GetMethod(nameof(EditorUtility.FormatBytes), new[] { typeof(long) })!, Method(nameof(FormatReplacement))))
        {
            for (var time = Stopwatch.StartNew(); time.ElapsedMilliseconds < 1000; await Task.Delay(5))
                for (var count = 0; count < 40; count++)
                    foreach (var call in calls)
                        call();
            await Task.Delay(500);
            Assert.That(calls.Select(static call => call()), Is.All.EqualTo("replaced"));
        }
        Assert.That(calls.Select(static call => call()), Is.EqualTo(originals));
    }

    // both runtimes pass the address for a large result after the receiver, but before the parameters of a static method
    [Test]
    public void MethodDetour_ReturnsStructsFromInstanceMethods()
    {
        var receiver = new ReferenceReceiver(4);
        var value = new ValueReceiver(5);
        var original = receiver.Scale(2);
        using (new MethodDetour(typeof(ReferenceReceiver).GetMethod(nameof(ReferenceReceiver.Scale))!, Method(nameof(ReferenceScaleReplacement))))
        using (new MethodDetour(typeof(ReferenceReceiver).GetMethod(nameof(ReferenceReceiver.Move))!, Method(nameof(MoveReplacement))))
        using (new MethodDetour(typeof(ValueReceiver).GetMethod(nameof(ValueReceiver.Scale))!, Method(nameof(ValueScaleReplacement))))
        {
            Assert.That(receiver.Scale(2), Is.EqualTo(ReferenceScaleReplacement(receiver, 2)));
            Assert.That(receiver.Move(Vector3.up, "axis"), Is.EqualTo(MoveReplacement(receiver, Vector3.up, "axis")));
            Assert.That(value.Scale(2), Is.EqualTo(ValueScaleReplacement(ref value, 2)));
            Assert.That((receiver.Offset, value.Offset), Is.EqualTo((4, 5)));
        }
        Assert.That(receiver.Scale(2), Is.EqualTo(original));
    }

    static Matrix4x4 ReferenceScaleReplacement(ReferenceReceiver @this, float factor) => Matrix4x4.Translate(Vector3.one * (@this.Offset * factor));
    static Matrix4x4 ValueScaleReplacement(ref ValueReceiver @this, float factor) => Matrix4x4.Translate(Vector3.right * (@this.Offset * factor));
    static Vector3 MoveReplacement(ReferenceReceiver @this, Vector3 delta, string axis) => delta * (@this.Offset + axis.Length);

    [Test]
    public unsafe void MethodDetour_ReturnsStructsFromMethodsWithPointers()
    {
        var receiver = new ReferenceReceiver(4);
        delegate*<int, int> increment = &Increment;
        var number = 7;
        Func<delegate*<int, int>[]> more = static () => new delegate*<int, int>[] { &Increment };
        var types = ReflectionQueryEngine.LoadIndexForHelpers().Count;
        using (new MethodDetour(typeof(ReferenceReceiver).GetMethod(nameof(ReferenceReceiver.Apply))!, Method(nameof(ApplyReplacement))))
            Assert.That(receiver.Apply(increment, ref increment, &number, more), Is.EqualTo(new Vector3(5, 6, 8)));
        Assert.That(ReflectionQueryEngine.LoadIndexForHelpers().Count, Is.EqualTo(types), "Agents find the types that detours need.");
    }

    static unsafe Vector3 ApplyReplacement(
        ReferenceReceiver @this, delegate*<int, int> first, ref delegate*<int, int> second, int* third, Func<delegate*<int, int>[]> more)
        => new(first(@this.Offset), second(5), more()[0](*third));

    [Test]
    public void MethodDetour_RejectsStructsThatContainFunctionPointers()
        => Assert.Throws<NotSupportedException>(() =>
            new MethodDetour(typeof(ReferenceReceiver).GetMethod(nameof(ReferenceReceiver.Combine))!, Method(nameof(CombineReplacement))));

    static unsafe Vector3 CombineReplacement(ReferenceReceiver @this, (int, delegate*<int, int>[]) pair) => Vector3.one;

    [Test]
    public void VirtualEngineMethodsNeedNoCallBeforeTheirFirstDetour()
    {
        var methods = typeof(Transform).Assembly.GetTypes()
            .Where(static type => type is { IsClass: true, ContainsGenericParameters: false })
            .SelectMany(static type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(static method => method is { IsVirtual: true, IsAbstract: false, ContainsGenericParameters: false } && method.GetMethodBody() != null)
            .ToArray();
        Assert.That(methods, Is.Not.Empty);
        foreach (var method in methods)
            Assert.DoesNotThrow(() => JitCompiler.GetCode(method));
    }

#if ENABLE_CORECLR
    [Test]
    public void MethodDetour_RetainsTheAssemblyCalledByAForwarder()
    {
        var (detour, replacement) = Install();
        using (detour)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.That(replacement.IsAlive, Is.True);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (MethodDetour, WeakReference) Install()
        {
            var image = EmittedAssembly.Build("ConduitDetour_" + Guid.NewGuid().ToString("N"), module =>
            {
                var type = module.DefineType("Replacement");
                var il = type.DefineMethod("Scale", MethodAttributes.Public | MethodAttributes.Static,
                    typeof(Matrix4x4), new[] { typeof(ReferenceReceiver), typeof(float) }).GetILGenerator();
                il.Emit(System.Reflection.Emit.OpCodes.Call, typeof(Matrix4x4).GetProperty(nameof(Matrix4x4.identity))!.GetMethod!);
                il.Emit(System.Reflection.Emit.OpCodes.Ret);
                type.CreateType();
            });
            var context = new AssemblyLoadContext(null, isCollectible: true);
            context.Resolving += Resolve;
            try
            {
                using var stream = new System.IO.MemoryStream(image);
                var assembly = context.LoadFromStream(stream);
                var detour = new MethodDetour(typeof(ReferenceReceiver).GetMethod(nameof(ReferenceReceiver.Scale))!,
                    assembly.GetType("Replacement")!.GetMethod("Scale")!);
                return (detour, new WeakReference(assembly));
            }
            finally
            {
                context.Resolving -= Resolve;
                context.Unload();
            }

            static Assembly? Resolve(AssemblyLoadContext _, AssemblyName name)
                => name.Name == typeof(ReferenceReceiver).Assembly.GetName().Name ? typeof(ReferenceReceiver).Assembly : null;
        }
    }

    [Test]
    public void MethodDetour_RejectsMethodsThatNativeCodeCalls()
        => Assert.Throws<NotSupportedException>(() => new MethodDetour(Method(nameof(NativeCallback)), Method(nameof(Replacement))));

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    static int NativeCallback(int value) => value;
#endif

    static string BoundsReplacement(ref Bounds @this) => "replaced";
    static string ContentReplacement(GUIContent @this) => "replaced";
    static string FormatReplacement(long bytes) => "replaced";

    [Test]
    public void MethodDetour_ReportsMissingNamesWithoutChangingTheTarget()
    {
        var type = typeof(DetourRuntimeTests);
        var original = Target(7);
        Assert.Throws<MissingMethodException>(() => new MethodDetour(type, "MissingMethod", type, nameof(Replacement)));
        Assert.Throws<MissingMethodException>(() => new MethodDetour(type, nameof(Target), type, "MissingMethod"));
        Assert.Throws<TypeLoadException>(() => new MethodDetour("MissingType.Target", type.FullName + "." + nameof(Replacement)));
        Assert.Throws<ArgumentException>(() => new MethodDetour("Target", "Replacement"));
        Assert.That(Target(7), Is.EqualTo(original));
    }

    [Test]
    public void MethodDetour_PreservesReferenceAndValueReceivers()
    {
        var type = typeof(DetourRuntimeTests);
        var receiver = new ReferenceReceiver(4);
        var other = new ReferenceReceiver(8);
        var original = receiver.Target(7);
        using (new MethodDetour(typeof(ReferenceReceiver), nameof(ReferenceReceiver.Target), type, nameof(ReferenceReceiverReplacement)))
        {
            Assert.That(receiver.Target(7), Is.EqualTo(ReferenceReceiverReplacement(receiver, 7)));
            Assert.That(other.Target(7), Is.EqualTo(ReferenceReceiverReplacement(other, 7)));
        }
        Assert.That(receiver.Target(7), Is.EqualTo(original));

        var value = new ValueReceiver(4);
        using (new MethodDetour(typeof(ValueReceiver), nameof(ValueReceiver.Target), type, nameof(ValueReceiverReplacement)))
            Assert.That(value.Target(7), Is.EqualTo(ValueReceiverReplacement(ref value, 7)));
        Assert.That(value.Target(7), Is.EqualTo(original));

        IDetourReceiver explicitReceiver = new ExplicitReceiver();
        using (new MethodDetour(typeof(ExplicitReceiver), typeof(IDetourReceiver).FullName!.Replace('+', '.') + ".Invoke", type, nameof(ExplicitReplacement)))
            Assert.That(explicitReceiver.Invoke(7), Is.EqualTo(ExplicitReplacement((ExplicitReceiver)explicitReceiver, 7)));
    }

    [Test]
    public void MethodDetour_PreservesRefOutAndReadonlyParameters()
    {
        var type = typeof(DetourRuntimeTests);
        var expectedValue = 3;
        var input = 7;
        var expectedResult = ByRefReplacement(ref expectedValue, out var expectedOutput, in input);
        using (new MethodDetour(type, nameof(ByRefTarget), type, nameof(ByRefReplacement),
                   new[] { typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType() }))
        {
            var value = 3;
            Assert.That(ByRefTarget(ref value, out var output, in input), Is.EqualTo(expectedResult));
            Assert.That(value, Is.EqualTo(expectedValue));
            Assert.That(output, Is.EqualTo(expectedOutput));
        }
    }

    [Test]
    public void MethodDetour_RejectsInvalidSignaturesBeforeChangingCode()
    {
        var target = Method(nameof(Target));
        var original = Target(7);
        var count = DetourRuntime.ActiveCount;
        Assert.Throws<ArgumentNullException>(() => new MethodDetour(null!, target));
        Assert.Throws<ArgumentNullException>(() => new MethodDetour(target, (MethodInfo)null!));
        Assert.Throws<ArgumentException>(() => new MethodDetour(target, target));
        Assert.Throws<ArgumentException>(() => new MethodDetour(target, typeof(ReferenceReceiver).GetMethod(nameof(ReferenceReceiver.Target))!));
        Assert.Throws<ArgumentException>(() => new MethodDetour(target, Method(nameof(ParameterlessReplacement))));
        Assert.Throws<ArgumentException>(() => new MethodDetour(target, Method(nameof(WrongReturnReplacement))));
        Assert.Throws<ArgumentException>(() => new MethodDetour(target, Method(nameof(WrongParameterReplacement))));
        Assert.Throws<ArgumentException>(() => new MethodDetour(Method(nameof(ByRefTarget)), Method(nameof(WrongByRefReplacement))));
        Assert.Throws<ArgumentException>(() => new MethodDetour(Method(nameof(RefReadonlyTarget)), Method(nameof(RefReplacement))));
        Assert.Throws<ArgumentException>(() => new MethodDetour(typeof(ValueReceiver).GetMethod(nameof(ValueReceiver.Target))!, Method(nameof(WrongReceiverReplacement))));
        Assert.Throws<NotSupportedException>(() => new MethodDetour(Method(nameof(GenericTarget)).MakeGenericMethod(typeof(int)), Method(nameof(Replacement))));
        Assert.That(Target(7), Is.EqualTo(original));
        Assert.That(DetourRuntime.ActiveCount, Is.EqualTo(count));
    }

    [Test]
    public unsafe void MethodDetour_PreservesAdvancedSignaturesAndRejectsDifferentFunctionPointers()
    {
        var values = new[] { 3, 7 };
        using (new MethodDetour(Method(nameof(SpanTarget)), Method(nameof(SpanReplacement))))
            Assert.That(SpanTarget(values), Is.EqualTo(SpanReplacement(values)));
        using (new MethodDetour(Method(nameof(SpanReturnTarget)), Method(nameof(SpanReturnReplacement))))
            Assert.That(SpanReturnTarget(values)[0], Is.EqualTo(SpanReturnReplacement(values)[0]));
        using (new MethodDetour(Method(nameof(RefTarget)), Method(nameof(RefReplacement))))
            Assert.That(RefTarget(), Is.EqualTo(RefReplacement()));
        using (new MethodDetour(Method(nameof(RefReadonlyTarget)), Method(nameof(RefReadonlyReplacement))))
            Assert.That(RefReadonlyTarget(), Is.EqualTo(RefReadonlyReplacement()));
        using (new MethodDetour(Method(nameof(PointerTarget)), Method(nameof(PointerReplacement))))
        {
            var value = 7;
            Assert.That(PointerTarget(&value), Is.EqualTo(PointerReplacement(&value)));
        }
        delegate*<int, int> operation = &Increment;
        var original = FunctionPointerTarget(operation, 7);
        Assert.Throws<ArgumentException>(() => new MethodDetour(Method(nameof(FunctionPointerTarget)), Method(nameof(WrongFunctionPointerReplacement))));
        Assert.That(FunctionPointerTarget(operation, 7), Is.EqualTo(original));
        using (new MethodDetour(typeof(DetourRuntimeTests), nameof(FunctionPointerTarget), typeof(DetourRuntimeTests), nameof(FunctionPointerReplacement)))
            Assert.That(FunctionPointerTarget(operation, 7), Is.EqualTo(FunctionPointerReplacement(operation, 7)));
        Assert.That(FunctionPointerTarget(operation, 7), Is.EqualTo(original));
    }

    static MethodInfo Method(string name)
        => typeof(DetourRuntimeTests).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;

    [TestCase(nameof(OutCallback), nameof(SameCallback), true)]
    [TestCase(nameof(OutCallback), nameof(StdcallCallback), false)]
    [TestCase(nameof(OutCallback), nameof(InCallback), false)]
    [TestCase(nameof(OutCallback), nameof(RefCallback), false)]
    [TestCase(nameof(CallbackList), nameof(SameCallbackList), true)]
    [TestCase(nameof(CallbackList), nameof(StdcallCallbackList), false)]
    public void MethodDetour_ComparesConventionsAndModifiersOfFunctionPointers(string target, string replacement, bool matches)
        => Assert.That(
            () => MethodDetourSupport.ValidateReplacement(Method(target), Method(replacement)),
            matches ? Throws.Nothing : Throws.ArgumentException
        );

    static unsafe void OutCallback(delegate* unmanaged[Cdecl]<out int, void> callback) { }
    static unsafe void SameCallback(delegate* unmanaged[Cdecl]<out int, void> callback) { }
    static unsafe void StdcallCallback(delegate* unmanaged[Stdcall]<out int, void> callback) { }
    static unsafe void InCallback(delegate* unmanaged[Cdecl]<in int, void> callback) { }
    static unsafe void RefCallback(delegate* unmanaged[Cdecl]<ref int, void> callback) { }
    static unsafe void CallbackList(List<delegate* unmanaged[Cdecl]<int, void>[]> callbacks) { }
    static unsafe void SameCallbackList(List<delegate* unmanaged[Cdecl]<int, void>[]> callbacks) { }
    static unsafe void StdcallCallbackList(List<delegate* unmanaged[Stdcall]<int, void>[]> callbacks) { }

    [Test]
    public void MethodDetour_RejectsAnInheritedAliasOfTheTarget()
    {
        var (target, replacement) = DetourRuntime.ResolveMethods(
            typeof(AliasBase), nameof(AliasBase.Echo), typeof(AliasChild), nameof(AliasChild.Echo), null);
        Assert.Throws<ArgumentException>(() => MethodDetourSupport.ValidateReplacement(target, replacement));
    }

    class AliasBase
    {
        public static int Echo(int input) => input;
    }

    sealed class AliasChild : AliasBase { }

    [Test]
    public void NamedDetour_SelectsTheMatchingCallbackConvention()
    {
        var type = typeof(DetourRuntimeTests);
        var (target, replacement) = DetourRuntime.ResolveMethods(type, nameof(OutCallback), type, nameof(CallbackOverload), null);
        MethodDetourSupport.ValidateReplacement(target, replacement);
    }

    static unsafe void CallbackOverload(delegate* unmanaged[Cdecl]<out int, void> callback) { }
    static unsafe void CallbackOverload(delegate* unmanaged[Stdcall]<out int, void> callback) { }

    [Test]
    public void MethodDetour_DistinguishesVectorsFromArraysWithLowerBounds()
        => Assert.That(SignatureType.Matches(typeof(int[]), typeof(int).MakeArrayType(1)), Is.False);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int OverloadedTarget(int value) => value + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int OverloadedTarget() => 3;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ParameterlessReplacement() => 9;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ByRefTarget(ref int value, out int output, in int input)
    {
        value += input;
        output = value;
        return value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ByRefReplacement(ref int value, out int output, in int input)
    {
        value *= input;
        output = value + input;
        return output - 1;
    }

    static long WrongReturnReplacement(int value) => value;
    static int WrongParameterReplacement(long value) => (int)value;
    static int WrongReceiverReplacement(ValueReceiver receiver, int value) => receiver.Offset + value;
    static int WrongByRefReplacement(ref int value, ref int output, in int input) => value + output + input;
    static unsafe int WrongFunctionPointerReplacement(delegate*<long, int> operation, int value) => operation(value);
    static T GenericTarget<T>(T value) => value;

    interface IDetourReceiver
    {
        int Invoke(int value);
    }

    sealed class ExplicitReceiver : IDetourReceiver
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        int IDetourReceiver.Invoke(int value) => value + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ExplicitReplacement(ExplicitReceiver receiver, int value) => value + 7;
}

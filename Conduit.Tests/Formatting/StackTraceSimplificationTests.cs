namespace Conduit;

public sealed class StackTraceSimplificationTests
{
    [Test]
    public async Task SimplifyStackTraceRestoresAsyncLocalFunction()
    {
        const string stackTrace = """
            UnityEngine.Logger:Log
            HK.Analytics/<<EnsureInitialized>g__InitializeAsync|17_0>d:MoveNext ()
            System.Runtime.CompilerServices.AsyncVoidMethodBuilder:Start<HK.Analytics/<<EnsureInitialized>g__InitializeAsync|17_0>d>
            HK.Analytics:<EnsureInitialized>g__InitializeAsync|17_0
            HK.Analytics:EnsureInitialized ()
            HK.Analytics:Bootstrap ()
            """;

        var expected = """
            UnityEngine.Logger:Log
            HK.Analytics:EnsureInitialized.InitializeAsync
            HK.Analytics:EnsureInitialized
            HK.Analytics:Bootstrap
            """.ReplaceLineEndings("\n");

        await Assert.That(ConduitText.SimplifyStackTrace(stackTrace)).IsEqualTo(expected);
    }

    [Test]
    public async Task SimplifyStackTracePreservesRecursionAndUnknownGeneratedFrames()
    {
        const string stackTrace = """
            Game.Loader/<Load>d__4:MoveNext () [0x00000] in /project/Loader.cs:line 42
            at System.Runtime.CompilerServices.AsyncTaskMethodBuilder`1<System.Boolean>:Start<Game.Loader/<Load>d__4>
            Game.Loader:Load ()
            Game.Loader:Load ()
            Game.Loader:<Load>g__Validate|4_1 ()
            Game.Loader/<>c/<<Load>b__4_0>d:MoveNext ()
            """;

        var expected = """
            Game.Loader:Load (Loader.cs:42)
            Game.Loader:Load
            Game.Loader:Load.Validate
            Game.Loader/<>c/<<Load>b__4_0>d:MoveNext
            """.ReplaceLineEndings("\n");

        await Assert.That(ConduitText.SimplifyStackTrace(stackTrace)).IsEqualTo(expected);
    }

    [Test]
    public async Task SimplifyStackTraceSeparatesTypesWithTheSamePrefix()
    {
        const string stackTrace = """
            Unit/<Build>d__1:MoveNext () (at Assets/Unit.cs:10)
            UnitTests:Build () (at Assets/UnitTests.cs:33)
            Farm.<Plant>d__1.MoveNext() in /src/Farm/Field.cs:line 7
            FarmTests.Field.Plant() in /src/Farm/FarmTests.cs:line 5
            """;

        var expected = """
            Unit:Build (Unit.cs:10)
            UnitTests:Build (UnitTests.cs:33)
            Farm.Plant (Field.cs:7)
            FarmTests.Field.Plant (FarmTests.cs:5)
            """.ReplaceLineEndings("\n");

        await Assert.That(ConduitText.SimplifyStackTrace(stackTrace)).IsEqualTo(expected);
    }

    [Test]
    public async Task SimplifyStackTraceReadsCoreClrLogs()
    {
        const string stackTrace = """
            UnityEngine.Debug.Log(Object)
            HK.<<Load>g__Read|4_0>d.MoveNext() in /src/Farm/Conduit.Demo/Loader.cs:line 42
            System.Runtime.CompilerServices.AsyncMethodBuilderCore.Start(TStateMachine&) in /home/bokken/build/output/unity/dotnet-runtime/src/AsyncMethodBuilderCore.cs:line 38
            HK.Loader.<Load>g__Read|4_0(String)
            <Update>d__2.MoveNext() in C:\src\Farm\Assets\Spawner.cs:line 7
            Spawner.Update()
            System.Int32.Parse(String s) in /home/bokken/build/output/unity/dotnet-runtime/src/Int32.cs:line 145
            Conduit.EditorPump.Run() in /src/Farm/EditorPump.cs:line 65
            """;

        var expected = """
            UnityEngine.Debug.Log
            HK.Loader.Load.Read (Loader.cs:42)
            Spawner.Update (Spawner.cs:7)
            System.Int32.Parse
            """.ReplaceLineEndings("\n");

        await Assert.That(ConduitText.SimplifyStackTrace(stackTrace)).IsEqualTo(expected);
    }
}

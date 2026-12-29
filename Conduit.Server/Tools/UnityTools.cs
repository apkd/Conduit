using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using CMD = Conduit.BridgeCommandTypes;

namespace Conduit;

[McpServerToolType]
[SuppressMessage("ReSharper", "RawStringCanBeSimplified")]
public sealed class UnityTools
{
    const string ProjectOrPlayer = "Project path, or `player:<pid>` for a running Development player listed by `status`";

    [McpServerTool(Name = CMD.Status, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        """Checks whether a Unity project is reachable through the bridge and returns the project status or failure diagnostics"""
    )]
    public static Task<string> Status(
        [Description(ProjectOrPlayer)] string projectPath,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => operations.StatusAsync(projectPath, ct);

    [McpServerTool(Name = CMD.PlayMode, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description(
        """Enters Play Mode, and reports when Unity is already in Play Mode"""
    )]
    public static Task<CallToolResult> PlayMode(
        [Description("Project path")] string projectPath,
        UnityProjectOperations operations,
        [Description("`true` pauses Play Mode, `false` resumes it. Omit to leave that unchanged.")]
        bool? paused = null,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.EnterPlayModeAsync(projectPath, paused, ct));

    [McpServerTool(Name = CMD.EditMode, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description(
        """Enters Edit Mode, and reports when Unity is already in Edit Mode"""
    )]
    public static Task<CallToolResult> EditMode(
        [Description("Project path")] string projectPath,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => ToToolResponseAsync(operations.EnterEditModeAsync(projectPath, ct));

    [McpServerTool(Name = CMD.Screenshot, ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        """
        Captures an image and saves it into `Temp/screenshot`.
        Supported targets include: `editor`, `game_view`, `scene_view`, `window:<name>`, a scene camera eid, an object eid/path/guid for preview capture,
        or a scene path/guid for top-down scene capture.
        The `editor` target saves the main editor client area and each persistent floating layout window as separate images.
        Native OS decorations and transient popups are excluded.
        Editor-view capture does not activate Unity or call `EditorWindow.Focus`.
        Minimized windows can yield their last rendered contents when the OS has discarded their backing buffer.
        A hidden target tab is temporarily selected with normal Unity tab lifecycle callbacks and then restored.
        A target hidden behind a maximized sibling is rejected rather than changing the editor layout.
        Useful for debugging and validation. Always use the `view_image` tool to inspect each captured image.
        """
    )]
    public static Task<CallToolResult> Screenshot(
        [Description(ProjectOrPlayer)] string projectPath,
        [Description("Capture target. Examples: `editor`, `game_view`, `scene_view`, `window:Inspector`, `eid:12345`, `Assets/Foo.prefab`, `/Main Camera`")]
        string target,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => ToToolResponseAsync(operations.ScreenshotAsync(projectPath, target, ct));

    [McpServerTool(Name = CMD.Record, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description(
        """
        Records a Unity Editor view under `Library/Recordings` using FFmpeg on `PATH`.
        `start` returns immediately; only `start` uses recording options. `status` reports the active or last session.
        `stop` saves accepted frames. `stop` and `wait` allow other calls to run. Cancelling `wait` does not stop recording.
        Fixed-step MP4 can omit the duration and then stops after 30 minutes of output.
        Editor pause suspends a recording; leaving Play Mode finalizes it.
        """
    )]
    public static Task<CallToolResult> Record(
        [Description("Project path")] string projectPath,
        [Description("Action to perform: `start`, `status`, `stop` or `wait`")] RecordAction action,
        UnityProjectOperations operations,
        [Description("Capture target: `game_view`, `scene_view` or `window:<name>`")] string target = "game_view",
        [Description("Positive output duration in seconds. Required and limited to 1800 for real-time, WebM and GIF.")]
        double? durationSeconds = null,
        [Description("`true` captures fixed steps through `Time.captureDeltaTime`, even if encoding is slow, and needs Play Mode. `false` captures in real time. Defaults to `true` in Play Mode and `false` in Edit Mode.")]
        bool? adjustDeltaTime = null,
        [Description("Output frame rate from 1 through 240")] int frameRate = 60,
        [Description("GPU capture scale from 0.1 through 1.0")] float resolutionScale = 1f,
        [Description("Encoding format: `auto`, `x264`, `x265`, `x264_hw`, `x265_hw`, `webm` or `gif`")]
        string format = "auto",
        [Description("Encoder quality value. Lower values generally preserve more detail; ignored for GIF.")] int crf = 23,
        [Description("Use the project mix in Play Mode, falling back to enabled Unity audio for fixed-step movies. GIF and Edit Mode are silent. `false` disables audio.")]
        bool audio = true,
        CancellationToken ct = default
    ) => ToToolResponseAsync(
        operations.RecordAsync(
            projectPath,
            action,
            target,
            durationSeconds,
            adjustDeltaTime,
            frameRate,
            resolutionScale,
            format,
            crf,
            audio,
            ct
        )
    );

    /// <summary>Starts or restarts a Unity Editor with process options scoped to its project.</summary>
    [McpServerTool(Name = "restart", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description(
        """
        Starts an offline Unity Editor or waits for startup. For code changes use `refresh_asset_database`.
        If prompted, repeat with the same arguments within 20 seconds to restart that Editor.
        Never kill the Unity process manually.
        """
    )]
    public static Task<CallToolResult> Restart(
        [Description(ProjectOrPlayer)] string projectPath,
        UnityProjectOperations operations,
        RequestContext<CallToolRequestParams> request,
        [Description("Additional editor launch arguments")]
        string[]? editorArguments = null,
        [Description("Launch env overrides; a `null` value removes an inherited variable")]
        Dictionary<string, string?>? environmentVariables = null,
        CancellationToken ct = default
    ) => ToToolResponseAsync(
        operations.RestartAsync(
            projectPath,
            editorArguments,
            environmentVariables,
            ct,
            new(request.Params?.Meta?["threadId"]?.ToString(), request.Params?.Meta?["sessionId"]?.ToString())
        )
    );

    [McpServerTool(Name = "help", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        $"""
         Returns usage guidance for the editor or a Development player, even when Unity is offline.
         Run this command once to see query and tool examples.
         """
    )]
    public static CallToolResult Help(
        [Description("Optional project path, or `player:<pid>` for a running Development player")]
        string? projectPath = null)
        => ToolResponseFormatter.Text(HelpTool.ForTarget(projectPath));

    [McpServerTool(Name = CMD.GetDependencies, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        """
        Lists the assets that this asset directly references. Answers 'what does this use?'
        """
    )]
    public static Task<CallToolResult> GetDependencies(
        [Description("Project path")] string projectPath,
        [Description("Asset path or a GUID string")]
        string asset,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => ToToolResponseAsync(operations.GetDependenciesAsync(projectPath, asset, ct));

    [McpServerTool(Name = CMD.FindReferencesTo, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        """Lists assets that directly reference the specified asset. """
    )]
    public static Task<CallToolResult> FindReferencesTo(
        [Description("Project path")] string projectPath,
        [Description("Asset path or a GUID string")]
        string asset,
        UnityProjectOperations operations,
        [Description("The object reference graph is cached after first call. Use this to invalidate the cache; usually unnecessary, unless you modified the assets")]
        bool rebuildCache = false,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.FindReferencesToAsync(projectPath, asset, rebuildCache, ct));

    [McpServerTool(Name = CMD.FindMissingScripts, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        """Finds missing MonoBehaviour scripts in one or more scenes or prefabs"""
    )]
    public static Task<CallToolResult> FindMissingScripts(
        [Description("Project path")] string projectPath,
        [Description("Scene or prefab path, directory, GUID, or wildcard pattern to scan. Examples: `Assets/Scenes`, `Assets/**/*.prefab`")]
        string assetPattern,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => ToToolResponseAsync(operations.FindMissingScriptsAsync(projectPath, assetPattern, ct));

    [McpServerTool(Name = CMD.Show, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        $"""
         Prints a compact, readable description of a Unity object. Displays both serialized and private fields.
         For GameObjects, scenes and prefabs, includes a compact hierarchy tree. For assets, includes sub-assets.
         Use this for inspecting runtime objects, prefabs, scenes, components, ScriptableObjects and any other assets.
         Useful for debugging and general exploration.
         """
    )]
    public static Task<CallToolResult> Show(
        [Description(ProjectOrPlayer)] string projectPath,
        [Description("Entity ID, asset path, hierarchy path, or Unity search query. Examples: `eid:12345`, `Assets/Foo.prefab`, `/Root/Child`")]
        string query,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => ToToolResponseAsync(operations.ShowAsync(projectPath, query, ct));

    [McpServerTool(Name = CMD.Search, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        $"""
        Universal Unity search tool that supports assets, prefabs, scene GameObjects, tests, and more.
        Prints each found object's name, asset path and ID.
        After you find an object, you can use its ID with other commands, such as `{CMD.Show}`, `{CMD.ToJson}`, etc.

        Use `help` for more search tips.
        """
    )]
    public static Task<CallToolResult> Search(
        [Description(ProjectOrPlayer)] string projectPath,
        [Description("The search query. Use `help` to learn more. Examples: `t:prefab camera`, `ext=mat`, `+fuzzy PlayerPrefab`")]
        string query,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => ToToolResponseAsync(operations.SearchAsync(projectPath, query, ct));

    [McpServerTool(Name = CMD.ToJson, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        $"""Reads a resolved Unity object and returns its JSON representation. (Combine with: `{CMD.FromJsonOverwrite}`.)"""
    )]
    public static Task<CallToolResult> ToJson(
        [Description(ProjectOrPlayer)] string projectPath,
        [Description("Entity ID, asset path, hierarchy path, or Unity search query")]
        string query,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => ToToolResponseAsync(operations.ToJsonAsync(projectPath, query, ct));

    [McpServerTool(Name = CMD.FromJsonOverwrite, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        """
        Changes fields of a single Unity object and returns the changed serialized property paths. Saves asset changes,
        but leaves scene and Prefab Mode changes dirty for `save_scenes`/`discard_scenes`. Fails without a change if a field is unknown
        """
    )]
    public static Task<CallToolResult> FromJsonOverwrite(
        [Description(ProjectOrPlayer)] string projectPath,
        [Description("Entity ID, asset path, hierarchy path, or Unity search query")]
        string query,
        [Description("JSON patch with the fields to change, using the names from `to_json`. Example: `{\"m_IsActive\": false}`")]
        string json,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => ToToolResponseAsync(operations.FromJsonOverwriteAsync(projectPath, query, json, ct));

    [McpServerTool(Name = CMD.SaveScenes, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        """Saves open scenes and the prefab open in Prefab Mode. Without a path, saves everything that has unsaved changes"""
    )]
    public static Task<CallToolResult> SaveScenes(
        [Description("Project path")] string projectPath,
        UnityProjectOperations operations,
        [Description("Optional path of one open scene or prefab. Also saves changes that Unity was not told about, such as snippet edits without Undo")]
        string? scenePath = null,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.SaveScenesAsync(projectPath, scenePath, ct));

    [McpServerTool(Name = CMD.DiscardScenes, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        """
        Discards changes in open scenes and the prefab open in Prefab Mode. Without a path, discards everything that has
        unsaved changes, including untitled scenes
        """
    )]
    public static Task<CallToolResult> DiscardScenes(
        [Description("Project path")] string projectPath,
        UnityProjectOperations operations,
        [Description("Optional path of one open scene or prefab. Also discards changes that Unity was not told about, such as snippet edits without Undo")]
        string? scenePath = null,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.DiscardScenesAsync(projectPath, scenePath, ct));

    [McpServerTool(Name = CMD.RefreshAssetDatabase, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true)]
    [Description(
        """
        Refreshes changed assets and scripts and waits for the Editor to settle. Prefer this over `reimport_assets`.
        Never call `AssetDatabase.Refresh` manually. Chain tests on final success in the same script (see `help`).
        """
    )]
    public static Task<CallToolResult> RefreshAssetDatabase(
        [Description("Project path")] string projectPath,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => ToToolResponseAsync(operations.RefreshAssetDatabaseAsync(projectPath, ct));

    [McpServerTool(Name = CMD.ReimportAssets, ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = true)]
    [Description(
        """
        Resolves all assets matching the query, forces synchronous reimport, and waits for the editor to become stable again.
        Do not use unless you actually need to force reimport an asset. Usually prefer `refresh_asset_database` after making changes.
        """
    )]
    public static Task<CallToolResult> ReimportAssets(
        [Description("Project path")] string projectPath,
        [Description("Entity ID, asset path, GUID, or Unity search query. All matching assets are reimported.")]
        string query,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => ToToolResponseAsync(operations.ReimportAssetsAsync(projectPath, query, ct));

    [McpServerTool(Name = CMD.ExecuteCode, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description(
        """
        Immediately compiles and runs a one-off C# snippet inside the selected Unity Editor or Development player.
        Pass a snippet filename returned by an earlier invocation, such as `7.cs`, to run it again without recompiling.
        Snippets start on Unity's main thread. While one awaits an incomplete Task, another can run on the same target.
        Use the invocation's `CancellationToken ct` (e.g. `await Task.Delay(60_000, ct);`) to respond to cancellation of this MCP request.
        Supports top-level statements, local functions, leading using directives, leading type declarations, and leading static fields.
        You can optionally return a result value to print it in the response.
        The generated snippet already imports `System`, `System.Collections.Generic`, `System.IO`, Linq, Tasks, and `UnityEngine`; Editor snippets also import `UnityEditor`.
        It also supports object search helpers; call `Search<T>("query")` or `SearchMany<T>("query")` to resolve Unity objects,
        supporting the same loaded-object queries as the `search` tool (use `help` for more search tips), as well as reflection helpers based on the `reflect` tool;
        for example, `Type t = Reflect.Type("Camera")`, `MethodInfo[] methods = Reflect.Methods(type: "UnsafeUtility")`.
        You can also skip whitespace and other tokens that don't impact execution. Prefer extremely terse code; single-letter variable names, etc.
        Useful for testing and debugging, prototyping code, validating assumptions, and even making modifications to the project.
        """
    )]
    public static Task<CallToolResult> ExecuteCode(
        [Description(ProjectOrPlayer)] string projectPath,
        [Description("C# code to execute, or a prior script filename such as `7.cs` to run again")]
        string snippet,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => ToToolResponseAsync(operations.ExecuteCodeAsync(projectPath, snippet, ct));

    [McpServerTool(Name = CMD.Detour, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description(
        """
        Replaces a managed C# method implementation at runtime.
        The replacement is a method-body snippet whose instance receiver is `@this` and parameters are `arg0`, `arg1`, etc.
        Call the original with `@base(arg0)` for static methods, `@base(@this, arg0)` for instances, or `@base(ref @this, arg0)` for structs.
        Forward ref/in/out arguments explicitly. Original calls can be repeated, skipped, returned by reference, or awaited.
        Only bodies using `@base` clone the original IL; unsupported IL fails before patching. Recursive original calls enter the detour again.
        Pass exactly `test` to inspect support and print the replacement signature, or `restore` to revert changes.
        Supports managed, non-generic static and instance methods, including ref/ref readonly returns, Span, pointers, and function pointers.
        Constructors, abstract/runtime/native methods, varargs, and signatures that C# cannot represent exactly are unsupported.
        Original calls additionally reject calli, jmp, synchronized methods, function-pointer signatures/locals, local custom modifiers, and unrepresentable exception layouts.
        Runtime patching requires Mono or CoreCLR on Windows or Linux x64.
        Use this for testing bugfixes, prototyping features, and any other scenario where changing a method's behavior is useful.
        Use the `reflect` tool with `mode=methods` to find methods that you can replace.
        Methods ending in `// detour-incompatible` cannot currently be replaced.
        """
    )]
    public static Task<CallToolResult> Detour(
        [Description(ProjectOrPlayer)] string projectPath,
        [Description("Target method name, including type name, or canonical selector returned by `test`")] string methodName,
        [Description("C# replacement body, `test`, `restore`, or a prior script filename such as `5.cs` to apply again")]
        string replacementBody,
        UnityProjectOperations operations,
        CancellationToken ct
    ) => ToToolResponseAsync(operations.DetourAsync(projectPath, methodName, replacementBody, ct));

    [McpServerTool(Name = CMD.ViewBurstAsm, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Inspect Burst output and optimization statistics. Browse or search returned references without recompiling. See `help` for examples.")]
    public static Task<CallToolResult> ViewBurstAsm(
        [Description("Project path")] string projectPath,
        [Description("Job or method name, partial name, or a returned `b:` reference")]
        string target,
        UnityProjectOperations operations,
        [Description("`x86` (default), `wasm32`, `armv8`, `armv9`, `cil` or `llvmir`. Omit for references.")]
        string? cpu = null,
        [Description("`auto` (default), `stats`, `code`, `remarks` or `raw`")]
        string? view = null,
        [Description("Search source locations, symbols, instructions, or compiler remarks")]
        string? find = null,
        [Description("Treat `find` as a regular expression instead of a case-insensitive literal")]
        bool regex = false,
        [Description("Maximum output lines (1–500). Omit for an adaptive limit.")]
        int? limit = null,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.ViewBurstAsmAsync(projectPath, target, cpu, view, find, regex, limit, ct));

    [McpServerTool(Name = CMD.Reflect, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        """
        Searches loaded assemblies for C# types and members.
        You can search for types (based on either a `type` name query or a contained `member` name query)
        or members (locally if you include the containing `type` name query or globally if you provide a `member` name query instead).
        Method declarations ending in `// detour-incompatible` cannot currently be replaced by the `detour` tool.
        """
    )]
    public static Task<CallToolResult> Reflect(
        [Description(ProjectOrPlayer)] string projectPath,
        [Description("Search mode: `types`, `classes`, `structs`, `enums`, `interfaces`, `delegates`, or `members`, `fields`, `properties`, `methods`, `constructors`")]
        string mode,
        UnityProjectOperations operations,
        [Description("Type name query. Use full type name or `Full.Type.Name, AssemblyName` to disambiguate.")]
        string? type = null,
        [Description("Member name query")]
        string? member = null,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.ReflectAsync(projectPath, mode, type, member, ct));

    /// <summary>Inspects a loaded type or member without invoking it; ambiguous targets return reusable selectors.</summary>
    [McpServerTool(Name = CMD.ViewIl, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        """
        Inspects managed method IL in the Editor or in Mono and CoreCLR players.
        """
    )]
    public static Task<CallToolResult> ViewIl(
        [Description(ProjectOrPlayer)] string projectPath,
        [Description("Type or member, e.g. `Game.Agent`, `int::GetHashCode()`, `Game.Agent::Update(float)`, `Game.Agent::.cctor`.")] string target,
        UnityProjectOperations operations,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.ViewIlAsync(projectPath, target, ct));

    [McpServerTool(Name = CMD.ProjectSettings, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        """
        Searches, reads or changes project-level settings.
        Supports a wide array of providers: player settings, quality/graphics/render pipeline settings, input system, build profiles, etc.
        `get` with an empty key lists setting groups; `get` with a group key lists every setting in that group.
        Scalar settings are simple C# values and compound values use JSON.
        """
    )]
    public static Task<CallToolResult> ProjectSettings(
        [Description("Project path")] string projectPath,
        [Description("Exact or partial setting key")] string key,
        [Description("Operation: `get`, `set`, `add_element` or `remove_element`")] string operation,
        UnityProjectOperations operations,
        [Description("Setting value. Omit to pass `null`.")]
        string? value = null,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.ProjectSettingsAsync(projectPath, key, operation, value, ct));

    [McpServerTool(Name = CMD.RunTestsEditMode, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("Runs the Edit Mode test suite.")]
    public static Task<CallToolResult> RunTestsEditMode(
        [Description("Project path")] string projectPath,
        UnityProjectOperations operations,
        [Description("Optional glob-like filter matched against full test names")]
        string? testFilter = null,
        [Description("Include the full names of tests that started.")]
        bool includeTestNames = false,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.RunTestsAsync(projectPath, CMD.RunTestsEditMode, testFilter, includeTestNames, ct));

    [McpServerTool(Name = CMD.RunTestsPlayMode, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("Runs the Play Mode test suite.")]
    public static Task<CallToolResult> RunTestsPlayMode(
        [Description("Project path")] string projectPath,
        UnityProjectOperations operations,
        [Description("Optional glob-like filter matched against full test names")]
        string? testFilter = null,
        [Description("Include the full names of tests that started.")]
        bool includeTestNames = false,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.RunTestsAsync(projectPath, CMD.RunTestsPlayMode, testFilter, includeTestNames, ct));

    [McpServerTool(Name = CMD.RunTestsPlayer, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
    [Description("Builds the player and runs tests using the current build target and settings.")]
    public static Task<CallToolResult> RunTestsPlayer(
        [Description("Project path")] string projectPath,
        UnityProjectOperations operations,
        [Description("Optional glob-like filter matched against full test names")]
        string? testFilter = null,
        [Description("Include the full names of tests that started.")]
        bool includeTestNames = false,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.RunTestsAsync(projectPath, CMD.RunTestsPlayer, testFilter, includeTestNames, ct));

    [McpServerTool(Name = CMD.ProfilerRecord, ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        """
        Captures Unity Profiler frames or saves/loads profiler capture files.
        """
    )]
    public static Task<CallToolResult> ProfilerRecord(
        [Description("Project path")] string projectPath,
        UnityProjectOperations operations,
        [Description("Action to perform: `capture`, `save`, `load` or `list`")]
        ProfilerRecordAction action = ProfilerRecordAction.Capture,
        [Description("Number of completed frames to capture with `action=capture` (max 600).")]
        int frames = 120,
        [Description("Seconds to wait before clearing profiler history and capturing frames. Applies only to `action=capture`.")]
        double delaySeconds = 1,
        [Description("Capture target: `play_mode` or `edit_mode`. Defaults to the Editor's current mode.")]
        string? target = null,
        [Description("Capture file name or path.")]
        string? fileName = null,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.ProfilerRecordAsync(projectPath, action, frames, delaySeconds, target, fileName, ct));

    [McpServerTool(Name = CMD.ProfilerOverview, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        """
        Summarizes captured frames and sample costs: mean, p95 (nearest rank), maximum, and worst-frame references.
        Totals are inclusive and per frame: ms for `cpu_ms`, KB for `gc_kb`. A frame without the sample counts as zero.
        Each path is measured separately, so parent and child totals overlap.
        `all_workers` sums CPU time across threads; it is not elapsed frame time.
        """
    )]
    public static Task<CallToolResult> ProfilerOverview(
        [Description("Project path")] string projectPath,
        UnityProjectOperations operations,
        [Description("Sort metric: `cpu_ms` or `gc_kb`")]
        ProfilerOverviewMode mode = ProfilerOverviewMode.CpuMs,
        [Description("Available-frame ordinal range. Examples: `0..^1`, `^120..^1`, `10..50`.")]
        string frameRange = "0..^1",
        [Description("Optional sample name, path, or hierarchy reference to measure over the range.")]
        string root = "",
        [Description("Thread selector: `main`, `render`, `all_workers`, `worker<N>`, or `t<index>` for another thread listed in the report.")]
        string thread = "main",
        [Description("Optional nonnegative CPU threshold in milliseconds. Counts frames whose sample total exceeds it; does not filter frames.")]
        double? thresholdMs = null,
        CancellationToken ct = default
    ) => ToToolResponseAsync(operations.ProfilerOverviewAsync(projectPath, mode, frameRange, root, thread, thresholdMs, ct));

    [McpServerTool(Name = CMD.ProfilerBrowse, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        """
        Browses a captured frame. Open a row for submitting scopes and completion details;
        follow calls or invocation references through `root` for individual timings and recorded evidence.
        Job flows are followed within the frame and its neighbours only.
        Job execution comes from recorded BeginJob/EndJob scopes; `unclassified` is other work or waiting.
        Execution samples show full sample durations, not a critical path. Flow endpoint times are those of the enclosing samples.
        """
    )]
    public static Task<CallToolResult> ProfilerBrowse(
        [Description("Project path")] string projectPath,
        UnityProjectOperations operations,
        [Description("Frame selector: `selected`, `latest`, or an available-frame ordinal.")]
        string frame = "selected",
        [Description("Thread selector: `main`, `render`, `all_workers`, `worker<N>`, or `t<index>` for another thread listed by `profiler_overview`.")]
        string thread = "main",
        [Description("Empty root, sample name/path, or returned reference. References carry their frame and thread; `frame` and `thread` then do not override them.")]
        string root = "",
        [Description("Number of hierarchy levels to print. Clamped to `1..32`.")]
        int depth = 3,
        [Description("Sort metric: `total_ms`, `self_ms`, `gc_bytes`, `calls`, or `start_ms` (individual calls in execution order).")]
        ProfilerBrowseSort sort = ProfilerBrowseSort.TotalMs,
        [Description("Maximum number of rows to print. Clamped to `1..200`.")]
        int limit = 50,
        [Description("Exclude rows that are insignificant for the selected sort metric.")]
        bool onlyNonTrivial = true,
        CancellationToken ct = default
    ) => ToToolResponseAsync(
        operations.ProfilerBrowseAsync(projectPath, frame, thread, root, depth, sort, limit, onlyNonTrivial, ct)
    );

    static async Task<CallToolResult> ToToolResponseAsync(Task<ToolExecutionResult> resultTask)
    {
        var result = await resultTask;
        return ToolResponseFormatter.Text(ToolResponseFormatter.Format(result), result.Outcome != ToolOutcome.Success);
    }
}

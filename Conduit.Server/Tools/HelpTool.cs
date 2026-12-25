namespace Conduit;

static class HelpTool
{
    internal static string ForTarget(string? projectPath)
    {
        var target = string.IsNullOrWhiteSpace(projectPath) ? "" : BridgeTarget.Normalize(projectPath);
        var unityVersion = target.Length == 0 || PlayerSelector.TryParse(target, out _) ? null : UnityProjectMetadata.TryReadEditorVersion(
            Path.Combine(ProjectPathNormalizer.ToPlatformPath(target), "ProjectSettings", "ProjectVersion.txt"));
        var usesEntityIds = UsesEntityIds(unityVersion);
        string eid = usesEntityIds ? "eid" : "id";
        string entity = usesEntityIds ? "entity" : "instance";

        return $"""
                # Common tool search format

                In the Editor and Development players, `search`, `show`, `to_json`, and `from_json_overwrite` use the same query format.
                Player searches inspect loaded objects only.

                Examples:
                - exact {entity} ID: `{eid}:12345`
                - exact hierarchy path: `/Root GameObject/Child (1)` for a scene object
                - type: `t:Camera`; in a player, a name fragment also matches loaded objects or types

                `show` prints the IDs of objects and components, also inside a prefab asset. Pass one to `to_json` or
                `from_json_overwrite` to read or edit exactly that component: `show Assets/Foo.prefab`, then `{eid}:12345`.

                `from_json_overwrite` accepts the JSON of `to_json`, or an object with just the fields that change.
                It changes nothing if a field does not exist. Scene and Prefab Mode edits stay unsaved until `save_scenes`.

                # Development players

                `status` on the Unity project lists its running players as `player:<pid>`. Pass that as `projectPath` to use
                `status`, `search`, `show`, `to_json`, `from_json_overwrite`, `execute_code`, `detour`, `reflect`, `view_il`,
                `screenshot` or `restart` in the player. A player started with `-nographics` cannot capture screenshots.

                # Project assets, tests, and Unity Search (Editor only)

                Use an exact asset path such as `Assets/Foo.prefab`, or list project NUnit tests with `t:test`, `t:test editmode`, or `t:test SomeModule`.
                `reimport_assets` also accepts editor search queries. Other queries use the Unity Search engine:

                ## Hierarchy (`h:`) filters

                - component search: `t:Camera`, `t=MeshRenderer`
                - property search: `Camera.Orthographic=false`, `fieldofview=60`, `p(Camera.Orthographic)=false`, `p(fieldofview)=60`
                - numeric layer filter: `layer=0`
                - tag filter: `tag=MainCamera`
                - references: `ref=Assets/HelpValidation/HelpMaterial.mat`, `ref:Assets/HelpValidation/HelpMaterial.mat`
                - prefab state: `prefab:any`, `prefab:variant`, `prefab:root`
                - scene-state filters: `active=true`, `components>3`, `is:child`, `is:leaf`, `is:prefab`, `is:root`, `is:static`, `path=/HelpRoot/HelpChild`, `size>1`
                - fuzzy matching: `+fuzzy HelpCam`

                ## Project (`p:`) filters

                - type: `t:material`, `t=Material`
                - labels: `l:Weapons`
                - search area: `a:assets`
                - prefab state: `prefab:any`, `prefab:variant`
                - references: `ref=Assets/HelpValidation/HelpMaterial.mat`
                - file filters: `dir=Assets/HelpValidation`, `ext=mat`, `name=HelpMaterial`, `is:subasset`, `size>0`
                - `+noResultsLimit`

                Fallback project queries index `Assets/`. Package assets resolve by exact `Packages/...` path;
                `UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages()` exposes package roots inside `execute_code`.
                Words with `t:` and `l:` find an asset right after its import. The other filters can miss it for about a minute.

                # Refresh and run tests (Editor only)

                If you know which tests to run, await `refresh_asset_database` and start them immediately on final success
                in the same script. Don't submit both calls in parallel or poll `status`.

                - For either call, stop on error or cancellation and report the diagnostics.
                - A reply ending in “again with the same arguments to continue waiting.” is progress, not success.
                  Repeat that call on the same server with the same arguments until it finishes.

                # `execute_code` search and reflection utilities

                Inside `execute_code`, use `Search<T>("query")` and `SearchMany<T>("query")` for typed object lookup.
                These helpers use the same query rules, filter for `T`, and return typed objects or components.
                `Search<T>` resolves one specific object; `SearchMany<T>` returns an array.

                You can also use `Reflect.Type("NativeArrayUnsafeUtility")`, `Reflect.Methods(type: "Camera")`, `Reflect.Interfaces(member: "Dispose")`,
                `Reflect.Classes("Handler")`, `Reflect.Enum("MethodImplOptions")` etc. for easy reflection lookup with the same API as the `reflect` tool.
                (Singular `Reflect.Method` returns exactly one MethodInfo; plural `Reflect.Methods` returns an array, and so on.)

                Use `return <value>;` to print the value in the tool response. `return;` exits without a result.
                Pass a prior snippet's filename, such as `7.cs` instead of source code to run it again.
                `execute_code` supplies `ct`, a `CancellationToken` signalled when the caller cancels that request.
                Use `await Task.Delay(60_000, ct);` for a cancellable wait or `ct.ThrowIfCancellationRequested();` in a loop.

                Call `Undo.RecordObject(target, "name")` before you change a scene object, or `EditorSceneManager.MarkSceneDirty(scene)`
                after it. Otherwise Unity does not know about unsaved changes, and only `save_scenes` with that `scenePath` saves them.

                # `view_il`

                Inspect managed method IL. Works in the Editor and in Mono and CoreCLR players.
                - method: `view_il(projectPath, target: "Game.Agent.Update")`
                - overload: `view_il(projectPath, target: "Game.Agent::Update(float)")`
                - operator: `view_il(projectPath, target: "Game.Value::op_Implicit(Game.Value) -> int")`
                - constructors: `view_il(projectPath, target: "Game.Agent::.ctor")` or `view_il(projectPath, target: "Game.Agent::.cctor")`
                - property: `view_il(projectPath, target: "Game.Agent::get_Equipment")`

                # `view_burst_asm` (Editor only)

                A job or method name compiles a fresh listing. By default you get compact statistics, a function map
                and the path to the exact raw dump. Paste a returned reference into `target` to browse the listing.
                After a script change, the same reference shows the new code. Omit `cpu` to use the reference's target.

                - Locate a source line: `target: "MoveJob", find: "Move.cs:87"`
                - Open a function: `target: "b:abc123/Execute"`; its first natural loop: `target: "b:abc123/Execute/L1"`
                - Search a function: `target: "b:abc123/Execute", find: "GatherNeighbors"`
                - Match instructions: `target: "b:abc123", regex: true, find: "v(add|mul)ps"`
                - Search compiler notes only: `target: "b:abc123", view: "remarks", find: "vector"`
                - Jump to absolute listing lines: `target: "b:abc123@315"` or `target: "b:abc123@310-320"`

                The root reference (`b:abc123`) reopens the summary and map. Override `view: "auto"` with `stats` for
                detailed statistics, `code` for instructions, `remarks` for compiler notes or `raw` for the numbered original dump.
                Searches are case-insensitive literals unless you enable bounded regular expressions with `regex: true`.
                Use `limit` to cap lines. For the next page, paste the continuation into `target` alone; it retains the search and view.
                Loop numbers are local to each function. To compare the code before and after a change, open the same
                loop again (`b:abc123/Execute/L1`). Line numbers move with most changes, loop numbers rarely do.

                # `detour`

                Replace a managed method body at runtime without recompiling the Unity project.
                Use cases: prototyping, debugging, testing fixes, checking hypotheses, etc.

                - inspect support and get the canonical selector: `detour(projectPath, methodName: "Game.Player.TakeDamage", replacementBody: "test")`
                - replace an instance method: `detour(projectPath, methodName: "Game.Player.TakeDamage", replacementBody: "@this.health -= arg0 * 2;")`
                - replace a returning method: `detour(projectPath, methodName: "Game.Player.GetHealth", replacementBody: "return 100;")`
                - wrap the original: `detour(projectPath, methodName: "Game.Player.GetHealth", replacementBody: "return @base(@this) * 2;")`
                - reuse a script from the same target: `detour(projectPath, methodName: "Game.Player.GetHealth", replacementBody: "7.cs")`
                - restore the original method: `detour(projectPath, methodName: "Game.Player.GetHealth", replacementBody: "restore")`

                You can use `detour` with supported managed methods from assemblies loaded in the target.
                Run `test` first to check whether the method is compatible.
                Replacement bodies use `@this` for the instance and `arg0`, `arg1`, etc. for parameters.
                `@base` calls the original loaded method body, even after updating the replacement.
                Pass `@this` first for instances, `ref @this` for structs, and only arguments for static methods.
                Does not support generic methods and small/inlined methods.

                # `project_settings` (Editor only)

                One central tool for reading and editing an extensive set of project-level options.

                - list all settings groups: `project_settings(projectPath, key: "", operation: "get")`
                - all settings in a group: `project_settings(projectPath, key: "build_settings", operation: "get")`
                - read or search: `project_settings(projectPath, key: "log shader compilation", operation: "get")`
                - set a value: `project_settings(projectPath, key: "graphics_settings.log_shader_compilation", operation: "set", value: "true")`
                - append an element: `project_settings(projectPath, key: "tag_manager.tags", operation: "add_element", value: "Gameplay")`
                - remove an element: `project_settings(projectPath, key: "tag_manager.tags.4", operation: "remove_element")`
                """;
    }

    static bool UsesEntityIds(string? unityVersion)
    {
        if (string.IsNullOrWhiteSpace(unityVersion))
            return true;

        var version = unityVersion.AsSpan();
        var firstDot = version.IndexOf('.');
        if (firstDot < 0)
            return true;

        var remainder = version[(firstDot + 1)..];
        var secondDot = remainder.IndexOf('.');
        var majorSpan = version[..firstDot];
        var minorSpan = secondDot < 0 ? remainder : remainder[..secondDot];
        if (!int.TryParse(majorSpan, out var major))
            return true;

        if (!int.TryParse(minorSpan, out var minor))
            return true;

        return (major, minor) is (> 6000, _) or (6000, >= 2);
    }
}

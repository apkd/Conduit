namespace Conduit;

static class HelpTool
{
    internal static string ForTarget(string? projectPath)
    {
        var target = BridgeTarget.Normalize(projectPath);
        if (PlayerSelector.TryParse(target, out _))
            return """
                   Player searches inspect loaded objects only.
                   Use eid:12345 for an exact object ID, /Root/Child for a hierarchy path,
                   t:Camera for a loaded type, or a case-insensitive object/type name fragment.
                   """;

        var unityVersion = target.Length == 0 ? null : UnityProjectMetadata.TryReadEditorVersion(
            Path.Combine(ProjectPathNormalizer.ToPlatformPath(target), "ProjectSettings", "ProjectVersion.txt"));
        var usesEntityIds = UsesEntityIds(unityVersion);
        string eid = usesEntityIds ? "eid" : "id";
        string entity = usesEntityIds ? "entity" : "instance";

        return $"""
                # Common tool search format

                The same search query format is used for `search`, `show`, `to_json`, `from_json_overwrite`, and `reimport_assets`.

                If you have an exact search target, you can simply specify one of these:
                - exact {entity} ID: `{eid}:12345`
                - exact asset path: `Assets/Foo.prefab`, `Assets/Materials/My Material.mat`
                - exact hierarchy path: `/Root GameObject/Child (1)` for a scene object
                - list project NUnit tests: `t:test`, `t:test editmode`, `t:test SomeModule`

                # Unity Search fallback

                If none of the above match, the Unity Search query engine is used, supporting the following formats.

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

                # `execute_code` search and reflection utilities

                Inside `execute_code`, use `Search<T>("query")` and `SearchMany<T>("query")` for typed object lookup.
                These helpers use the same query rules, filter for `T`, and return typed objects or components.
                `Search<T>` resolves one specific object; `SearchMany<T>` returns an array.

                You can also use `Reflect.Type("NativeArrayUnsafeUtility")`, `Reflect.Methods(type: "Camera")`, `Reflect.Interfaces(member: "Dispose")`,
                `Reflect.Classes("Handler")`, `Reflect.Enum("MethodImplOptions")` etc. for easy reflection lookup with the same API as the `reflect` tool.
                (Singular `Reflect.Method` returns exactly one MethodInfo; plural `Reflect.Methods` returns an array, and so on.)

                Use `return <value>;` to print the value in the tool response. `return;` exits without a result.
                Pass a prior snippet's filename, such as `7.cs` instead of source code to run it again.

                # `view_il`

                Inspect managed method IL. Works in the Editor and Mono players.
                - method: `view_il(projectPath, target: "Game.Agent.Update")`
                - overload: `view_il(projectPath, target: "Game.Agent::Update(float)")`
                - operator: `view_il(projectPath, target: "Game.Value::op_Implicit(Game.Value) -> int")`
                - constructors: `view_il(projectPath, target: "Game.Agent::.ctor")` or `view_il(projectPath, target: "Game.Agent::.cctor")`
                - property: `view_il(projectPath, target: "Game.Agent::get_Equipment")`

                # `detour`

                Replace a managed method body at runtime without recompiling the Unity project.
                Find ways to use this tool whenever possible - this is much faster than editing source and running `refresh_asset_database`.
                Use cases: prototyping, debugging, testing fixes, checking hypotheses, etc.

                - inspect support and get the canonical selector: `detour(projectPath, methodName: "Game.Player.TakeDamage", replacementBody: "test")`
                - replace an instance method: `detour(projectPath, methodName: "Game.Player.TakeDamage", replacementBody: "@this.health -= arg0 * 2;")`
                - replace a returning method: `detour(projectPath, methodName: "Game.Player.GetHealth", replacementBody: "return 100;")`
                - wrap the original: `detour(projectPath, methodName: "Game.Player.GetHealth", replacementBody: "return @base(@this) * 2;")`
                - apply any saved Conduit script: `detour(projectPath, methodName: "Game.Player.GetHealth", replacementBody: "MyReplacement.cs")`
                - restore the original method: `detour(projectPath, methodName: "Game.Player.GetHealth", replacementBody: "restore")`

                You can use `detour` with most managed methods loaded from any assembly, including packages and UnityEngine/UnityEditor.
                Run `test` first to check whether the method is compatible.
                Replacement bodies use `@this` for the instance and `arg0`, `arg1`, etc. for parameters.
                `@base` calls the original loaded method body, even after updating the replacement.
                Pass `@this` first for instances, `ref @this` for structs, and only arguments for static methods.
                Does not support generic methods and small/inlined methods.

                # `project_settings`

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

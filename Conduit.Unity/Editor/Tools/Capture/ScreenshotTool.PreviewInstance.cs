#nullable enable

using System;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Conduit
{
    static partial class ScreenshotTool
    {
        // these play, move or register themselves as soon as they are active. matched by name because their modules are optional.
        static readonly string[] activeOnStart =
        {
            "Animation", "Animator", "AudioSource", "NavMeshAgent", "PlayableDirector", "VideoPlayer",
        };

        /// <summary>Copies an object for rendering, without the scripts and components that would act on the project.</summary>
        /// <returns>The parent of the copy. Destroy it after rendering.</returns>
        static GameObject CreatePreviewInstance(GameObject source, Scene scene)
        {
            var holder = CreateSceneObject("__ConduitScreenshotPreview", scene);
            try
            {
                // nothing below an inactive parent receives Awake or OnEnable
                holder.SetActive(false);
                // like every copy, this one still runs the serialization callbacks of the scripts
                var copy = Object.Instantiate(source, holder.transform);
                copy.SetActive(true);
                foreach (var transform in copy.GetComponentsInChildren<Transform>(true))
                    RemoveScripts(transform);
                foreach (var behaviour in copy.GetComponentsInChildren<Behaviour>(true))
                    if (behaviour != null && Array.IndexOf(activeOnStart, behaviour.GetType().Name) >= 0)
                        behaviour.enabled = false;
                holder.SetActive(true);
                return holder;
            }
            catch
            {
                Object.DestroyImmediate(holder);
                throw;
            }
        }

        static void RemoveScripts(Transform transform)
        {
            var scripts = transform.GetComponents<MonoBehaviour>()
                .Where(static script => script != null && !IsNeededForRendering(script.GetType()))
                .ToList();
            while (scripts.Count > 0)
            {
                // Unity refuses to remove a component that another one requires
                var index = scripts.FindIndex(script => !scripts.Any(other => other != script && Requires(other, script)));
                index = Math.Max(index, 0);
                Object.DestroyImmediate(scripts[index]);
                scripts.RemoveAt(index);
            }

            static bool Requires(MonoBehaviour script, MonoBehaviour required)
                => script.GetType()
                    .GetCustomAttributes<RequireComponent>(inherit: true)
                    .SelectMany(static attribute => new[] { attribute.m_Type0, attribute.m_Type1, attribute.m_Type2 })
                    .Any(type => type?.IsInstanceOfType(required) == true);
        }

        // UI, text, sprites and render pipelines draw with the help of scripts
        static bool IsNeededForRendering(Type script)
        {
            var assembly = script.Assembly.GetName().Name ?? string.Empty;
            return assembly == "Unity.TextMeshPro"
                   || assembly == "UnityEngine.UI" && script.Namespace != "UnityEngine.EventSystems"
                   || assembly.StartsWith("Unity.RenderPipelines.", StringComparison.Ordinal)
                   || assembly.StartsWith("Unity.2D.", StringComparison.Ordinal);
        }
    }
}

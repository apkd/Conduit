#nullable enable

using System;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace Conduit
{
    static partial class SerializedProjectSettingsProvider
    {
        // Unity serializes these enums as plain integers.
        static Type? ResolveIntegerEnumType(SerializedProperty property)
            => property.serializedObject.targetObject switch
            {
                EditorSettings => property.propertyPath switch
                {
                    "m_AssetPipelineMode"          => typeof(AssetPipelineMode),
                    "m_CacheServerMode"            => typeof(CacheServerMode),
                    "m_CacheServerValidationMode"  => typeof(CacheServerValidationMode),
                    "m_DefaultBehaviorMode"        => typeof(EditorBehaviorMode),
                    "m_EnterPlayModeOptions"       => typeof(EnterPlayModeOptions),
                    "m_GameObjectNamingScheme"     => typeof(EditorSettings.NamingScheme),
                    "m_LineEndingsForNewScripts"   => typeof(LineEndingsMode),
                    "m_RefreshImportMode"          => typeof(AssetDatabase.RefreshImportMode),
                    "m_SerializationMode"          => typeof(SerializationMode),
                    "m_SpritePackerMode"           => typeof(SpritePackerMode),
                    _                              => null,
                },
                PlayerSettings => property.propertyPath switch
                {
                    "fullscreenMode"     => typeof(FullScreenMode),
                    "insecureHttpOption" => typeof(InsecureHttpOption),
                    "webGLLinkerTarget"  => typeof(PlayerSettings).Assembly.GetType("UnityEditor.WebGLLinkerTarget"),
                    _                    => null,
                },
                _ => null,
            };
    }
}

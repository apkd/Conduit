#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Conduit
{
    // serialized access keeps built-in and package settings version-tolerant without compiling against optional APIs.
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static partial class SerializedProjectSettingsProvider
    {
        const string ArrayElementMarker = ".Array.data[";
        static readonly int guidPropertyType = Enum.TryParse(
            "GUID",
            out SerializedPropertyType parsedGuidPropertyType
        )
            ? (int)parsedGuidPropertyType
            : -1;
        static readonly PropertyInfo? guidValueProperty = typeof(SerializedProperty).GetProperty(
            "guidValue",
            BindingFlags.Instance | BindingFlags.Public
        );

        internal static void RegisterFile(
            ProjectSettingsRegistry registry,
            string prefix,
            string path,
            Func<string, string?>? mapPath = null)
        {
            if (!registry.Includes(prefix) || !File.Exists(path))
                return;

            if (LoadSettingsAsset(path) is not { } target)
                return;

            using var serializedObject = new SerializedObject(target);
            RegisterProperties(
                registry,
                prefix,
                serializedObject,
                mapPath,
                propertyPath => ReadFile(path, propertyPath),
                (propertyPath, value) => WriteFile(path, propertyPath, value),
                propertyPath => RemoveFile(path, propertyPath)
            );
        }

        internal static void RegisterObject(
            ProjectSettingsRegistry registry,
            string prefix,
            Object target,
            Action? save,
            Func<string, string?>? mapPath = null)
        {
            if (target == null || !registry.Includes(prefix))
                return;

            using var serializedObject = new SerializedObject(target);
            RegisterProperties(
                registry,
                prefix,
                serializedObject,
                mapPath,
                propertyPath =>
                {
                    using var current = new SerializedObject(target);
                    return ReadValue(current, propertyPath);
                },
                save == null
                    ? null
                    : (propertyPath, value) => Modify(target, save, propertyPath, value, remove: false),
                save == null
                    ? null
                    : propertyPath => Modify(target, save, propertyPath, null, remove: true)
            );
        }

        static void RegisterProperties(
            ProjectSettingsRegistry registry,
            string prefix,
            SerializedObject serializedObject,
            Func<string, string?>? mapPath,
            Func<string, string> read,
            Func<string, string, string?>? write,
            Action<string>? remove)
        {
            string? Map(string path) => mapPath == null ? ToKey(path) : mapPath(path);

            var iterator = serializedObject.GetIterator();
            if (!iterator.NextVisible(true))
                return;

            do
            {
                string propertyPath = iterator.propertyPath;
                if (ShouldSkip(propertyPath))
                    continue;

                if (iterator.propertyType == SerializedPropertyType.ArraySize)
                {
                    string arrayPath = propertyPath[..^".Array.size".Length];
                    string? relativeArrayKey = Map(arrayPath);
                    if (string.IsNullOrWhiteSpace(relativeArrayKey))
                        continue;

                    string capturedSizePath = propertyPath;
                    registry.Add($"{prefix}.{relativeArrayKey}.count", () => read(capturedSizePath));
                    var array = serializedObject.FindProperty(arrayPath);
                    if (write != null && array != null && IsSupportedArrayElement(array))
                    {
                        int appendIndex = array.arraySize;
                        string appendPath = $"{arrayPath}.Array.data[{appendIndex}]";
                        registry.Register(
                            $"{prefix}.{relativeArrayKey}.{appendIndex}",
                            () => read(appendPath),
                            add: value => write(appendPath, value)
                        );
                    }

                    continue;
                }

                if (!IsSupportedLeaf(iterator) && !IsCompoundArrayElement(iterator))
                    continue;

                string? relativeKey = Map(propertyPath);
                if (string.IsNullOrWhiteSpace(relativeKey))
                    continue;

                string capturedPath = propertyPath;
                bool isWritable = write != null && !IsReadOnly(iterator);
                string key = $"{prefix}.{relativeKey}";
                registry.Register(
                    key,
                    () => read(capturedPath),
                    isWritable ? value => write!(capturedPath, value) : null,
                    remove: isWritable && IsArrayElementPath(propertyPath) ? () => remove!(capturedPath) : null,
                    clearsOnRemove: isWritable && key.StartsWith("tag_manager.layers.", StringComparison.Ordinal)
                );
            }
            while (iterator.NextVisible(true));
        }

        internal static string ReadFile(string path, string propertyPath)
        {
            var target = LoadSettingsAsset(path)
                         ?? throw new InvalidOperationException($"Unity could not load `{path}`.");

            using var serializedObject = new SerializedObject(target);
            return ReadValue(serializedObject, propertyPath);
        }

        internal static string? WriteFile(string path, string propertyPath, string value)
        {
            var target = LoadSettingsAsset(path)
                         ?? throw new InvalidOperationException($"Unity could not load `{path}`.");
            return Modify(target, SelectiveAssetSave.SaveProjectSettings, propertyPath, value, remove: false);
        }

        static void RemoveFile(string path, string propertyPath)
        {
            var target = LoadSettingsAsset(path)
                         ?? throw new InvalidOperationException($"Unity could not load `{path}`.");
            Modify(target, SelectiveAssetSave.SaveProjectSettings, propertyPath, null, remove: true);
        }

        // returns the written value as Unity formats it, before Unity validates its settings
        static string? Modify(
            Object target,
            Action save,
            string propertyPath,
            string? value,
            bool remove)
        {
            using var serializedObject = new SerializedObject(target);
            serializedObject.Update();
            SerializedProperty? appendedArray = null;
            string? requested = null;
            try
            {
                if (remove)
                    RemoveProperty(Find(serializedObject, propertyPath));
                else
                {
                    var property = FindForWrite(serializedObject, propertyPath, out appendedArray);
                    WriteProperty(property, value!);
                    if (appendedArray?.propertyPath == "m_SortingLayers"
                        && AssetDatabase.GetAssetPath(target) == "ProjectSettings/TagManager.asset")
                    {
                        // renderers bind to this ID, not to the layer's name or position
                        int id;
                        do id = Guid.NewGuid().GetHashCode();
                        while (id == 0 || SortingLayer.IsValid(id));
                        property.FindPropertyRelative("uniqueID").uintValue = unchecked((uint)id);
                    }
                    requested = ReadValue(property);
                }
                serializedObject.ApplyModifiedPropertiesWithoutUndo();
                EditorUtility.SetDirty(target);
                save();
                return requested;
            }
            catch
            {
                RemoveAppendedElement(appendedArray);
                throw;
            }
        }

        // native managers must be edited through Unity's live asset; deserializing a copy can reinitialize subsystems.
        internal static Object? LoadSettingsAsset(string path) => AssetDatabase.LoadMainAssetAtPath(path);

        static SerializedProperty Find(SerializedObject serializedObject, string path)
            => serializedObject.FindProperty(path)
               ?? throw new InvalidOperationException(
                   $"Serialized setting `{path}` is unavailable in this Unity version."
               );

        static string ReadValue(SerializedObject serializedObject, string path)
        {
            if (serializedObject.FindProperty(path) is { } property)
                return ReadValue(property);

            if (TryParseArrayElementPath(path, out var arrayPath, out var index)
                && serializedObject.FindProperty(arrayPath) is { isArray: true } array
                && index == array.arraySize)
                return "<append>";

            throw new InvalidOperationException(
                $"Serialized setting `{path}` is unavailable in this Unity version."
            );
        }

        static SerializedProperty FindForWrite(
            SerializedObject serializedObject,
            string path,
            out SerializedProperty? appendedArray)
        {
            appendedArray = null;
            if (serializedObject.FindProperty(path) is { } existing)
                return existing;

            if (!TryParseArrayElementPath(path, out var arrayPath, out var index))
                return Find(serializedObject, path);

            var array = Find(serializedObject, arrayPath);
            if (!array.isArray || index != array.arraySize)
                throw new InvalidOperationException(
                    $"Append at index {index} is invalid; "
                    + $"the next index for `{array.propertyPath}` is {array.arraySize}."
                );

            // unity duplicates the previous slot when inserting; reset it so an append never inherits hidden fields.
            array.InsertArrayElementAtIndex(index);
            appendedArray = array;
            var element = array.GetArrayElementAtIndex(index);
            ResetValue(element);
            return element;
        }

        static void RemoveAppendedElement(SerializedProperty? array)
        {
            if (array == null || array.arraySize == 0)
                return;

            DeleteArraySlot(array, array.arraySize - 1);
        }

        // json utility needs serializable field wrappers for engine-native curve and gradient values.
        [Serializable]
        sealed class AnimationCurveValue
        {
            [SerializeField]
            internal AnimationCurve value = new();
        }

        [Serializable]
        sealed class GradientValue
        {
            [SerializeField]
            internal Gradient value = new();
        }

    }
}

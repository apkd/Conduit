#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
using static Conduit.ConduitSimpleJson;

namespace Conduit
{
    static class SceneObjectJson
    {
        internal static string ToJson(Object target)
        {
            var json = EditorJsonUtility.ToJson(target, true);
            if (target is not (GameObject or Component) || EditorUtility.IsPersistent(target)
                || !json.Contains("\"instanceID\"", StringComparison.Ordinal))
                return json;

            var document = ParseObject(json, allowUnityFloats: true);
            using var source = new SerializedObject(target);
            bool changed = false;
            VisitReferences(document, (path, id) =>
            {
                if (source.FindProperty(path) is not { propertyType: SerializedPropertyType.ObjectReference } property
                    || property.objectReferenceValue is not { } value || !value || EditorUtility.IsPersistent(value))
                    return;

                id.Value = unchecked((long)ConduitObjectId.GetObjectId(value)).ToString(CultureInfo.InvariantCulture);
                changed = true;
            });
            return changed ? SerializeValue(document.Root) : json;
        }

        internal static void Overwrite(Object target, string json)
        {
            // editor JSON handles persistent references, but it cannot restore pointers into a loaded scene
            using var pooled = ConduitPool.GetPooledList<(string Path, Object Value)>(out var links);
            if (json.Contains("\"instanceID\"", StringComparison.Ordinal))
            {
                using var source = new SerializedObject(target);
                VisitReferences(ParseObject(json, allowUnityFloats: true), (path, id) =>
                {
                    if (source.FindProperty(path) is { propertyType: not SerializedPropertyType.ObjectReference })
                        return;
                    if (!ulong.TryParse(id.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                        number = unchecked((ulong)long.Parse(id.Value, CultureInfo.InvariantCulture));
                    if (number == 0)
                        return;
                    var value = ConduitObjectId.ResolveObjectId(number);
                    if (!value)
                        throw new InvalidOperationException($"Scene reference {id.Value} for '{path}' is not loaded.");
                    links.Add((path, value!));
                });
            }

            EditorJsonUtility.FromJsonOverwrite(json, target);
            if (links.Count == 0)
                return;
            // native overwrite may have resized arrays or replaced managed references
            using var destination = new SerializedObject(target);
            foreach (var (path, value) in links)
            {
                var property = destination.FindProperty(path);
                if (property is not { propertyType: SerializedPropertyType.ObjectReference })
                    throw new InvalidOperationException($"Cannot assign a scene reference to '{path}'.");
                property.objectReferenceValue = value;
            }
            destination.ApplyModifiedPropertiesWithoutUndo();
        }

        static void VisitReferences(JsonDocument document, Action<string, JsonNumberValue> visit)
        {
            var body = document.Root;
            if (body.Properties.Count == 1)
                foreach (var pair in document.Root.Properties)
                    if (pair.Key.Length > 0 && char.IsUpper(pair.Key[0]) && pair.Value is JsonObjectValue wrapper)
                        body = wrapper;

            // managed objects live in a separate table in the JSON but at normal field paths in SerializedObject
            var managed = new Dictionary<string, JsonValue?>();
            if (body.Properties.TryGetValue("references", out var table) && table is JsonObjectValue registry
                && registry.Properties.TryGetValue("RefIds", out var rows) && rows is JsonArrayValue entries)
                foreach (var item in entries.Items)
                    if (item is JsonObjectValue entry && entry.Properties.TryGetValue("rid", out var key)
                        && key is JsonNumberValue id && entry.Properties.TryGetValue("data", out var data))
                        managed[id.Value] = data;

            bool hasManagedTable = managed.Count != 0;
            foreach (var pair in body.Properties)
                if (!hasManagedTable || pair.Value != table)
                    Walk(pair.Value, pair.Key);

            void Walk(JsonValue? node, string path)
            {
                if (node is JsonArrayValue array)
                {
                    for (int i = 0; i < array.Items.Count; i++)
                        Walk(array.Items[i], $"{path}.Array.data[{i}]");
                }
                else if (node is JsonObjectValue obj)
                {
                    if (obj.Properties.Count == 1 && obj.Properties.TryGetValue("instanceID", out var pointer)
                        && pointer is JsonNumberValue number)
                        visit(path, number);
                    else if (obj.Properties.Count == 1 && obj.Properties.TryGetValue("rid", out var key)
                             && key is JsonNumberValue id && managed.Remove(id.Value, out var data))
                        Walk(data, path);
                    else
                        foreach (var child in obj.Properties)
                            Walk(child.Value, path + "." + child.Key);
                }
            }
        }
    }
}

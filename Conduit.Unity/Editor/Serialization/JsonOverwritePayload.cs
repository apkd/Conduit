#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;
using static Conduit.ConduitSimpleJson;

namespace Conduit
{
    /// <summary>Unity silently ignores a wrong wrapper and unknown fields. This corrects the former and reports the latter.</summary>
    static class JsonOverwritePayload
    {
        // Unity lists the values of [SerializeReference] fields here, but only if there are any
        const string ManagedReferences = "references";

        internal static string Normalize(Object target, string json, string currentJson)
        {
            JsonObjectValue payload;
            try
            {
                payload = ParseObject(json, allowUnityFloats: true).Root;
            }
            catch (ToolInputException exception)
            {
                throw new ToolInputException($"Invalid JSON payload. {exception.Message}");
            }

            var (wrapper, currentValue) = ParseObject(currentJson, allowUnityFloats: true).Root.Properties.Single();
            var current = (JsonObjectValue)currentValue!;
            var fields = Unwrap(target, payload, wrapper, current);
            if (target is Material)
                return SerializeValue(fields); // has its own fields, and checks them itself

            CheckObject(fields, current, string.Empty);
            if (payload.Properties.TryGetValue(wrapper, out var wrapped) && wrapped == fields)
                return json;

            var result = new JsonObjectValue();
            result.Properties[wrapper] = fields;
            return SerializeValue(result);
        }

        /// <summary>
        /// Checks an applied payload again. The elements of an array that was empty have no known fields before that.
        /// </summary>
        internal static void ThrowIfIgnored(string json, string updatedJson)
        {
            CheckObject(Read(json), Read(updatedJson), string.Empty);

            static JsonObjectValue Read(string text)
                => (JsonObjectValue)ParseObject(text, allowUnityFloats: true).Root.Properties.Single().Value!;
        }

        static JsonObjectValue Unwrap(Object target, JsonObjectValue payload, string wrapper, JsonObjectValue current)
        {
            if (payload.Properties.Count != 1)
                return payload;

            var (name, value) = payload.Properties.Single();
            if (value is not JsonObjectValue body || current.Properties.ContainsKey(name))
                return payload;
            if (name == wrapper || IsTypeName(target, name))
                return body;
            if (name.Length > 0 && char.IsUpper(name[0]))
                throw new ToolInputException($"JSON wrapper '{name}' does not match target type '{target.GetType().Name}'. Expected '{wrapper}'.");
            return payload;
        }

        static bool IsTypeName(Object target, string name)
        {
            for (var type = target.GetType(); type != null && type != typeof(object); type = type.BaseType)
                if (type.Name == name)
                    return true;
            return false;
        }

        static void CheckObject(JsonObjectValue fields, JsonObjectValue current, string path)
        {
            foreach (var (name, value) in fields.Properties)
            {
                var fieldPath = path.Length == 0 ? name : $"{path}.{name}";
                if (current.Properties.TryGetValue(name, out var existing))
                    CheckValue(value, existing, fieldPath);
                else if (!IsManagedReferenceTable(value, fieldPath))
                    throw new ToolInputException($"Unknown field '{fieldPath}'. Nothing was changed. Available: {string.Join(", ", current.Properties.Keys)}.");
            }
        }

        static void CheckValue(JsonValue? value, JsonValue? existing, string path)
        {
            if (value is null or JsonNullValue || existing is null or JsonNullValue || IsManagedReferenceTable(value, path))
                return;

            switch (value, existing)
            {
                // a reference can be written as an object ID or as an asset GUID
                case (JsonObjectValue fields, JsonObjectValue current) when IsReference(fields) && IsReference(current):
                    return;
                case (JsonObjectValue fields, JsonObjectValue current):
                    CheckObject(fields, current, path);
                    return;
                case (JsonArrayValue array, JsonArrayValue current):
                    // added elements have the same fields as the existing ones. an empty array says nothing about them.
                    for (var index = 0; index < array.Items.Count && current.Items.Count > 0; index++)
                        CheckValue(array.Items[index], current.Items[Math.Min(index, current.Items.Count - 1)], $"{path}[{index}]");
                    return;
                case (JsonObjectValue or JsonArrayValue, _) or (_, JsonObjectValue or JsonArrayValue):
                    throw new ToolInputException($"Field '{path}' has the wrong shape. Nothing was changed. Its current value is {SerializeValue(existing)}");
            }
        }

        static bool IsManagedReferenceTable(JsonValue? value, string path)
            => path == ManagedReferences && value is JsonObjectValue table && table.Properties.ContainsKey("RefIds");

        static bool IsReference(JsonObjectValue value)
            => value.Properties.ContainsKey("instanceID") || value.Properties.ContainsKey("fileID") && value.Properties.ContainsKey("guid");
    }
}

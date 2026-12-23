#nullable enable

using System;
using System.Globalization;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Conduit
{
    /// <summary>Formats and parses Unity object identifiers consistently in the Editor and player.</summary>
    static class BridgeObjectId
    {
#if UNITY_6000_2_OR_NEWER
        internal const string Prefix = "eid:";
#else
        internal const string Prefix = "id:";
#endif

        internal static ulong Get(Object target)
        {
#if UNITY_6000_4_OR_NEWER
            return EntityId.ToULong(target.GetEntityId());
#elif UNITY_6000_2_OR_NEWER
            return unchecked((uint)(int)target.GetEntityId());
#else
            return unchecked((uint)target.GetInstanceID());
#endif
        }

        internal static Object? Resolve(ulong objectId)
        {
#if UNITY_6000_4_OR_NEWER
            var entityId = EntityId.FromULong(objectId);
            return entityId.IsValid() ? Resources.EntityIdToObject(entityId) : null;
#else
            return Resources.InstanceIDToObject(unchecked((int)objectId));
#endif
        }

        internal static string Format(Object target) => Format(Get(target));

        // EntityId.ToString and GetInstanceID print signed numbers, so tools print and accept the same form.
        internal static string Format(ulong objectId)
#if UNITY_6000_4_OR_NEWER
            => Prefix + unchecked((long)objectId).ToString(CultureInfo.InvariantCulture);
#else
            => Prefix + unchecked((int)objectId).ToString(CultureInfo.InvariantCulture);
#endif

        internal static bool TryParse(string value, out ulong objectId)
            => TryParse(value.AsSpan(), out objectId);

        internal static bool TryParse(ReadOnlySpan<char> value, out ulong objectId)
        {
#if UNITY_6000_4_OR_NEWER
            if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signed))
            {
                objectId = unchecked((ulong)signed);
                return true;
            }

            return ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out objectId);
#else
            if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signed))
            {
                objectId = unchecked((uint)signed);
                return true;
            }

            if (uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unsigned))
            {
                objectId = unsigned;
                return true;
            }

            objectId = 0;
            return false;
#endif
        }
    }
}

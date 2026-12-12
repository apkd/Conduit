#nullable enable

using System;
using System.Collections.Generic;

namespace Conduit
{
    static partial class ReflectionQueryEngine
    {
        internal static Type? ResolveTypeName(string query)
            => MatchSingleType(LoadIndex(out _), query).Type;

        internal static bool MatchesTypeName(Type type, string query)
            => MatchesTypeName(type, GetTypeSearchInfo(type), new(query));

        internal static bool MatchesTypeName(
            IReadOnlyList<Type> index,
            int position,
            TypeNameQuery query)
        {
            var type = index[position];
            return MatchesTypeName(type, GetTypeSearchInfo(index, position), query);
        }

        static bool MatchesTypeName(Type type, TypeSearchInfo info, TypeNameQuery query)
        {
            // FullName falls back to Name and always contains the unqualified runtime name.
            if (type == query.Alias || Contains(info.FullName, query.Text))
                return true;

            return Contains(info.AssemblyName, query.Text)
                   || query.AssemblyQualifiedName(info) is { } qualified && Contains(qualified, query.Text)
                   || MatchesDisplayName(type, info, query);
        }

        static bool MatchesDisplayName(Type type, TypeSearchInfo info, TypeNameQuery query)
        {
            if (!query.CanMatchDisplayName(type, info))
                return false;

            // Only constructed arguments can make the short name differ from the qualified name's suffix.
            return Contains(info.FullDisplayName(type), query.Text)
                   || info.IsGenericType && !type.IsGenericTypeDefinition
                   && Contains(info.ShortDisplayName(type), query.Text);
        }

        static TypeSearchInfo GetTypeSearchInfo(IReadOnlyList<Type> index, int position)
            => index is TypeIndex typeIndex
                ? typeIndex.SearchInfos[position]
                : GetTypeSearchInfo(index[position]);

        static Dictionary<string, Type?> BuildExactTypeLookup(IReadOnlyList<Type> types)
        {
            var lookup = new Dictionary<string, Type?>(
                types.Count * 3,
                StringComparer.OrdinalIgnoreCase
            );
            AddExactTypes(lookup, types, loadedLater: false);
            return lookup;
        }

        static Dictionary<string, Type?> GetExactTypeLookup()
        {
            while (exactTypeLookup == null)
            {
                var currentTypes = cachedIndex!;
                var lookup = BuildExactTypeLookup(currentTypes);
                // metadata inspection can load another assembly reentrantly.
                if (!ReferenceEquals(currentTypes, cachedIndex))
                    continue;

                exactTypeLookup = lookup;
            }

            return exactTypeLookup;
        }

        static void AddExactTypes(Dictionary<string, Type?> lookup, IReadOnlyList<Type> types, bool loadedLater)
        {
            for (var position = 0; position < types.Count; position++)
            {
                var type = types[position];
                var info = GetTypeSearchInfo(types, position);
                Add(info.Name);
                if (!string.Equals(info.FullName, info.Name, StringComparison.Ordinal))
                    Add(info.FullName);
                Add($"{info.FullName}, {info.AssemblyName}");

                // display names are memoized only after a scan proves them unique.
                // a later load may duplicate one, so its lookups must scan again.
                if (loadedLater && (info.IsGenericType || info.IsNested))
                {
                    MarkAmbiguous(info.ShortDisplayName(type));
                    MarkAmbiguous(info.FullDisplayName(type));
                }

                void Add(string name)
                {
                    if (lookup.TryAdd(name, type))
                        return;

                    if (lookup[name] is { } existing && existing != type)
                        lookup[name] = null;
                }

                void MarkAmbiguous(string name)
                {
                    if (lookup.ContainsKey(name))
                        lookup[name] = null;
                }
            }
        }
    }
}

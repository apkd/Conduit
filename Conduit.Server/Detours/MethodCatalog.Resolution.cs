namespace Conduit;

sealed partial class MethodCatalog
{
    internal MethodResolution Resolve(string selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
            return MethodResolution.Failed("`methodName` must identify a method.");

        if (resolutionCache.TryGetValue(selector, out var cached))
            return cached;

        var resolved = ResolveUncached(selector);
        return resolved.Target == null
            ? resolved
            : resolutionCache.GetOrAdd(selector, resolved);
    }

    MethodResolution ResolveUncached(string selector)
    {
        var signatureStart = selector.IndexOf('(');
        var name = signatureStart < 0 ? selector.AsSpan() : selector.AsSpan(0, signatureStart).TrimEnd();
        var signature = signatureStart < 0 ? default : selector.AsSpan(signatureStart);
        var separator = name.LastIndexOfAny('.', ':');
        if (separator < 0 || separator + 1 == name.Length)
            return MethodResolution.Failed($"No loaded managed method matches `{selector}`.");
        var lookup = methodBuckets.GetAlternateLookup<ReadOnlySpan<char>>();
        var methodName = name[(separator + 1)..];
        if (!lookup.TryGetValue(methodName, out var bucket)
            && (methodName[0] != '@' || !lookup.TryGetValue(methodName[1..], out bucket)))
            return MethodResolution.Failed($"No loaded managed method matches `{selector}`.");

        List<MethodTarget>? matches = null;
        List<string>? overloads = null;
        List<MethodTarget>? supported = null;
        var end = bucket.Offset + bucket.Count;
        for (var index = bucket.Offset; index < end; index++)
        {
            var method = indexedMethods[index];
            if (!method.MatchesName(name))
                continue;
            if (!method.MatchesSignature(signature))
            {
                (overloads ??= []).Add(method.CanonicalSelector);
                continue;
            }

            (matches ??= []).Add(method);
            if (method.UnsupportedReason is null)
                (supported ??= []).Add(method);
        }

        if (matches is not { Count: > 0 })
            return MethodResolution.Failed(overloads is null
                ? $"No loaded managed method matches `{selector}`."
                : $"No overload matches `{selector}`. Use one of:\n" + string.Join("\n", overloads));

        if (supported is { Count: 1 })
            return MethodResolution.Succeeded(supported[0]);

        if (supported is not { Count: > 0 })
        {
            var reasons = matches
                .Select(method => $"`{method.CanonicalSelector}`: {method.UnsupportedReason}")
                .Distinct(StringComparer.Ordinal);
            return MethodResolution.Failed(string.Join("\n", reasons));
        }

        return MethodResolution.Ambiguous(
            "Method selector is ambiguous. Use one of:\n" + string.Join("\n", supported.Select(static method => method.CanonicalSelector))
        );
    }
}


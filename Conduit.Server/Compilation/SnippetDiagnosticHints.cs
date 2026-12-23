using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Conduit;

sealed class SnippetDiagnosticHints(CSharpCompilation compilation, CancellationToken ct)
{
    SemanticModel? model;
    SemanticModel Model => model ??= compilation.GetSemanticModel(compilation.SyntaxTrees[0]);

    internal string Format(Diagnostic diagnostic)
    {
        var original = diagnostic.ToString();
        if (diagnostic.Location.SourceTree is not { } tree
            || diagnostic.Id is not ("CS0103" or "CS1061" or "CS0117" or "CS0234" or "CS0246" or "CS0122"
                or "CS1654" or "CS1501" or "CS1503" or "CS7036"))
            return original;

        var node = tree.GetRoot(ct).FindToken(diagnostic.Location.SourceSpan.Start).Parent!;
        IEnumerable<string> hints = diagnostic.Id switch
        {
            "CS0103" => node is IdentifierNameSyntax { Identifier.ValueText: "Collect" or "Cancel", Parent: InvocationExpressionSyntax } call
                ? [$"`{call.Identifier.ValueText}` works only as the entire snippet, without other code."] : [],
            "CS1654" => ReadOnlyVariable(node),
            "CS1501" or "CS1503" or "CS7036" => Signatures(node, diagnostic.Id),
            _ when node is MemberBindingExpressionSyntax binding => Names(binding.Name, diagnostic.Id),
            _ when node is SimpleNameSyntax name => Names(name, diagnostic.Id),
            _ => [],
        };
        return string.Join("\n  Hint: ", hints.Distinct().Take(3).Prepend(original));
    }

    IEnumerable<string> Names(SimpleNameSyntax name, string id)
    {
        int position = name.SpanStart;
        bool types = id is "CS0234" or "CS0246";
        if (id == "CS0122")
        {
            var inaccessible = Model.GetSymbolInfo(name, ct).CandidateSymbols.FirstOrDefault();
            if (inaccessible == null && name.Parent is ObjectCreationExpressionSyntax creation)
                inaccessible = Model.GetSymbolInfo(creation, ct).CandidateSymbols.FirstOrDefault();
            if (inaccessible != null)
            {
                types = inaccessible is INamedTypeSymbol;
                string access = inaccessible.DeclaredAccessibility switch
                {
                    Accessibility.ProtectedAndInternal => "private protected",
                    Accessibility.ProtectedOrInternal => "protected internal",
                    var value => value.ToString().ToLowerInvariant(),
                };
                yield return $"`{Signature(inaccessible)}` is {access}. Use a public API or expose an accessible wrapper.";
            }
        }

        ExpressionSyntax? receiver = name.Parent switch
        {
            MemberAccessExpressionSyntax access when access.Name == name => access.Expression,
            MemberBindingExpressionSyntax => name.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
            QualifiedNameSyntax qualified when qualified.Right == name => qualified.Left,
            AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax initializer } =>
                initializer.Parent as BaseObjectCreationExpressionSyntax,
            _ => null,
        };
        var qualifier = receiver == null ? null : Model.GetSymbolInfo(receiver, ct).Symbol as INamespaceOrTypeSymbol;
        var container = qualifier ?? (receiver == null ? null : Model.GetTypeInfo(receiver, ct).Type);
        if (container == null && (!types || receiver != null))
            yield break;

        var symbols = types
            ? Model.LookupNamespacesAndTypes(position, container)
            : Model.LookupSymbols(position, container);
        var invocation = name.Parent?.Parent as InvocationExpressionSyntax;
        string requested = name.Identifier.ValueText;
        int budget = requested.Length switch { < 3 => 0, < 6 => 1, _ => 2 };
        var candidates = symbols
            .Where(MatchesContext)
            .Select(s => (Symbol: s, Distance: Distance(requested, s.Name, budget)))
            .Where(x => x.Distance <= budget)
            .OrderBy(x => x.Distance)
            .ThenBy(x => invocation != null && x.Symbol is IMethodSymbol method
                ? Math.Abs(method.Parameters.Length - invocation.ArgumentList.Arguments.Count)
                : 0)
            .ThenBy(x => x.Symbol.Name, StringComparer.Ordinal);
        foreach (var (symbol, _) in candidates)
            yield return "Did you mean " + (types ? symbol.ToDisplayString() : Signature(symbol)) + "?";

        bool MatchesContext(ISymbol symbol)
        {
            if (!symbol.CanBeReferencedByName)
                return false;
            if (types)
                return true;
            return symbol.IsStatic == (qualifier != null)
                && (symbol is IMethodSymbol || invocation == null && symbol is IFieldSymbol or IPropertySymbol or IEventSymbol);
        }
    }

    IEnumerable<string> ReadOnlyVariable(SyntaxNode node)
    {
        if (Model.GetSymbolInfo(node, ct).Symbol is not ILocalSymbol local)
            yield break;
        yield return local switch
        {
            { IsForEach: true } => $"`foreach` makes `{local.Name}` read-only. To change the collection, write back a modified copy.",
            { IsUsing: true } => $"`using` keeps `{local.Name}` read-only for disposal. Modify a separate writable copy.",
            _ => $"`{local.Name}` is read-only. Modify a writable copy instead.",
        };
    }

    IEnumerable<string> Signatures(SyntaxNode node, string id)
    {
        var call = id == "CS1503"
            ? node.FirstAncestorOrSelf<ArgumentSyntax>()?.Parent?.Parent
            : node.AncestorsAndSelf().FirstOrDefault(n => n is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax);
        if (call == null)
            yield break;
        int count = call.ChildNodes().OfType<BaseArgumentListSyntax>().FirstOrDefault()?.Arguments.Count ?? 0;
        var methods = Model.GetSymbolInfo(call, ct).CandidateSymbols
            .OfType<IMethodSymbol>()
            .Where(m => Model.IsAccessible(call.SpanStart, m))
            .OrderBy(m => Math.Abs(m.Parameters.Length - count));
        foreach (var method in methods)
            yield return $"Available overload: `{Signature(method)}`";
    }

    static string Signature(ISymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

    // At most two edits: only branch at mismatches, including swapped neighbors.
    static int Distance(ReadOnlySpan<char> left, ReadOnlySpan<char> right, int budget)
    {
        if (Math.Abs(left.Length - right.Length) > budget)
            return budget + 1;
        while (!left.IsEmpty && !right.IsEmpty && Equal(left[0], right[0]))
        {
            left = left[1..];
            right = right[1..];
        }

        if (left.IsEmpty || right.IsEmpty)
            return left.Length + right.Length;
        if (budget == 0)
            return 1;

        int best = Math.Min(Distance(left[1..], right, budget - 1), Distance(left, right[1..], budget - 1));
        best = Math.Min(best, Distance(left[1..], right[1..], budget - 1));
        if (left.Length > 1 && right.Length > 1 && Equal(left[0], right[1]) && Equal(left[1], right[0]))
            best = Math.Min(best, Distance(left[2..], right[2..], budget - 1));
        return best + 1;

        static bool Equal(char a, char b) => char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
    }
}

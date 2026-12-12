using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Conduit;

readonly record struct SnippetEntryPoint(
    SnippetChunk Body,
    bool Async,
    bool ReturnsValue,
    bool AmbiguousAwait = false)
{
    internal static SnippetEntryPoint Analyze(SnippetChunk body, CSharpParseOptions options)
    {
        if (!body.Text.Contains("await", StringComparison.Ordinal) && !MayHaveBareReturn(body.Text))
            return new(body, false, true);

        // Parse in a synchronous block: await is also a legal identifier in that context.
        const string prefix = "{\n";
        var block = SyntaxFactory.ParseStatement(prefix + body.Text + "\n}", options: options);
        bool async = false;
        bool ambiguousAwait = false;
        bool valueReturn = false;
        List<int>? bareReturns = null;
        foreach (var token in block.DescendantTokens(static node => !IsNestedFunction(node)))
        {
            switch (token.Kind())
            {
                case SyntaxKind.AwaitKeyword:
                    async = true;
                    break;
                case SyntaxKind.IdentifierToken when IsAmbiguousAwait(token):
                    ambiguousAwait = true;
                    break;
                case SyntaxKind.ReturnKeyword when token.Parent is ReturnStatementSyntax statement:
                    if (statement.Expression is not null)
                        valueReturn = true;
                    else if (!statement.SemicolonToken.IsMissing)
                        (bareReturns ??= []).Add(token.Span.End - prefix.Length);
                    break;
            }
        }

        if (bareReturns is not null && valueReturn)
        {
            var builder = new StringBuilder(body.Text);
            for (int i = bareReturns.Count - 1; i >= 0; i--)
                builder.Insert(bareReturns[i], " null");
            body = body with { Text = builder.ToString() };
        }
        return new(body, async, bareReturns is null || valueReturn, !async && ambiguousAwait);
    }

    static bool MayHaveBareReturn(ReadOnlySpan<char> text)
    {
        const string keyword = "return";
        while (text.IndexOf(keyword) is var index and >= 0)
        {
            text = text[(index + keyword.Length)..];
            if (text.TrimStart() is [';' or '/' or '#', ..])
                return true;
        }
        return false;
    }

    static bool IsNestedFunction(SyntaxNode node) =>
        node is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax;

    // In a synchronous method Roslyn parses "await task;" as a declaration and "await (expr)" as a call.
    static bool IsAmbiguousAwait(SyntaxToken token) =>
        token.Text == "await" && token.Parent is IdentifierNameSyntax
        {
            Parent: InvocationExpressionSyntax or VariableDeclarationSyntax { Variables: [{ Initializer: null }] }
        };

    internal static bool IsUnboundAwait(Diagnostic diagnostic)
    {
        if (diagnostic.Id is not ("CS0246" or "CS0103") || diagnostic.Location.SourceTree is not { } tree)
            return false;

        var token = tree.GetRoot().FindToken(diagnostic.Location.SourceSpan.Start);
        return IsAmbiguousAwait(token) && !token.Parent!.Ancestors().Any(IsNestedFunction);
    }
}

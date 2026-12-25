using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Conduit;

/// <summary>Lets Unity stop the endless loops of a snippet on .NET, where code that never waits cannot be interrupted.</summary>
static class SnippetLoopChecks
{
    static readonly StatementSyntax check = SyntaxFactory.ParseStatement("global::Conduit.SnippetLoop.Check();");

    /// <summary>Returns null if the snippet has no loops, or if the Unity package can stop them without help.</summary>
    internal static CSharpCompilation? Add(CSharpCompilation compilation, SyntaxTree tree, CancellationToken ct)
    {
        if (compilation.GetTypeByMetadataName("Conduit.SnippetLoop") is null)
            return null;

        var root = tree.GetRoot(ct);
        var repeated = root.DescendantNodes()
            .OfType<StatementSyntax>()
            .Where(static statement => statement is GotoStatementSyntax
                // A block would turn an invalid embedded declaration or label into legal C#.
                || statement.Parent is WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or CommonForEachStatementSyntax
                && statement is not (LocalDeclarationStatementSyntax or LocalFunctionStatementSyntax or LabeledStatementSyntax))
            .ToArray();
        if (repeated.Length == 0)
            return null;

        // the new statements add no lines, so stack traces stay correct
        var checkedRoot = root.ReplaceNodes(
            repeated,
            static (_, statement) => statement is BlockSyntax block
                ? block.WithStatements(block.Statements.Insert(0, check))
                : SyntaxFactory.Block(check, statement)
        );
        return compilation.ReplaceSyntaxTree(tree, tree.WithRootAndOptions(checkedRoot, tree.Options));
    }
}

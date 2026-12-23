#nullable enable

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Conduit
{
    static partial class ConduitCodeParser
    {
        sealed partial class Parser
        {
            bool TryReadStaticFieldDeclaration(int startIndex, int startLine, out SnippetChunk chunk, out int endIndex)
            {
                var cursor = startIndex;
                var currentLine = startLine;
                SkipTrivia(ref cursor, ref currentLine);
                SkipDeclarationPrefix(ref cursor, ref currentLine, out var sawStatic);

                if (!sawStatic || SyntaxFactory.ParseMemberDeclaration(snippet, startIndex, consumeFullText: false)
                    is not FieldDeclarationSyntax field)
                {
                    chunk = default;
                    endIndex = startIndex;
                    return false;
                }

                if (field.SemicolonToken.IsMissing)
                    throw CreateParseException(startLine, "Unterminated top-level static field declaration.");

                endIndex = startIndex + field.Span.End;
                chunk = new(snippet[startIndex..endIndex], startLine);
                return true;
            }

            int ReadSemicolonTerminatedChunk(int startIndex, int startLine, string description)
            {
                var cursor = startIndex;
                var currentLine = startLine;
                var parenDepth = 0;
                var bracketDepth = 0;
                var braceDepth = 0;

                while (cursor < snippet.Length)
                {
                    if (TrySkipCommentOrString(ref cursor, ref currentLine))
                        continue;

                    var ch = snippet[cursor];
                    switch (ch)
                    {
                        case '(':
                            parenDepth++;
                            cursor++;
                            break;
                        case ')':
                            if (parenDepth > 0)
                                parenDepth--;

                            cursor++;
                            break;
                        case '[':
                            bracketDepth++;
                            cursor++;
                            break;
                        case ']':
                            if (bracketDepth > 0)
                                bracketDepth--;

                            cursor++;
                            break;
                        case '{':
                            braceDepth++;
                            cursor++;
                            break;
                        case '}':
                            if (braceDepth > 0)
                                braceDepth--;

                            cursor++;
                            break;
                        case ';':
                            if (parenDepth == 0 && bracketDepth == 0 && braceDepth == 0)
                                return cursor + 1;

                            cursor++;
                            break;
                        case '\n':
                            currentLine++;
                            cursor++;
                            break;
                        case '\r':
                            cursor++;
                            break;
                        default:
                            cursor++;
                            break;
                    }
                }

                throw CreateParseException(startLine, $"Unterminated {description}.");
            }
        }
    }
}


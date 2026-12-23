using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Conduit;

/// <summary>Shortens very long replies, and saves them in full for the agent to search.</summary>
static class ReplyLimitFilter
{
    internal const int MaxLength = 30_000;
    const int MaxErrorLength = 5_000;
    const int HeadLength = MaxLength - MaxErrorLength - 1_000;

    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> Apply(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next
    ) => async (request, ct) =>
    {
        var result = await next(request, ct);
        foreach (var block in result.Content.OfType<TextContentBlock>())
            if (block.Text.Length > MaxLength)
                block.Text = Shorten(block.Text, GetDirectory(request.Params?.Arguments));
        return result;
    };

    static string GetDirectory(IDictionary<string, JsonElement>? arguments)
    {
        var project = arguments != null && arguments.TryGetValue("projectPath", out var value) && value.ValueKind == JsonValueKind.String
            ? ProjectPathNormalizer.ToPlatformPath(value.GetString()) : null;
        return Directory.Exists(project) ? Path.Combine(project, "Temp", "Conduit") : Path.Combine(Path.GetTempPath(), "conduit");
    }

    internal static string Shorten(string text, string directory)
    {
        var lineEnd = text.LastIndexOf('\n', HeadLength);
        var head = lineEnd > HeadLength / 2 ? lineEnd : HeadLength;
        var omitted = text.AsSpan(head);
        var errors = FindErrors(omitted);
        return $"{text.AsSpan(0, head)}\n\n… {omitted.Length:N0} more characters. {Save(text, directory)}"
               + (errors.Length > 0 ? $"\n\nErrors in the omitted part:\n{errors}" : "");
    }

    static string Save(string text, string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            for (var number = 1;; number++)
            {
                var path = Path.Combine(directory, $"reply-{number}.txt");
                FileStream file;
                try
                {
                    file = new(path, FileMode.CreateNew);
                }
                catch (IOException) when (File.Exists(path))
                {
                    continue;
                }

                using (var writer = new StreamWriter(file))
                    writer.Write(text);
                return $"The full reply is in `{path}`.";
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"The full reply could not be saved: {exception.Message}";
        }
    }

    static string FindErrors(ReadOnlySpan<char> text)
    {
        var errors = new StringBuilder();
        var insideError = false;
        foreach (var line in text.EnumerateLines())
        {
            // the lines of a stack trace follow their log entry with an indent
            insideError = line.StartsWith("> [ERROR]") || line.Contains(": error ", StringComparison.Ordinal) || insideError && line.StartsWith("  ");
            if (!insideError)
                continue;
            if (errors.Length + line.Length >= MaxErrorLength)
                return errors.Append(line[..(MaxErrorLength - errors.Length)]).Append('…').ToString();
            errors.Append(line).Append('\n');
        }
        return errors.ToString().TrimEnd();
    }
}

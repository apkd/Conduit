namespace Conduit;

public sealed class ReplyLimitFilterTests
{
    [Test]
    public async Task LongReplyIsSavedAndItsErrorsStayVisible()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"conduit-reply-{Guid.NewGuid():N}");
        try
        {
            var padding = string.Concat(Enumerable.Repeat("> ordinary log line\n", 5_000));
            var text = $"RESULT:\nstart\n{padding}> [ERROR] Something broke\n  Enemy.Update (Enemy.cs:12)\n{padding}";

            var reply = ReplyLimitFilter.Shorten(text, directory);

            await Assert.That(reply.Length).IsLessThanOrEqualTo(ReplyLimitFilter.MaxLength);
            await Assert.That(reply).StartsWith("RESULT:\nstart");
            await Assert.That(reply).EndsWith("> [ERROR] Something broke\n  Enemy.Update (Enemy.cs:12)");
            var path = Directory.GetFiles(directory).Single();
            await Assert.That(reply).Contains(path);
            await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(text);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task ManyErrorsAndOneLongLineStayBelowTheLimit()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"conduit-reply-{Guid.NewGuid():N}");
        try
        {
            var errors = string.Concat(Enumerable.Repeat($"> [ERROR] {new string('x', 200)}\n", 1_000));
            await Assert.That(ReplyLimitFilter.Shorten(new string('y', 40_000) + "\n" + errors, directory).Length)
                .IsLessThanOrEqualTo(ReplyLimitFilter.MaxLength);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

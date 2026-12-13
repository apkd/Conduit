namespace Conduit;

public sealed class ConduitHostConfiguration
{
    public string? PipeName { get; init; }

    public string? StateDirectoryPath { get; init; }

    public string? TimingDirectory { get; init; }

    public int? RecentProjectRetentionDays { get; init; }

    public int? ClientSideTimeoutSeconds { get; init; }

    public ConduitOptions ToOptions(int? clientTimeout = null)
    {
        var options = new ConduitOptions();

        if (PipeName is { Length: > 0 })
            options.PipeName = PipeName;

        if (StateDirectoryPath is { Length: > 0 })
            options.StateDirectoryPath = StateDirectoryPath;

        if (RecentProjectRetentionDays is > 0)
            options.RecentProjectRetention = TimeSpan.FromDays(RecentProjectRetentionDays.Value);

        if ((clientTimeout ?? ClientSideTimeoutSeconds) is { } seconds)
        {
            if (seconds is < 1 or > 4294967) // maximum supported by .NET timers, in whole seconds
                throw new ArgumentException("--client-side-timeout must be between 1 and 4294967 seconds.");
            options.ClientSideTimeout = TimeSpan.FromSeconds(seconds);
        }
        return options;
    }
}

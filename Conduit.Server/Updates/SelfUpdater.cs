using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Conduit;

static class SelfUpdater
{
    const string Repository = "apkd/Conduit";
    const string ReplacedSuffix = ".old-";
    static readonly TimeSpan DownloadIdleTimeout = TimeSpan.FromSeconds(30);

    static readonly Uri LatestReleaseUri = new($"https://api.github.com/repos/{Repository}/releases/latest");

    public static async Task<SelfUpdateResult> UpdateAsync(CancellationToken ct)
    {
        var executablePath = GetCurrentExecutablePath();
        var assetName = GetReleaseAssetName();

        using var httpClient = CreateHttpClient();
        using var release = await ReadLatestReleaseAsync(httpClient, ct);
        var releaseName = GetReleaseName(release.RootElement);
        var asset = FindAsset(release.RootElement, assetName)
                    ?? throw new InvalidOperationException(
                        $"Release '{releaseName}' does not contain asset '{assetName}'. Available assets: {ListAssetNames(release.RootElement)}."
                    );

        var stagedPath = GetStagedPath(executablePath);
        try
        {
            await using (var file = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await DownloadAsync(httpClient, asset.DownloadUrl, file, ct);
            await ApplyUnixModeAsync(executablePath, stagedPath, ct);

            if (FilesAreEqual(executablePath, stagedPath))
            {
                File.Delete(stagedPath);
                return new($"Conduit is already current ({releaseName}).");
            }

            var runningServers = CountRunningServers(executablePath);
            if (OperatingSystem.IsWindows())
                ReplaceRunningExecutable(executablePath, stagedPath);
            else
                File.Move(stagedPath, executablePath, overwrite: true);

            var message = $"Updated Conduit to {releaseName}.";
            if (runningServers > 0)
                message += $" Running Conduit servers ({runningServers}) use the previous version until their clients restart them.";
            return new(message);
        }
        catch
        {
            TryDelete(stagedPath);
            throw;
        }
    }

    internal static string GetReleaseAssetName()
    {
        var architecture = RuntimeInformation.ProcessArchitecture;
        if (architecture != Architecture.X64)
            throw new PlatformNotSupportedException($"Self-update only supports x64 builds. Current architecture: {architecture}.");

        if (OperatingSystem.IsWindows())
            return "conduit-win-x64.exe";

        if (OperatingSystem.IsLinux())
            return "conduit-linux-x64";

        throw new PlatformNotSupportedException($"Self-update is not supported on {RuntimeInformation.OSDescription}.");
    }

    internal static ReleaseAsset? FindAsset(JsonElement release, string assetName)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var asset in assets.EnumerateArray())
        {
            if (!asset.TryGetProperty("name", out var nameProperty) || nameProperty.GetString() is not { } name)
                continue;

            if (!string.Equals(name, assetName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!asset.TryGetProperty("browser_download_url", out var urlProperty)
                || Uri.TryCreate(urlProperty.GetString(), UriKind.Absolute, out var downloadUrl) is false)
                throw new InvalidOperationException($"Release asset '{assetName}' does not have a valid download URL.");

            return new(name, downloadUrl);
        }

        return null;
    }

    static async Task<JsonDocument> ReadLatestReleaseAsync(HttpClient httpClient, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await DownloadAsync(httpClient, LatestReleaseUri, buffer, ct);
        return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
    }

    static async Task DownloadAsync(HttpClient httpClient, Uri downloadUrl, Stream destination, CancellationToken ct)
    {
        using var response = await httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await CopyDownloadAsync(source, destination, DownloadIdleTimeout, ct);
    }

    internal static async Task CopyDownloadAsync(Stream source, Stream destination, TimeSpan idleTimeout, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            int count;
            idle.CancelAfter(idleTimeout);
            try
            {
                count = await source.ReadAsync(buffer, idle.Token);
            }
            catch (OperationCanceledException) when (idle.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Download stalled for {idleTimeout.TotalSeconds} s.");
            }

            if (count == 0)
                return;

            idle.CancelAfter(Timeout.Infinite);
            await destination.WriteAsync(buffer.AsMemory(0, count), ct);
        }
    }

    static Task ApplyUnixModeAsync(string executablePath, string stagedPath, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return Task.CompletedTask;

        ct.ThrowIfCancellationRequested();

        var mode = File.GetUnixFileMode(executablePath)
                   | UnixFileMode.UserExecute
                   | UnixFileMode.GroupExecute
                   | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(stagedPath, mode);
        return Task.CompletedTask;
    }

    static HttpClient CreateHttpClient()
    {
        var httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue(
                Assembly.GetExecutingAssembly().GetName().Name ?? "conduit",
                ConduitServerMetadata.GetPackageVersion()
            )
        );
        httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return httpClient;
    }

    static string GetCurrentExecutablePath()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("Unable to determine the current executable path.");

        if (string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Self-update requires running the published executable, not 'dotnet <assembly>'.");

        if (!File.Exists(path))
            throw new FileNotFoundException("Current executable path does not exist.", path);

        return path;
    }

    static string GetStagedPath(string executablePath)
    {
        var directory = Path.GetDirectoryName(executablePath)
                        ?? throw new InvalidOperationException("Unable to determine the executable directory.");
        return Path.Combine(directory, $".{Path.GetFileName(executablePath)}.update-{Guid.NewGuid():N}");
    }

    static string GetReleaseName(JsonElement release)
    {
        if (release.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } releaseName)
            return releaseName;

        if (release.TryGetProperty("tag_name", out var tag) && tag.GetString() is { Length: > 0 } tagName)
            return tagName;

        return "latest release";
    }

    static string ListAssetNames(JsonElement release)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return "none";

        var names = assets.EnumerateArray()
            .Select(static asset => asset.TryGetProperty("name", out var name) ? name.GetString() : null)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .ToArray();

        return names.Length == 0 ? "none" : string.Join(", ", names);
    }

    static bool FilesAreEqual(string left, string right)
    {
        using var leftStream = File.OpenRead(left);
        using var rightStream = File.OpenRead(right);
        return SHA256.HashData(leftStream).SequenceEqual(SHA256.HashData(rightStream));
    }

    /// <summary>Windows cannot overwrite a running executable, but it can rename it. Running servers continue with the old file.</summary>
    internal static void ReplaceRunningExecutable(string executablePath, string stagedPath)
    {
        var replacedPath = $"{executablePath}{ReplacedSuffix}{Guid.NewGuid():N}";
        File.Move(executablePath, replacedPath);
        try
        {
            File.Move(stagedPath, executablePath);
        }
        catch
        {
            File.Move(replacedPath, executablePath);
            throw;
        }
    }

    /// <summary>Deletes executables that earlier updates replaced. Those of servers that still run are locked and stay.</summary>
    internal static void DeleteReplacedExecutables(string executablePath)
    {
        var pattern = $"{Path.GetFileName(executablePath)}{ReplacedSuffix}*";
        foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(executablePath)!, pattern, new EnumerationOptions { IgnoreInaccessible = true }))
            if (Guid.TryParseExact(path[(path.LastIndexOf(ReplacedSuffix, StringComparison.Ordinal) + ReplacedSuffix.Length)..], "N", out _))
                TryDelete(path); // other names belong to the user
    }

    static int CountRunningServers(string executablePath)
    {
        var count = 0;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executablePath)))
            using (process)
                try
                {
                    if (process.Id != Environment.ProcessId && ProjectPathComparer.Instance.Equals(process.MainModule?.FileName, executablePath))
                        count++;
                }
                catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
                {
                    // the process has exited, or belongs to another user
                }
        return count;
    }

    static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // the next update or start tries again
        }
    }
}

#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
#if MODULE_UNITYWEBREQUEST
using UnityEngine.Networking;
#endif

namespace Conduit
{
    static class ServerInstaller
    {
        internal static async Task DownloadTargetsAsync(
            ServerDownloadTarget[] targets, int progressId, Func<bool> wasCancelled
        )
        {
            // a project install can target multiple binaries; don't update any if the Windows server is in use
            if (Application.platform == RuntimePlatform.WindowsEditor)
                foreach (var target in targets)
                    ForEachRunningServer(Path.GetFullPath(target.DestinationPath), static (process, path) =>
                        throw new IOException(
                            $"The MCP server at `{path}` is running (PID {process.Id}). Stop it in your MCP client, then retry."
                        ));

            for (int index = 0; index < targets.Length; ++index)
                await DownloadTargetAsync(targets[index], progressId, wasCancelled, index, targets.Length);
        }

#if MODULE_UNITYWEBREQUEST
        static async Task DownloadTargetAsync(
            ServerDownloadTarget target,
            int progressId,
            Func<bool> wasCancelled,
            int index,
            int total
        )
        {
            string destinationPath = Path.GetFullPath(target.DestinationPath);
            string destinationDirectory = Path.GetDirectoryName(destinationPath)
                                          ?? throw new InvalidOperationException(
                                              $"Invalid destination path '{destinationPath}'."
                                          );
            string stagedPath = Path.Combine(
                destinationDirectory,
                $".{Path.GetFileName(destinationPath)}-{Guid.NewGuid():N}.update"
            );
            try
            {
                Directory.CreateDirectory(destinationDirectory);
                await DownloadToStageAsync(); // release the download handler before moving its file on Windows
                if (target.NeedsExecutableBit)
                    ServerInstallation.SetExecutableBit(stagedPath);

                if (Application.platform != RuntimePlatform.WindowsEditor)
                    ForEachRunningServer(destinationPath, static (process, path) =>
                    {
                        process.Kill();
                        if (!process.WaitForExit(5000))
                            throw new TimeoutException($"Timed out waiting for '{path}' to exit.");
                    });

                ReplaceDownloadedFile(stagedPath, destinationPath);
            }
            finally
            {
                ConduitFileUtility.TryDelete(stagedPath);
            }

            async Task DownloadToStageAsync()
            {
                using var request = UnityWebRequest.Get(target.Url);
                request.downloadHandler = new DownloadHandlerFile(stagedPath) { removeFileOnAbort = true };
                request.SetRequestHeader("User-Agent", "Conduit-Unity-Setup");

                var operation = request.SendWebRequest();
                while (!operation.isDone)
                {
                    if (wasCancelled())
                    {
                        request.Abort();
                        throw new OperationCanceledException("Server download was cancelled.");
                    }

                    float progress = request.downloadProgress >= 0 ? request.downloadProgress : 0f;
                    Progress.Report(
                        progressId,
                        (index + progress) / total,
                        $"Downloading {Path.GetFileName(destinationPath)} ({index + 1}/{total})");
                    await Task.Delay(100);
                }

                if (request.result != UnityWebRequest.Result.Success)
                    throw new InvalidOperationException(request.error ?? $"Download failed for '{target.Url}'.");
            }
        }
#else
        static Task DownloadTargetAsync(
            ServerDownloadTarget target,
            int progressId,
            Func<bool> wasCancelled,
            int index,
            int total
        ) => Task.FromException(
            new NotSupportedException("The Unity Web Request module is unavailable.")
        );
#endif

        internal static void ReplaceDownloadedFile(string stagedPath, string destinationPath)
        {
            try
            {
                if (File.Exists(destinationPath))
                    File.Replace(stagedPath, destinationPath, null);
                else
                    File.Move(stagedPath, destinationPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // another client or file handle can arrive after the process check
                throw new IOException(
                    $"Could not install the MCP server at `{destinationPath}`: {exception.Message} " +
                    "If the file is in use, stop the server in its MCP client; otherwise check write permissions, then retry.",
                    exception
                );
            }
        }

        static void ForEachRunningServer(string destinationPath, Action<Process, string> visit)
        {
            if (!File.Exists(destinationPath))
                return;

            var processes = Application.platform == RuntimePlatform.WindowsEditor
                ? Process.GetProcessesByName(Path.GetFileNameWithoutExtension(destinationPath))
                : Process.GetProcesses();
            try
            {
                foreach (var process in processes)
                    if (process.Id != BridgeStatusUtility.ProcessId
                        && SetupPathUtility.PathsEqual(TryGetProcessPath(process), destinationPath))
                        visit(process, destinationPath);
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }

            static string? TryGetProcessPath(Process process)
            {
                try
                {
                    return process.MainModule?.FileName;
                }
                catch
                {
                    return null;
                }
            }
        }

        internal static Task<string> DownloadServerAsync(string existingExecutablePath = "")
            => DownloadServerAsync(SetupConfigurationLocation.Project, existingExecutablePath);

        internal static async Task<string> DownloadServerAsync(
            SetupConfigurationLocation location,
            string existingExecutablePath = ""
        )
        {
            if (!ServerInstallation.CanDownloadServer(out var reason))
                throw new InvalidOperationException(reason);

            if (existingExecutablePath.Length > 0
                && !ServerInstallation.CanAutomaticallyUpdateServer(
                    existingExecutablePath,
                    out var updateReason
                ))
                throw new InvalidOperationException(updateReason);

            int progressId = Progress.Start(
                "Conduit Setup",
                "Downloading MCP server",
                Progress.Options.Managed
            );
            bool wasCancelled = false;
            Progress.RegisterCancelCallback(progressId, () =>
            {
                wasCancelled = true;
                return true;
            });

            try
            {
                await DownloadTargetsAsync(
                    ServerInstallation.CreateDownloadTargets(location, existingExecutablePath),
                    progressId,
                    () => wasCancelled
                );

                if (existingExecutablePath.Length > 0)
                    return Path.GetFullPath(existingExecutablePath);

                if (location == SetupConfigurationLocation.User)
                    return ServerInstallation.GetUserInstalledExecutablePath();

                if (!ServerInstallation.TryGetInstalledExecutablePath(out var executablePath))
                    throw new InvalidOperationException(
                        "The server binaries were downloaded, but no executable matches the current OS."
                    );

                return executablePath;
            }
            finally
            {
                Progress.Remove(progressId);
            }
        }

        internal static void ResetInstallStateForTests()
        {
            ServerVersionProbe.ResetForTests();
            ServerExecutableLocator.ResetForTests();
        }
    }
}

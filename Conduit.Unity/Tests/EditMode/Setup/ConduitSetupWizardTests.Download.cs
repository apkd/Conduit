#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using Conduit;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

public sealed partial class ConduitSetupWizardTests
{
    [Test]
    [UnityPlatform(RuntimePlatform.WindowsEditor)]
    public async Task RunningServerBlocksOnlyItsOwnUpdateUntilExit()
    {
        using var update = new LocalUpdate(tempRoot);
        var original = File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "cmd.exe"));
        File.WriteAllBytes(update.Destination, original);
        using var child = Process.Start(new ProcessStartInfo(update.Destination, "/D /Q /C \"echo ready&set /p done=\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        })!;
        try
        {
            var ready = child.StandardOutput.ReadLineAsync();
            Assert.That(await Task.WhenAny(ready, Task.Delay(10000)), Is.SameAs(ready));
            Assert.That(await ready, Is.EqualTo("ready"));

            string otherDirectory = Directory.CreateDirectory(Path.Combine(update.DirectoryPath, "other")).FullName;
            string other = Path.Combine(otherDirectory, Path.GetFileName(update.Destination));
            File.WriteAllBytes(other, original);

            // the missing release for the first target must not hide a running image at the second one
            var failure = await update.GetFailureAsync(other, update.Destination);
            Assert.That(failure.Message, Does.Contain(update.Destination));
            Assert.That(failure.Message, Does.Contain(child.Id.ToString()));
            Assert.That(child.HasExited, Is.False);
            Assert.That(File.ReadAllBytes(update.Destination), Is.EqualTo(original));

            File.WriteAllText(update.Release, "new server");
            await update.InstallAsync(other);
            Assert.That(File.ReadAllText(other), Is.EqualTo("new server"));
            Assert.That(child.HasExited, Is.False);
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(5000))
            {
                child.Kill();
                Assert.That(child.WaitForExit(5000), Is.True, "The fixture process did not exit.");
            }
        }

        await update.InstallAsync();
        Assert.That(File.ReadAllText(update.Destination), Is.EqualTo("new server"));
    }

    [Test]
    [UnityPlatform(RuntimePlatform.WindowsEditor)]
    public async Task FileSharingConflictLeavesInstalledServerIntactAndCanBeRetried()
    {
        using var update = new LocalUpdate(tempRoot);
        File.WriteAllText(update.Destination, "old server");
        File.WriteAllText(update.Release, "new server");
        using (File.Open(update.Destination, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var failure = await update.GetFailureAsync();
            Assert.That(failure.Message, Does.Contain(update.Destination));
            Assert.That(failure.InnerException, Is.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
            Assert.That(File.ReadAllText(update.Destination), Is.EqualTo("old server"));
            Assert.That(Directory.GetFiles(update.DirectoryPath),
                Is.EquivalentTo(new[] { update.Destination, update.Release }));
        }

        await update.InstallAsync();
        Assert.That(File.ReadAllText(update.Destination), Is.EqualTo("new server"));
    }

    sealed class LocalUpdate : IDisposable
    {
        readonly int progressId;
        internal string DirectoryPath { get; }
        internal string Destination { get; }
        internal string Release => Path.Combine(DirectoryPath, "release");

        internal LocalUpdate(string tempRoot)
        {
            string id = Guid.NewGuid().ToString("N");
            DirectoryPath = Directory.CreateDirectory(Path.Combine(tempRoot, id)).FullName;
            Destination = Path.Combine(DirectoryPath, $"conduit-test-{id}.exe");
            progressId = Progress.Start("Conduit installer test");
        }

        internal Task InstallAsync(params string[] destinations)
        {
            string url = new Uri(Release).AbsoluteUri;
            return ServerInstaller.DownloadTargetsAsync(
                Array.ConvertAll(destinations.Length > 0 ? destinations : new[] { Destination },
                    path => new ServerDownloadTarget(url, path, false)),
                progressId,
                static () => false
            );
        }

        internal async Task<IOException> GetFailureAsync(params string[] destinations)
        {
            try
            {
                await InstallAsync(destinations);
            }
            catch (IOException exception)
            {
                return exception;
            }

            throw new AssertionException("The locked server was replaced.");
        }

        public void Dispose()
        {
            Progress.Remove(progressId);
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }

    [Test]
    public void DownloadedExecutableReplacementSwapsTheCompleteStagedFile()
    {
        string destinationPath = Path.Combine(tempRoot, "conduit-replace-destination");
        string stagedPath = Path.Combine(tempRoot, "conduit-replace-staged");
        using var destinationScope = new FileScope(destinationPath);
        using var stagedScope = new FileScope(stagedPath);
        File.WriteAllText(destinationPath, "old executable");
        File.WriteAllText(stagedPath, "new executable");

        ServerInstaller.ReplaceDownloadedFile(stagedPath, destinationPath);

        Assert.That(File.ReadAllText(destinationPath), Is.EqualTo("new executable"));
        Assert.That(File.Exists(stagedPath), Is.False);
    }

    [Test]
    public void IsNixOsLinuxDetectsNixOsReleaseId()
    {
        var files = new System.Collections.Generic.Dictionary<string, string[]>
        {
            ["/etc/os-release"] = new[]
            {
                "NAME=\"NixOS\"",
                "ID=nixos",
            },
        };

        Assert.That(
            ServerInstallation.IsNixOsLinux(
                isLinux: true,
                files.ContainsKey,
                path => files[path]
            ),
            Is.True
        );
    }

    [Test]
    public void IsNixOsLinuxRejectsRegularDistrosAndNonLinux()
    {
        var files = new System.Collections.Generic.Dictionary<string, string[]>
        {
            ["/etc/os-release"] = new[]
            {
                "NAME=\"Ubuntu\"",
                "ID=ubuntu",
                "ID_LIKE=debian",
            },
        };

        Assert.That(
            ServerInstallation.IsNixOsLinux(
                isLinux: true,
                files.ContainsKey,
                path => files[path]
            ),
            Is.False
        );
        Assert.That(
            ServerInstallation.IsNixOsLinux(
                isLinux: false,
                files.ContainsKey,
                path => files[path]
            ),
            Is.False
        );
        Assert.That(
            ServerInstallation.IsNixOsLinux(
                isLinux: true,
                _ => true,
                _ => throw new IOException("blocked")
            ),
            Is.False
        );
    }

}

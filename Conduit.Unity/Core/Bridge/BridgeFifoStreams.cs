#nullable enable

using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Conduit
{
    static class BridgeFifoStreams
    {
        /// <summary>
        /// Accepts a client that published its request, without waiting for it.
        /// A client that is already gone looks like one that disconnects at once.
        /// </summary>
        /// <param name="openWineInput">Replaces the input stream under Wine, where opening a FIFO never blocks.</param>
        /// <returns>The connected streams, or null if there is nothing to accept.</returns>
        internal static (Stream Input, FileStream Output)? TryAccept(
            string clientDirectory,
            Func<string, Stream>? openWineInput = null)
        {
            var publicationPath = Path.Combine(clientDirectory, "request.json");
            if (!File.Exists(publicationPath))
                return null;

            try
            {
                File.Move(publicationPath, Path.Combine(clientDirectory, "accepted.json"));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            var inputPath = Path.Combine(clientDirectory, "to-unity.fifo");
            var outputPath = Path.Combine(clientDirectory, "from-unity.fifo");
            Stream? input = null;
            FileStream? output = null;
            try
            {
                // opening one end of a FIFO blocks until the other end is open, so hold both ends meanwhile
                using var inputKeeper = openWineInput == null ? new Keeper(inputPath) : null;
                using var outputKeeper = openWineInput == null ? new Keeper(outputPath) : null;
                input = openWineInput?.Invoke(inputPath) ?? OpenRead(inputPath);
                output = new(outputPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.Asynchronous);
                File.WriteAllText(Path.Combine(clientDirectory, "connected"), string.Empty);
                return (input, output);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                input?.Dispose();
                output?.Dispose();
                Remove(clientDirectory);
                return null;
            }
        }

        /// <summary>Deletes what a client left behind. A live client cleans up after itself.</summary>
        internal static void Remove(string clientDirectory)
        {
            try
            {
                Directory.Delete(clientDirectory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        // let StreamReader buffer input: Mono refills its own buffer before returning a short read
        internal static FileStream OpenRead(string path, bool asynchronous = true)
            => new(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                1,
                asynchronous ? FileOptions.Asynchronous : FileOptions.None
            );

        sealed class Keeper : IDisposable
        {
            readonly int descriptor;

            internal Keeper(string path)
            {
                const int readWrite = 2;
                const int nonBlocking = 0x800;
                const int closeOnExec = 0x80000;
                descriptor = open(path, readWrite | nonBlocking | closeOnExec);
                if (descriptor < 0)
                    throw new IOException($"Could not open FIFO `{path}` (errno {Marshal.GetLastWin32Error()}).");
            }

            public void Dispose() => close(descriptor);

            [DllImport("libc", SetLastError = true)]
            static extern int open(string path, int flags);

            [DllImport("libc")]
            static extern int close(int descriptor);
        }
    }
}

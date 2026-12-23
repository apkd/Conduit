using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Conduit;

sealed partial class BridgeTransport
{
    static async Task<BridgeTransport> ConnectFifoAsync(
        string endpointDirectory,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("POSIX FIFOs require a Linux MCP server.");
        if (!Directory.Exists(endpointDirectory))
            throw new DirectoryNotFoundException(
                $"Unity FIFO endpoint '{endpointDirectory}' is unavailable."
            );

        var clientsDirectory = Path.Combine(endpointDirectory, "clients");
        Directory.CreateDirectory(clientsDirectory);
        var clientDirectory = Path.Combine(clientsDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(clientDirectory);

        SafeFileHandle? requestKeeper = null;
        SafeFileHandle? responseKeeper = null;
        FifoWriter? request = null;
        FifoLineReader? response = null;

        try
        {
            TrySetDirectoryMode(clientDirectory);
            var requestPath = Path.Combine(clientDirectory, "to-unity.fifo");
            var responsePath = Path.Combine(clientDirectory, "from-unity.fifo");
            CreateFifo(requestPath);
            CreateFifo(responsePath);
            requestKeeper = OpenFifoKeeper(requestPath);
            responseKeeper = OpenFifoKeeper(responsePath);

            var publicationPath = Path.Combine(clientDirectory, "request.json");
            await File.WriteAllTextAsync(
                publicationPath + ".tmp",
                $$"""{"protocol_version":{{BridgeProtocol.Version}}}""",
                utf8NoBom,
                ct
            );
            File.Move(publicationPath + ".tmp", publicationPath);

            request = FifoWriter.Open(requestPath);
            response = FifoLineReader.Open(responsePath);

            var connectedPath = Path.Combine(clientDirectory, "connected");
            var deadline = DateTime.UtcNow + timeout;
            while (!File.Exists(connectedPath))
            {
                ct.ThrowIfCancellationRequested();
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException(
                        $"Unity did not accept FIFO client '{clientDirectory}' in time."
                    );

                await Task.Delay(10, ct);
            }

            requestKeeper.Dispose();
            responseKeeper.Dispose();
            var connected = true;
            return new(
                response.ReadLineAsync,
                (payload, writeToken) => WritePayloadAsync(request.WriteAsync, payload, writeToken),
                () => connected,
                () =>
                {
                    connected = false;
                    Close();
                    return ValueTask.CompletedTask;
                }
            );
        }
        catch
        {
            requestKeeper?.Dispose();
            responseKeeper?.Dispose();
            Close();
            throw;
        }

        void Close()
        {
            response?.Dispose();
            request?.Dispose();
            TryDeleteClientDirectory(clientDirectory);
        }
    }

    static string ResolveEditorFifoEndpoint(string pipeName)
    {
        string? fallback = null;
        foreach (var root in ConduitIpcPaths.GetDiscoveryRoots())
        {
            var path = ConduitIpcPaths.GetEndpointDirectory(
                root,
                "editor-" + pipeName
            );
            fallback ??= path;
            if (Directory.Exists(path))
                return path;
        }

        return fallback
               ?? throw new IOException(
                   "No IPC root is available for the Unity Editor FIFO endpoint."
               );
    }

    static void CreateFifo(string path)
    {
        const uint userReadWrite = 0x180;
        if (mkfifo(path, userReadWrite) != 0)
            throw new IOException(
                $"Could not create FIFO '{path}' (errno {Marshal.GetLastPInvokeError()})."
            );
    }

    // holding both ends lets either side open the FIFO without waiting for the other.
    static SafeFileHandle OpenFifoKeeper(string path) => new(FifoEnd.OpenDescriptor(path, access: 2), ownsHandle: true);

    static void TrySetDirectoryMode(string path)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
    }

    static void TryDeleteClientDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { }
    }

    [DllImport("libc", SetLastError = true)]
    static extern int mkfifo(string pathname, uint mode);
}

using System.Runtime.InteropServices;
using System.Text;

namespace Conduit;

/// <summary>
/// Owns one end of a FIFO. Its descriptor never blocks a thread, so cancellation and disposal
/// end a pending operation even when Unity stops reading or writing.
/// </summary>
abstract class FifoEnd(int descriptor, bool writes, LinuxFifoReadiness? readiness) : IDisposable
{
    const int NonBlocking = 0x800;
    const int CloseOnExec = 0x80000;
    const int ErrorAgain = 11;
    const int ErrorInterrupted = 4;

    readonly object gate = new();
    readonly CancellationTokenSource disposeCts = new();
    int descriptor = descriptor;
    int pending;

    internal static int OpenDescriptor(string path, int access)
    {
        var descriptor = open(path, access | NonBlocking | CloseOnExec);
        return descriptor >= 0
            ? descriptor
            : throw new IOException($"Could not open FIFO `{path}` (errno {Marshal.GetLastPInvokeError()}).");
    }

    /// <summary>Repeats a system call each time the FIFO is ready, until the attempt reports that it is done.</summary>
    protected async ValueTask RunAsync(Func<int, bool> attempt, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref pending, 1, 0) != 0)
            throw new InvalidOperationException("Only one FIFO operation may be pending.");

        CancellationTokenSource? waitCts = null;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                Task wait;
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(descriptor < 0, this);
                    if (attempt(descriptor))
                        return;

                    // an operation that completes at once needs no cancellation registration.
                    waitCts ??= CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
                    wait = (readiness ?? LinuxFifoReadiness.Shared).WaitAsync(descriptor, waitCts.Token, writes);
                }

                await wait.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref descriptor) < 0)
        {
            throw new ObjectDisposedException(GetType().Name);
        }
        finally
        {
            waitCts?.Dispose();
            Volatile.Write(ref pending, 0);
        }
    }

    /// <summary>Reads the outcome of a system call. Returns false when the FIFO isn't ready.</summary>
    protected static bool TryGetCount(nint result, string operation, out int count)
    {
        count = checked((int)result);
        if (count >= 0)
            return true;

        count = 0;
        return Marshal.GetLastPInvokeError() switch
        {
            ErrorInterrupted or ErrorAgain => false, // readiness is immediate after an interruption
            var error                      => throw new IOException($"Could not {operation} the Unity FIFO (errno {error})."),
        };
    }

    public void Dispose()
    {
        int current;
        lock (gate)
        {
            if (descriptor < 0)
                return;
            current = descriptor;
            Volatile.Write(ref descriptor, -1);
        }

        // mark disposed before closing so a resumed operation cannot use a recycled descriptor.
        disposeCts.Cancel();
        close(current);
        disposeCts.Dispose();
    }

    [DllImport("libc", SetLastError = true)]
    static extern int open(string pathname, int flags);

    [DllImport("libc", SetLastError = true)]
    static extern int close(int descriptor);
}

sealed class FifoLineReader : FifoEnd
{
    const int InitialLineBufferLength = 8192;
    const int MaximumRetainedLineBufferLength = 1024 * 1024;
    static readonly UTF8Encoding utf8NoBom = new(false);

    readonly byte[] readBuffer = new byte[4096];
    readonly MemoryStream lineBuffer = new();
    readonly Queue<string> lines = new();
    readonly Func<int, bool> tryReadLine;
    string? line;
    bool endOfStream;

    internal FifoLineReader(int descriptor, LinuxFifoReadiness? readiness = null) : base(descriptor, writes: false, readiness)
        => tryReadLine = TryReadLine;

    internal static FifoLineReader Open(string path, LinuxFifoReadiness? readiness = null)
        => new(OpenDescriptor(path, access: 0), readiness);

    internal async ValueTask<string?> ReadLineAsync(CancellationToken ct)
    {
        await RunAsync(tryReadLine, ct).ConfigureAwait(false);
        return line;
    }

    bool TryReadLine(int descriptor)
    {
        while (!lines.TryDequeue(out line))
        {
            if (endOfStream)
            {
                line = lineBuffer.Length == 0 ? null : TakeLine();
                return true;
            }

            if (!TryGetCount(read(descriptor, readBuffer, (nuint)readBuffer.Length), "read", out var count))
                return false;

            endOfStream = count == 0;
            Append(readBuffer.AsSpan(0, count));
        }

        return true;
    }

    void Append(ReadOnlySpan<byte> bytes)
    {
        var start = 0;
        for (var index = 0; index < bytes.Length; ++index)
        {
            if (bytes[index] != (byte)'\n')
                continue;

            if (lineBuffer.Length == 0)
                lines.Enqueue(DecodeLine(bytes[start..index]));
            else
            {
                lineBuffer.Write(bytes[start..index]);
                lines.Enqueue(TakeLine());
            }
            start = index + 1;
        }

        lineBuffer.Write(bytes[start..]);
    }

    string TakeLine()
    {
        var taken = DecodeLine(lineBuffer.GetBuffer().AsSpan(0, checked((int)lineBuffer.Length)));
        lineBuffer.SetLength(0);
        if (lineBuffer.Capacity > MaximumRetainedLineBufferLength)
            lineBuffer.Capacity = InitialLineBufferLength;
        return taken;
    }

    static string DecodeLine(ReadOnlySpan<byte> bytes)
    {
        if (bytes is [.., (byte)'\r'])
            bytes = bytes[..^1];
        return utf8NoBom.GetString(bytes);
    }

    [DllImport("libc", SetLastError = true)]
    static extern nint read(int descriptor, [Out] byte[] buffer, nuint count);
}

sealed class FifoWriter(int descriptor, LinuxFifoReadiness? readiness = null) : FifoEnd(descriptor, writes: true, readiness)
{
    /// <summary>Opens a FIFO that already has a reader.</summary>
    internal static FifoWriter Open(string path) => new(OpenDescriptor(path, access: 1));

    internal unsafe ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct) => RunAsync(
        descriptor =>
        {
            while (!bytes.IsEmpty)
            {
                using var pin = bytes.Pin();
                if (!TryGetCount(write(descriptor, (byte*)pin.Pointer, (nuint)bytes.Length), "write to", out var count))
                    return false;
                bytes = bytes[count..];
            }

            return true;
        }, ct);

    [DllImport("libc", SetLastError = true)]
    static extern unsafe nint write(int descriptor, byte* buffer, nuint count);
}

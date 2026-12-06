using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Gua.Cloud.Client;
using Microsoft.Win32.SafeHandles;

namespace Gua.QA.Cli;

internal static class CloudAuthCommand
{
    public static async Task<int> StoreAsync(string origin, string project, CancellationToken cancellation)
    {
        // Credential Manager accepts 2560 bytes. Allow CRLF and an overflow sentinel.
        byte[] input = new byte[2560 + 3];
        try
        {
            var endpoint = new RunnerEndpoint(origin, project);
            int count = OperatingSystem.IsMacOS()
                ? ReadMacPipe(input, cancellation)
                : await ReadWindowsPipeAsync(input, cancellation);

            if (count > 0 && input[count - 1] == '\n')
            {
                count--;
                if (count > 0 && input[count - 1] == '\r') count--;
            }
            cancellation.ThrowIfCancellationRequested();
            RunnerCredentialStore.ForCurrentUser().Store(endpoint, input.AsSpan(0, count));
            Console.WriteLine("Runner credential stored.");
            return 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return 4; }
        catch (Exception e) when (e is ArgumentException or InvalidDataException)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
        catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(e.Message);
            return 3;
        }
        finally { CryptographicOperations.ZeroMemory(input); }
    }

    private static async Task<int> ReadWindowsPipeAsync(byte[] input, CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Cloud credentials require Windows or macOS.");
        using var handle = new SafeFileHandle(GetStdHandle(-10), ownsHandle: false);
        if (!Console.IsInputRedirected || handle.IsInvalid || GetFileType(handle) != 3)
            throw new InvalidDataException("Pipe the registration credential to standard input.");

        using var stream = Console.OpenStandardInput();
        int count = 0;
        while (count < input.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            // An empty synchronous Windows pipe can block even with ReadAsync cancellation.
            if (!PeekNamedPipe(handle, IntPtr.Zero, 0, IntPtr.Zero, out uint available, IntPtr.Zero))
            {
                if (Marshal.GetLastWin32Error() == 109) break; // Writer closed the pipe.
                throw new IOException("Could not read the registration credential.");
            }
            if (available == 0)
            {
                await Task.Delay(25, cancellation);
                continue;
            }
            int read = stream.Read(input, count, (int)Math.Min(available, (uint)(input.Length - count)));
            if (read == 0) break;
            count += read;
        }
        return count;
    }

    private static int ReadMacPipe(byte[] input, CancellationToken cancellation)
    {
        const string instruction = "Pipe the registration credential to standard input.";
        if (!Console.IsInputRedirected) throw new InvalidDataException(instruction);
        using var handle = new SafePipeHandle(0, ownsHandle: false);
        // The constructor verifies that stdin is a pipe, including when a file was redirected.
        AnonymousPipeClientStream pipe;
        try { pipe = new AnonymousPipeClientStream(PipeDirection.In, handle); }
        catch (IOException) { throw new InvalidDataException(instruction); }
        using (pipe)
        using (var stream = Console.OpenStandardInput())
        {
            var descriptor = new PollDescriptor { Descriptor = 0, Events = 1 }; // POLLIN
            int count = 0;
            while (count < input.Length)
            {
                cancellation.ThrowIfCancellationRequested();
                int ready = poll(ref descriptor, 1, 100);
                if (ready == 0 || (ready < 0 && Marshal.GetLastPInvokeError() == 4)) continue; // EINTR
                if (ready < 0) throw new IOException("Could not read the registration credential.");
                int read = stream.Read(input, count, input.Length - count);
                if (read == 0) break;
                count += read;
            }
            return count;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        public int Descriptor;
        public short Events, ReturnedEvents;
    }

    [DllImport("libSystem.B.dylib", SetLastError = true)]
    private static extern int poll(ref PollDescriptor descriptor, uint count, int timeout);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int stdHandle);
    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PeekNamedPipe(SafeFileHandle handle, IntPtr buffer, uint size, IntPtr read, out uint available, IntPtr left);
}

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
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Windows Credential Manager required.");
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

            if (count > 0 && input[count - 1] == '\n')
            {
                count--;
                if (count > 0 && input[count - 1] == '\r') count--;
            }
            cancellation.ThrowIfCancellationRequested();
            new WindowsRunnerCredentials().Store(endpoint, input.AsSpan(0, count));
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

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int stdHandle);
    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PeekNamedPipe(SafeFileHandle handle, IntPtr buffer, uint size, IntPtr read, out uint available, IntPtr left);
}

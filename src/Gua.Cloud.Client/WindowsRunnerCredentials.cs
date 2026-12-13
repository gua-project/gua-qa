using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Gua.Cloud.Client;

/// <summary>Returns a fresh credential buffer. The client clears it after each exchange.</summary>
public interface IRunnerCredentialSource
{
    byte[] Read(RunnerEndpoint endpoint);
}

public sealed class WindowsRunnerCredentials : RunnerCredentialStore
{
    public override void Store(RunnerEndpoint endpoint, ReadOnlySpan<byte> secret)
    {
        RequireWindows();
        Validate(secret);
        var buffer = secret.ToArray();
        var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var entry = new Credential
            {
                Target = endpoint.CredentialTarget, Type = 1, Persistence = 2,
                Size = (uint)buffer.Length, Blob = pin.AddrOfPinnedObject()
            };
            if (!CredWriteW(ref entry, 0)) throw new IOException("Credential write failed.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            pin.Free();
        }
    }

    public override byte[] Read(RunnerEndpoint endpoint)
    {
        RequireWindows();
        if (!CredReadW(endpoint.CredentialTarget, 1, 0, out var pointer))
            throw new IOException("Runner credential unavailable.");
        try
        {
            var entry = Marshal.PtrToStructure<Credential>(pointer);
            if (entry.Size is 0 or > 2560) throw new InvalidDataException("Invalid credential size.");
            byte[] buffer = new byte[entry.Size];
            try
            {
                Marshal.Copy(entry.Blob, buffer, 0, buffer.Length);
                Validate(buffer);
                return buffer;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(buffer);
                throw;
            }
        }
        finally { CredFree(pointer); }
    }

    public bool Exists(RunnerEndpoint endpoint)
    {
        RequireWindows();
        if (CredReadW(endpoint.CredentialTarget, 1, 0, out var pointer))
        {
            CredFree(pointer);
            return true;
        }
        if (Marshal.GetLastWin32Error() == 1168) return false;
        throw new IOException("Cannot check the existing runner credential.");
    }

    public override void Forget(RunnerEndpoint endpoint)
    {
        RequireWindows();
        if (!CredDeleteW(endpoint.CredentialTarget, 1, 0) && Marshal.GetLastWin32Error() != 1168)
            throw new IOException("Credential removal failed.");
    }

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows Credential Manager required.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string Target;
        public IntPtr Comment;
        public long LastWritten;
        public uint Size;
        public IntPtr Blob;
        public uint Persistence, AttributeCount;
        public IntPtr Attributes, Alias, User;
    }

    [DllImport("advapi32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW(ref Credential credential, uint flags);
    [DllImport("advapi32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);
    [DllImport("advapi32")]
    private static extern void CredFree(IntPtr credential);
}

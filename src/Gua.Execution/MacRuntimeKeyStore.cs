using System.Runtime.InteropServices;
using System.Text;

namespace Gua.Execution;

// Accounts are scoped to the Playtest runtime-key service for migration of existing
// device registrations. No Cloud credential service is accepted as an input.
public sealed class MacRuntimeKeyStore : IRuntimeKeyStore
{
    private const string Service = "Gua.Playtest.RuntimeNetwork";
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";

    public Task<byte[]> ReadAsync(string reference, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("macOS Keychain required.");
        token.ThrowIfCancellationRequested();
        byte[] account = Encoding.UTF8.GetBytes(reference);
        if (SecKeychainFindGenericPassword(0, Service.Length, Service, account.Length, account,
            out int length, out nint password, 0) != 0)
            throw new InvalidDataException("Runtime key unavailable.");
        try
        {
            if (length != 64) throw new InvalidDataException("Invalid runtime key length.");
            var key = new byte[length];
            Marshal.Copy(password, key, 0, length);
            return Task.FromResult(key);
        }
        finally { SecKeychainItemFreeContent(0, password); }
    }

    [DllImport(Security)]
    private static extern int SecKeychainFindGenericPassword(nint keychain, int serviceLength, string service,
        int accountLength, byte[] account, out int passwordLength, out nint password, nint item);
    [DllImport(Security)]
    private static extern int SecKeychainItemFreeContent(nint attributes, nint data);
}

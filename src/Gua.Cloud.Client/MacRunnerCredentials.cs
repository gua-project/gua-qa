using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Gua.Cloud.Client;

internal sealed class MacRunnerCredentials : RunnerCredentialStore
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string Service = "Gua.QA.CloudRunner";
    private const int DuplicateItem = -25299;
    private const int ItemNotFound = -25300;

    public override void Store(RunnerEndpoint endpoint, ReadOnlySpan<byte> secret)
    {
        Validate(secret);
        byte[] bytes = secret.ToArray();
        string account = endpoint.CredentialTarget; // ASCII prefix and hex digest.
        try
        {
            int status = SecKeychainAddGenericPassword(0, Service.Length, Service, account.Length, account,
                bytes.Length, bytes, 0);
            if (status == DuplicateItem)
            {
                Check(FindItem(account, out var item));
                try { status = SecKeychainItemModifyAttributesAndData(item, 0, bytes.Length, bytes); }
                finally { CFRelease(item); }
            }
            Check(status);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public override byte[] Read(RunnerEndpoint endpoint)
    {
        string account = endpoint.CredentialTarget;
        Check(SecKeychainFindGenericPassword(0, Service.Length, Service, account.Length, account,
            out int size, out var data, 0));
        try
        {
            if (size is <= 0 or > 2560) throw new InvalidDataException("Invalid credential size.");
            byte[] bytes = new byte[size];
            try
            {
                Marshal.Copy(data, bytes, 0, size);
                Validate(bytes);
                return bytes;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(bytes);
                throw;
            }
        }
        finally { SecKeychainItemFreeContent(0, data); }
    }

    public override void Forget(RunnerEndpoint endpoint)
    {
        int status = FindItem(endpoint.CredentialTarget, out var item);
        if (status == ItemNotFound) return;
        Check(status);
        try { Check(SecKeychainItemDelete(item)); }
        finally { CFRelease(item); }
    }

    private static int FindItem(string account, out nint item) =>
        FindItemReference(0, Service.Length, Service, account.Length, account, 0, 0, out item);

    private static void Check(int status)
    {
        if (status == -25308)
            throw new IOException("Keychain interaction is unavailable. Unlock the runner user's keychain and allow CLI access.");
        if (status != 0) throw new IOException($"Runner Keychain operation failed (OSStatus {status}).");
    }

    [DllImport(Security)]
    private static extern int SecKeychainAddGenericPassword(nint keychain, int serviceLength, string service,
        int accountLength, string account, int length, byte[] data, nint item);
    [DllImport(Security)]
    private static extern int SecKeychainFindGenericPassword(nint keychain, int serviceLength, string service,
        int accountLength, string account, out int length, out nint data, nint item);
    [DllImport(Security, EntryPoint = "SecKeychainFindGenericPassword")]
    private static extern int FindItemReference(nint keychain, int serviceLength, string service,
        int accountLength, string account, nint length, nint data, out nint item);
    [DllImport(Security)]
    private static extern int SecKeychainItemModifyAttributesAndData(nint item, nint attributes, int length, byte[] data);
    [DllImport(Security)]
    private static extern int SecKeychainItemDelete(nint item);
    [DllImport(Security)]
    private static extern int SecKeychainItemFreeContent(nint attributes, nint data);
    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(nint item);
}

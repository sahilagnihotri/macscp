using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MacSCP.Core.Sites;

public interface ISecretStore
{
    string? Get(string account);
    void Set(string account, string value);
    void Remove(string account);
}

/// <summary>
/// Windows Credential Manager, generic credentials named "prefix/account". Windows encrypts them for this user.
/// They stay on this PC. Tests use a prefix of their own, so they never touch saved sites.
/// </summary>
public sealed unsafe partial class CredentialManagerStore(string prefix = "MacSCP") : ISecretStore
{
    private const uint Generic = 1, LocalMachine = 2;
    private const int NotFound = 1168;
    private const int MaxBytes = 5 * 512;

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags, Type;
        public char* TargetName, Comment;
        public long LastWritten;
        public uint BlobSize;
        public byte* Blob;
        public uint Persist, AttributeCount;
        public void* Attributes;
        public char* TargetAlias, UserName;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CredRead(string target, uint type, uint flags, out Credential* credential);
    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CredWrite(Credential* credential, uint flags);
    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CredDelete(string target, uint type, uint flags);
    [LibraryImport("advapi32.dll")] private static partial void CredFree(void* buffer);

    private string Target(string account) => $"{prefix}/{account}";

    public string? Get(string account)
    {
        if (!CredRead(Target(account), Generic, 0, out var c))
            return Marshal.GetLastPInvokeError() == NotFound ? null : throw Failure("read");
        try { return Encoding.Unicode.GetString(c->Blob, (int)c->BlobSize); }
        finally
        {
            CryptographicOperations.ZeroMemory(new Span<byte>(c->Blob, (int)c->BlobSize));
            CredFree(c);
        }
    }

    public void Set(string account, string value)
    {
        var bytes = Encoding.Unicode.GetBytes(value);
        if (bytes.Length > MaxBytes) throw MacScpException.Local($"The password is too long for Windows Credential Manager (at most {MaxBytes / 2} characters).");
        try
        {
            fixed (byte* blob = bytes)
            fixed (char* target = Target(account), user = account)
            {
                var c = new Credential { Type = Generic, TargetName = target, UserName = user, Blob = blob, BlobSize = (uint)bytes.Length, Persist = LocalMachine };
                if (!CredWrite(&c, 0)) throw Failure("save");
            }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public void Remove(string account)
    {
        if (!CredDelete(Target(account), Generic, 0) && Marshal.GetLastPInvokeError() != NotFound) throw Failure("delete");
    }

    private static MacScpException Failure(string what)
    {
        var e = new Win32Exception(Marshal.GetLastPInvokeError());
        return MacScpException.Local($"Windows Credential Manager could not {what} the password: {e.Message}", e);
    }
}

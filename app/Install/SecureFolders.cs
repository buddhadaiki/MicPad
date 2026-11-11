using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace MicPad.Install;

/// <summary>
/// A folder the installer writes to is a junction/link or not a folder at all. The only
/// folder problem that stops an install or update; any other one just turns the log off.
/// </summary>
public sealed class UnsafeFolderException : InvalidOperationException
{
    public UnsafeFolderException(string message) : base(message) { }
}

/// <summary>
/// Locks down the folders the elevated installer writes to (C:\ProgramData\MicPad and \apo).
/// ProgramData lets any user create folders and files, so before the first install anybody
/// could have created them, or put a junction where they go. This:
///  - refuses folders that are reparse points (junctions, symbolic links);
///  - holds each folder open without delete sharing while it works, so it cannot be swapped;
///  - gives it a protected ACL: SYSTEM and Administrators full control, Users read, plus
///    Modify for one extra account (LocalService on \apo, where the effect writes its log);
///  - removes links planted in place of the log files and resets the other files' ACLs.
/// Only the elevated helper writes there; the app itself only reads install.log.
/// </summary>
public static class SecureFolders
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    public static readonly SecurityIdentifier LocalService = new(WellKnownSidType.LocalServiceSid, null);

    /// <summary>
    /// Creates (if needed) and locks down <paramref name="path"/>. The returned handle keeps the
    /// folder from being renamed or deleted; dispose it when done. <paramref name="takeOwnership"/>
    /// makes Administrators the owner (needs an elevated token; the tests pass false).
    /// </summary>
    public static SafeFileHandle Secure(string path, SecurityIdentifier? modifier, bool takeOwnership)
    {
        if (File.Exists(path)) // a file (or a link to one) where the folder should be
            throw new UnsafeFolderException($"{path} não é uma pasta. Apague esse arquivo e tente de novo.");
        Directory.CreateDirectory(path); // an existing junction counts as "exists": checked below
        var handle = CreateFileW(path, FileListDirectory | FileReadAttributes, FileShare.Read | FileShare.Write,
            IntPtr.Zero, FileMode.Open, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Não consegui abrir a pasta {path}");
        try
        {
            if (!GetFileInformationByHandle(handle, out var info))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Não consegui ler a pasta {path}");
            var attributes = (FileAttributes)info.FileAttributes;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnsafeFolderException(
                    $"{path} é um atalho (junção ou link simbólico), não uma pasta comum. Por segurança a instalação parou. " +
                    "Apague esse atalho e tente de novo.");
            if ((attributes & FileAttributes.Directory) == 0)
                throw new UnsafeFolderException($"{path} não é uma pasta. Apague esse arquivo e tente de novo.");

            var dir = new DirectoryInfo(path);
            if (takeOwnership)
            {
                // Owner first, on its own: the owner may always rewrite the ACL, even one that
                // a user wrote to keep administrators out.
                var owner = new DirectorySecurity();
                owner.SetOwner(Administrators);
                dir.SetAccessControl(owner);
            }

            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            acl.AddAccessRule(new FileSystemAccessRule(System, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            if (modifier != null)
                acl.AddAccessRule(new FileSystemAccessRule(modifier, FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
            dir.SetAccessControl(acl);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// For a file the installer or the effect writes in a secured folder: deletes it when it is a
    /// link (reparse point or extra hard link) somebody planted, otherwise makes it inherit the
    /// folder's ACL (and, when elevated, be owned by Administrators). Best effort: returns a
    /// warning instead of throwing.
    /// </summary>
    public static string? SanitizeFile(string path, bool takeOwnership)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return null;
            var attributes = File.GetAttributes(path); // the link itself, not its target
            if ((attributes & FileAttributes.Directory) != 0)
                return $"{path} é uma pasta onde deveria haver um arquivo; deixei como está";
            if ((attributes & FileAttributes.ReparsePoint) != 0 || LinkCount(path) > 1)
            {
                File.Delete(path);
                return $"{path} era um link e foi apagado";
            }
            if (takeOwnership)
            {
                var owner = new FileSecurity();
                owner.SetOwner(Administrators);
                new FileInfo(path).SetAccessControl(owner);
            }
            var acl = new FileSecurity();
            acl.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
            new FileInfo(path).SetAccessControl(acl);
            return null;
        }
        catch (Exception ex)
        {
            return $"Não consegui conferir {path}: {ex.Message}";
        }
    }

    /// <summary>
    /// True when the file at <paramref name="path"/> is a link: a reparse point (symbolic link,
    /// junction) or a file with more than one hard link. Throws when it cannot be checked.
    /// </summary>
    public static bool IsLink(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || LinkCount(path) > 1;

    private static uint LinkCount(string path)
    {
        using var handle = CreateFileW(path, FileReadAttributes, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return info.NumberOfLinks;
    }

    private const uint FileListDirectory = 0x1;
    private const uint FileReadAttributes = 0x80;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);
}

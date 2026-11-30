using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Vanara.PInvoke;

namespace Synclet.Sync.Windows;

/// <summary>Win32 declarations Vanara does not cover conveniently.</summary>
internal static class NativeMethods
{
    private const uint FileReadData = 0x0001;
    private const uint FileReadAttributes = 0x0080;
    private const uint FileWriteAttributes = 0x0100;
    private const uint WriteDac = 0x00040000;
    private const uint FileShareWrite = 0x2;
    private const uint FileShareAll = 0x1 | 0x2 | 0x4; // READ | WRITE | DELETE
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    // Placeholder attributes (winnt.h).
    public const FileAttributes Pinned = (FileAttributes)0x00080000;
    public const FileAttributes Unpinned = (FileAttributes)0x00100000;
    public const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    /// <summary>
    /// Opens a file or folder for attribute and DAC access only: never hydrates it, and works while other programs
    /// hold it open (share modes do not apply to attribute access). Enough for the Cf* placeholder calls.
    /// </summary>
    public static SafeFileHandle OpenForPlaceholderUpdate(string fullPath)
    {
        var handle = CreateFile(@"\\?\" + fullPath, FileReadAttributes | FileWriteAttributes | WriteDac, FileShareAll,
            IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Opening {fullPath} failed (Win32 error {error}).", HResultFromWin32(error));
        }
        return handle;
    }

    /// <summary>
    /// Opens a file with data access and no sharing: fails (sharing violation) while any other program has it open, and
    /// keeps every other program from opening it for data until the handle is closed. Used to drop local content
    /// only when nobody can write it at the same moment. Never hydrates it (the provider process gets no callbacks).
    /// </summary>
    public static SafeFileHandle OpenExclusive(string fullPath)
    {
        var handle = CreateFile(@"\\?\" + fullPath, FileReadData | FileReadAttributes | FileWriteAttributes | WriteDac, 0,
            IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException(error == SharingViolation
                ? $"{fullPath} is open in another program."
                : $"Opening {fullPath} exclusively failed (Win32 error {error}).", HResultFromWin32(error));
        }
        return handle;
    }

    private const int SharingViolation = 32;

    private const uint Delete = 0x00010000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    public const FileAttributes ReparsePoint = FileAttributes.ReparsePoint;

    /// <summary>
    /// Opens the item itself, never what a junction or symbolic link points to (FILE_FLAG_OPEN_REPARSE_POINT), without
    /// hydrating it; with <paramref name="forDelete"/> also with DELETE access. For the cleanup before unregistering.
    /// </summary>
    public static SafeFileHandle OpenNoFollow(string fullPath, bool forDelete = false, bool shareWrite = true)
    {
        var handle = CreateFile(@"\\?\" + fullPath, FileReadAttributes | (forDelete ? Delete : 0),
            shareWrite ? FileShareAll : FileShareAll & ~FileShareWrite,
            IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Opening {fullPath} failed (Win32 error {error}).", HResultFromWin32(error));
        }
        return handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        // Three FILETIMEs as DWORD pairs: the native struct is 4-byte aligned (a long field would be padded).
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);

    /// <summary>
    /// The attributes and NTFS file ID (what a placeholder reports as its sync root's ID) of an open item, read from the
    /// handle itself.
    /// </summary>
    public static (FileAttributes Attributes, long FileId) GetFileInfo(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("GetFileInformationByHandle failed.", HResultFromWin32(Marshal.GetLastWin32Error()));
        return ((FileAttributes)info.FileAttributes, ((long)info.FileIndexHigh << 32) | info.FileIndexLow);
    }

    public static long GetFileId(SafeFileHandle handle) => GetFileInfo(handle).FileId;

    /// <summary>
    /// Last write time (UTC ticks, as <see cref="FileInfo.LastWriteTimeUtc"/>) and size of an open file, read from the
    /// handle itself.
    /// </summary>
    public static (long MtimeTicksUtc, long Size) GetFileStamps(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("GetFileInformationByHandle failed.", HResultFromWin32(Marshal.GetLastWin32Error()));
        var write = ((long)info.WriteHigh << 32) | info.WriteLow;
        return (DateTime.FromFileTimeUtc(write).Ticks, ((long)info.FileSizeHigh << 32) | info.FileSizeLow);
    }

    /// <summary>
    /// Opens the item itself (no follow, never hydrates) with DELETE access and no sharing: fails (sharing violation)
    /// while any other program has it open, and keeps every other program from opening it until the handle is closed.
    /// What is checked on this handle cannot change before <see cref="DeleteIgnoringReadOnly"/> through it.
    /// </summary>
    public static SafeFileHandle OpenExclusiveForDelete(string fullPath)
    {
        var handle = CreateFile(@"\\?\" + fullPath, FileReadAttributes | Delete, 0,
            IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException(error == SharingViolation
                ? $"{fullPath} is open in another program."
                : $"Opening {fullPath} for deletion failed (Win32 error {error}).", HResultFromWin32(error));
        }
        return handle;
    }

    private const int FileDispositionInfoEx = 21;
    private const uint DispositionDelete = 0x1;
    private const uint DispositionIgnoreReadOnly = 0x10;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref uint info, uint size);

    /// <summary>
    /// Deletes the open item (opened with DELETE access) without touching its attributes, ignoring the read-only
    /// attribute: clearing it first would change the item and clear its in-sync state.
    /// </summary>
    public static void DeleteIgnoringReadOnly(SafeFileHandle handle, string path)
    {
        var flags = DispositionDelete | DispositionIgnoreReadOnly;
        if (!SetFileInformationByHandle(handle, FileDispositionInfoEx, ref flags, sizeof(uint)))
            throw new IOException($"Deleting {path} failed.", HResultFromWin32(Marshal.GetLastWin32Error()));
    }

    public static HFILE ToHFile(SafeFileHandle handle) => new(handle.DangerousGetHandle());

    private static int HResultFromWin32(int error) => error <= 0 ? error : unchecked((int)(0x80070000u | (uint)error));
}

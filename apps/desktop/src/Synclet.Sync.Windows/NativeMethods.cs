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

    public static HFILE ToHFile(SafeFileHandle handle) => new(handle.DangerousGetHandle());

    private static int HResultFromWin32(int error) => error <= 0 ? error : unchecked((int)(0x80070000u | (uint)error));
}

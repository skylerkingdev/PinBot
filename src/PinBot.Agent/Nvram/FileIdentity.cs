using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PinBot.Agent.Nvram;

/// <summary>
/// Which file a file is, whatever its name, folder or content: the volume's serial number and the file's NTFS number.
/// It stays the same when the file is renamed or moved with its folder on the same drive, and when a program writes
/// it anew in place (PinMAME saves its NVRAM that way: CreateFile with CREATE_ALWAYS, src/windows/fileio.c). A copy
/// is another file and has another number, and so has the file after a move to another drive.
///
/// Only on a local NTFS drive. Elsewhere (FAT, exFAT, a network share) the numbers are not kept for good, so there is
/// no identity: null, and whoever asks must do without being certain.
/// </summary>
public static class FileIdentity
{
    public static string? Of(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetPathRoot(full) is not { Length: > 0 } root) return null;
            var drive = new DriveInfo(root);
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) return null;
            // no access asked for but to read what the file is: never in the way of the program that has it open
            using var handle = CreateFileW(full, 0x80 /* FILE_READ_ATTRIBUTES */, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
                FileMode.Open, 0, IntPtr.Zero);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) return null;
            if ((info.FileAttributes & (uint)FileAttributes.Directory) != 0) return null;
            return $"{info.VolumeSerialNumber:x8}:{((ulong)info.FileIndexHigh << 32) | info.FileIndexLow:x16}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security, FileMode disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);
}

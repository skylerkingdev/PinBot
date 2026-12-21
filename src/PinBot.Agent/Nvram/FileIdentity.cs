using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PinBot.Agent.Nvram;

/// <summary>
/// Which file a file is, whatever its name, folder or content: the volume's serial number and the file's NTFS number.
/// It stays the same when the file is renamed or moved with its folder on the same drive, and when a program writes
/// it anew in place (PinMAME saves its NVRAM that way: CreateFile with CREATE_ALWAYS, src/windows/fileio.c). A copy
/// is another file and has another number, and so has the file after a move to another drive.
///
/// Only on a local NTFS volume. Elsewhere (FAT, exFAT, ReFS, a network share) the numbers are not kept for good, so
/// there is no identity: null, and whoever asks must do without being certain.
/// </summary>
public static class FileIdentity
{
    public static string? Of(string path)
    {
        try
        {
            // no access asked for but to read what the file is: never in the way of the program that has it open
            using var handle = CreateFileW(Path.GetFullPath(path), 0x80 /* FILE_READ_ATTRIBUTES */, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
                FileMode.Open, 0, IntPtr.Zero);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) return null;
            if ((info.FileAttributes & (uint)FileAttributes.Directory) != 0) return null;
            // asked of the file's own volume, not of the drive letter in its path: a folder under C:\ can be another
            // volume (a mount point, a link), with another file system
            var fileSystem = new char[64];
            if (!GetVolumeInformationByHandleW(handle, null, 0, out _, out _, out _, fileSystem, fileSystem.Length)) return null;
            // answers only for a file that is reached over the network; a local file has no such information
            bool remote = GetFileInformationByHandleEx(handle, 13 /* FileRemoteProtocolInfo */, new byte[116], 116);
            return Key(new string(fileSystem).TrimEnd('\0'), remote, info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// The identity from what Windows says about the file, or none. NTFS's 64-bit number is the file's place in the
    /// volume's table and a count of how often that place was used anew: a later file in the same place has another
    /// number. Other file systems number files without that count (or by where they lie), so a number can come
    /// back for another file; a file server's numbers are its own business.
    /// </summary>
    internal static string? Key(string fileSystem, bool remote, uint volumeSerial, ulong fileNumber) =>
        remote || fileNumber == 0 || !string.Equals(fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ? null
        : $"{volumeSerial:x8}:{fileNumber:x16}";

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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, char[]? volumeName, int volumeNameSize, out uint serial,
        out uint maxComponentLength, out uint flags, [Out] char[] fileSystemName, int fileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, [Out] byte[] info, int size);
}

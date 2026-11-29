using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ArkOptimizer.Core.Native;

public readonly record struct FileIdentity(
    uint VolumeSerialNumber,
    ulong FileIndex,
    uint NumberOfLinks,
    long LogicalSize)
{
    public FileKey Key => new(VolumeSerialNumber, FileIndex);
}

public readonly record struct FileKey(uint VolumeSerialNumber, ulong FileIndex);

public static class NtfsNative
{
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint INVALID_FILE_SIZE = 0xFFFFFFFF;
    private const uint MOVEFILE_REPLACE_EXISTING = 0x00000001;

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT64
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    private struct SHFILEOPSTRUCT32
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(
        string lpFileName,
        out uint lpFileSizeHigh);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(
        string lpFileName,
        string lpExistingFileName,
        IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(
        string lpExistingFileName,
        string lpNewFileName,
        uint dwFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation64(ref SHFILEOPSTRUCT64 fileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation32(ref SHFILEOPSTRUCT32 fileOp);

    public static string ToExtendedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path;

        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + full[2..];

        return @"\\?\" + full;
    }

    public static bool IsNtfsVolume(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root))
                return false;

            var drive = new DriveInfo(root);
            return drive.IsReady && drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryGetFileIdentity(string path, out FileIdentity identity)
    {
        identity = default;
        var extPath = ToExtendedPath(path);

        using var handle = CreateFileW(
            extPath,
            0, // Query metadata only — succeeds even on read-only or write-locked files
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return false;

        if (!GetFileInformationByHandle(handle, out var info))
            return false;

        ulong fileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        long logicalSize = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;

        identity = new FileIdentity(info.VolumeSerialNumber, fileIndex, info.NumberOfLinks, logicalSize);
        return true;
    }

    public static long GetCompressedFileSize(string path)
    {
        var extPath = ToExtendedPath(path);
        uint low = GetCompressedFileSizeW(extPath, out uint high);
        if (low == INVALID_FILE_SIZE)
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 0)
            {
                // Fallback to logical size if unavailable
                var fi = new FileInfo(path);
                return fi.Exists ? fi.Length : 0;
            }
        }

        return ((long)high << 32) | low;
    }

    /// <summary>
    /// Atomically replaces <paramref name="targetDuplicatePath"/> with an NTFS hardlink pointing to
    /// <paramref name="canonicalSourcePath"/>. Returns true if a new hardlink was created, false if
    /// both paths already pointed to the same NTFS file record.
    /// </summary>
    public static bool ReplaceWithHardLinkAtomic(string targetDuplicatePath, string canonicalSourcePath)
    {
        if (!TryGetFileIdentity(canonicalSourcePath, out var sourceId))
            throw new IOException($"Cannot read NTFS identity of source file: {canonicalSourcePath}");

        if (!TryGetFileIdentity(targetDuplicatePath, out var targetId))
            throw new IOException($"Cannot read NTFS identity of target file: {targetDuplicatePath}");

        if (sourceId.VolumeSerialNumber != targetId.VolumeSerialNumber)
            throw new IOException("Cannot create hardlink across different NTFS volumes.");

        if (sourceId.FileIndex == targetId.FileIndex)
            return false; // Already hardlinked to the same MFT entry

        var targetDir = Path.GetDirectoryName(Path.GetFullPath(targetDuplicatePath))
            ?? throw new IOException($"Cannot determine directory of target: {targetDuplicatePath}");

        var tempLinkPath = Path.Combine(targetDir, $".arkopt_{Guid.NewGuid():N}.tmp");
        var extTarget = ToExtendedPath(targetDuplicatePath);
        var extSource = ToExtendedPath(canonicalSourcePath);
        var extTemp = ToExtendedPath(tempLinkPath);

        bool clearedReadOnly = false;
        try
        {
            var attrs = File.GetAttributes(extTarget);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(extTarget, attrs & ~FileAttributes.ReadOnly);
                clearedReadOnly = true;
            }

            if (!CreateHardLinkW(extTemp, extSource, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"CreateHardLinkW failed ({err}) for '{targetDuplicatePath}' -> '{canonicalSourcePath}'.");
            }

            if (!MoveFileExW(extTemp, extTarget, MOVEFILE_REPLACE_EXISTING))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"MoveFileExW failed ({err}) replacing '{targetDuplicatePath}'.");
            }

            return true;
        }
        catch
        {
            // Restore ReadOnly if replacement did not happen
            if (clearedReadOnly && File.Exists(extTarget))
            {
                try
                {
                    File.SetAttributes(extTarget, File.GetAttributes(extTarget) | FileAttributes.ReadOnly);
                }
                catch { /* best effort */ }
            }

            // Always remove orphaned temp link on failure
            if (File.Exists(extTemp))
            {
                try { File.Delete(extTemp); } catch { /* best effort */ }
            }

            throw;
        }
    }

    /// <summary>
    /// Moves a file or directory to the Windows Recycle Bin.
    /// </summary>
    public static bool MoveToRecycleBin(string path)
    {
        var fullPath = Path.GetFullPath(path);
        // SHFileOperationW expects double-null-terminated string and does not accept \\?\ prefix
        var doubleNullPath = fullPath + "\0\0";
        const ushort flags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI;

        if (IntPtr.Size == 8)
        {
            var op = new SHFILEOPSTRUCT64
            {
                wFunc = FO_DELETE,
                pFrom = doubleNullPath,
                fFlags = flags
            };
            int res = SHFileOperation64(ref op);
            return res == 0 && !op.fAnyOperationsAborted;
        }
        else
        {
            var op = new SHFILEOPSTRUCT32
            {
                wFunc = FO_DELETE,
                pFrom = doubleNullPath,
                fFlags = flags
            };
            int res = SHFileOperation32(ref op);
            return res == 0 && !op.fAnyOperationsAborted;
        }
    }
}

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ArkOptimizer.Core.Native;

/// <summary>
/// Windows Overlay Filter (WOF) file-provider compression algorithms.
/// Matches FILE_PROVIDER_COMPRESSION_* constants in winnt.h.
/// </summary>
public enum WofAlgorithm : uint
{
    Xpress4K = 0,
    Lzx = 1,
    Xpress8K = 2,
    Xpress16K = 3
}

public enum WofStatus
{
    Compressed,
    Decompressed,
    AlreadyInTargetState,
    NotBeneficial,
    SkippedTooSmall,
    LockedOrAccessDenied,
    Failed
}

public readonly record struct WofOperationResult(WofStatus Status, int ErrorCode = 0);

public static class WofNative
{
    private const uint WOF_PROVIDER_FILE = 2;
    private const uint FILE_PROVIDER_CURRENT_VERSION = 1;

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    // CTL_CODE(FILE_DEVICE_FILE_SYSTEM (9), 197, METHOD_BUFFERED (0), FILE_ANY_ACCESS (0))
    private const uint FSCTL_DELETE_EXTERNAL_BACKING = 0x00090314;

    private const int HRESULT_COMPRESSION_NOT_BENEFICIAL = unchecked((int)0x80070158); // Win32 344
    private const int HRESULT_SHARING_VIOLATION = unchecked((int)0x80070020);          // Win32 32
    private const int HRESULT_ACCESS_DENIED = unchecked((int)0x80070005);              // Win32 5
    private const int ERROR_SHARING_VIOLATION = 32;
    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_OBJECT_NOT_FOUND = 4312;
    private const int ERROR_NOT_A_REPARSE_POINT = 4390;

    [StructLayout(LayoutKind.Sequential)]
    private struct WOF_FILE_COMPRESSION_INFO_V1
    {
        public uint Algorithm;
        public uint Flags;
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

    [DllImport("wofutil.dll", SetLastError = false)]
    private static extern int WofSetFileDataLocation(
        SafeFileHandle fileHandle,
        uint provider,
        ref WOF_FILE_COMPRESSION_INFO_V1 externalFileInfo,
        uint length);

    [DllImport("wofutil.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern int WofIsExternalFile(
        string filepath,
        [MarshalAs(UnmanagedType.Bool)] out bool isExternalFile,
        out uint provider,
        ref WOF_FILE_COMPRESSION_INFO_V1 externalFileInfo,
        ref uint bufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    /// <summary>
    /// Checks whether a file is currently backed by Windows Overlay Filter (WOF) compression
    /// and returns the algorithm if so.
    /// </summary>
    public static bool TryGetWofAlgorithm(string path, out WofAlgorithm? algorithm)
    {
        algorithm = null;
        var info = new WOF_FILE_COMPRESSION_INFO_V1();
        uint bufferLength = (uint)Marshal.SizeOf<WOF_FILE_COMPRESSION_INFO_V1>();

        // WofIsExternalFile works with standard paths and extended paths
        int hr = WofIsExternalFile(
            path,
            out bool isExternal,
            out uint provider,
            ref info,
            ref bufferLength);

        if (hr != 0)
        {
            // Retry with extended path for paths > 260 chars
            bufferLength = (uint)Marshal.SizeOf<WOF_FILE_COMPRESSION_INFO_V1>();
            hr = WofIsExternalFile(
                NtfsNative.ToExtendedPath(path),
                out isExternal,
                out provider,
                ref info,
                ref bufferLength);
        }

        if (hr == 0 && isExternal && provider == WOF_PROVIDER_FILE)
        {
            algorithm = (WofAlgorithm)info.Algorithm;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Compresses a single file in-place using Windows WOF API.
    /// Temporarily clears ReadOnly attribute if needed and restores it afterwards.
    /// </summary>
    public static WofOperationResult CompressFile(string path, WofAlgorithm algorithm, bool skipIfSameAlgorithm = true)
    {
        if (skipIfSameAlgorithm && TryGetWofAlgorithm(path, out var existing) && existing == algorithm)
            return new WofOperationResult(WofStatus.AlreadyInTargetState);

        var extPath = NtfsNative.ToExtendedPath(path);
        bool hadReadOnly = false;
        FileAttributes originalAttrs = FileAttributes.Normal;

        try
        {
            originalAttrs = File.GetAttributes(extPath);
            if ((originalAttrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(extPath, originalAttrs & ~FileAttributes.ReadOnly);
                hadReadOnly = true;
            }

            using var handle = CreateFileW(
                extPath,
                GENERIC_READ,
                FILE_SHARE_READ,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                if (err is ERROR_SHARING_VIOLATION or ERROR_ACCESS_DENIED)
                    return new WofOperationResult(WofStatus.LockedOrAccessDenied, err);
                return new WofOperationResult(WofStatus.Failed, err);
            }

            var info = new WOF_FILE_COMPRESSION_INFO_V1
            {
                Algorithm = (uint)algorithm,
                Flags = 0
            };

            uint size = (uint)Marshal.SizeOf<WOF_FILE_COMPRESSION_INFO_V1>();
            int hr = WofSetFileDataLocation(handle, WOF_PROVIDER_FILE, ref info, size);

            if (hr == 0)
                return new WofOperationResult(WofStatus.Compressed);

            if (hr == HRESULT_COMPRESSION_NOT_BENEFICIAL)
                return new WofOperationResult(WofStatus.NotBeneficial, hr);

            if (hr is HRESULT_SHARING_VIOLATION or HRESULT_ACCESS_DENIED)
                return new WofOperationResult(WofStatus.LockedOrAccessDenied, hr);

            return new WofOperationResult(WofStatus.Failed, hr);
        }
        catch (UnauthorizedAccessException)
        {
            return new WofOperationResult(WofStatus.LockedOrAccessDenied, ERROR_ACCESS_DENIED);
        }
        catch (IOException ex)
        {
            return new WofOperationResult(WofStatus.LockedOrAccessDenied, ex.HResult);
        }
        finally
        {
            if (hadReadOnly)
            {
                try { File.SetAttributes(extPath, originalAttrs); } catch { /* best effort */ }
            }
        }
    }

    /// <summary>
    /// Removes WOF external backing from a file, restoring it to uncompressed NTFS storage.
    /// </summary>
    public static WofOperationResult DecompressFile(string path)
    {
        if (!TryGetWofAlgorithm(path, out _))
            return new WofOperationResult(WofStatus.AlreadyInTargetState);

        var extPath = NtfsNative.ToExtendedPath(path);
        bool hadReadOnly = false;
        FileAttributes originalAttrs = FileAttributes.Normal;

        try
        {
            originalAttrs = File.GetAttributes(extPath);
            if ((originalAttrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(extPath, originalAttrs & ~FileAttributes.ReadOnly);
                hadReadOnly = true;
            }

            using var handle = CreateFileW(
                extPath,
                GENERIC_READ,
                FILE_SHARE_READ,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                if (err is ERROR_SHARING_VIOLATION or ERROR_ACCESS_DENIED)
                    return new WofOperationResult(WofStatus.LockedOrAccessDenied, err);
                return new WofOperationResult(WofStatus.Failed, err);
            }

            bool ok = DeviceIoControl(
                handle,
                FSCTL_DELETE_EXTERNAL_BACKING,
                IntPtr.Zero,
                0,
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero);

            if (ok)
                return new WofOperationResult(WofStatus.Decompressed);

            int ioErr = Marshal.GetLastWin32Error();
            if (ioErr is ERROR_OBJECT_NOT_FOUND or ERROR_NOT_A_REPARSE_POINT)
                return new WofOperationResult(WofStatus.AlreadyInTargetState);

            if (ioErr is ERROR_SHARING_VIOLATION or ERROR_ACCESS_DENIED)
                return new WofOperationResult(WofStatus.LockedOrAccessDenied, ioErr);

            return new WofOperationResult(WofStatus.Failed, ioErr);
        }
        catch (UnauthorizedAccessException)
        {
            return new WofOperationResult(WofStatus.LockedOrAccessDenied, ERROR_ACCESS_DENIED);
        }
        catch (IOException ex)
        {
            return new WofOperationResult(WofStatus.LockedOrAccessDenied, ex.HResult);
        }
        finally
        {
            if (hadReadOnly)
            {
                try { File.SetAttributes(extPath, originalAttrs); } catch { /* best effort */ }
            }
        }
    }
}

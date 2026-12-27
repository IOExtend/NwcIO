using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

#if NWCIO_CLI
namespace NwcIO.Cli.Internal;
#else
namespace NwcIO.Internal.IO;
#endif

/// <summary>What the file system says about a path, beyond its spelling: which file or folder it names, the volume a
/// drive names, and the name of the directory entry it reaches. Each answer is null where the file system cannot give
/// it, so a caller falls back to comparing spellings.</summary>
internal static class FileSystemEntry
{
    /// <summary>The identity of an existing file or folder, its volume and file index on Windows and its device and inode
    /// on Linux and macOS, and the file's number of links.</summary>
    internal static (ulong Device, ulong File, ulong Links)? Identity(string path) => Usable(Query(path));

    /// <summary>An identity as the file system gave it, or null where its file number names no one file: 0, which some
    /// file systems report for every file (WinFsp volumes such as sshfs-win), and all ones, the invalid file ID. A
    /// caller then compares paths, rather than take every file of such a volume for one file.</summary>
    internal static (ulong Device, ulong File, ulong Links)? Usable((ulong Device, ulong File, ulong Links)? identity) =>
        identity is { File: not 0 and not ulong.MaxValue } ? identity : null;

    private static (ulong Device, ulong File, ulong Links)? Query(string path)
    {
        try
        {
            // The path as .NET opens it, with its ".." folded as spelled, so the identity is that of the file that is read
            path = Path.GetFullPath(path);
            if (!File.Exists(path) && !Directory.Exists(path)) return null;
            if (OperatingSystem.IsWindows())
            {
                using var handle = OpenForQuery(path);
                if (handle.IsInvalid) return null;
                var info = new byte[52]; // BY_HANDLE_FILE_INFORMATION
                if (!GetFileInformationByHandle(handle, info)) return null;
                return (BitConverter.ToUInt32(info, 28), (ulong)BitConverter.ToUInt32(info, 44) << 32 | BitConverter.ToUInt32(info, 48),
                    BitConverter.ToUInt32(info, 40));
            }

            var arch = RuntimeInformation.ProcessArchitecture;
            var buffer = new byte[512]; // larger than struct stat on every platform handled here
            if (OperatingSystem.IsLinux() && arch is Architecture.X64 or Architecture.Arm64)
            {
                // st_dev and st_ino are the first two 64-bit fields on both, with glibc and with musl; st_nlink is a 64-bit
                // field after them on x64, and a 32-bit one after the 32-bit st_mode on Arm64
                if (UnixStat(["libc.so.6", "libc"], "stat", path, buffer) is not 0 &&
                    UnixXStat(["libc.so.6"], arch == Architecture.X64 ? 1 : 0, path, buffer) is not 0) return null;
                ulong links = arch == Architecture.X64 ? BitConverter.ToUInt64(buffer, 16) : BitConverter.ToUInt32(buffer, 20);
                return (BitConverter.ToUInt64(buffer, 0), BitConverter.ToUInt64(buffer, 8), links);
            }

            if (OperatingSystem.IsMacOS())
            {
                // The 64-bit-inode struct stat: a 32-bit st_dev, a 16-bit mode and link count, then st_ino at byte 8
                string entry = arch == Architecture.X64 ? "stat$INODE64" : "stat";
                if (UnixStat(["/usr/lib/libSystem.B.dylib"], entry, path, buffer) is not 0) return null;
                return (BitConverter.ToUInt32(buffer, 0), BitConverter.ToUInt64(buffer, 8), BitConverter.ToUInt16(buffer, 6));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or ArgumentException or NotSupportedException)
        {
            // A file that cannot be opened, or a platform without the call, gives no identity to compare
            return null;
        }

        return null;
    }

    /// <summary>The name of the volume a drive's root names on Windows (<c>\\?\Volume{…}\</c>), or null.</summary>
    internal static string? VolumeName(string driveRoot)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            char[] volume = new char[64];
            if (!GetVolumeNameForVolumeMountPoint(driveRoot, volume, volume.Length)) return null;
            string name = new string(volume).TrimEnd('\0');
            return name.EndsWith('\\') ? name : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The name of the directory entry an existing path reaches, as the file system stores it: on Windows a short
    /// 8.3 spelling reads as the long name, a file opened through one of its hard links keeps that link's name, and a named
    /// stream (<c>a.json:list.nwl</c>) reads as the entry of the file that holds it. Elsewhere, and where the file system
    /// does not say, the last segment of the full path.</summary>
    internal static string EntryName(string path) => StoredEntryName(path).Name;

    /// <summary>The entry name as <see cref="EntryName"/> gives it, and whether the file system gave it rather than the
    /// spelling of the path.</summary>
    internal static (string Name, bool Stored) StoredEntryName(string path)
    {
        string spelled = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        if (!OperatingSystem.IsWindows()) return (spelled, false);
        spelled = WithoutStream(spelled);
        try
        {
            using var handle = OpenForQuery(path);
            if (handle.IsInvalid) return (spelled, false);
            var buffer = new char[32_768];
            // FILE_NAME_NORMALIZED | VOLUME_NAME_NONE: the path within its volume, with every segment's long name
            uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0x4);
            if (length == 0 || length >= buffer.Length) return (spelled, false);
            return (WithoutStream(Path.GetFileName(new string(buffer, 0, (int)length).TrimEnd('\\'))), true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return (spelled, false);
        }
    }

    /// <summary>A Windows entry name without the stream a colon names after it: a file name holds no colon, so what follows
    /// one is the stream of the file the name before it names.</summary>
    internal static string WithoutStream(string name) => name.IndexOf(':') is var colon and >= 0 ? name[..colon] : name;

    // Opened for no access and with backup semantics, so a folder opens too, and anyone may have the file open; by its
    // full path, in the extended form when it is long, as .NET opens a file, so a long path opens without long path support
    private static SafeFileHandle OpenForQuery(string path) =>
        CreateFile(ExtendedPath(Path.GetFullPath(path)), 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);

    /// <summary>A full Windows path as the system call takes it: a path of 248 characters or more (the shortest that a
    /// folder may not have) in the extended form, <c>\\?\</c> for a drive path and <c>\\?\UNC\</c> for a share, so it
    /// is not cut at the old length limit; any other path, and one already in a device form, as it is.</summary>
    internal static string ExtendedPath(string fullPath)
    {
        if (fullPath.Length < 248 || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            return fullPath;
        return fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string fileName, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, [Out] byte[] information);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint length, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, [Out] char[] volumeName, int length);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int StatFunction([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] buffer);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XStatFunction(int version, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] buffer);

    // -1 when the library or the function is not there, so the caller can try another
    private static int UnixStat(string[] libraries, string entry, string path, byte[] buffer) =>
        Export(libraries, entry) is { } function ? Marshal.GetDelegateForFunctionPointer<StatFunction>(function)(path, buffer) : -1;

    private static int UnixXStat(string[] libraries, int version, string path, byte[] buffer) =>
        Export(libraries, "__xstat") is { } function ? Marshal.GetDelegateForFunctionPointer<XStatFunction>(function)(version, path, buffer) : -1;

    private static IntPtr? Export(string[] libraries, string entry)
    {
        foreach (string library in libraries)
        {
            if (NativeLibrary.TryLoad(library, out IntPtr handle) && NativeLibrary.TryGetExport(handle, entry, out IntPtr function))
                return function;
        }

        return null;
    }
}

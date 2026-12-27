using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ArcProbe.Adapters.Ghidra;

public static class GhidraCachePathPolicy
{
    private const uint WindowsFileReadAttributes = 0x00000080;
    private const uint WindowsShareRead = 0x00000001;
    private const uint WindowsShareWrite = 0x00000002;
    private const uint WindowsShareDelete = 0x00000004;
    private const uint WindowsOpenExisting = 3;
    private const uint WindowsFlagBackupSemantics = 0x02000000;
    private const uint WindowsFlagOpenReparsePoint = 0x00200000;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    public static string NormalizeCacheRoot(string cacheDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory));
    }

    public static void ValidateCacheRoot(string cacheDirectory)
    {
        var cacheRoot = NormalizeCacheRoot(cacheDirectory);
        InspectPathAndAncestors(cacheRoot, "cache root");
    }

    public static void ValidateCacheEntry(
        string cacheDirectory,
        string cacheEntryPath)
    {
        var cacheRoot = NormalizeCacheRoot(cacheDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheEntryPath);
        var entryPath = Path.GetFullPath(cacheEntryPath);
        var entryDirectory = Path.GetDirectoryName(entryPath);
        if (entryDirectory is null ||
            !string.Equals(
                Path.TrimEndingDirectorySeparator(entryDirectory),
                cacheRoot,
                PathComparison))
        {
            throw new ArgumentException(
                "The Ghidra cache entry must be a direct child of the configured cache directory.",
                nameof(cacheEntryPath));
        }

        ValidateCacheRoot(cacheRoot);
        InspectCacheEntryFile(entryPath);
    }

    public static string ValidateProjectDirectory(
        string cacheDirectory,
        string projectDirectory)
    {
        var cacheRoot = NormalizeCacheRoot(cacheDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);
        var projectPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory));
        var relativePath = Path.GetRelativePath(cacheRoot, projectPath);
        if (relativePath == ".." ||
            relativePath.StartsWith(
                $"..{Path.DirectorySeparatorChar}",
                StringComparison.Ordinal) ||
            Path.IsPathRooted(relativePath))
        {
            throw new ArgumentException(
                "The Ghidra project directory must be the configured cache directory or a child of it.",
                nameof(projectDirectory));
        }

        InspectPathAndAncestors(cacheRoot, "cache root");
        InspectDescendantComponents(cacheRoot, projectPath);
        return projectPath;
    }

    private static void InspectPathAndAncestors(string path, string description)
    {
        var current = path;
        while (current is not null)
        {
            InspectDirectoryComponent(current, description);
            var parent = Path.GetDirectoryName(current);
            if (parent is null || string.Equals(parent, current, PathComparison))
            {
                break;
            }

            current = Path.TrimEndingDirectorySeparator(parent);
        }
    }

    private static void InspectDescendantComponents(string cacheRoot, string projectPath)
    {
        var current = projectPath;
        while (!string.Equals(current, cacheRoot, PathComparison))
        {
            InspectDirectoryComponent(current, "Ghidra project path");
            var parent = Path.GetDirectoryName(current);
            if (parent is null)
            {
                throw new ArgumentException(
                    "The Ghidra project directory must be the configured cache directory or a child of it.",
                    nameof(projectPath));
            }

            current = Path.TrimEndingDirectorySeparator(parent);
        }

        InspectDirectoryComponent(cacheRoot, "cache root");
    }

    private static void InspectDirectoryComponent(string path, string description)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"The {description} path '{path}' could not be inspected safely.",
                exception);
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException(
                $"The {description} path '{path}' cannot be a reparse point, junction, or symbolic link.");
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            throw new ArgumentException(
                $"The {description} path '{path}' must be a directory.",
                nameof(path));
        }
    }

    private static void InspectCacheEntryFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            InspectWindowsCacheEntry(path);
            return;
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"The cache entry '{path}' could not be inspected safely.",
                exception);
        }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException(
                $"The cache entry '{path}' cannot be a symbolic link or other reparse point.");
        }

        if ((attributes & FileAttributes.Directory) != 0)
        {
            throw new InvalidOperationException(
                $"The cache entry '{path}' must be a regular file.");
        }

        var linkCount = GetUnixLinkCount(path);
        if (linkCount is not null && linkCount != 1)
        {
            throw new InvalidOperationException(
                $"The cache entry '{path}' must not have additional hard links (link count {linkCount}).");
        }
    }

    private static void InspectWindowsCacheEntry(string path)
    {
        using var handle = CreateFileW(
            path,
            WindowsFileReadAttributes,
            WindowsShareRead | WindowsShareWrite | WindowsShareDelete,
            IntPtr.Zero,
            WindowsOpenExisting,
            WindowsFlagBackupSemantics | WindowsFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is ErrorFileNotFound or ErrorPathNotFound)
            {
                return;
            }

            throw new Win32Exception(
                error,
                $"The cache entry '{path}' could not be opened for safe inspection.");
        }

        if (!GetFileInformationByHandle(handle, out var information))
        {
            throw new Win32Exception(
                Marshal.GetLastPInvokeError(),
                $"The cache entry '{path}' identity could not be inspected.");
        }

        if (((FileAttributes)information.FileAttributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException(
                $"The cache entry '{path}' cannot be a symbolic link, junction, or other reparse point.");
        }

        if (((FileAttributes)information.FileAttributes & FileAttributes.Directory) != 0)
        {
            throw new InvalidOperationException(
                $"The cache entry '{path}' must be a regular file.");
        }

        if (information.NumberOfLinks != 1)
        {
            throw new InvalidOperationException(
                $"The cache entry '{path}' must not have additional hard links " +
                $"(link count {information.NumberOfLinks}).");
        }
    }

    private static ulong? GetUnixLinkCount(string path)
    {
        if (OperatingSystem.IsLinux() &&
            RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            return LStatLinuxX64(path, out var status) == 0
                ? status.LinkCount
                : HandleUnixStatFailure(path);
        }

        if (OperatingSystem.IsLinux() &&
            RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            return LStatLinuxArm64(path, out var status) == 0
                ? status.LinkCount
                : HandleUnixStatFailure(path);
        }

        if (OperatingSystem.IsMacOS() &&
            RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64)
        {
            return LStatDarwin(path, out var status) == 0
                ? status.LinkCount
                : HandleUnixStatFailure(path);
        }

        throw new PlatformNotSupportedException(
            "Hard-link verification for cache entries is unavailable on this operating system or architecture.");
    }

    private static ulong? HandleUnixStatFailure(string path)
    {
        var error = Marshal.GetLastPInvokeError();
        if (error is ErrorFileNotFound or ErrorPathNotFound)
        {
            return null;
        }

        throw new Win32Exception(
            error,
            $"The cache entry '{path}' link count could not be inspected.");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(
        [MarshalAs(UnmanagedType.LPWStr)] string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle fileHandle,
        out ByHandleFileInformation fileInformation);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStatLinuxX64(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out LinuxX64Stat status);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStatLinuxArm64(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out LinuxArm64Stat status);

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LStatDarwin(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out DarwinStat status);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public WindowsFileTime CreationTime;
        public WindowsFileTime LastAccessTime;
        public WindowsFileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxX64Stat
    {
        public ulong Device;
        public ulong Inode;
        public ulong LinkCount;
        public uint Mode;
        public uint UserId;
        public uint GroupId;
        public int Padding;
        public ulong DeviceType;
        public long Size;
        public long BlockSize;
        public long Blocks;
        public UnixTimespec AccessTime;
        public UnixTimespec ModificationTime;
        public UnixTimespec ChangeTime;
        public long Reserved0;
        public long Reserved1;
        public long Reserved2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxArm64Stat
    {
        public ulong Device;
        public ulong Inode;
        public uint Mode;
        public uint LinkCount;
        public uint UserId;
        public uint GroupId;
        public ulong DeviceType;
        public ulong Padding;
        public long Size;
        public int BlockSize;
        public int Padding2;
        public long Blocks;
        public UnixTimespec AccessTime;
        public UnixTimespec ModificationTime;
        public UnixTimespec ChangeTime;
        public int Unused0;
        public int Unused1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DarwinStat
    {
        public int Device;
        public ushort Mode;
        public ushort LinkCount;
        public ulong Inode;
        public uint UserId;
        public uint GroupId;
        public int DeviceType;
        public UnixTimespec AccessTime;
        public UnixTimespec ModificationTime;
        public UnixTimespec ChangeTime;
        public UnixTimespec BirthTime;
        public long Size;
        public long Blocks;
        public int BlockSize;
        public uint Flags;
        public uint Generation;
        public int Spare;
        public long Spare0;
        public long Spare1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnixTimespec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
}

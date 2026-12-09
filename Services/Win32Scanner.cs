using System.IO;
using System.Runtime.InteropServices;
using DiskGuard.Models;

namespace DiskGuard.Services;

public sealed class ScanResult
{
    public string RootPath { get; init; } = "";
    public long TotalBytes { get; init; }
    public List<FolderSpaceItem> Children { get; init; } = [];
    public List<FolderSpaceItem> LargestFiles { get; init; } = [];
    public List<FolderSpaceItem> SkippedJunctions { get; init; } = [];
    public double ElapsedSeconds { get; init; }
    public bool WasCanceled { get; init; }
}

public static class Win32Scanner
{
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
    private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
    private const uint FIND_FIRST_EX_LARGE_FETCH = 2;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WIN32_FIND_DATA
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string cFileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string cAlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileExW(
        string lpFileName,
        int fInfoLevelId,
        out WIN32_FIND_DATA lpFindFileData,
        int fSearchOp,
        IntPtr lpSearchFilter,
        uint dwAdditionalFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATA lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindClose(IntPtr hFindFile);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public static (long Items, long Bytes) QueryRecycleBin()
    {
        try
        {
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            if (SHQueryRecycleBinW(null, ref info) == 0)
                return (info.i64NumItems, info.i64Size);
        }
        catch { }
        return (0, 0);
    }

    public static bool EmptyRecycleBin()
    {
        // SHERB_NOCONFIRMATION (1) | SHERB_NOPROGRESSUI (2) | SHERB_NOSOUND (4)
        try
        {
            int hr = SHEmptyRecycleBinW(IntPtr.Zero, null, 1 | 2 | 4);
            return hr == 0 || hr == unchecked((int)0x8000FFFF); // already empty returns E_UNEXPECTED on some builds
        }
        catch
        {
            return false;
        }
    }

    public static long GetDirectorySizeFast(string dirPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
            return 0;

        try
        {
            var attr = File.GetAttributes(dirPath);
            if ((attr & FileAttributes.ReparsePoint) != 0)
                return 0;
        }
        catch { return 0; }

        long total = 0;
        var stack = new Stack<string>();
        stack.Push(dirPath.TrimEnd('\\'));

        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested) break;
            string cur = stack.Pop();
            string search = (cur.StartsWith(@"\\?\") ? cur : @"\\?\" + cur) + @"\*";
            IntPtr h = FindFirstFileExW(search, 1, out var data, 0, IntPtr.Zero, FIND_FIRST_EX_LARGE_FETCH);
            if (h == INVALID_HANDLE_VALUE) continue;
            try
            {
                do
                {
                    string name = data.cFileName;
                    if (name == "." || name == "..") continue;
                    if ((data.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0) continue; // Strict no-junction traversal

                    if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                    {
                        stack.Push(cur + "\\" + name);
                    }
                    else
                    {
                        total += (((long)data.nFileSizeHigh) << 32) | data.nFileSizeLow;
                    }
                } while (FindNextFileW(h, out data));
            }
            finally
            {
                FindClose(h);
            }
        }
        return total;
    }

    public static ScanResult ScanFolderBreakdown(
        string rootPath,
        long bigFileThresholdBytes,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string normalized = rootPath.TrimEnd('\\');
        if (normalized.Length == 2 && normalized[1] == ':')
            normalized += "\\";

        var children = new List<FolderSpaceItem>();
        var largeFiles = new List<(string Path, long Bytes, DateTime LastWrite)>();
        var skippedJunctions = new List<FolderSpaceItem>();
        long totalBytes = 0;

        try
        {
            var rootInfo = new DirectoryInfo(normalized);
            var entries = rootInfo.GetFileSystemInfos();
            int idx = 0;

            foreach (var entry in entries)
            {
                if (ct.IsCancellationRequested) break;
                idx++;
                bool isReparse = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                bool isDir = (entry.Attributes & FileAttributes.Directory) != 0;

                if (isReparse)
                {
                    string target = "";
                    try { target = entry.LinkTarget ?? "(软链目标)"; } catch { target = "(软链目标)"; }
                    var jItem = new FolderSpaceItem
                    {
                        Name = entry.Name,
                        FullPath = entry.FullName,
                        IsDirectory = isDir,
                        IsJunction = true,
                        LinkTarget = target,
                        LastWriteText = SafeDate(entry.LastWriteTime)
                    };
                    children.Add(jItem);
                    skippedJunctions.Add(jItem);
                    continue;
                }

                if (isDir)
                {
                    progress?.Report($"正在扫描 ({idx}/{entries.Length})：{entry.FullName}");
                    long dirBytes = ScanSubtreeAndCollect(entry.FullName, bigFileThresholdBytes, largeFiles, skippedJunctions, ct);
                    totalBytes += dirBytes;
                    children.Add(new FolderSpaceItem
                    {
                        Name = entry.Name,
                        FullPath = entry.FullName,
                        SizeBytes = dirBytes,
                        IsDirectory = true,
                        LastWriteText = SafeDate(entry.LastWriteTime)
                    });
                }
                else if (entry is FileInfo fi)
                {
                    long len = 0;
                    try { len = fi.Length; } catch { }
                    totalBytes += len;
                    children.Add(new FolderSpaceItem
                    {
                        Name = fi.Name,
                        FullPath = fi.FullName,
                        SizeBytes = len,
                        IsDirectory = false,
                        LastWriteText = SafeDate(fi.LastWriteTime)
                    });
                    if (len >= bigFileThresholdBytes)
                    {
                        largeFiles.Add((fi.FullName, len, fi.LastWriteTime));
                    }
                }
            }
        }
        catch { }

        sw.Stop();

        var sortedChildren = children
            .OrderByDescending(c => c.SizeBytes)
            .ThenBy(c => c.IsJunction)
            .Select(c => new FolderSpaceItem
            {
                Name = c.Name,
                FullPath = c.FullPath,
                SizeBytes = c.SizeBytes,
                Percent = totalBytes > 0 ? c.SizeBytes * 100.0 / totalBytes : 0,
                IsDirectory = c.IsDirectory,
                IsJunction = c.IsJunction,
                LinkTarget = c.LinkTarget,
                LastWriteText = c.LastWriteText
            })
            .ToList();

        var sortedLarge = largeFiles
            .OrderByDescending(f => f.Bytes)
            .Take(35)
            .Select(f => new FolderSpaceItem
            {
                Name = Path.GetFileName(f.Path),
                FullPath = f.Path,
                SizeBytes = f.Bytes,
                Percent = totalBytes > 0 ? f.Bytes * 100.0 / totalBytes : 0,
                IsDirectory = false,
                LastWriteText = SafeDate(f.LastWrite)
            })
            .ToList();

        return new ScanResult
        {
            RootPath = normalized,
            TotalBytes = totalBytes,
            Children = sortedChildren,
            LargestFiles = sortedLarge,
            SkippedJunctions = skippedJunctions.Take(40).ToList(),
            ElapsedSeconds = sw.Elapsed.TotalSeconds,
            WasCanceled = ct.IsCancellationRequested
        };
    }

    private static long ScanSubtreeAndCollect(
        string dirPath,
        long bigThreshold,
        List<(string Path, long Bytes, DateTime LastWrite)> largeFiles,
        List<FolderSpaceItem> skippedJunctions,
        CancellationToken ct)
    {
        long total = 0;
        var stack = new Stack<string>();
        stack.Push(dirPath.TrimEnd('\\'));

        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested) break;
            string cur = stack.Pop();
            string search = (cur.StartsWith(@"\\?\") ? cur : @"\\?\" + cur) + @"\*";
            IntPtr h = FindFirstFileExW(search, 1, out var data, 0, IntPtr.Zero, FIND_FIRST_EX_LARGE_FETCH);
            if (h == INVALID_HANDLE_VALUE) continue;

            try
            {
                do
                {
                    string name = data.cFileName;
                    if (name == "." || name == "..") continue;
                    string full = cur + "\\" + name;

                    if ((data.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                    {
                        if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0 && skippedJunctions.Count < 40)
                        {
                            string target = "";
                            try { target = new DirectoryInfo(full).LinkTarget ?? ""; } catch { }
                            if (!string.IsNullOrWhiteSpace(target) && !target.StartsWith("C:\\Windows\\WinSxS", StringComparison.OrdinalIgnoreCase))
                            {
                                skippedJunctions.Add(new FolderSpaceItem
                                {
                                    Name = name,
                                    FullPath = full,
                                    IsDirectory = true,
                                    IsJunction = true,
                                    LinkTarget = target
                                });
                            }
                        }
                        continue;
                    }

                    if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                    {
                        stack.Push(full);
                    }
                    else
                    {
                        long sz = (((long)data.nFileSizeHigh) << 32) | data.nFileSizeLow;
                        total += sz;
                        if (sz >= bigThreshold)
                        {
                            DateTime lw = FileTimeToDateTime(data.ftLastWriteTime);
                            largeFiles.Add((full, sz, lw));
                        }
                    }
                } while (FindNextFileW(h, out data));
            }
            finally
            {
                FindClose(h);
            }
        }
        return total;
    }

    private static DateTime FileTimeToDateTime(System.Runtime.InteropServices.ComTypes.FILETIME ft)
    {
        try
        {
            long ticks = (((long)ft.dwHighDateTime) << 32) | (uint)ft.dwLowDateTime;
            return DateTime.FromFileTime(ticks);
        }
        catch { return DateTime.MinValue; }
    }

    private static string SafeDate(DateTime dt) =>
        dt.Year > 1990 ? dt.ToString("yyyy-MM-dd") : "-";
}

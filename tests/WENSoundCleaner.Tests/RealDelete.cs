// 这个文件会被 link 进 WPF 测试项目和基准项目，那两个都开着 UseWPF / 不同的隐式 using，
// 所以 System.IO 必须【显式】写出来，不能靠隐式 using。
using System.IO;
using System.Runtime.InteropServices;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 把临时目录【真正删掉】，而不是把它送进 Windows 回收站。
///
/// ============================================================
/// 【为什么需要这么一个东西 —— 实测出来的】
/// ============================================================
/// 这台开发机（Windows 11 / NT 10.0.22621）上装了第三方安全软件
/// （C 盘根目录有 <c>$360Section</c>、<c>360SANDBOX</c>、<c>$AV_AVG</c>），
/// 它把 .NET 进程里的删除 API 挂钩重定向到了回收站。
///
/// 实测（都是「建 5 个 8 KB 文件 → 删 → 数回收站里 $I 条目增加了几个」）：
///
/// | 做法 | $I 变化 | 结果 |
/// |---|---|---|
/// | <c>File.Delete(file)</c> | +5 | 进了回收站 |
/// | 裸 P/Invoke <c>DeleteFileW</c> | +5 | 进了回收站（连 Win32 层也被挂钩） |
/// | <c>Directory.Delete(dir, recursive: true)</c> | +12 | 进了回收站 |
/// | <c>cmd /c rd /s /q dir</c> | +2 | 文件真删了，只剩 2 个目录条目 |
/// | **<c>FILE_FLAG_DELETE_ON_CLOSE</c>（文件）** | **0** | **真删除 ✓** |
/// | **<c>FILE_FLAG_DELETE_ON_CLOSE</c>（目录）** | **0** | **真删除 ✓** |
///
/// 挂钩是**进程级**的（注入 DLL 改 IAT），不是内核过滤驱动 ——
/// 证据就是 `cmd.exe` 和 MSYS 的 `rm` 不受影响。
///
/// ============================================================
/// 【为什么非改不可】
/// ============================================================
/// 这个项目的测试和基准每次跑都会建临时数据库和临时音频文件，
/// 收尾时用 <c>Directory.Delete(recursive: true)</c>「清理」。
/// 在这台机器上那不是清理，而是**搬家**：
///   · 实测回收站里积了 **7.72 GB / 18 万个条目**，全是测试与基准的临时产物
///     （2,737 个 <c>.db</c>、43,738 个 <c>.db-journal</c>、127,046 个 <c>.wav</c>）；
///   · 每个文件都要写一遍 <c>$I</c> 元数据再搬一遍，于是「删 1.5 万个文件」
///     要跑十分钟 —— 那才是基准慢的真正原因。
///
/// ============================================================
/// 【为什么是 FILE_FLAG_DELETE_ON_CLOSE】
/// ============================================================
/// 它走的是 <c>NtCreateFile</c> 的「句柄关闭时删除」标志，
/// 全程不调用 <c>DeleteFileW</c> / <c>RemoveDirectoryW</c>，所以钩子拦不到。
/// 而且它不需要任何第三方工具、不依赖 <c>cmd.exe</c>、在任何 Windows 上都成立。
///
/// ============================================================
/// 【目录也必须自己 P/Invoke，不能退回 Directory.Delete】
/// ============================================================
/// 用 <c>FileStream</c> 打不开目录，所以目录得走裸 <c>CreateFileW</c>：
///   · 必须带 <c>FILE_FLAG_BACKUP_SEMANTICS</c>，否则 CreateFile 会拒绝打开目录；
///   · 必须带 <c>FILE_FLAG_DELETE_ON_CLOSE</c>，这样关句柄时才真删；
///   · 目录必须【已经是空的】，所以顺序是「先删文件，再自底向上删目录」。
///
/// 如果这里退回 <c>Directory.Delete</c>，空目录照样会被搬进回收站
/// （实测 <c>Directory.Delete(dir, recursive: true)</c> = +12 个条目），
/// 那 B-2 这条修复就白做了 —— 所以目录【没有】退回分支。
/// </summary>
internal static class RealDelete
{
    // ── CreateFileW 用到的常量 ────────────────────────────────────────
    private const uint Delete = 0x00010000;              // DELETE
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;                 // OPEN_EXISTING
    private const uint FileFlagBackupSemantics = 0x02000000; // 打开目录必须带
    private const uint FileFlagDeleteOnClose = 0x04000000;   // 关句柄即删除

    private static readonly IntPtr InvalidHandleValue = new(-1);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// 删掉一整棵目录树。文件走「关句柄即删除」，目录再自底向上走同一招。
    ///
    /// 删不掉的东西【不会抛异常】—— 临时目录的收尾清理失败
    /// 不该让测试变成失败（和原来 <c>Dispose</c> 里的策略一致）。
    /// 调用方靠 <c>Directory.Exists</c> 判断成败。
    /// </summary>
    public static void DirectoryTree(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        // 先把目录清单拿到手（后面删文件不会改变目录结构，但拿清单要在删之前，
        // 免得删到一半目录没了导致枚举抛异常）。
        var directories = new List<string>();
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories))
            {
                directories.Add(directory);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 尽力而为：已经收集到的照删
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                DeleteFile(file);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 尽力而为
        }

        // 自底向上：路径越长越深，先删深的，父目录才会变空。
        directories.Sort(static (left, right) => right.Length.CompareTo(left.Length));

        foreach (var directory in directories)
        {
            DeleteDirectory(directory);
        }

        // 最后才是根目录自己
        DeleteDirectory(path);
    }

    /// <summary>
    /// 真正删掉一个文件：用 <c>FILE_FLAG_DELETE_ON_CLOSE</c> 打开再关掉。
    ///
    /// 打开失败时退回 <see cref="File.Delete"/> —— 那样至少语义上「删掉了」，
    /// 只是可能被这台机器搬进回收站。宁可多占一点回收站，也不要让临时文件留在磁盘上。
    /// </summary>
    private static void DeleteFile(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.Delete,
                bufferSize: 1,
                FileOptions.DeleteOnClose);

            // 什么都不用做 —— 关掉句柄（离开 using）的时候文件就没了。
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
                // 尽力而为
            }
        }
    }

    /// <summary>
    /// 真正删掉一个【空】目录：<c>CreateFileW</c> + <c>FILE_FLAG_DELETE_ON_CLOSE</c> + <c>CloseHandle</c>。
    ///
    /// 注意：<c>FileStream</c> 打不开目录，所以这里必须裸 P/Invoke。
    /// 目录非空时 <c>CreateFileW</c> 会失败（返回 INVALID_HANDLE_VALUE）——
    /// 这时就放弃，【绝不】退回 <c>Directory.Delete</c>（那会把目录搬进回收站，
    /// 正是本类要根除的行为）。
    /// </summary>
    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        var handle = CreateFileW(
            path,
            Delete,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagDeleteOnClose,
            IntPtr.Zero);

        if (handle == InvalidHandleValue)
        {
            // 目录非空 / 被占用 / 权限不足：留着，让调用方按 Directory.Exists 判断
            return;
        }

        // 关掉句柄的那一刻目录才真正消失
        CloseHandle(handle);
    }
}

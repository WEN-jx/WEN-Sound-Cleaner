using System.IO;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Tests;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 真实 Windows 回收站的运行测试。
///
/// ============================================================
/// 【这是整个项目里唯一一个真的会动磁盘的测试】
/// ============================================================
/// 其余所有清理测试都跑在 FakeRecycleBinService 上，磁盘一个字节都不会少。
/// 但「假实现能通过」证明不了「真实 API 真的把文件送进了回收站」——
/// 尤其是本项目实测到一个反直觉的行为：
///
///     FileSystem.DeleteFile(..., RecycleOption.SendToRecycleBin)
///     在【操作其实成功】的情况下也会抛 FileNotFoundException。
///
/// 所以这个测试存在的意义，就是拿真文件、真回收站把这件事钉死：
/// 判成功【不能】看有没有抛异常，只能看文件是不是真的从原路径上消失了。
///
/// ============================================================
/// 【它会对用户的回收站做什么】
/// ============================================================
/// 会把一个名叫 WENSoundCleaner-stage7-*.wav 的小文件（约 1 KB）放进回收站。
///
/// 【不会】清空回收站，【不会】还原任何东西，【不会】碰回收站里已有的条目。
/// 跑完用户可以在回收站里看到那个文件，自行清掉即可 —— 这是有意为之：
/// 为了「保持干净」而去自动清空用户的回收站，比留下一个 1 KB 文件危险得多。
/// </summary>
public sealed class WindowsRecycleBinRuntimeTests
{
    /// <summary>放进回收站的文件大小。小到无所谓，大到足以做逐字节比对。</summary>
    private const int PayloadSize = 1234;

    /// <summary>回收站条目出现可能有极短的延迟，最多等这么久。</summary>
    private static readonly TimeSpan RecycleBinWait = TimeSpan.FromSeconds(5);

    // ================================================================
    // 一、真文件 → 真的进了回收站 → 原路径消失
    // ================================================================

    /// <summary>
    /// Stage 7 的核心命题的可执行版本。
    /// </summary>
    [Fact]
    public void SendToRecycleBin_RealFile_LandsInTheRecycleBinAndLeavesTheOriginalPath()
    {
        RequireInteractiveSession();

        using var directory = new TempDirectory();

        // 名字取得很好认：用户在回收站里一眼就能看出这是测试留下的。
        var path = directory.CreateFile("WENSoundCleaner-stage7-runtime-test-a.wav", PayloadSize);
        var originalBytes = File.ReadAllBytes(path);

        var driveRoot = Path.GetPathRoot(path)
            ?? throw new InvalidOperationException($"拿不到盘符：{path}");

        var before = SnapshotRecycleBinEntries(driveRoot);

        var result = new WindowsRecycleBinService().SendToRecycleBin(path);

        Assert.True(
            result.Succeeded,
            $"把文件发送到回收站失败了：{result.FailureKind} / {result.FailureMessage}");

        // 第一条断言：原路径上必须已经没有这个文件了。
        Assert.False(File.Exists(path), "回收站报告成功，但文件还在原路径上。");

        // 第二条断言：回收站里必须真的多了一个条目，而且内容就是我们那个文件。
        // 「没抛异常」不算数 —— 上一行才是判成功的依据。
        var added = WaitForNewRecycleBinEntries(driveRoot, before);

        Assert.True(
            added.Count > 0,
            $"回收站报告成功，但 {driveRoot}$Recycle.Bin 下没有多出任何 $R 条目。"
            + "如果回收站被组策略禁用（该卷不保留回收站），就会出现这种情况。");

        var matched = added.Any(entry => MatchesPayload(entry, originalBytes));

        Assert.True(
            matched,
            "回收站里确实多出了条目，但没有一个的内容和刚才那个文件一致："
            + Environment.NewLine
            + string.Join(Environment.NewLine, added));
    }

    // ================================================================
    // 二、不该动的东西一律不动（下面这几条完全不碰回收站）
    // ================================================================

    /// <summary>文件不存在 → 如实报「文件不存在」。</summary>
    [Fact]
    public void SendToRecycleBin_MissingFile_IsReportedAsFileNotFound()
    {
        RequireInteractiveSession();

        using var directory = new TempDirectory();
        var path = directory.Combine("WENSoundCleaner-stage7-does-not-exist.wav");

        Assert.False(File.Exists(path));

        var result = new WindowsRecycleBinService().SendToRecycleBin(path);

        Assert.False(result.Succeeded);
        Assert.Equal(RecycleFailureKind.FileNotFound, result.FailureKind);
    }

    /// <summary>
    /// 传进来一个【目录】→ 必须拒绝。
    ///
    /// 守的是「操作对象永远是文件，不是文件夹」这条铁律：
    /// 界面上的 Duplicate Group 是逻辑分组，绝不是文件夹。
    /// </summary>
    [Fact]
    public void SendToRecycleBin_Directory_IsRejectedAndTheDirectorySurvives()
    {
        RequireInteractiveSession();

        using var directory = new TempDirectory();
        var folder = directory.CreateSubdirectory("a-folder-not-a-file");

        var result = new WindowsRecycleBinService().SendToRecycleBin(folder);

        Assert.False(result.Succeeded);
        Assert.Equal(RecycleFailureKind.FileNotFound, result.FailureKind);

        Assert.True(Directory.Exists(folder), "目录被动了 —— 这个实现只应该处理文件。");
    }

    /// <summary>空路径 / 全空白路径 → 直接拒绝，绝不带着空路径去调 Windows API。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void SendToRecycleBin_BlankPath_IsRejected(string path)
    {
        var result = new WindowsRecycleBinService().SendToRecycleBin(path);

        Assert.False(result.Succeeded);
        Assert.Equal(RecycleFailureKind.InvalidPath, result.FailureKind);
    }

    /// <summary>
    /// 被独占占用的文件 → 报失败，而且【文件必须还在原处】。
    ///
    /// 这一条测的是最要紧的那个安全性质：
    /// 失败的时候绝不能已经顺手把文件弄没了。
    /// （清理服务正是靠这个性质，才敢「失败就不改数据库状态」。）
    /// </summary>
    [Fact]
    public void SendToRecycleBin_LockedFile_FailsAndLeavesTheFileInPlace()
    {
        RequireInteractiveSession();

        using var directory = new TempDirectory();
        var path = directory.CreateFile("WENSoundCleaner-stage7-locked.wav", PayloadSize);

        // 独占打开：别的进程（包括回收站操作）都碰不了它。
        using var hold = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = new WindowsRecycleBinService().SendToRecycleBin(path);

        Assert.False(
            result.Succeeded,
            "一个被独占占用的文件居然被成功送进了回收站 —— 说明这个测试没有真的把文件锁住。");

        Assert.True(
            File.Exists(path),
            "回收站操作失败了，文件却从原路径消失了 —— 这是最坏的情况：既没进回收站，又没了。");

        // 内容也必须是完整的。
        Assert.Equal(PayloadSize, new FileInfo(path).Length);
    }

    // ================================================================
    // 辅助
    // ================================================================

    /// <summary>
    /// 非交互式会话下 Windows 会把「发送到回收站」降级成永久删除。
    /// 那种情况下这个测试本身就失去了意义，所以直接拒绝运行，
    /// 而不是「悄悄地通过」—— 悄悄通过等于骗自己。
    /// </summary>
    private static void RequireInteractiveSession() =>
        Assert.True(
            Environment.UserInteractive,
            "这个测试必须在交互式 Windows 会话里运行：非交互式会话下 Windows 会把"
            + "「发送到回收站」降级成永久删除，测出来的结果没有意义。");

    /// <summary>
    /// 列出这个盘上所有能读到的回收站条目（<c>$R</c> 开头的那些真实文件）。
    ///
    /// 只做「有没有多出一条、内容对不对」这件事，
    /// 【不解析】<c>$I</c> 元数据文件 —— 那是 Stage 8 的撤销功能才需要的。
    ///
    /// 读不到的目录直接跳过：别人的 SID 目录本来就读不到，那不是错误，
    /// 是权限模型本来就这样。
    /// </summary>
    private static HashSet<string> SnapshotRecycleBinEntries(string driveRoot)
    {
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recycleRoot = Path.Combine(driveRoot, "$Recycle.Bin");

        foreach (var sidFolder in ListSafely(recycleRoot, "*", directories: true))
        {
            foreach (var entry in ListSafely(sidFolder, "$R*", directories: false))
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    private static List<string> WaitForNewRecycleBinEntries(string driveRoot, HashSet<string> before)
    {
        var deadline = DateTime.UtcNow + RecycleBinWait;

        while (true)
        {
            var added = SnapshotRecycleBinEntries(driveRoot)
                .Where(entry => !before.Contains(entry))
                .ToList();

            if (added.Count > 0 || DateTime.UtcNow >= deadline)
            {
                return added;
            }

            Thread.Sleep(100);
        }
    }

    /// <summary>这个回收站条目的内容是不是就是我们刚才那个文件。</summary>
    private static bool MatchesPayload(string recycleBinEntry, byte[] expected)
    {
        try
        {
            var info = new FileInfo(recycleBinEntry);
            if (!info.Exists || info.Length != expected.Length)
            {
                return false;
            }

            return File.ReadAllBytes(recycleBinEntry).AsSpan().SequenceEqual(expected);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 目录枚举，读不到就当没有 —— 绝不因为「某个子目录读不到」让整个测试崩掉。
    /// </summary>
    private static List<string> ListSafely(string directory, string pattern, bool directories)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return [];
            }

            return directories
                ? Directory.EnumerateDirectories(directory, pattern).ToList()
                : Directory.EnumerateFiles(directory, pattern).ToList();
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
        catch (IOException)
        {
            return [];
        }
    }
}

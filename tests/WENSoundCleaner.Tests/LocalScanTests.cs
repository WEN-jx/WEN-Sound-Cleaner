using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.Tests;

/// <summary>
/// V1.6 Step 1：局部扫描 + 缺失标记安全闸门。
///
/// ============================================================
/// 【这一组测试真正守住的是什么】
/// ============================================================
/// 一条产品原则：
///     软件可以发现问题，但【不能替用户猜测问题】。
///
/// 落到代码上就是两句话：
///   1. 只要有任何一个目录 / 文件没能读到，这次扫描的结果就是【不完整的】，
///      此时绝不能执行「缺失文件标记」—— 否则会把一批好好躺在磁盘上的
///      文件标成「丢失」，而那是一次伪装成成功的【数据损坏】。
///   2. 局部扫描必须【保持局部】：只扫了 A 就只许动 A，
///      绝不能顺手把库里其它几十万个没扫到的记录标成丢失。
///
/// 所有测试都在临时目录 + 临时数据库上跑，碰不到任何真实音频库。
/// </summary>
public class LocalScanTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    // ================================================================
    // Test 1：整库扫描 + 零错误 → 允许库级缺失标记
    // ================================================================
    [Fact]
    public async Task FullScan_WithNoErrors_PerformsLibraryWideMissingCheck()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile("keep.wav");
        var gone = fixture.Directory.CreateFile("gone.wav");

        await fixture.ScanAsync();
        File.Delete(gone);

        var second = await fixture.ScanAsync().WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, second.Status);
        Assert.Equal(0, second.ErrorCount);
        Assert.False(second.IsLocalScan);
        Assert.Equal([PathHelper.Normalize(fixture.Directory.Root)], second.ScanRoots);

        Assert.True(second.MissingCheckPerformed);
        Assert.Null(second.MissingCheckSkippedReason);
        Assert.True(second.IsFullyConfirmed);
        Assert.False(second.IsPartial);

        Assert.Equal(1, second.MissingCount);
        Assert.Equal(
            FileStatuses.Missing,
            fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single(f => f.Filename == "gone.wav").Status);
    }

    // ================================================================
    // Test 2：整库扫描 + 有错误 → 禁止库级缺失标记
    // ================================================================
    /// <summary>
    /// ⭐ 这是本步骤最重要的一条测试。
    ///
    /// 场景：`gone.wav` 真的被删了，但同时有一个目录在扫描过程中读不到。
    /// 旧行为：扫描「完成」→ 库级 MarkMissing → `gone.wav` 被标成 MISSING。
    ///         看起来没问题，其实那次扫描根本没走全 —— 同样的逻辑会把
    ///         「读不到的目录里的文件」也一起标成丢失。
    /// 新行为：有错误 ⇒ 整件事不做，`gone.wav` 保持 ACTIVE。
    ///
    /// 代价是「丢失」这件事晚一轮才被发现；换来的是永远不会制造假的丢失。
    /// </summary>
    [Fact]
    public async Task FullScan_WithErrors_DoesNotPerformMissingCheck()
    {
        using var fixture = new ScanFixture();

        var gone = fixture.Directory.CreateFile("gone.wav");
        fixture.Directory.CreateFile("keep.wav");

        var doomed = fixture.Directory.CreateSubdirectory("doomed");
        fixture.Directory.CreateFile(Path.Combine("doomed", "inner.wav"));

        await fixture.ScanAsync();
        File.Delete(gone);

        var breaker = new DirectoryBreaker(doomed);
        var second = await fixture.ScanAsync(breaker.Progress).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, second.Status);
        Assert.True(second.ErrorCount >= 1, "应该记录到目录读取失败。");

        Assert.False(second.MissingCheckPerformed);
        Assert.NotNull(second.MissingCheckSkippedReason);
        Assert.Contains("缺失文件标记", second.MissingCheckSkippedReason, StringComparison.Ordinal);

        Assert.True(second.IsPartial);
        Assert.False(second.IsFullyConfirmed);
        Assert.Equal(0, second.MissingCount);

        // ⭐ 关键断言：没做缺失标记，所以这个「确实没了」的文件仍然是 ACTIVE。
        Assert.Equal(
            FileStatuses.Active,
            fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single(f => f.Filename == "gone.wav").Status);
    }

    // ================================================================
    // Test 3：局部扫描只影响被扫的那个目录
    // ================================================================
    [Fact]
    public async Task LocalScan_OnlyTouchesTheScannedDirectory()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile(Path.Combine("A", "a.wav"));
        fixture.Directory.CreateFile(Path.Combine("B", "c.wav"));

        await fixture.ScanAsync();
        var bBefore = fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single(f => f.Filename == "c.wav");

        // A 里多了一个文件
        fixture.Directory.CreateFile(Path.Combine("A", "new.wav"));

        var aRoot = fixture.Directory.Combine("A");
        var result = await fixture.ScanRootsAsync([aRoot]).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.True(result.IsLocalScan);
        Assert.Equal([PathHelper.Normalize(aRoot)], result.ScanRoots);

        // 只有 A 被走了：里面是 a.wav + new.wav（B\c.wav 完全没被看到）
        Assert.Equal(2, result.TotalFiles);
        Assert.Equal(1, result.AddedCount);
        Assert.True(result.MissingCheckPerformed);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(3, files.Count);
        Assert.Contains(files, f => f.Filename == "new.wav");

        // ⭐ B 的记录一个字节都没动
        var bAfter = files.Single(f => f.Filename == "c.wav");
        Assert.Equal(bBefore.Id, bAfter.Id);
        Assert.Equal(bBefore.Status, bAfter.Status);
        Assert.Equal(bBefore.UpdatedTime, bAfter.UpdatedTime);
    }

    // ================================================================
    // Test 4：局部扫描范围内被删掉的文件 → MISSING
    // ================================================================
    [Fact]
    public async Task LocalScan_MarksDeletedFileInsideScopeAsMissing()
    {
        using var fixture = new ScanFixture();

        var aFile = fixture.Directory.CreateFile(Path.Combine("A", "a.wav"));
        fixture.Directory.CreateFile(Path.Combine("A", "b.wav"));

        await fixture.ScanAsync();
        File.Delete(aFile);

        var result = await fixture.ScanRootsAsync([fixture.Directory.Combine("A")]).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(0, result.ErrorCount);
        Assert.True(result.MissingCheckPerformed);
        Assert.Equal(1, result.MissingCount);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(FileStatuses.Missing, files.Single(f => f.Filename == "a.wav").Status);
        Assert.Equal(FileStatuses.Active, files.Single(f => f.Filename == "b.wav").Status);
    }

    // ================================================================
    // Test 5：局部扫描绝不碰范围外的「丢失」
    // ================================================================
    /// <summary>
    /// ⭐ 范围限定的核心测试。
    ///
    /// `B\b.wav` 在磁盘上确实没了，但这次只扫 A。
    /// 如果收尾用的是【库级】MarkMissing，那么：
    ///   · `B\b.wav` 会被标成 MISSING（碰巧对）；
    ///   · 库里所有其它没被扫到的记录也会被标成 MISSING（灾难）。
    /// 所以这里断言的是「B\b.wav 完全不变」—— 它是「没有波及范围外」的证据。
    /// </summary>
    [Fact]
    public async Task LocalScan_DoesNotTouchMissingFilesOutsideScope()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile(Path.Combine("A", "a.wav"));
        var bFile = fixture.Directory.CreateFile(Path.Combine("B", "b.wav"));

        await fixture.ScanAsync();

        File.Delete(bFile);

        var result = await fixture.ScanRootsAsync([fixture.Directory.Combine("A")]).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(0, result.ErrorCount);
        Assert.True(result.MissingCheckPerformed);
        Assert.Equal(0, result.MissingCount);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(FileStatuses.Active, files.Single(f => f.Filename == "b.wav").Status);
        Assert.Equal(FileStatuses.Active, files.Single(f => f.Filename == "a.wav").Status);
    }

    // ================================================================
    // Test 6：局部扫描遇到读取错误 → 不做缺失标记（安全优先）
    // ================================================================
    /// <summary>
    /// 对应需求 §二十 的「模拟 A 内部一个无法访问的目录」。
    ///
    /// ⚠️ 这里用的是「扫描到该目录时把它删掉」来制造一个【确定性的】读取异常，
    /// 而不是去改 ACL —— 改 ACL 需要管理员权限、在不同机器上表现也不一样，
    /// 会让测试变成「看环境脸色」。
    ///
    /// 但它走的是【完全同一条代码路径】：<c>Walk</c> 对目录的 try/catch
    /// 把 <c>UnauthorizedAccessException</c> / <c>IOException</c> /
    /// <c>DirectoryNotFoundException</c> 一视同仁地记成一条错误然后继续。
    /// 闸门看到的都是「errors &gt; 0」，行为完全一致。
    /// </summary>
    [Fact]
    public async Task LocalScan_WithUnreadableSubdirectory_DoesNotPerformMissingCheck()
    {
        using var fixture = new ScanFixture();

        var aGone = fixture.Directory.CreateFile(Path.Combine("A", "gone.wav"));
        fixture.Directory.CreateFile(Path.Combine("A", "keep.wav"));

        var doomed = fixture.Directory.CreateSubdirectory(Path.Combine("A", "doomed"));
        fixture.Directory.CreateFile(Path.Combine("A", "doomed", "inner.wav"));

        fixture.Directory.CreateFile(Path.Combine("B", "b.wav"));

        await fixture.ScanAsync();
        File.Delete(aGone);

        var breaker = new DirectoryBreaker(doomed);
        var result = await fixture
            .ScanRootsAsync([fixture.Directory.Combine("A")], breaker.Progress)
            .WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.True(result.ErrorCount >= 1, "应该记录到目录读取失败。");
        Assert.True(result.IsPartial);

        Assert.False(result.MissingCheckPerformed);
        Assert.Equal(0, result.MissingCount);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);

        // A\gone.wav 确实没了，但这次扫描不完整 ⇒ 不许下「它丢了」的结论
        Assert.Equal(FileStatuses.Active, files.Single(f => f.Filename == "gone.wav").Status);

        // B 更不许动
        Assert.Equal(FileStatuses.Active, files.Single(f => f.Filename == "b.wav").Status);
    }

    // ================================================================
    // Test 7：局部扫描被取消 → 不做缺失标记
    // ================================================================
    [Fact]
    public async Task LocalScan_Cancelled_DoesNotPerformMissingCheck()
    {
        using var fixture = new ScanFixture();

        for (var i = 0; i < 200; i++)
        {
            fixture.Directory.CreateFile(Path.Combine("A", $"f-{i:D3}.wav"));
        }

        fixture.Directory.CreateFile(Path.Combine("B", "b.wav"));

        await fixture.ScanAsync();

        var aRoot = fixture.Directory.Combine("A");
        File.Delete(Path.Combine(aRoot, "f-000.wav"));

        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress<ScanProgress>(p =>
        {
            if (p.Status == JobStatus.Running && p.ScannedCount >= 5)
            {
                cancellation.Cancel();
            }
        });

        var result = await fixture
            .ScanRootsAsync([aRoot], progress, cancellation.Token)
            .WaitAsync(Timeout);

        Assert.Equal(JobStatus.Cancelled, result.Status);
        Assert.False(result.MissingCheckPerformed);
        Assert.Equal(0, result.MissingCount);

        // 取消 ⇒ 什么都不许标记
        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.Equal(FileStatuses.Active, files.Single(f => f.Filename == "f-000.wav").Status);
        Assert.Equal(FileStatuses.Active, files.Single(f => f.Filename == "b.wav").Status);
    }

    // ================================================================
    // Test 8：范围不在本音频库内 → 拒绝
    // ================================================================
    [Fact]
    public async Task LocalScan_WithRootOutsideLibrary_IsRejected()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile(Path.Combine("A", "a.wav"));
        await fixture.ScanAsync();

        var outside = Path.Combine(Path.GetTempPath(), "WENSoundCleanerTests", "not-this-library");

        var result = await fixture.Scanner.ScanAsync(new ScanRequest
        {
            LibraryId = fixture.Library.Id,
            ScanRoots = [outside],
        }).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Failed, result.Status);
        Assert.True(result.ErrorCount >= 1);
        Assert.Empty(result.ScanRoots);
        Assert.Contains("不在音频库根目录", result.Errors[0].Message, StringComparison.Ordinal);

        // 被拒绝的请求不许动任何记录
        Assert.All(
            fixture.Db.GetFilesByLibrary(fixture.Library.Id),
            f => Assert.Equal(FileStatuses.Active, f.Status));
    }

    /// <summary>
    /// 需求里点名的场景：拿【另一个音频库】的根目录当扫描范围。
    /// </summary>
    [Fact]
    public async Task LocalScan_WithAnotherLibrariesRoot_IsRejected()
    {
        using var fixture = new ScanFixture();
        using var other = new TempDirectory();

        fixture.Directory.CreateFile(Path.Combine("A", "a.wav"));
        await fixture.ScanAsync();

        var otherLibrary = fixture.Libraries.AddLibrary("另一个库", other.Root);
        other.CreateFile("x.wav");

        var result = await fixture.Scanner.ScanAsync(new ScanRequest
        {
            LibraryId = fixture.Library.Id,
            ScanRoots = [otherLibrary.RootPath],
        }).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Failed, result.Status);
        Assert.True(result.ErrorCount >= 1);
        Assert.Empty(result.ScanRoots);

        // 另一个库没有被碰过（它甚至还没被扫描过）
        Assert.Empty(fixture.Db.GetFilesByLibrary(otherLibrary.Id));
    }

    /// <summary>
    /// 需求里点名的前缀误判：音频库根目录是 <c>…\Library\A</c>，
    /// 而候选范围是 <c>…\Library\AB</c> —— 只有公共字符串前缀，并不是子目录。
    /// 用 <c>StartsWith</c> 判断就会把隔壁目录当成自己的范围，必须拒绝。
    /// </summary>
    [Fact]
    public async Task LocalScan_WithSiblingSharingPrefix_IsRejected()
    {
        // 这里要自己搭一个「库根目录正好以 A 结尾」的环境，
        // 否则造不出「A 与 AB 共享前缀」这个形状。
        using var temp = new TempDirectory();
        using var database = new TempDatabase();
        database.Service.Initialize();

        var libraryRoot = temp.CreateSubdirectory(Path.Combine("Library", "A"));
        var sibling = temp.CreateSubdirectory(Path.Combine("Library", "AB"));

        var libraries = new LibraryService(database.Service);
        var library = libraries.AddLibrary("前缀测试库", libraryRoot);

        var scanner = new AudioScanService(database.Service);

        var result = await scanner.ScanAsync(new ScanRequest
        {
            LibraryId = library.Id,
            ScanRoots = [sibling],
        }).WaitAsync(Timeout);

        Assert.Equal(JobStatus.Failed, result.Status);
        Assert.True(result.ErrorCount >= 1);
        Assert.Empty(result.ScanRoots);
        Assert.Contains("不在音频库根目录", result.Errors[0].Message, StringComparison.Ordinal);
    }

    // ================================================================
    // Test 11：局部扫描不会顺手算 Hash
    // ================================================================
    [Fact]
    public async Task LocalScan_DoesNotTriggerHashing()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile(Path.Combine("A", "a.wav"));
        fixture.Directory.CreateFile(Path.Combine("B", "b.wav"));

        await fixture.ScanAsync();
        var needingBefore = fixture.Db.CountFilesNeedingHash(fixture.Library.Id);
        Assert.Equal(2, needingBefore);

        fixture.Directory.CreateFile(Path.Combine("A", "new.wav"));

        var result = await fixture.ScanRootsAsync([fixture.Directory.Combine("A")]).WaitAsync(Timeout);
        Assert.Equal(1, result.AddedCount);

        // ⭐ 扫描【绝不】顺手算 Hash：新文件只是「还没算过」，
        //    等用户自己去跑 Hash 任务（现有的 FileHash IS NULL 机制会接住它）。
        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.All(files, f => Assert.Null(f.FileHash));
        Assert.Equal(needingBefore + 1, fixture.Db.CountFilesNeedingHash(fixture.Library.Id));
    }

    // ================================================================
    // Test 12：局部扫描不会顺手补读 metadata
    // ================================================================
    [Fact]
    public async Task LocalScan_DoesNotTriggerMetadataBackfill()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile(Path.Combine("A", "a.wav"));
        fixture.Directory.CreateFile(Path.Combine("B", "b.wav"));

        await fixture.ScanAsync();
        Assert.Equal(2, fixture.Db.CountFilesNeedingMetadata(fixture.Library.Id));

        fixture.Directory.CreateFile(Path.Combine("A", "new.wav"));

        await fixture.ScanRootsAsync([fixture.Directory.Combine("A")]).WaitAsync(Timeout);

        // ⭐ 补读是用户显式触发的任务，扫描不许替用户决定。
        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);
        Assert.All(files, f => Assert.Null(f.Format));
        Assert.Equal(3, fixture.Db.CountFilesNeedingMetadata(fixture.Library.Id));
    }

    // ================================================================
    // 需求 §二十：真实文件系统验证
    // ================================================================
    /// <summary>
    /// 完全按需求里的样子搭一棵真树，先整库扫，再删一个文件，再局部扫 A：
    ///
    ///     TempLibrary
    ///     ├── A
    ///     │   ├── a.wav
    ///     │   └── b.wav     ← 删掉它
    ///     └── B
    ///         └── c.wav
    ///
    /// 期望：A\b.wav → MISSING；A\a.wav 与 B\c.wav 一动不动。
    /// </summary>
    [Fact]
    public async Task RealFilesystem_TempLibrary_LocalScanUpdatesOnlyTheScannedSubtree()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile(Path.Combine("A", "a.wav"));
        var aB = fixture.Directory.CreateFile(Path.Combine("A", "b.wav"));
        fixture.Directory.CreateFile(Path.Combine("B", "c.wav"));

        var first = await fixture.ScanAsync().WaitAsync(Timeout);
        Assert.Equal(3, first.AddedCount);
        Assert.True(first.MissingCheckPerformed);

        // 真的把文件从磁盘上删掉
        File.Delete(aB);

        var local = await fixture
            .ScanRootsAsync([fixture.Directory.Combine("A")])
            .WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, local.Status);
        Assert.Equal(0, local.ErrorCount);
        Assert.True(local.IsLocalScan);
        Assert.True(local.MissingCheckPerformed);
        Assert.Equal(1, local.MissingCount);

        var files = fixture.Db.GetFilesByLibrary(fixture.Library.Id);

        Assert.Equal(FileStatuses.Missing, files.Single(f => f.Filename == "b.wav").Status);
        Assert.Equal(FileStatuses.Active, files.Single(f => f.Filename == "a.wav").Status);

        // ⭐ 范围外的 B\c.wav 完全没变
        Assert.Equal(FileStatuses.Active, files.Single(f => f.Filename == "c.wav").Status);
    }

    /// <summary>
    /// 需求 §二十 的后半段：A 内部有一个读不到的目录时，局部扫描必须
    /// 被当成「不完整」，从而【不执行】缺失标记。
    /// （制造错误的方式与 Test 6 相同，见那里的说明。）
    /// </summary>
    [Fact]
    public async Task RealFilesystem_UnreadableDirectoryInsideScope_BlocksMissingCheck()
    {
        using var fixture = new ScanFixture();

        fixture.Directory.CreateFile(Path.Combine("A", "a.wav"));
        var aB = fixture.Directory.CreateFile(Path.Combine("A", "b.wav"));

        var doomed = fixture.Directory.CreateSubdirectory(Path.Combine("A", "doomed"));
        fixture.Directory.CreateFile(Path.Combine("A", "doomed", "inner.wav"));

        await fixture.ScanAsync();
        File.Delete(aB);

        var breaker = new DirectoryBreaker(doomed);
        var result = await fixture
            .ScanRootsAsync([fixture.Directory.Combine("A")], breaker.Progress)
            .WaitAsync(Timeout);

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.True(result.ErrorCount >= 1);
        Assert.False(result.MissingCheckPerformed);
        Assert.Equal(0, result.MissingCount);

        // 不完整 ⇒ 不许把 A\b.wav 判成丢失
        Assert.Equal(
            FileStatuses.Active,
            fixture.Db.GetFilesByLibrary(fixture.Library.Id).Single(f => f.Filename == "b.wav").Status);
    }

    // ================================================================
    // 辅助：确定性地制造一次「目录读不到」
    // ================================================================

    /// <summary>
    /// 在扫描走到指定目录时把它删掉，让紧接着的目录枚举抛异常。
    ///
    /// 为什么用「删目录」而不是改 ACL：ACL 需要管理员权限、跨机器表现不一致，
    /// 会让测试变成看环境脸色。而 <c>Walk</c> 对目录的 try/catch 对所有异常
    /// 一视同仁，所以两条路对闸门来说完全等价。
    ///
    /// <c>_fired</c> 保证只触发一次 —— 两遍遍历都会回调，
    /// 不设闸门的话第一次就把目录删了，第二次的行为会变得不好预测。
    /// </summary>
    private sealed class DirectoryBreaker
    {
        private readonly string _directory;
        private bool _fired;

        public DirectoryBreaker(string directory) => _directory = directory;

        public IProgress<ScanProgress> Progress => new InlineProgress<ScanProgress>(OnProgress);

        private void OnProgress(ScanProgress progress)
        {
            if (_fired || progress.Status != JobStatus.Running)
            {
                return;
            }

            if (!string.Equals(progress.CurrentFile, _directory, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _fired = true;
            Directory.Delete(_directory, recursive: true);
        }
    }
}

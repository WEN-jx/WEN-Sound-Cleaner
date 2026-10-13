// 【必须显式写】本项目开了 UseWPF，隐式 using 集合里没有 System.IO。
using System.IO;
using System.Security.Principal;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Restore;
using WENSoundCleaner.Tests;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// Stage 8 的真实运行测试：真的把文件送进 Windows 回收站，
/// 再让【真实】的定位器 + 解析器 + 搬运器把它捞回来。
///
/// ============================================================
/// 【为什么必须有一条这样的测试】
/// ============================================================
/// 其余所有撤销测试跑在一个「假回收站目录」上：$I 的字节是真的，
/// 但目录是我们自己挑的。这证明不了下面这三件事：
///
///   1. <see cref="RecycleBinLayout"/> 能不能在【真实机器】上找对
///      <c>C:\$Recycle.Bin\&lt;当前用户 SID&gt;</c>（SID 是运行时取的，不是写死的）；
///   2. <see cref="RecycleBinParser"/> 能不能读懂一个【刚刚由 Windows 写出来】
///      的 $I —— 我们那份 28 字节布局的结论来自对 11 万个历史条目的统计，
///      但「统计对」不等于「新写出来的也对」；
///   3. <see cref="RestoreFileMover"/> 能不能把 $R 从回收站里搬回原路径 ——
///      这中间要穿过回收站目录的 ACL（普通读取能过，改名能不能过要实测）。
///
/// 顺带还压了一次性能：C: 上的回收站有 11 万多个条目，
/// 定位一个条目如果实现得不对（逐个打开文件），这里会明显变慢。
///
/// ============================================================
/// 【它会对用户的回收站做什么】
/// ============================================================
/// 每个测试会把【一个】约 1 KB 的小文件放进回收站，名字是
/// WENSoundCleaner-stage8-*.wav，用户在回收站里一眼能认出来。
///
/// 【不会】清空回收站，【不会】碰回收站里已有的条目。
///
/// 恢复之后会在回收站里留下一个「孤零零的 $I」（$R 已经被搬走了）。
/// 这是 Stage 8 的【有意设计】：程序在任何时候都不删 $I / $R
/// （删 $I 就是永久删除，而本项目不存在永久删除这条路径）。
/// 代价是资源管理器里可能看到一个失效条目 —— 这个取舍写在 Stage 8 报告里。
///
/// 想彻底清干净：把回收站里名字带 WENSoundCleaner-stage8 的条目删掉即可。
/// </summary>
public sealed class RecycleBinRestoreRuntimeTests
{
    /// <summary>放进回收站的文件大小。小到无所谓，大到足以做逐字节比对。</summary>
    private const int PayloadSize = 1234;

    /// <summary>回收站条目出现可能有极短延迟，最多等这么久。</summary>
    private static readonly TimeSpan RecycleBinWait = TimeSpan.FromSeconds(15);

    // ================================================================
    // 一、完整走一遍：真回收 → 真定位 → 真解析 → 真恢复
    // ================================================================

    [Fact]
    public async Task RealRecycle_ThenRealRestore_PutsTheFileBackByteForByte()
    {
        RequireInteractiveSession();

        using var scenario = await RecycleOneRealFileAsync("restore");

        var plan = await BuildPlanWhenReadyAsync(scenario);

        // ---------- 计划阶段：条目必须来自【当前用户自己的】回收站目录 ----------
        var item = Assert.Single(plan.Items);
        Assert.Equal(scenario.VictimPath, item.OriginalPath, ignoreCase: true);
        Assert.Equal(RestorePlanItemState.Ready, item.State);
        Assert.Equal(1, plan.ReadyCount);

        var binItem = item.RecycleBinItem
            ?? throw new InvalidOperationException("计划说 Ready，却没有关联任何回收站条目。");

        // $I 真的在 <这个盘>:\$Recycle.Bin\<当前用户 SID>\ 下面。
        // 这一条就是「不许把路径写死成 C:\$Recycle.Bin」的可执行版本：
        // 盘符来自文件自己的路径，SID 来自 WindowsIdentity。
        var expectedFolder = Path.Combine(
            scenario.DriveRoot, RecycleBinLayout.RecycleBinFolderName, scenario.Sid);

        Assert.True(
            string.Equals(
                Path.GetDirectoryName(binItem.MetadataPath), expectedFolder, StringComparison.OrdinalIgnoreCase),
            $"回收站条目不在当前用户的目录下。期望 {expectedFolder}，实际 {binItem.MetadataPath}");

        // $I 里记的大小必须就是进回收站那一刻的大小。
        Assert.Equal(PayloadSize, binItem.FileSize);

        // $R 里的字节必须和原文件一致（恢复之前先确认一次）。
        Assert.True(File.Exists(binItem.DataPath), $"$R 不存在：{binItem.DataPath}");
        Assert.Equal(scenario.OriginalBytes, File.ReadAllBytes(binItem.DataPath));

        // ---------- 执行 ----------
        var result = await scenario.Restore.ExecuteAsync(plan);

        Assert.Equal(1, result.Restored);
        Assert.False(result.Cancelled);

        // ---------- 磁盘 ----------
        Assert.True(File.Exists(scenario.VictimPath), "撤销报告成功，但文件没回到原路径上。");
        Assert.Equal(scenario.OriginalBytes, File.ReadAllBytes(scenario.VictimPath));

        // ---------- 数据库 ----------
        var record = scenario.Db.GetFileById(scenario.VictimId)
            ?? throw new InvalidOperationException("文件记录不见了。");

        Assert.Equal(FileStatuses.Active, record.Status);

        // 写了一条 RESTORE 操作记录，OriginalPath 是回收前的原始路径。
        var restoreRows = ReadOperations(scenario.Db, result.BatchId)
            .Where(op => op.OperationType == OperationTypes.Restore)
            .ToList();

        var row = Assert.Single(restoreRows);
        Assert.Equal(scenario.VictimPath, row.OriginalPath, ignoreCase: true);
        Assert.Equal(FileStatuses.Active, row.FileStatus);
        Assert.Equal(PayloadSize, row.FileSize);
    }

    // ================================================================
    // 二、最高安全规则：目标已存在 → 跳过，绝不覆盖
    // ================================================================

    /// <summary>
    /// 用户已经自己把文件放回去了（手工从回收站还原、或者又存了一份）。
    /// 撤销必须【跳过】，绝不能覆盖用户的文件。
    /// </summary>
    [Fact]
    public async Task RealRecycle_RestoreIsSkipped_WhenTheUserAlreadyPutAFileBack()
    {
        RequireInteractiveSession();

        using var scenario = await RecycleOneRealFileAsync("conflict");

        var plan = await BuildPlanWhenReadyAsync(scenario);
        Assert.Equal(1, plan.ReadyCount);

        // 用户自己放了一个文件回原位置。
        var userContent = new byte[] { 7, 7, 7, 7, 7 };
        File.WriteAllBytes(scenario.VictimPath, userContent);

        // 重新建计划：这一次必须在建计划阶段就看出来。
        var conflicted = await scenario.Restore.BuildPlanAsync(new RestoreRequest(scenario.BatchId));

        var blocked = Assert.Single(conflicted.Items);
        Assert.Equal(RestorePlanItemState.DestinationExists, blocked.State);
        Assert.Equal(0, conflicted.ReadyCount);
        Assert.False(conflicted.HasReady);

        var result = await scenario.Restore.ExecuteAsync(conflicted);

        // 什么都没做。
        Assert.Equal(0, result.Restored);
        Assert.Empty(result.Items);

        // 用户的文件一个字节都没变。
        Assert.Equal(userContent, File.ReadAllBytes(scenario.VictimPath));

        // 状态也没有被改成 ACTIVE —— 文件其实还在回收站里。
        Assert.Equal(FileStatuses.Deleted, scenario.Db.GetFileById(scenario.VictimId)!.Status);

        // 回收站里的那一份必须还在（没有被覆盖，也没有被删）。
        var binItem = blocked.RecycleBinItem
            ?? throw new InvalidOperationException("DestinationExists 的条目也应该带上回收站信息。");

        Assert.True(File.Exists(binItem.DataPath), "$R 被动了 —— 这是最坏的情况。");
        Assert.Equal(scenario.OriginalBytes, File.ReadAllBytes(binItem.DataPath));

        // ---------- 收尾：把用户那个文件拿掉，正常恢复一次 ----------
        // 不这么做的话，用户的回收站里会一直留着一个 1 KB 的 $R。
        // 注意删的是【测试自己刚写的那个临时文件】，不是用户的素材。
        File.Delete(scenario.VictimPath);

        var second = await scenario.Restore.BuildPlanAsync(new RestoreRequest(scenario.BatchId));
        Assert.Equal(1, second.ReadyCount);

        var secondResult = await scenario.Restore.ExecuteAsync(second);
        Assert.Equal(1, secondResult.Restored);
        Assert.Equal(scenario.OriginalBytes, File.ReadAllBytes(scenario.VictimPath));
    }

    // ================================================================
    // 场景搭建
    // ================================================================

    /// <summary>
    /// 造一个真实场景：两个内容相同的 wav → 扫描 + Hash →
    /// 用【真实的 CleanupService + 真实的 WindowsRecycleBinService】回收掉一个。
    ///
    /// 也就是说从扫描到回收，中间没有任何一步是假的 ——
    /// 只有这样才能证明 Stage 8 面对的是一条真实的 Stage 7 操作记录。
    /// </summary>
    private static async Task<RealScenario> RecycleOneRealFileAsync(string tag)
    {
        var fixture = new ScanFixture();

        try
        {
            var keepPath = fixture.Directory.CreateFile(
                $"WENSoundCleaner-stage8-{tag}-keep.wav", PayloadSize, fill: 9);

            var victimPath = fixture.Directory.CreateFile(
                $"WENSoundCleaner-stage8-{tag}-victim.wav", PayloadSize, fill: 9);

            var originalBytes = File.ReadAllBytes(victimPath);

            await fixture.ScanAsync();
            await fixture.HashAsync();

            var victimId = IdOf(fixture, victimPath);
            var hash = fixture.Db.GetFileById(victimId)?.FileHash
                ?? throw new InvalidOperationException("算完 Hash 之后 FileHash 还是空的。");

            // ---- Stage 7：真实清理（回收站也是真的）----
            var cleanup = new CleanupService(fixture.Db, new WindowsRecycleBinService(), fixture.Gate)
            {
                ProgressInterval = TimeSpan.Zero,
            };

            var cleanupPlan = await cleanup.BuildPlanAsync(
                new CleanupRequest(
                    new Dictionary<string, long>(StringComparer.Ordinal) { [hash] = IdOf(fixture, keepPath) }));

            var cleanupResult = await cleanup.ExecuteAsync(cleanupPlan);

            if (cleanupResult.SucceededCount != 1)
            {
                var detail = string.Join(
                    Environment.NewLine,
                    cleanupResult.Items.Select(i => $"{i.Outcome} / {i.Reason} / {i.FullPath}"));

                throw new InvalidOperationException(
                    "把文件送进真实回收站失败了 —— 后面的撤销测试没有意义。"
                    + Environment.NewLine + detail);
            }

            if (File.Exists(victimPath))
            {
                throw new InvalidOperationException(
                    "清理报告成功，但文件还在原路径上 —— 这个场景不可信。");
            }

            // ---- Stage 8：真实定位 + 真实解析 + 真实搬运 ----
            var driveRoot = Path.GetPathRoot(victimPath)
                ?? throw new InvalidOperationException($"拿不到盘符：{victimPath}");

            var sid = CurrentUserSid();

            var restore = new RestoreService(
                fixture.Db,
                new RecycleBinParser(),
                new RecycleBinLayout(sid),
                new RestoreFileMover())
            {
                ProgressInterval = TimeSpan.Zero,
            };

            return new RealScenario(
                fixture,
                keepPath,
                victimPath,
                victimId,
                originalBytes,
                driveRoot,
                sid,
                cleanupResult.BatchId,
                restore);
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 回收站条目不是瞬间可见的（Windows 写完 $I / $R 之后还可能挪动）。
    /// 这里等它真的能被计划看到，最多等 <see cref="RecycleBinWait"/>。
    ///
    /// 【为什么是重试而不是 Thread.Sleep 一个固定值】
    /// 固定 sleep 要么太短（偶发失败）要么太长（每次白等）。
    /// </summary>
    private static async Task<RestorePlan> BuildPlanWhenReadyAsync(RealScenario scenario)
    {
        var deadline = DateTime.UtcNow + RecycleBinWait;

        while (true)
        {
            var plan = await scenario.Restore.BuildPlanAsync(new RestoreRequest(scenario.BatchId));

            if (plan.ReadyCount > 0 || DateTime.UtcNow >= deadline)
            {
                return plan;
            }

            await Task.Delay(200);
        }
    }

    private static long IdOf(ScanFixture fixture, string fullPath) =>
        fixture.Db.GetFilesByLibrary(fixture.Library.Id)
            .Single(file => string.Equals(file.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
            .Id;

    /// <summary>
    /// 直接读某个批次的操作记录。
    ///
    /// 故意用原始 SQL 而不是给 <see cref="DatabaseService"/> 加一个公开方法 ——
    /// 那会为了测试往产品 API 上加东西。Core 测试里也是这么做的。
    /// </summary>
    private static List<OperationRow> ReadOperations(DatabaseService db, string batchId)
    {
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT OperationType, OriginalPath, FileStatus, FileSize
            FROM Operations
            WHERE BatchId = $batchId
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$batchId", batchId);

        using var reader = command.ExecuteReader();

        var rows = new List<OperationRow>();

        while (reader.Read())
        {
            rows.Add(new OperationRow(
                OperationType: reader.GetString(0),
                OriginalPath: reader.IsDBNull(1) ? null : reader.GetString(1),
                FileStatus: reader.IsDBNull(2) ? null : reader.GetString(2),
                FileSize: reader.IsDBNull(3) ? null : reader.GetInt64(3)));
        }

        return rows;
    }

    private sealed record OperationRow(
        string OperationType,
        string? OriginalPath,
        string? FileStatus,
        long? FileSize);

    /// <summary>
    /// 当前用户的 SID。绝不写死 —— 写死的 SID 在别人的机器上会指向别人的回收站。
    /// </summary>
    private static string CurrentUserSid() =>
        WindowsIdentity.GetCurrent().User?.Value
        ?? throw new InvalidOperationException("拿不到当前用户的 SID。");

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

    /// <summary>一次真实场景用到的全部东西。</summary>
    private sealed class RealScenario(
        ScanFixture fixture,
        string keepPath,
        string victimPath,
        long victimId,
        byte[] originalBytes,
        string driveRoot,
        string sid,
        string batchId,
        RestoreService restore) : IDisposable
    {
        private readonly ScanFixture _fixture = fixture;

        /// <summary>被保留的那一份（从未被动过）。</summary>
        public string KeepPath { get; } = keepPath;

        /// <summary>被回收的那一份的原始路径。</summary>
        public string VictimPath { get; } = victimPath;

        /// <summary>被回收那一份的 Files.Id。</summary>
        public long VictimId { get; } = victimId;

        /// <summary>回收之前读出来的字节。</summary>
        public byte[] OriginalBytes { get; } = originalBytes;

        /// <summary>这个文件所在的盘符（例如 <c>C:\</c>）。</summary>
        public string DriveRoot { get; } = driveRoot;

        /// <summary>当前用户的 SID。</summary>
        public string Sid { get; } = sid;

        /// <summary>Stage 7 清理写下的批次号。</summary>
        public string BatchId { get; } = batchId;

        /// <summary>被测的撤销服务（定位器 / 解析器 / 搬运器全都是真的）。</summary>
        public RestoreService Restore { get; } = restore;

        public DatabaseService Db => _fixture.Db;

        public void Dispose() => _fixture.Dispose();
    }
}

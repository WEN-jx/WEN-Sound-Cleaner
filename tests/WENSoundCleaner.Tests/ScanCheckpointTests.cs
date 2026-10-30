using System.IO;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 扫描任务与进度快照的集成测试。
///
/// ============================================================
/// 【这一组测试守的是什么】
/// ============================================================
/// 需求里最要紧的两条，都只能在这里验证：
///
///   1. 「任务运行期间要不断把进度落盘，而且【任务结束立即保存一次】」——
///      这条必须真的跑一次扫描才看得到（快照是节流写的）。
///
///   2. 「⚠️ 不要拿 processedFiles 当恢复位置」——
///      这条不能靠「记得别那么写」，只能靠一条【行为断言】：
///      带着续跑起点扫一遍，结果必须和不带起点扫一遍【完全一样】。
///      如果哪天有人真的按数字去跳过前 N 个文件，这条测试当场变红。
///
/// 全程使用临时目录和临时数据库，绝不碰 E:\WEN Sound Cleaner Data。
/// </summary>
public sealed class ScanCheckpointTests : IDisposable
{
    private readonly TempDatabase _database = new();
    private readonly TempDirectory _audio = new();
    private readonly TempDirectory _data = new();
    private readonly LibraryService _libraries;
    private readonly JobCheckpointStore _store;
    private readonly AudioScanService _scanner;

    public ScanCheckpointTests()
    {
        _database.Service.Initialize();
        _libraries = new LibraryService(_database.Service);

        _store = new JobCheckpointStore(Path.Combine(_data.Root, "pending-task.json"));

        _scanner = new AudioScanService(_database.Service, _store)
        {
            // 关掉进度节流：测试要看到每一次进度，才能精确地「在某一刻取消」。
            ProgressInterval = TimeSpan.Zero,
        };
    }

    // ================================================================
    // 运行期间落盘 / 收尾处理
    // ================================================================

    /// <summary>
    /// 扫描运行期间快照必须不断更新；正常跑完之后快照必须被【删掉】。
    ///
    /// 不删的话，用户下次启动会被问「要不要继续上次那个已经做完的任务」——
    /// 比不提示还烦人。
    /// </summary>
    [Fact]
    public async Task Scan_WritesCheckpointWhileRunning_AndDeletesItOnCompletion()
    {
        CreateFiles(250);
        var library = AddLibrary();

        JobCheckpoint? lastSeen = null;

        var result = await _scanner.ScanAsync(
            new ScanRequest { LibraryId = library.Id },
            new InlineProgress<ScanProgress>(_ =>
            {
                if (_store.TryRead() is { } snapshot)
                {
                    lastSeen = snapshot;
                }
            }));

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(250, result.AddedCount);

        // ---------- 运行期间确实落过盘 ----------
        Assert.NotNull(lastSeen);
        Assert.Equal(JobKind.Scan, lastSeen!.TaskType);
        Assert.Equal(JobCheckpointStatus.Running, lastSeen.Status);
        Assert.Equal(library.RootPath, Assert.Single(lastSeen.RootPaths));
        Assert.Equal(library.Name, lastSeen.LibraryName);
        Assert.Equal(250, lastSeen.TotalFiles);
        Assert.True(lastSeen.ProcessedFiles > 0, "运行期间落盘的那份必须记着已经处理了多少。");
        Assert.False(string.IsNullOrWhiteSpace(lastSeen.TaskId), "每次任务都必须有自己的 Id。");

        // ---------- 正常跑完 → 快照被删掉 ----------
        Assert.Null(_store.TryRead());
    }

    /// <summary>
    /// 任务【失败】时，快照要如实写成 failed。
    ///
    /// 失败是一次「有结论的运行」，不是「被打断了」：
    /// 用户需要知道它失败了，但不需要被问「要不要接着跑」——
    /// 接着跑一个刚刚失败的任务，多半还是失败。
    /// </summary>
    [Fact]
    public async Task FailedScan_WritesTheFailedStatus()
    {
        var root = _audio.CreateSubdirectory("会消失的库");
        var library = _libraries.AddLibrary("测试音频库", root);

        // 把根目录整个删掉，制造「音频库根目录不存在」
        RealDelete.DirectoryTree(root);

        var result = await _scanner.ScanAsync(new ScanRequest { LibraryId = library.Id });

        Assert.Equal(JobStatus.Failed, result.Status);

        var checkpoint = _store.TryRead();

        Assert.NotNull(checkpoint);
        Assert.Equal(JobCheckpointStatus.Failed, checkpoint!.Status);

        // 失败状态不该被当成「未完成」去问用户
        Assert.False(JobCheckpointStatus.IsUnfinished(checkpoint.Status));
    }

    /// <summary>
    /// 取消扫描时，快照必须【原样保留】，而且状态仍然是 running。
    ///
    /// ============================================================
    /// 【为什么这条最容易被写错】
    /// ============================================================
    /// 「取消」有两个来源，对用户的意义完全不同：
    ///   · 用户按了界面上的「取消扫描」；
    ///   · 程序正在退出（托盘「退出软件」/ 关机），退出流程顺手取消了任务。
    ///
    /// 两种情况下任务都【确实没做完】。如果这里把它改写成 cancelled，
    /// 第二次启动就不会问用户了 —— 等于把「任务没做完」这件事悄悄抹掉，
    /// 而那正是这个功能要防的。所以宁可多问一次。
    /// </summary>
    [Fact]
    public async Task CancelledScan_KeepsTheCheckpointAsRunning()
    {
        CreateFiles(400);
        var library = AddLibrary();

        IScanSession? session = null;
        var cancelled = false;

        session = _scanner.StartScan(
            new ScanRequest { LibraryId = library.Id },
            new InlineProgress<ScanProgress>(_ =>
            {
                // 等磁盘上真的出现了一份「已经处理过一些」的快照再取消。
                // 这样无论机器快慢，取消点都落在同一个语义位置上。
                if (cancelled || _store.TryRead() is not { ProcessedFiles: > 0 })
                {
                    return;
                }

                cancelled = true;
                session!.Cancel();
            }));

        var result = await session.Completion;

        Assert.True(cancelled, "测试没有在扫描过程中成功取消 —— 文件数太少，扫描已经跑完了。");
        Assert.Equal(JobStatus.Cancelled, result.Status);

        var checkpoint = _store.TryRead();

        Assert.NotNull(checkpoint);
        Assert.Equal(JobCheckpointStatus.Running, checkpoint!.Status);
        Assert.True(checkpoint.ProcessedFiles > 0);
        Assert.True(JobCheckpointStatus.IsUnfinished(checkpoint.Status));
    }

    /// <summary>
    /// 没有给快照存放位置时，扫描必须一切照旧 —— 而且不在磁盘上留任何东西。
    ///
    /// 现有的一大堆扫描单元测试就是这么建的（构造函数只传 database），
    /// 这条测试同时守住「这个新参数是可选的、而且默认什么都不做」。
    /// </summary>
    [Fact]
    public async Task ScanWithoutACheckpointStore_StillWorksAndWritesNothing()
    {
        CreateFiles(20);
        var library = AddLibrary();

        var scanner = new AudioScanService(_database.Service)
        {
            ProgressInterval = TimeSpan.Zero,
        };

        var result = await scanner.ScanAsync(new ScanRequest { LibraryId = library.Id });

        Assert.Equal(JobStatus.Completed, result.Status);
        Assert.Equal(20, result.AddedCount);

        Assert.Null(_store.TryRead());
    }

    // ================================================================
    // 续跑
    // ================================================================

    /// <summary>
    /// ⚠️⚠️ 【本阶段最要紧的一条断言】
    ///
    /// 续跑起点【不参与任何处理判断】。带着它扫一遍，
    /// 结果必须和不带它扫一遍【一模一样】。
    ///
    /// 需求第六条点名了这个坑：文件顺序会变，所以
    /// 「已经处理了 12583 个，那就跳过前 12583 个」是错的 ——
    /// 目录里增删一个文件，第 12583 个就换人了，跳过的会是一批不相干的文件。
    ///
    /// 真正的「不重复处理」由扫描本来就有的大小 + 修改时间增量保证。
    /// 如果有人哪天改成按数字跳过，这条测试会立刻变红。
    /// </summary>
    [Fact]
    public async Task ResumeFrom_DoesNotChangeWhatGetsProcessed()
    {
        CreateFiles(200);
        var library = AddLibrary();

        // ---------- 第一遍：全新扫描，全部新增 ----------
        var first = await _scanner.ScanAsync(new ScanRequest { LibraryId = library.Id });

        Assert.Equal(200, first.AddedCount);
        Assert.Equal(0, first.SkippedCount);

        // ---------- 第二遍：带一个「上次已经处理了 150 个」的起点 ----------
        var withResume = await _scanner.ScanAsync(new ScanRequest
        {
            LibraryId = library.Id,
            ResumeFrom = new JobResumePoint
            {
                TaskType = JobKind.Scan,
                TaskId = "resume-test",
                LibraryId = library.Id,
                ProcessedFiles = 150,
                TotalFiles = 200,
            },
        });

        // ---------- 第三遍：不带起点，同样的库 ----------
        var withoutResume = await _scanner.ScanAsync(new ScanRequest { LibraryId = library.Id });

        // ⭐ 三者的处理结果必须完全一致：一个都没新增，全部跳过。
        Assert.Equal(0, withResume.AddedCount);
        Assert.Equal(200, withResume.SkippedCount);

        Assert.Equal(withoutResume.AddedCount, withResume.AddedCount);
        Assert.Equal(withoutResume.UpdatedCount, withResume.UpdatedCount);
        Assert.Equal(withoutResume.SkippedCount, withResume.SkippedCount);
        Assert.Equal(withoutResume.RestoredCount, withResume.RestoredCount);
        Assert.Equal(withoutResume.ErrorCount, withResume.ErrorCount);
    }

    /// <summary>
    /// 续跑起点【只】影响进度显示：进度条从上次的位置往后画，而且绝不显示超过 100%。
    /// </summary>
    [Fact]
    public async Task ResumeFrom_OnlyChangesTheProgressNumbers()
    {
        CreateFiles(200);
        var library = AddLibrary();

        await _scanner.ScanAsync(new ScanRequest { LibraryId = library.Id });

        ScanProgress? last = null;

        await _scanner.ScanAsync(
            new ScanRequest
            {
                LibraryId = library.Id,
                ResumeFrom = new JobResumePoint
                {
                    TaskType = JobKind.Scan,
                    TaskId = "resume-test",
                    LibraryId = library.Id,
                    ProcessedFiles = 150,
                    TotalFiles = 200,
                },
            },
            new InlineProgress<ScanProgress>(progress => last = progress));

        Assert.NotNull(last);
        Assert.True(last!.IsResumed);
        Assert.Equal(150, last.ResumedFromCount);

        // 从用户视角看：上次 150 + 这次 200 = 350
        Assert.Equal(last.ScannedCount + last.ResumedFromCount, last.EffectiveScannedCount);
        Assert.Equal(350, last.EffectiveScannedCount);

        // 分母是这一遍重新数出来的 200 → 350/200 被 Min 夹到 100，绝不显示超过 100%
        Assert.Equal(100.0, last.ProgressPercent!.Value, 3);
    }

    /// <summary>
    /// ⭐ 完整走一遍需求里的验收场景（Test 4 的核心）：
    ///
    ///   跑到一半被强行结束（断电 / 任务管理器）
    ///     → 磁盘上留下一份 running 的快照
    ///     → 重启后判断出「可以继续」
    ///     → 带着起点接着跑
    ///     → 进度【不从 0 开始】，而且已经落盘的那批文件确实被跳过了。
    ///
    /// ============================================================
    /// ⚠️ 【为什么这里要用 1000 个文件，而不是 100 个】
    /// ============================================================
    /// 扫描不是每写一条就提交一次事务的：<see cref="ScanWorkspace"/> 每累计
    /// <c>DefaultCommitBatchSize</c>（1000）次写操作才提交一批，
    /// 而每个文件要写两次（临时表的「见过」+ Files 表的新增），
    /// 所以大约每 500 个文件才真正落盘一次。
    ///
    /// 也就是说：快照里的 <c>processedFiles</c> 可能比【真正落盘】的记录
    /// 多出最多约 500 个。这不是缺陷，是 <see cref="ScanWorkspace"/> 刻意的取舍 ——
    /// 「宁可丢掉最后不到 1000 条，也不要留下一个写了一半的批次」。
    ///
    /// 于是这条测试必须跨过至少一个提交点，否则「跳过已经处理过的文件」这件事
    /// 根本无从发生（全被回滚了），测试会假红。
    ///
    /// 也正因为如此，续跑的保证【不是】「一个都不重复处理」，
    /// 而是「不会把同一个文件插两次、也不会丢文件」—— 这才是真正要守住的东西。
    /// </summary>
    [Fact]
    public async Task InterruptedScan_ThenResume_DoesNotStartFromTheFirstFile()
    {
        const int fileCount = 1000;
        const long cancelAfter = 600;

        CreateFiles(fileCount);
        var library = AddLibrary();

        // ---------- 第一次：跑到一半被取消（模拟被强杀） ----------
        IScanSession? session = null;
        var cancelled = false;

        session = _scanner.StartScan(
            new ScanRequest { LibraryId = library.Id },
            new InlineProgress<ScanProgress>(_ =>
            {
                // 等到 600 个 —— 那时至少已经提交过一批（约 500 个）真正落盘了。
                if (cancelled || _store.TryRead() is not { ProcessedFiles: >= cancelAfter })
                {
                    return;
                }

                cancelled = true;
                session!.Cancel();
            }));

        var interrupted = await session.Completion;

        Assert.True(cancelled, "测试没能在扫描中途取消 —— 文件数太少。");
        Assert.Equal(JobStatus.Cancelled, interrupted.Status);

        // ---------- 磁盘上留下的那一份，就是「现场」 ----------
        var checkpoint = _store.TryRead();

        Assert.NotNull(checkpoint);
        Assert.Equal(JobCheckpointStatus.Running, checkpoint!.Status);

        var processedBefore = checkpoint.ProcessedFiles;
        Assert.True(processedBefore > 0, "被强杀之前必须已经落过一次盘，否则没有东西可以续。");

        // ---------- 重启：判断要不要问用户 ----------
        var decision = JobResumePolicy.Evaluate(checkpoint, Directory.Exists);

        Assert.True(decision.ShouldPrompt);
        Assert.True(decision.CanResume);

        // 对话框上要显示的那一行「已处理 / 总数」
        Assert.Contains("/", decision.Checkpoint!.ProgressText, StringComparison.Ordinal);

        // ---------- 用户点了「继续任务」 ----------
        ScanProgress? last = null;
        JobCheckpoint? duringResume = null;

        var resumed = await _scanner.ScanAsync(
            new ScanRequest
            {
                LibraryId = library.Id,
                ResumeFrom = JobResumePoint.From(checkpoint),
            },
            new InlineProgress<ScanProgress>(progress =>
            {
                last = progress;

                if (_store.TryRead() is { } snapshot)
                {
                    duringResume = snapshot;
                }
            }));

        Assert.Equal(JobStatus.Completed, resumed.Status);

        // ⭐ 1. 进度不是从 0 开始的
        Assert.NotNull(last);
        Assert.True(last!.IsResumed);
        Assert.Equal(processedBefore, last.ResumedFromCount);
        Assert.True(
            last.EffectiveScannedCount >= processedBefore,
            "续跑之后显示的进度必须从上次的位置往后走，而不是从 0 开始。");

        // ⭐ 2. 续跑沿用了同一个 TaskId —— 两次运行在用户看来是同一条任务
        Assert.NotNull(duringResume);
        Assert.Equal(checkpoint.TaskId, duringResume!.TaskId);

        // ⭐ 3. 上一轮【已经提交落盘】的那批文件确实被跳过了 —— 这就是「没有从头再来」
        //
        // 阈值为什么是「一批的四分之一」而不是「500 条」：
        //   工作区的提交判据是【写操作次数】（默认 1000 次一提交），不是文件数。
        //   而每登记一个新文件会产生 3 次写：记「见过」、插 Files 记录、发稳定身份
        //   （FileAssetMap）。所以一次提交约覆盖 333 个文件。
        //   这里取 250，是「至少有一整批提交真的落了盘」的下界，
        //   不随将来写操作条数的微调而随机失败，同时依然能抓住
        //   「取消时什么都没提交 / 续跑从头再来」这两种真正的错误。
        Assert.True(
            resumed.SkippedCount >= ScanWorkspace.DefaultCommitBatchSize / 4,
            $"上一轮至少提交了一整批记录（约 {ScanWorkspace.DefaultCommitBatchSize / 3} 条），"
            + $"续跑时应该把它们跳过；实际只跳过了 {resumed.SkippedCount} 个。");

        // ⭐ 4. 更要紧的：每个路径最终只有一条记录 —— 既没有重复插入，也没有丢
        Assert.Equal((long)fileCount, CountRecords(library.Id));

        // ⭐ 5. 这一次是真的跑完了 → 快照被删掉
        Assert.Null(_store.TryRead());
    }

    // ================================================================
    // ScanProgress 的续跑算术（纯单元测试）
    // ================================================================

    [Fact]
    public void ScanProgress_WithoutResume_UsesThePlainCount()
    {
        var progress = new ScanProgress { ScannedCount = 25, TotalCount = 100 };

        Assert.False(progress.IsResumed);
        Assert.Equal(25, progress.EffectiveScannedCount);
        Assert.Equal(25.0, progress.ProgressPercent!.Value, 3);
    }

    [Fact]
    public void ScanProgress_WithResume_AddsThePreviousCount()
    {
        var progress = new ScanProgress
        {
            ScannedCount = 25,
            TotalCount = 200,
            IsResumed = true,
            ResumedFromCount = 150,
        };

        Assert.Equal(175, progress.EffectiveScannedCount);
        Assert.Equal(87.5, progress.ProgressPercent!.Value, 3);
    }

    /// <summary>
    /// 上次的位置超过了这一遍数出来的总数（文件被删了）时必须夹住，
    /// 绝不显示超过 100%。
    /// </summary>
    [Fact]
    public void ScanProgress_WithResume_ClampsAtHundredPercent()
    {
        var progress = new ScanProgress
        {
            ScannedCount = 100,
            TotalCount = 200,
            IsResumed = true,
            ResumedFromCount = 150,
        };

        Assert.Equal(100.0, progress.ProgressPercent!.Value, 3);
    }

    [Fact]
    public void ScanProgress_ReturnsNullPercentWhenTheTotalIsUnknown()
    {
        var progress = new ScanProgress { ScannedCount = 25, TotalCount = null };

        Assert.Null(progress.ProgressPercent);
    }

    [Fact]
    public void ScanProgress_WithZeroTotal_IsComplete()
    {
        var progress = new ScanProgress { ScannedCount = 0, TotalCount = 0 };

        Assert.Equal(100.0, progress.ProgressPercent!.Value, 3);
    }

    // ================================================================
    // 辅助
    // ================================================================

    private LibraryModel AddLibrary() => _libraries.AddLibrary("测试音频库", _audio.Root);

    private void CreateFiles(int count)
    {
        for (var index = 0; index < count; index++)
        {
            _audio.CreateFile($"f{index:D4}.wav", sizeInBytes: 64, fill: (byte)index);
        }
    }

    /// <summary>数一下这个音频库在数据库里有多少条记录。</summary>
    private long CountRecords(long libraryId)
    {
        using var connection = _database.Service.OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = "SELECT COUNT(*) FROM Files WHERE LibraryId = $libraryId;";
        command.Parameters.AddWithValue("$libraryId", libraryId);

        return (long)command.ExecuteScalar()!;
    }

    public void Dispose()
    {
        _database.Dispose();
        _audio.Dispose();
        _data.Dispose();
    }
}

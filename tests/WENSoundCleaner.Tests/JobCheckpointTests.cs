using System.IO;
using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 托盘提示文字的测试。
///
/// 重点是那个【长度上限】：超了不是被截断，而是直接抛异常，
/// 而抛异常的时刻恰好是后台任务在跑的时候。
/// </summary>
public sealed class TrayTooltipTests
{
    [Fact]
    public void Build_PutsTheProductNameOnTheFirstLine()
    {
        var text = TrayTooltip.Build("正在扫描：1 / 2");

        var lines = text.Split('\n');

        Assert.Equal(2, lines.Length);
        Assert.Equal(TrayTooltip.ProductName, lines[0]);
        Assert.Equal("正在扫描：1 / 2", lines[1]);
    }

    [Fact]
    public void Build_SkipsEmptyLines()
    {
        var text = TrayTooltip.Build("就绪", null, "   ", string.Empty);

        Assert.Equal(TrayTooltip.Build("就绪"), text);
    }

    /// <summary>
    /// 上限本身必须是实测出来的那个数。
    ///
    /// 写死成 127 而不是「< 128」是有意的：这条断言的意义就在于
    /// 有人凭记忆把它改回 63 时，测试会当场变红。
    /// </summary>
    [Fact]
    public void MaxLength_IsTheMeasuredLimit()
    {
        Assert.Equal(127, TrayTooltip.MaxLength);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(126)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(500)]
    public void Truncate_NeverExceedsTheLimit(int length)
    {
        var text = new string('扫', length);

        var truncated = TrayTooltip.Truncate(text);

        Assert.True(
            truncated.Length <= TrayTooltip.MaxLength,
            $"截断后长度 {truncated.Length} 超过了上限 {TrayTooltip.MaxLength}。");

        if (length <= TrayTooltip.MaxLength)
        {
            Assert.Equal(text, truncated);
        }
        else
        {
            Assert.EndsWith("…", truncated, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Truncate_SupportsACustomLimit()
    {
        var truncated = TrayTooltip.Truncate(new string('x', 200), TrayTooltip.MaxBalloonTitleLength);

        Assert.Equal(TrayTooltip.MaxBalloonTitleLength, truncated.Length);
        Assert.EndsWith("…", truncated, StringComparison.Ordinal);
    }

    /// <summary>气泡标题的上限必须比悬停提示短 —— 它们走的是两个不同的 Win32 缓冲区。</summary>
    [Fact]
    public void BalloonLimits_AreShorterThanTheTooltipLimit()
    {
        Assert.True(TrayTooltip.MaxBalloonTitleLength < TrayTooltip.MaxLength);
        Assert.True(TrayTooltip.MaxBalloonTextLength > TrayTooltip.MaxBalloonTitleLength);
    }

    [Fact]
    public void ProgressLine_ShowsTheTotalWhenItIsKnown()
    {
        Assert.Equal("正在扫描：12,583 / 86,421", TrayTooltip.ProgressLine("正在扫描", 12583, 86421));
    }

    [Fact]
    public void ProgressLine_OmitsTheTotalWhenItIsUnknown()
    {
        Assert.Equal("正在扫描：12,583", TrayTooltip.ProgressLine("正在扫描", 12583, null));
    }
}

/// <summary>
/// 进度快照文件的读写。
/// </summary>
public sealed class JobCheckpointStoreTests
{
    [Fact]
    public void TryRead_ReturnsNullWhenTheFileDoesNotExist()
    {
        using var directory = new TempDirectory();

        var store = new JobCheckpointStore(Path.Combine(directory.Root, "pending-task.json"));

        Assert.Null(store.TryRead());
    }

    /// <summary>
    /// 存进去再读出来，内容必须一模一样 —— 而且 JSON 里的字段名
    /// 必须是需求里写的那一套 camelCase 名字。
    /// </summary>
    [Fact]
    public void TrySave_ThenTryRead_RoundTripsEveryField()
    {
        using var directory = new TempDirectory();

        var path = Path.Combine(directory.Root, "pending-task.json");
        var store = new JobCheckpointStore(path);

        var startedAt = new DateTime(2026, 9, 30, 14, 3, 5);

        var checkpoint = new JobCheckpoint
        {
            TaskType = JobKind.Scan,
            TaskId = "scan-20260930140305-abc123",
            Status = JobCheckpointStatus.Running,
            StartedAt = startedAt,
            LibraryId = 7,
            LibraryName = "测试音频库",
            RootPaths = ["E:\\SFX"],
            TotalFiles = 86421,
            ProcessedFiles = 12583,
            SuccessFiles = 12304,
            FailedFiles = 135,
            SkippedFiles = 73982,
            Progress = 14.56,
            Stage = "正在扫描",
            LastProcessedPath = "E:\\SFX\\a.wav",
        };

        Assert.True(store.TrySave(checkpoint));

        var read = store.TryRead();

        Assert.NotNull(read);
        Assert.Equal(JobKind.Scan, read!.TaskType);
        Assert.Equal("scan-20260930140305-abc123", read.TaskId);
        Assert.Equal(JobCheckpointStatus.Running, read.Status);
        Assert.Equal(startedAt, read.StartedAt);
        Assert.Equal(7, read.LibraryId);
        Assert.Equal("测试音频库", read.LibraryName);
        Assert.Equal(["E:\\SFX"], read.RootPaths);
        Assert.Equal(86421, read.TotalFiles);
        Assert.Equal(12583, read.ProcessedFiles);
        Assert.Equal(12304, read.SuccessFiles);
        Assert.Equal(135, read.FailedFiles);
        Assert.Equal(73982, read.SkippedFiles);
        Assert.Equal(14.56, read.Progress);
        Assert.Equal("正在扫描", read.Stage);
        Assert.Equal("E:\\SFX\\a.wav", read.LastProcessedPath);

        // TrySave 会刷新 UpdatedAt，它必须落在开始时间之后
        Assert.True(read.UpdatedAt >= startedAt);
    }

    /// <summary>
    /// 落盘用的字段名必须是需求里给的那一套。换个名字就等于
    /// 「别人照着需求文档去读这个文件」读不到东西。
    /// </summary>
    [Fact]
    public void TrySave_UsesTheCamelCaseFieldNamesFromTheRequirement()
    {
        using var directory = new TempDirectory();

        var path = Path.Combine(directory.Root, "pending-task.json");
        var store = new JobCheckpointStore(path);

        store.TrySave(new JobCheckpoint { TaskType = JobKind.Scan });

        var json = File.ReadAllText(path);

        string[] required =
        [
            "\"taskType\"", "\"taskId\"", "\"status\"", "\"startedAt\"", "\"updatedAt\"",
            "\"libraryId\"", "\"libraryName\"", "\"rootPaths\"", "\"totalFiles\"",
            "\"processedFiles\"", "\"successFiles\"", "\"failedFiles\"", "\"skippedFiles\"",
            "\"progress\"", "\"stage\"", "\"lastProcessedPath\"", "\"errorMessage\"",
        ];

        foreach (var field in required)
        {
            Assert.Contains(field, json, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// 文件坏掉时必须当成「没有快照」，【绝不】抛异常。
    ///
    /// 这个方法是启动流程调的，而它要回答的问题只是「有没有未完成的任务」，
    /// 不是「磁盘健康不健康」。让它抛异常 = 用户看到「程序启动就崩」，
    /// 而且会以为是自己上次强退把软件搞坏了。
    /// </summary>
    [Fact]
    public void TryRead_TreatsGarbageAsNoCheckpoint()
    {
        using var directory = new TempDirectory();

        var path = Path.Combine(directory.Root, "pending-task.json");
        var store = new JobCheckpointStore(path);

        File.WriteAllText(path, "{ 这不是合法 JSON");

        Assert.Null(store.TryRead());
    }

    [Fact]
    public void TryRead_TreatsAnEmptyFileAsNoCheckpoint()
    {
        using var directory = new TempDirectory();

        var path = Path.Combine(directory.Root, "pending-task.json");
        var store = new JobCheckpointStore(path);

        File.WriteAllText(path, string.Empty);

        Assert.Null(store.TryRead());
    }

    [Fact]
    public void TryDelete_RemovesTheFileAndLeavesNoTemporaryFileBehind()
    {
        using var directory = new TempDirectory();

        var path = Path.Combine(directory.Root, "pending-task.json");
        var store = new JobCheckpointStore(path);

        store.TrySave(new JobCheckpoint { TaskType = JobKind.Scan });

        Assert.True(File.Exists(path));

        Assert.True(store.TryDelete());

        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"), "替换用的临时文件必须一起清掉。");
        Assert.Null(store.TryRead());

        // 再删一次也必须成功（文件已经不在了）
        Assert.True(store.TryDelete());
    }

    /// <summary>
    /// 保存不能留下临时文件：写失败时磁盘上也不能有半截的正式文件。
    /// </summary>
    [Fact]
    public void TrySave_DoesNotLeaveATemporaryFileBehind()
    {
        using var directory = new TempDirectory();

        var path = Path.Combine(directory.Root, "pending-task.json");
        var store = new JobCheckpointStore(path);

        store.TrySave(new JobCheckpoint { TaskType = JobKind.Scan });

        Assert.True(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    /// <summary>
    /// 覆盖写：第二次保存之后读到的必须是【第二份】，而不是第一份。
    /// </summary>
    [Fact]
    public void TrySave_OverwritesThePreviousCheckpoint()
    {
        using var directory = new TempDirectory();

        var store = new JobCheckpointStore(Path.Combine(directory.Root, "pending-task.json"));

        store.TrySave(new JobCheckpoint { TaskType = JobKind.Scan, ProcessedFiles = 100 });
        store.TrySave(new JobCheckpoint { TaskType = JobKind.Scan, ProcessedFiles = 200 });

        var read = store.TryRead();

        Assert.NotNull(read);
        Assert.Equal(200, read!.ProcessedFiles);
    }
}

/// <summary>
/// 进度快照的节流保存。
///
/// 需求要求「不要每处理一个文件就写一次磁盘」，而是
/// 「每 N 个文件 或 每固定时间间隔，二者满足其一」。
/// </summary>
public sealed class JobCheckpointSaverTests
{
    [Fact]
    public void ReportProcessed_SavesOnlyAfterTheFileInterval()
    {
        using var directory = new TempDirectory();

        var store = new JobCheckpointStore(Path.Combine(directory.Root, "pending-task.json"));

        // 时间条件设成 1 小时，保证这一次只可能被「文件数」触发。
        var saver = new JobCheckpointSaver(store, fileInterval: 3, timeInterval: TimeSpan.FromHours(1));

        var checkpoint = new JobCheckpoint { TaskType = JobKind.Scan, Status = JobCheckpointStatus.Running };

        // 每 3 个落盘一次，所以第 3、6、9… 次返回 true，其余返回 false。
        Assert.False(saver.ReportProcessed(checkpoint));
        Assert.False(saver.ReportProcessed(checkpoint));

        Assert.True(saver.ReportProcessed(checkpoint), "第 3 个必须落盘。");
        Assert.Equal(1, saver.SaveCount);

        // ⚠️ 落盘之后计数器【归零】，所以要再攒满 3 个才会写第二次 ——
        // 不是「每 3 个里挑一个」那么简单。
        Assert.False(saver.ReportProcessed(checkpoint));
        Assert.False(saver.ReportProcessed(checkpoint));
        Assert.Equal(1, saver.SaveCount);

        Assert.True(saver.ReportProcessed(checkpoint), "第 6 个必须落盘。");
        Assert.Equal(2, saver.SaveCount);

        // 落盘次数远小于报告次数 —— 这就是节流本身
        Assert.True(saver.SaveCount < 6);
    }

    /// <summary>
    /// 时间条件单独也能触发保存 —— 否则卡在一个巨大文件上时，
    /// 可能几十秒都不落盘一次，断电就白干了。
    /// </summary>
    [Fact]
    public void ReportProcessed_SavesOnTheTimeIntervalAlone()
    {
        using var directory = new TempDirectory();

        var store = new JobCheckpointStore(Path.Combine(directory.Root, "pending-task.json"));

        // 文件数条件设成一百万，永远不可能触发。
        var saver = new JobCheckpointSaver(store, fileInterval: 1_000_000, timeInterval: TimeSpan.Zero);

        var checkpoint = new JobCheckpoint { TaskType = JobKind.Scan };

        Assert.True(
            saver.ReportProcessed(checkpoint),
            "文件数没到，但时间条件满足了，也必须落盘。");

        Assert.True(File.Exists(store.FilePath));
    }

    [Fact]
    public void SaveNow_IgnoresTheThrottle()
    {
        using var directory = new TempDirectory();

        var store = new JobCheckpointStore(Path.Combine(directory.Root, "pending-task.json"));
        var saver = new JobCheckpointSaver(store, fileInterval: 100, timeInterval: TimeSpan.FromHours(1));

        var checkpoint = new JobCheckpoint { TaskType = JobKind.Scan, ProcessedFiles = 42 };

        Assert.True(saver.SaveNow(checkpoint));
        Assert.Equal(1, saver.SaveCount);

        var read = store.TryRead();

        Assert.NotNull(read);
        Assert.Equal(42, read!.ProcessedFiles);
    }

    [Fact]
    public void Clear_RemovesTheCheckpoint()
    {
        using var directory = new TempDirectory();

        var store = new JobCheckpointStore(Path.Combine(directory.Root, "pending-task.json"));
        var saver = new JobCheckpointSaver(store);

        saver.SaveNow(new JobCheckpoint { TaskType = JobKind.Scan });
        Assert.True(File.Exists(store.FilePath));

        Assert.True(saver.Clear());
        Assert.False(File.Exists(store.FilePath));
    }

    /// <summary>默认值就是需求里写的「每 100 个文件 或 每 3 秒」。</summary>
    [Fact]
    public void Defaults_MatchTheRequirement()
    {
        Assert.Equal(100, JobCheckpointSaver.DefaultFileInterval);
        Assert.Equal(TimeSpan.FromSeconds(3), JobCheckpointSaver.DefaultTimeInterval);
    }
}

/// <summary>
/// 「要不要问用户继续上次的任务」的判断。
///
/// 这个类是纯逻辑：磁盘上目录在不在是由调用方传进来的函数回答的，
/// 所以测试可以构造出「盘符没接上」这种场景。
/// </summary>
public sealed class JobResumePolicyTests
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;

    [Fact]
    public void Evaluate_ReturnsNoWhenThereIsNoCheckpoint()
    {
        Assert.False(JobResumePolicy.Evaluate(null, AlwaysExists).ShouldPrompt);
    }

    [Theory]
    [InlineData(JobCheckpointStatus.Completed)]
    [InlineData(JobCheckpointStatus.Cancelled)]
    [InlineData(JobCheckpointStatus.Failed)]
    public void Evaluate_ReturnsNoForAnyFinishedStatus(string status)
    {
        var checkpoint = new JobCheckpoint
        {
            TaskType = JobKind.Scan,
            Status = status,
            ProcessedFiles = 100,
            RootPaths = ["E:\\SFX"],
        };

        Assert.False(
            JobResumePolicy.Evaluate(checkpoint, AlwaysExists).ShouldPrompt,
            "已经结束的任务不该再问用户「要不要继续」。");
    }

    [Fact]
    public void Evaluate_ReturnsNoForAnUnknownTaskType()
    {
        var checkpoint = new JobCheckpoint
        {
            TaskType = "something-else",
            Status = JobCheckpointStatus.Running,
            ProcessedFiles = 100,
            RootPaths = ["E:\\SFX"],
        };

        Assert.False(JobResumePolicy.Evaluate(checkpoint, AlwaysExists).ShouldPrompt);
    }

    /// <summary>
    /// 一个单位都没处理过的「任务」没有可续的价值 ——
    /// 那几乎肯定是刚点下按钮就被强退了，重新开始更干净。
    /// </summary>
    [Fact]
    public void Evaluate_ReturnsNoWhenNothingWasProcessed()
    {
        var checkpoint = new JobCheckpoint
        {
            TaskType = JobKind.Scan,
            Status = JobCheckpointStatus.Running,
            ProcessedFiles = 0,
            RootPaths = ["E:\\SFX"],
        };

        Assert.False(JobResumePolicy.Evaluate(checkpoint, AlwaysExists).ShouldPrompt);
    }

    [Fact]
    public void Evaluate_AsksButCannotResumeWhenNoRootPathWasRecorded()
    {
        var checkpoint = new JobCheckpoint
        {
            TaskType = JobKind.Scan,
            Status = JobCheckpointStatus.Running,
            ProcessedFiles = 12583,
            RootPaths = [],
        };

        var decision = JobResumePolicy.Evaluate(checkpoint, AlwaysExists);

        Assert.True(decision.ShouldPrompt);
        Assert.False(decision.CanResume);
        Assert.False(string.IsNullOrWhiteSpace(decision.Message));
    }

    /// <summary>
    /// 盘符没接上：仍然要问（否则用户以为任务凭空消失了），
    /// 但【不能】继续。
    /// </summary>
    [Fact]
    public void Evaluate_AsksButCannotResumeWhenTheRootPathIsGone()
    {
        var checkpoint = new JobCheckpoint
        {
            TaskType = JobKind.Scan,
            Status = JobCheckpointStatus.Running,
            ProcessedFiles = 12583,
            RootPaths = ["H:\\Offline"],
        };

        var decision = JobResumePolicy.Evaluate(checkpoint, _ => false);

        Assert.True(decision.ShouldPrompt);
        Assert.False(decision.CanResume);
        Assert.Contains("H:\\Offline", decision.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Evaluate_CanResumeWhenEverythingIsInPlace()
    {
        var checkpoint = new JobCheckpoint
        {
            TaskType = JobKind.Scan,
            Status = JobCheckpointStatus.Running,
            ProcessedFiles = 12583,
            TotalFiles = 86421,
            RootPaths = ["E:\\SFX"],
        };

        var decision = JobResumePolicy.Evaluate(checkpoint, AlwaysExists);

        Assert.True(decision.ShouldPrompt);
        Assert.True(decision.CanResume);
        Assert.Same(checkpoint, decision.Checkpoint);

        // 界面要显示「12,583 / 86,421」这一行
        Assert.Equal("12,583 / 86,421", decision.Checkpoint!.ProgressText);
    }

    /// <summary>
    /// 只要有【一个】根目录不在了就不能继续 —— 半跑一遍比不跑更糟。
    /// </summary>
    [Fact]
    public void Evaluate_RequiresEveryRootPathToExist()
    {
        var checkpoint = new JobCheckpoint
        {
            TaskType = JobKind.Scan,
            Status = JobCheckpointStatus.Running,
            ProcessedFiles = 100,
            RootPaths = ["E:\\SFX", "F:\\Backup"],
        };

        var decision = JobResumePolicy.Evaluate(checkpoint, path => path == "E:\\SFX");

        Assert.True(decision.ShouldPrompt);
        Assert.False(decision.CanResume);
        Assert.Contains("F:\\Backup", decision.Message, StringComparison.Ordinal);
    }
}

/// <summary>
/// 任务种类常量。
/// </summary>
public sealed class JobKindTests
{
    [Fact]
    public void IsKnown_AcceptsTheDeclaredKindsOnly()
    {
        Assert.True(JobKind.IsKnown(JobKind.Scan));
        Assert.True(JobKind.IsKnown(JobKind.Hash));

        Assert.False(JobKind.IsKnown(null));
        Assert.False(JobKind.IsKnown(string.Empty));
        Assert.False(JobKind.IsKnown("SCAN"));
        Assert.False(JobKind.IsKnown("something-else"));
    }

    [Fact]
    public void DisplayName_FallsBackToAGenericLabel()
    {
        Assert.Equal("音效库扫描", JobKind.DisplayName(JobKind.Scan));
        Assert.Equal("Hash 计算", JobKind.DisplayName(JobKind.Hash));
        Assert.Equal("后台任务", JobKind.DisplayName("unknown"));
    }
}

/// <summary>
/// 托盘右键菜单的【定义】。
///
/// 需求点名规定了菜单里必须有哪几项，所以这里逐项断言 ——
/// 菜单的文字和顺序放在 Core 而不是托盘实现里，正是为了让这条能测。
/// </summary>
public sealed class TrayMenuTests
{
    [Fact]
    public void ItemLabels_ContainExactlyTheRequiredEntries()
    {
        string[] required = ["显示主界面", "隐藏主界面", "当前任务状态", "退出软件"];

        Assert.Equal(required, TrayMenu.ItemLabels);
    }

    [Fact]
    public void Layout_SeparatesTheDestructiveExitFromTheRest()
    {
        // 「退出软件」是唯一会结束程序的动作，必须和别的项隔开一条分隔线 ——
        // 免得用户想点「当前任务状态」时手一滑把程序关了。
        var layout = TrayMenu.Layout;

        var exitIndex = layout.ToList().IndexOf(TrayMenu.Exit);

        Assert.True(exitIndex > 0);
        Assert.Null(layout[exitIndex - 1]);
    }

    [Fact]
    public void Layout_ShowsAndHidesTheWindowNextToEachOther()
    {
        var layout = TrayMenu.Layout.ToList();

        Assert.Equal(layout.IndexOf(TrayMenu.ShowWindow) + 1, layout.IndexOf(TrayMenu.HideWindow));
    }
}

/// <summary>
/// 界面偏好设置文件（「关闭提示不再显示」）。
/// </summary>
public sealed class UiSettingsStoreTests
{
    [Fact]
    public void Load_ReturnsDefaultsWhenTheFileIsMissing()
    {
        using var directory = new TempDirectory();

        var store = new UiSettingsStore(Path.Combine(directory.Root, "ui-settings.json"));

        Assert.False(store.Load().SuppressCloseToTrayHint);
    }

    [Fact]
    public void Save_ThenLoad_RoundTripsTheFlag()
    {
        using var directory = new TempDirectory();

        var store = new UiSettingsStore(Path.Combine(directory.Root, "ui-settings.json"));

        Assert.True(store.Save(new UiSettings { SuppressCloseToTrayHint = true }));

        Assert.True(store.Load().SuppressCloseToTrayHint);
    }

    [Fact]
    public void Load_TreatsGarbageAsDefaults()
    {
        using var directory = new TempDirectory();

        var path = Path.Combine(directory.Root, "ui-settings.json");
        var store = new UiSettingsStore(path);

        File.WriteAllText(path, "not json at all");

        Assert.False(store.Load().SuppressCloseToTrayHint);
    }
}

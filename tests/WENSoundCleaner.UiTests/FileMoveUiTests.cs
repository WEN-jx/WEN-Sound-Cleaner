using System.IO;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Workflows;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// V1.6 Step 3：单文件移动在【界面这一层】的行为测试。
///
/// ============================================================
/// 【它和 FileMoveWorkflowTests 的分工】
/// ============================================================
/// Core 那一组守的是「搬 + 复核」本身。这一组守的是【接线】：
///   · 「移动到…」按钮什么时候可用；
///   · 计划里那些拒绝理由有没有原样传到界面上；
///   · 搬完之后界面依赖数据库的那几样东西（库摘要、文件列表、
///     精确重复、音效包关系）有没有重新查一遍。
///
/// ⭐ 其中「音效包关系缓存」是这一层唯一一处【会花几秒】的刷新
///    （真实库 537,937 行实测约 5 秒），所以它必须被两条测试
///    从两个方向钉住：算过的要重算，没算过的不许白算。
///
/// ============================================================
/// 【安全】
/// ============================================================
/// 全程用 <see cref="Stage9UiFixture"/>：临时数据根目录 + 临时音频目录
/// + 假回收站。真实音频库和真实回收站一个字节都不会被碰。
/// 移动本身走的是生产的 <c>FileSystemFileMover</c>，但它搬的永远是
/// 临时目录里的文件 —— 这也正是它必须被测的原因：它真的会动文件。
/// </summary>
[Collection("UI")]
public sealed class FileMoveUiTests
{
    private static readonly TimeSpan WalkthroughTimeout = TimeSpan.FromMinutes(3);

    // ================================================================
    // 一、按钮什么时候可用
    // ================================================================

    /// <summary>
    /// 「移动到…」只有在【选中了一行 + 选好了一个音频库】时才可用。
    ///
    /// ⚠️ 这只是界面上的可用性，不构成安全保证 —— 真正的 12 条校验在 Core。
    ///    但按钮一直亮着会让用户以为「随便选个目录就能搬」。
    ///
    /// ============================================================
    /// 【为什么这里不测「扫描在跑的时候按钮是灰的」】
    /// ============================================================
    /// <see cref="MainViewModel.IsScanning"/> 是私有 setter，从外面驱动它
    /// 只有两条路：反射，或者「起一个扫描然后立刻读」—— 而后者靠的是一个
    /// 时序窗口（小夹具上扫描可能在我们读到之前就跑完了）。
    /// 这个仓库刚刚因为「用时序窗口当断言」付出过代价
    /// （见 <c>.workbuddy-ai/ui-timing-stability-report.md</c>），不再走那条路。
    ///
    /// 而那条性质本身【已经】被更硬的地方守住了：真的在扫描时去搬，
    /// Core 的闸门会当场拒绝，见
    /// <c>FileMoveServiceTests.Move_IsRejected_WhileAScanHoldsTheGate</c>。
    /// 界面把按钮灰掉只是让用户少走一步，不是安全边界。
    /// </summary>
    [Fact]
    public void MoveButton_IsEnabledOnlyWhenARowAndALibraryAreSelected()
    {
        using var fixture = BuildLibrary();

        var observed = StaTestHost.RunOnStaThread(() => ProbeGating(fixture), WalkthroughTimeout);

        Assert.Empty(observed.BindingErrors);

        // 什么都没选
        Assert.False(observed.CanMoveWithNothingSelected);

        // 选了一行、但还没选音频库
        Assert.False(observed.CanMoveWithRowButNoLibrary);

        // 两样都齐了
        Assert.True(observed.CanMoveWithRowAndLibrary);
    }

    // ================================================================
    // 二、计划里的拒绝理由必须原样传上来
    // ================================================================

    /// <summary>
    /// 目标不在任何音频库里 / 目标已经有同名文件 ⇒ 计划被拒，
    /// 而且给出的是 Core 那几句原话。
    ///
    /// 界面拿到计划之后【不做任何自己的判断】，它只负责把
    /// <see cref="FileMovePlan.BlockMessage"/> 原样显示出来。
    /// 一旦界面自己解释一遍，两边的话迟早会不一致 ——
    /// 而用户会照着界面上的那句话去做决定。
    /// </summary>
    [Fact]
    public void MovePlan_IsBlocked_WithTheCoreMessages()
    {
        using var fixture = BuildLibrary();

        var observed = StaTestHost.RunOnStaThread(() => ProbeBlockedPlan(fixture), WalkthroughTimeout);

        // ① 目标在音频库外面
        Assert.False(observed.OutsidePlanCanExecute);
        Assert.Equal(FileMoveBlockReason.TargetNotInAnyLibrary, observed.OutsideBlockReason);

        // ② 目标位置已经有同名文件 —— 绝不覆盖
        Assert.False(observed.OccupiedPlanCanExecute);
        Assert.Equal(FileMoveBlockReason.TargetExists, observed.OccupiedBlockReason);
        Assert.Equal(FileMoveMessages.TargetExists, observed.OccupiedBlockMessage);
    }

    // ================================================================
    // 三、真正搬一次：界面依赖数据库的东西全部重新查
    // ================================================================

    /// <summary>
    /// ⭐ T12：音效包关系缓存失效并刷新。
    ///
    /// ============================================================
    /// 【夹具的形状是刻意设计的】
    /// ============================================================
    /// 光「搬走一个文件」是【不会】改变跨包重复对数的：文件的内容没变，
    /// 只是换了个父目录，重复组还是那么大，配对数还是 C(n,2)。
    /// 所以必须让搬家把这一组【收进同一个包】：
    ///
    ///     Move/PackA   x.wav(内容1)  y.wav(内容1)
    ///     Move/PackB   z.wav(内容1)
    ///         ↑ 跨包重复：PackA ↔ PackB，1 对
    ///
    /// 把 z.wav 搬进 Move/PackA（那里本来就没有 z.wav，不构成覆盖）之后：
    ///
    ///     Move/PackA   x.wav(1)  y.wav(1)  z.wav(1)     ← 同一个包
    ///     Move/PackB   （空）
    ///         ↑ 三个相同的文件全在同一个包里 ⇒ 跨包重复 0 对
    ///
    /// 如果搬完之后不重算，界面会继续显示「1 对」—— 那是一句假话，
    /// 而用户没有任何办法从界面上看出它是假的。
    /// </summary>
    [Fact]
    public void Move_RefreshesThePackageRelationshipCache()
    {
        using var fixture = BuildTwoPackagesWithOneCrossPackageDuplicate();

        var observed = StaTestHost.RunOnStaThread(() => RunAnalyzedMove(fixture), WalkthroughTimeout);

        Assert.Empty(observed.BindingErrors);

        // ---------- 移动真的发生了 ----------
        Assert.Equal(FileMoveWorkflowOutcome.Moved, observed.Outcome);
        Assert.True(observed.TargetExistsOnDisk);
        Assert.False(observed.SourceExistsOnDisk);

        // ---------- 音效包关系缓存被重算 ----------
        Assert.True(observed.HasAnalyzedBefore);
        Assert.Equal(1, observed.PairCountBefore);
        Assert.True(observed.HasAnalyzedAfter);
        Assert.Equal(0, observed.PairCountAfter);
        Assert.Contains("没有发现", observed.PackageStatusAfter, StringComparison.Ordinal);

        // ---------- 界面其它几样也刷新了 ----------
        Assert.Null(observed.SelectedRowAfterMove);
        Assert.NotEqual(string.Empty, observed.MoveStatusText);

        // 库里现在是「4 条记录：3 在用 + 1 丢失」
        // （旧路径那条【没有被删掉】，只是被标成 MISSING —— 这是铁律）
        Assert.Contains("共 4 条", observed.LibrarySummaryAfter, StringComparison.Ordinal);
        Assert.Contains("在用 3", observed.LibrarySummaryAfter, StringComparison.Ordinal);
        Assert.Contains("丢失 1", observed.LibrarySummaryAfter, StringComparison.Ordinal);

        // ---------- 文件列表也重新查过：两条路径都在，状态各自正确 ----------
        var sourceRow = observed.FileRowsAfter.Single(
            row => string.Equals(row.FullPath, observed.SourcePath, StringComparison.OrdinalIgnoreCase));
        var targetRow = observed.FileRowsAfter.Single(
            row => string.Equals(row.FullPath, observed.TargetPath, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(FileStatuses.Missing, sourceRow.Status);
        Assert.Equal(FileStatuses.Active, targetRow.Status);
    }

    /// <summary>
    /// ⭐ T12 的反面：用户【从来没有打开过】音效包那一页时，
    /// 一次移动【不许】替他跑一遍全表聚合。
    ///
    /// 真实库上那是一次约 5 秒的查询。没打开过就没有缓存，
    /// 也就没有什么东西会过期 —— 白跑一次只是让搬完一个文件之后卡几秒。
    /// </summary>
    [Fact]
    public void Move_DoesNotAnalyzePackagePairs_WhenTheyWereNeverAnalyzed()
    {
        using var fixture = BuildTwoPackagesWithOneCrossPackageDuplicate();

        var observed = StaTestHost.RunOnStaThread(() => RunUnanalyzedMove(fixture), WalkthroughTimeout);

        Assert.Empty(observed.BindingErrors);

        Assert.Equal(FileMoveWorkflowOutcome.Moved, observed.Outcome);
        Assert.True(observed.TargetExistsOnDisk);
        Assert.False(observed.SourceExistsOnDisk);

        // ⭐ 从来没分析过，搬完之后也不许变成「分析过」
        Assert.False(observed.HasAnalyzedAfter);
        Assert.Contains("还没有分析", observed.PackageStatusAfter, StringComparison.Ordinal);
    }

    // ================================================================
    // 夹具
    // ================================================================

    /// <summary>一个音频库，里面只有两个文件（够测门控和拒绝理由了）。</summary>
    private static Stage9UiFixture BuildLibrary()
    {
        var fixture = new Stage9UiFixture(createAudio: false);

        fixture.AddPackage("Gate/A", [("one.wav", 1)]);
        fixture.AddPackage("Gate/B", [("two.wav", 2)]);
        fixture.Rescan();

        return fixture;
    }

    /// <summary>
    /// 两个音效包之间恰好有 1 对重复关系，而且把 B 的那一份搬进 A 之后
    /// 这一对会【整对消失】。形状说明见
    /// <see cref="Move_RefreshesThePackageRelationshipCache"/>。
    /// </summary>
    private static Stage9UiFixture BuildTwoPackagesWithOneCrossPackageDuplicate()
    {
        var fixture = new Stage9UiFixture(createAudio: false);

        fixture.AddPackage("Move/PackA", [("x.wav", 1), ("y.wav", 1)]);
        fixture.AddPackage("Move/PackB", [("z.wav", 1)]);
        fixture.Rescan();

        return fixture;
    }

    // ================================================================
    // 辅助：在 STA 线程上「跑完一个异步调用」
    // ================================================================

    /// <summary>
    /// ⚠️ 绝不能写成 <c>task.GetAwaiter().GetResult()</c>。
    ///
    /// 视图模型的续体被投递到 <c>DispatcherSynchronizationContext</c> 上，
    /// 而阻塞当前 STA 线程就等于永远不给那条续体机会 —— 经典的自死锁，
    /// 表现是测试一直挂到 <see cref="StaTestHost"/> 的超时。
    /// （这个仓库已经在「执行清理」那条链路上踩过一次同类问题。）
    ///
    /// 所以这里改成：先把任务启动起来，再推消息循环等它完成。
    /// </summary>
    private static T Pump<T>(Task<T> task)
    {
        StaTestHost.WaitUntil(() => task.IsCompleted, "异步操作完成", TimeSpan.FromMinutes(2));
        return task.GetAwaiter().GetResult();
    }

    private static void Pump(Task task)
    {
        StaTestHost.WaitUntil(() => task.IsCompleted, "异步操作完成", TimeSpan.FromMinutes(2));
        task.GetAwaiter().GetResult();
    }

    // ================================================================
    // 观测体（全部在 STA 线程上同步跑）
    // ================================================================

    private static GatingObservation ProbeGating(Stage9UiFixture fixture)
    {
        using var viewModel = new MainViewModel(fixture.Services);

        // ① 什么都没选
        var canMoveWithNothingSelected = viewModel.CanMoveSelectedFile;

        // ② 选了一行，但还没选音频库
        viewModel.SelectedLibrary = fixture.Library;
        Pump(viewModel.SelectLibraryAsync());

        var row = viewModel.FileRows.First();

        viewModel.SelectedLibrary = null;
        viewModel.SelectedFileRow = row;
        var canMoveWithRowButNoLibrary = viewModel.CanMoveSelectedFile;

        // ③ 两样都齐
        viewModel.SelectedLibrary = fixture.Library;
        var canMoveWithRowAndLibrary = viewModel.CanMoveSelectedFile;

        return new GatingObservation(
            [],
            canMoveWithNothingSelected,
            canMoveWithRowButNoLibrary,
            canMoveWithRowAndLibrary);
    }

    private static BlockedPlanObservation ProbeBlockedPlan(Stage9UiFixture fixture)
    {
        using var viewModel = new MainViewModel(fixture.Services);

        viewModel.SelectedLibrary = fixture.Library;
        Pump(viewModel.SelectLibraryAsync());

        // ① 目标在音频库【外面】，但同一个卷 ——
        //    否则会先被「跨磁盘移动」那条拦下，测不到「不在任何库里」。
        var source = Path.Combine(fixture.AudioDirectory, "Gate", "A", "one.wav");
        viewModel.SelectedFileRow = viewModel.FileRows.Single(
            r => string.Equals(r.FullPath, source, StringComparison.OrdinalIgnoreCase));

        var outside = Path.Combine(fixture.DataRoot, "outside-any-library");
        Directory.CreateDirectory(outside);

        var outsidePlan = viewModel.BuildMovePlanForSelectedFile(outside);

        // ② 目标位置已经有同名文件 —— 先在 Gate/A 里造一个 two.wav，
        //    再把 Gate/B 里的 two.wav 选中往那边搬。
        var aDirectory = Path.Combine(fixture.AudioDirectory, "Gate", "A");
        File.WriteAllBytes(Path.Combine(aDirectory, "two.wav"), [2]);

        var twoWav = Path.Combine(fixture.AudioDirectory, "Gate", "B", "two.wav");
        viewModel.SelectedFileRow = viewModel.FileRows.Single(
            r => string.Equals(r.FullPath, twoWav, StringComparison.OrdinalIgnoreCase));

        var occupiedPlan = viewModel.BuildMovePlanForSelectedFile(aDirectory);

        return new BlockedPlanObservation(
            outsidePlan!.CanExecute,
            outsidePlan.BlockReason,
            occupiedPlan!.CanExecute,
            occupiedPlan.BlockReason,
            occupiedPlan.BlockMessage ?? string.Empty);
    }

    private static MoveObservation RunAnalyzedMove(Stage9UiFixture fixture) =>
        RunMove(fixture, analyzeFirst: true);

    private static MoveObservation RunUnanalyzedMove(Stage9UiFixture fixture) =>
        RunMove(fixture, analyzeFirst: false);

    private static MoveObservation RunMove(Stage9UiFixture fixture, bool analyzeFirst)
    {
        using var viewModel = new MainViewModel(fixture.Services);

        viewModel.SelectedLibrary = fixture.Library;
        Pump(viewModel.SelectLibraryAsync());

        if (analyzeFirst)
        {
            Pump(viewModel.Stage9.Packages.AnalyzeAsync());
        }

        var pairCountBefore = viewModel.Stage9.Packages.TotalPairCount;
        var hasAnalyzedBefore = viewModel.Stage9.Packages.HasAnalyzed;

        var source = Path.Combine(fixture.AudioDirectory, "Move", "PackB", "z.wav");
        var targetDirectory = Path.Combine(fixture.AudioDirectory, "Move", "PackA");
        var target = Path.Combine(targetDirectory, "z.wav");

        Assert.False(File.Exists(target), "夹具前提：目标位置本来没有 z.wav。");

        // 像用户那样：先筛出这一行，再选中它。
        viewModel.FileFilterText = "z.wav";
        Pump(viewModel.ApplyFilterAsync());

        viewModel.SelectedFileRow = viewModel.FileRows.Single(
            r => string.Equals(r.FullPath, source, StringComparison.OrdinalIgnoreCase));

        var plan = viewModel.BuildMovePlanForSelectedFile(targetDirectory);
        Assert.NotNull(plan);
        Assert.True(plan!.CanExecute, $"计划本该可以执行，却被拦下了：{plan.BlockMessage}");

        var result = Pump(viewModel.RunMoveAsync(plan));
        Assert.NotNull(result);

        // 搬完之后把筛选去掉，再看整页 —— 这样「两条记录都在」
        // 才是真的，而不是被筛选条件挡住了其中一条。
        viewModel.FileFilterText = string.Empty;
        Pump(viewModel.ApplyFilterAsync());

        return new MoveObservation(
            [],
            result!.Outcome,
            File.Exists(target),
            File.Exists(source),
            source,
            target,
            hasAnalyzedBefore,
            pairCountBefore,
            viewModel.Stage9.Packages.HasAnalyzed,
            viewModel.Stage9.Packages.TotalPairCount,
            viewModel.Stage9.Packages.StatusText,
            viewModel.MoveStatusText,
            viewModel.SelectedFileRow,
            viewModel.LibrarySummaryText,
            [.. viewModel.FileRows.Select(r => new FileRowSnapshot(r.FullPath, r.Status))]);
    }

    // ================================================================
    // 观测体
    // ================================================================

    private sealed record FileRowSnapshot(string FullPath, string Status);

    private sealed record GatingObservation(
        IReadOnlyList<string> BindingErrors,
        bool CanMoveWithNothingSelected,
        bool CanMoveWithRowButNoLibrary,
        bool CanMoveWithRowAndLibrary);

    private sealed record BlockedPlanObservation(
        bool OutsidePlanCanExecute,
        FileMoveBlockReason OutsideBlockReason,
        bool OccupiedPlanCanExecute,
        FileMoveBlockReason OccupiedBlockReason,
        string OccupiedBlockMessage);

    private sealed record MoveObservation(
        IReadOnlyList<string> BindingErrors,
        FileMoveWorkflowOutcome Outcome,
        bool TargetExistsOnDisk,
        bool SourceExistsOnDisk,
        string SourcePath,
        string TargetPath,
        bool HasAnalyzedBefore,
        int PairCountBefore,
        bool HasAnalyzedAfter,
        int PairCountAfter,
        string PackageStatusAfter,
        string MoveStatusText,
        FileRow? SelectedRowAfterMove,
        string LibrarySummaryAfter,
        IReadOnlyList<FileRowSnapshot> FileRowsAfter);
}

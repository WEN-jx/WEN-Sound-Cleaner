using System.ComponentModel;
using System.IO;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Directories;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// R2：文件移动进行中，界面上其它「会动文件 / 会写库」的操作必须不可用，
/// 移动结束后必须恢复。
///
/// ============================================================
/// 【为什么这一层也要测】
/// ============================================================
/// Core 的闸门（R1）才是唯一真正说了算的那一层 —— 它已经在
/// <c>OperationGateR1Tests</c> 里被 14 条测试钉住了。
/// 但界面如果【不】跟着灰，用户会按下一个注定被拒绝的按钮，
/// 然后对着一句「另一个任务正在进行中」发懵。
///
/// ⚠️ 反过来说：这一层【不构成任何安全保证】。它只是让用户少走一步。
///    所以这一组只断言「按钮状态」，不重复断言 Core 的拒绝行为。
///
/// ============================================================
/// 【怎么拿到「移动进行中」这一刻】
/// ============================================================
/// <c>IsMovingFile</c> 是私有 setter，外面驱动不了它。
/// 这里【不】用「起一个移动然后猜时序」那种写法 ——
/// 而是订阅 <c>PropertyChanged</c>：<c>IsMovingFile</c> 的通知
/// 和它自己的取值是同一个字段，所以在通知到达的那一刻读到的
/// 就是「移动刚开始」的确定状态。没有任何 sleep。
/// </summary>
[Collection("UI")]
public sealed class MoveCommandStateUiTests
{
    private static readonly TimeSpan WalkthroughTimeout = TimeSpan.FromMinutes(3);

    // ================================================================
    // 一、移动进行中：四个命令都不可用
    // ================================================================

    /// <summary>
    /// 移动一开始，扫描 / Hash / 清理 / 补读四个命令立刻变灰；
    /// 空文件夹清理和音效包合并也跟着灰。
    ///
    /// ⚠️ 还顺手验证「按钮变灰之外还有守卫」：移动期间直接调
    ///    <c>StartScanAsync</c> / <c>StartHashAsync</c> / <c>StartMetadataBackfillAsync</c>
    ///    也必须返回 null 而且不启动任何任务。
    /// </summary>
    [Fact]
    public void DuringAMove_AllConflictingCommandsAreDisabled()
    {
        using var fixture = BuildLibrary();

        var observed = StaTestHost.RunOnStaThread(
            () => ProbeMoveGating(fixture),
            WalkthroughTimeout);

        Assert.NotNull(observed.During);
        var during = observed.During!;

        Assert.True(during.IsMovingFile);

        // ① 四个直接命令
        Assert.False(during.CanStartScan);
        Assert.False(during.CanStartHash);
        Assert.False(during.CanRunCleanup);
        Assert.False(during.CanStartMetadataBackfill);

        // ② 住在别的视图模型里的两块
        Assert.True(during.Stage9IsFileMoveInProgress);
        Assert.False(during.CanCleanEmptyFolders);
        Assert.False(during.CanMerge);

        // ③ 守卫：直接调用也必须被挡住 —— 而且不是「返回个好看的 null」就算数，
        //    必须真的【一个任务都没跑起来】（§四.④：不能只靠按钮变灰）。
        Assert.Null(during.StartScanResult);
        Assert.Null(during.StartHashResult);
        Assert.Null(during.StartBackfillResult);
        Assert.False(during.ScanStarted, "移动期间直接调 StartScanAsync 也绝不能真的把扫描跑起来。");
        Assert.False(during.HashStarted, "移动期间直接调 StartHashAsync 也绝不能真的把 Hash 跑起来。");
        Assert.False(during.BackfillStarted, "移动期间直接调 StartMetadataBackfillAsync 也绝不能真的把补读跑起来。");
        Assert.False(observed.IsScanningAfter);
        Assert.False(observed.IsHashingAfter);
        Assert.False(observed.IsBackfillingAfter);
    }

    // ================================================================
    // 二、移动结束：状态必须恢复
    // ================================================================

    /// <summary>移动结束之后，被移动挡住的那些命令必须恢复可用。</summary>
    [Fact]
    public void AfterAMove_CommandStatesAreRestored()
    {
        using var fixture = BuildLibrary();

        var observed = StaTestHost.RunOnStaThread(
            () => ProbeMoveGating(fixture),
            WalkthroughTimeout);

        Assert.False(observed.IsMovingFileAfter);
        Assert.False(observed.Stage9IsFileMoveInProgressAfter);

        // 闸门空了 ⇒ 这四个命令重新可用（夹具里已经选好了一个音频库、
        // 标记了一组保留、勾选了一个空文件夹）。
        Assert.True(observed.CanStartScanAfter);
        Assert.True(observed.CanStartHashAfter);
        Assert.True(observed.CanStartMetadataBackfillAfter);
        Assert.True(observed.CanRunCleanupAfter);

        // 空文件夹清理：移动因素解除后，剩下的只是「有没有勾选」。
        Assert.True(observed.CanCleanEmptyFoldersAfter);

        // 移动确实发生了。
        Assert.True(observed.TargetExistsAfter);
        Assert.False(observed.SourceExistsAfter);
    }

    // ================================================================
    // 三、空文件夹清理：移动中被挡，而且直接调用也不动目录
    // ================================================================

    /// <summary>
    /// 「清理空文件夹」在移动期间必须不可用，而且【直接调用】也一个目录都不动。
    ///
    /// ⚠️ 只挡「清理」这个会动文件的操作；「扫描空文件夹」是只读的，
    ///    不挡（R1 需求 §三.7：不得扩大锁的范围去阻塞无关只读操作）。
    /// </summary>
    [Fact]
    public async Task EmptyFolderCleanup_IsBlocked_WhileAMoveIsInProgress()
    {
        using var fixture = new Stage9UiFixture(createAudio: false);

        var emptyDirectory = Path.Combine(fixture.AudioDirectory, "empty-for-r2");
        Directory.CreateDirectory(emptyDirectory);

        var stage9 = fixture.CreateViewModel();

        stage9.SetEmptyRoot(fixture.AudioDirectory);
        stage9.AddNewlyEmptyParents([new EmptyFolder(emptyDirectory, "empty-for-r2")]);
        stage9.EmptyFolders[0].IsSelected = true;
        stage9.NotifyEmptySelectionChanged();

        Assert.True(stage9.CanCleanEmptyFolders, "前提：勾选之后本来是可以清理的。");

        stage9.IsFileMoveInProgress = true;

        Assert.False(stage9.CanCleanEmptyFolders);
        // 只读的那一个不挡。
        Assert.True(stage9.CanScanEmptyFolders);

        // 移动期间这个方法在第一个 await 之前就返回了，所以这个 Task 是【已完成】的，
        // 直接 await 不会让出线程、也不会撞上 DispatcherSynchronizationContext。
        var result = await stage9.CleanEmptyFoldersAsync();

        Assert.Equal(0, result.DeletedCount);
        Assert.Empty(result.Items);
        Assert.True(Directory.Exists(emptyDirectory), "移动期间一个目录都不许动。");

        stage9.IsFileMoveInProgress = false;

        Assert.True(stage9.CanCleanEmptyFolders, "移动结束后必须恢复。");
    }

    // ================================================================
    // 四、音效包合并：移动中被挡
    // ================================================================

    /// <summary>
    /// 「合并音效包」在移动期间必须不可用（而且它本来就只开预览窗，真正执行还要再确认一次）。
    ///
    /// ⚠️ 同样只挡「合并」；「分析」是只读的，不挡。
    /// </summary>
    [Fact]
    public async Task Merge_IsBlocked_WhileAMoveIsInProgress()
    {
        using var fixture = new RelationshipFixture();
        fixture.BuildWithConflict();

        var stage9 = fixture.CreateViewModel();

        await stage9.Packages.AnalyzeAsync();
        var found = await stage9.Packages.SelectPairAsync(fixture.PathA, fixture.PathB);

        Assert.True(found, "前提：分析结果里应该能找到 Rel/PackA ↔ Rel/PackB。");
        Assert.True(stage9.Packages.CanMerge, "前提：有冲突时本来【不】拦合并。");
        Assert.True(stage9.Packages.CanAnalyze);

        stage9.IsFileMoveInProgress = true;

        Assert.False(stage9.Packages.CanMerge);
        // 只读的那一个不挡。
        Assert.True(stage9.Packages.CanAnalyze);

        stage9.IsFileMoveInProgress = false;

        Assert.True(stage9.Packages.CanMerge, "移动结束后必须恢复。");
    }

    // ================================================================
    // 辅助
    // ================================================================

    private static Stage9UiFixture BuildLibrary()
    {
        var fixture = new Stage9UiFixture(createAudio: false);

        // ⚠️ 两个文件的内容必须【逐字节相同】—— 这样它们才是一个重复组，
        //    「执行清理」才有东西可清，CanRunCleanup 才不会恒假。
        //    早先这里用 1 / 2 两种不同的填充字节，两个文件内容不同 ⇒
        //    根本没有重复组 ⇒ Duplicates.CanCleanup 恒为 false ⇒
        //    「移动中 CanRunCleanup 是灰的」这条断言测的是「没东西可清」，
        //    而不是「被移动挡住」。RED-CHECK 撤掉 UI 守卫时它照样是绿的。
        fixture.AddPackage("Gate/A", [("one.wav", 1)]);
        fixture.AddPackage("Gate/B", [("two.wav", 1)]);
        fixture.Rescan();

        return fixture;
    }

    /// <summary>
    /// ⚠️ 绝不能写成 <c>task.GetAwaiter().GetResult()</c>（在 STA 线程上会自死锁）。
    /// 见 <c>FileMoveUiTests.Pump</c> 上的长注释。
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

    private static MoveGatingObservation ProbeMoveGating(Stage9UiFixture fixture)
    {
        using var viewModel = new MainViewModel(fixture.Services);

        viewModel.SelectedLibrary = fixture.Library;
        Pump(viewModel.SelectLibraryAsync());

        // ================================================================
        // R2 前提：让「执行清理」真的处于「本来可用」的状态。
        //
        // Duplicates.CanCleanup = 至少标记了一组保留。夹具里的两个文件内容相同，
        // 所以本来就是一个重复组 —— 标记一份保留之后，这条命令应该是亮的。
        // 不先把它点亮，下面「移动中它是灰的」就测不出任何东西。
        // ================================================================
        Pump(viewModel.Duplicates.LoadPageAsync(1));

        Assert.True(
            viewModel.Duplicates.Groups.Count > 0,
            "前提：夹具里的两个文件内容相同，应该能算出一个重复组。");

        viewModel.Duplicates.SelectedGroup = viewModel.Duplicates.Groups[0];
        Pump(viewModel.Duplicates.SelectGroupAsync());

        Assert.True(viewModel.Duplicates.GroupFiles.Count >= 2, "前提：重复组里应该有两份文件。");

        viewModel.Duplicates.GroupFiles[0].IsKept = true;

        Assert.True(
            viewModel.Duplicates.CanCleanup,
            "前提：标记了一组保留之后，「执行清理」本来是可用的。");

        // ================================================================
        // R2 前提：「清理空文件夹」要能被观测到「移动中被挡 → 移动后恢复」，
        // 就必须先有一个【勾选好的】空文件夹。
        //
        // 否则 SelectedEmptyFolderCount 恒为 0，这条命令永远灰着 ——
        // 那么断言测出来的是「没勾选」，而不是「被移动挡住」，
        // 一条恒假的东西是测不出任何东西的。
        // ================================================================
        var emptyDirectory = Path.Combine(fixture.AudioDirectory, "empty-for-r2");
        Directory.CreateDirectory(emptyDirectory);

        viewModel.Stage9.SetEmptyRoot(fixture.AudioDirectory);
        viewModel.Stage9.AddNewlyEmptyParents([new EmptyFolder(emptyDirectory, "empty-for-r2")]);
        viewModel.Stage9.EmptyFolders[0].IsSelected = true;
        viewModel.Stage9.NotifyEmptySelectionChanged();

        Assert.True(
            viewModel.Stage9.CanCleanEmptyFolders,
            "前提：勾选了一个空文件夹之后，「清理空文件夹」本来是可用的（否则下面测不出东西）。");

        var source = Path.Combine(fixture.AudioDirectory, "Gate", "B", "two.wav");
        var targetDirectory = Path.Combine(fixture.AudioDirectory, "Gate", "A");
        var target = Path.Combine(targetDirectory, "two.wav");

        Assert.False(File.Exists(target), "夹具前提：目标位置本来没有 two.wav。");

        viewModel.FileFilterText = "two.wav";
        Pump(viewModel.ApplyFilterAsync());

        viewModel.SelectedFileRow = viewModel.FileRows.Single(
            row => string.Equals(row.FullPath, source, StringComparison.OrdinalIgnoreCase));

        var plan = viewModel.BuildMovePlanForSelectedFile(targetDirectory);
        Assert.NotNull(plan);
        Assert.True(plan!.CanExecute, $"计划本该可以执行，却被拦下了：{plan.BlockMessage}");

        DuringMove? during = null;

        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(MainViewModel.IsMovingFile) || !viewModel.IsMovingFile)
            {
                return;
            }

            // IsMovingFile 的通知和它的取值是同一个字段 ——
            // 所以这里读到的就是「移动刚开始」的确定状态，不是猜出来的时序。
            //
            // ⚠️ 必须【先】把这一刻的状态全部抓下来：下面那三次守卫调用有可能
            //    把 IsScanning 之类的属性改掉，抓晚了测到的就不是那一刻了。
            var isMovingFile = viewModel.IsMovingFile;
            var canStartScan = viewModel.CanStartScan;
            var canStartHash = viewModel.CanStartHash;
            var canRunCleanup = viewModel.CanRunCleanup;
            var canStartBackfill = viewModel.CanStartMetadataBackfill;
            var stage9IsMoving = viewModel.Stage9.IsFileMoveInProgress;
            var canCleanEmptyFolders = viewModel.Stage9.CanCleanEmptyFolders;
            var canMerge = viewModel.Stage9.Packages.CanMerge;

            // 守卫（§四.④）：这三个方法在移动期间必须被挡住，
            // 而且【不能只是返回一个好看的 null】。
            //
            // ⚠️ 光断言「返回值是 null」是没有用的：启动成功时它们也返回 null
            //    （null 的含义就是「启动成功」）。所以紧接着调用之后要【同步】
            //    读一次 IsScanning / IsHashing / IsBackfillingMetadata ——
            //    这三个属性是在 StartXxxAsync 内部同步置上的，
            //    读到 true 就说明它真的把任务跑起来了。
            var scanResult = viewModel.StartScanAsync().GetAwaiter().GetResult();
            var scanStarted = viewModel.IsScanning;

            var hashResult = viewModel.StartHashAsync().GetAwaiter().GetResult();
            var hashStarted = viewModel.IsHashing;

            var backfillResult = viewModel.StartMetadataBackfillAsync().GetAwaiter().GetResult();
            var backfillStarted = viewModel.IsBackfillingMetadata;

            during = new DuringMove(
                isMovingFile,
                canStartScan,
                canStartHash,
                canRunCleanup,
                canStartBackfill,
                stage9IsMoving,
                canCleanEmptyFolders,
                canMerge,
                scanResult,
                hashResult,
                backfillResult,
                scanStarted,
                hashStarted,
                backfillStarted);
        }

        viewModel.PropertyChanged += OnChanged;

        try
        {
            Pump(viewModel.RunMoveAsync(plan));
        }
        finally
        {
            viewModel.PropertyChanged -= OnChanged;
        }

        return new MoveGatingObservation(
            during,
            viewModel.IsMovingFile,
            viewModel.Stage9.IsFileMoveInProgress,
            viewModel.CanStartScan,
            viewModel.CanStartHash,
            viewModel.CanStartMetadataBackfill,
            viewModel.CanRunCleanup,
            viewModel.Stage9.CanCleanEmptyFolders,
            viewModel.IsScanning,
            viewModel.IsHashing,
            viewModel.IsBackfillingMetadata,
            File.Exists(source),
            File.Exists(target));
    }

    private sealed record DuringMove(
        bool IsMovingFile,
        bool CanStartScan,
        bool CanStartHash,
        bool CanRunCleanup,
        bool CanStartMetadataBackfill,
        bool Stage9IsFileMoveInProgress,
        bool CanCleanEmptyFolders,
        bool CanMerge,
        string? StartScanResult,
        string? StartHashResult,
        string? StartBackfillResult,
        bool ScanStarted,
        bool HashStarted,
        bool BackfillStarted);

    private sealed record MoveGatingObservation(
        DuringMove? During,
        bool IsMovingFileAfter,
        bool Stage9IsFileMoveInProgressAfter,
        bool CanStartScanAfter,
        bool CanStartHashAfter,
        bool CanStartMetadataBackfillAfter,
        bool CanRunCleanupAfter,
        bool CanCleanEmptyFoldersAfter,
        bool IsScanningAfter,
        bool IsHashingAfter,
        bool IsBackfillingAfter,
        bool SourceExistsAfter,
        bool TargetExistsAfter);
}

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using WENSoundCleaner.App;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Directories;
using WENSoundCleaner.Core.Duplicates;
using WENSoundCleaner.Core.FolderDiff;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Merge;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Scanner;
using WENSoundCleaner.Tests;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 「音效包重复清理」界面的测试（Stage 9.1 第一块）+ 保留下来的空文件夹清理测试。
///
/// ============================================================
/// 【这一组在守什么】
/// ============================================================
/// Stage 9.1 把界面从「用户自己选 A / B 两个文件夹各自扫描」改成了
/// 「从【精确重复】的结果里按父文件夹聚合出包对」。这个改动最容易被悄悄改回去的
/// 地方，恰恰是那些「看起来一样能用」的地方：
///
///   · 又去扫磁盘 / 重算 Hash（用户以为在看结果，其实在等一个几十分钟的扫描）；
///   · 把包内文件数和共有重复数并列成一句话（用户没法判断到底重复了多少）；
///   · metadata 还没读的时候把「属性一致」说出来（一句看起来很确定、实际是空话的结论）；
///   · 12,952 个包对一次性变成界面行对象（内存随总数线性增长）；
///   · 确认窗口说不清「删的是整个文件夹」，或者混进「删除 WAV」这种操作。
///
/// 所以这里逐条钉死，而且尽量钉在【真实数据链路】上：
/// 建文件 → 扫描 → 算 Hash → 真的分析 → 真的删包（假回收站）。
///
/// 回收站用的是 <see cref="SimulatedDirectoryRecycleBin"/>：
/// 它真的把文件和目录搬进一个临时假回收站，所以「删除之后目录真的没了」
/// 是可以断言的；而用户磁盘上、用户真实回收站里一个文件都不会多也不会少。
/// </summary>
public sealed class Stage9UiTests
{
    // ================================================================
    // 一、分析：数据来自「精确重复」，不是来自扫描
    // ================================================================

    [Fact]
    public async Task Analyze_DerivesPackagePairsFromTheExactDuplicateResults()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = fixture.CreateViewModel();

        // 分析之前：什么都还没有，界面必须能区分「还没分析」和「分析了但没重复」。
        Assert.False(viewModel.Packages.HasAnalyzed);

        await viewModel.Packages.AnalyzeAsync();

        Assert.True(viewModel.Packages.HasAnalyzed);

        // ---------- 包对 ----------
        // A 组（Pack_A1 / Pack_A2 / Pack_B1）之间 3 对；
        // C 组 12 个包两两一对 = C(12,2) = 66 对。合计 69 对。
        Assert.Equal(69, viewModel.Packages.TotalPairCount);

        // ---------- 包 ----------
        // A1 / A2 / B1 + C1..C12 = 15 个。
        Assert.Equal(15, viewModel.Packages.TotalPackageCount);

        // ---------- 单独看一对 ----------
        var pair = PairRow(viewModel, "Pack_A1", "Pack_B1");

        Assert.Equal(2, pair.SharedFileCount);

        // ⚠️ 两个数字必须各是各的：包自己的规模 vs 两边共有的重复。
        Assert.Equal(3, pair.FileCountA);
        Assert.Equal(2, pair.FileCountB);

        // 汇总文字里两个数字都要出现，而且不能混成一句话。
        Assert.Contains("15 个音效包", viewModel.Packages.SummaryText, StringComparison.Ordinal);
        Assert.Contains("69 对", viewModel.Packages.SummaryText, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⭐ 把音频文件【从磁盘上删掉】之后，分析结果必须一个都不变。
    ///
    /// 这条测试直接钉住 Stage 9.1 的核心：「A / B 不是扫出来的」。
    /// 如果哪天有人把实现改回「遍历目录找包」，这个测试会立刻变红 ——
    /// 因为那时候磁盘上已经没有音频了。
    /// </summary>
    [Fact]
    public async Task Analyze_StillWorksAfterTheAudioFilesAreGoneFromDisk()
    {
        using var fixture = new Stage9UiFixture();

        var before = fixture.CreateViewModel();
        await before.Packages.AnalyzeAsync();

        // 把整个音频目录从磁盘上抹掉（只动临时目录）。
        RealDelete.DirectoryTree(fixture.AudioDirectory);
        Assert.False(Directory.Exists(fixture.AudioDirectory));

        var after = fixture.CreateViewModel();
        await after.Packages.AnalyzeAsync();

        Assert.Equal(before.Packages.TotalPairCount, after.Packages.TotalPairCount);
        Assert.Equal(before.Packages.TotalPackageCount, after.Packages.TotalPackageCount);
    }

    [Fact]
    public async Task Analyze_OnALibraryWithNoDuplicates_SaysSoInsteadOfPretendingToBeReady()
    {
        using var fixture = new Stage9UiFixture();

        // 一个全新的空库：没扫过、没算过 Hash。
        using var empty = new Stage9UiFixture(createAudio: false);

        var viewModel = empty.CreateViewModel();

        await viewModel.Packages.AnalyzeAsync();

        Assert.True(viewModel.Packages.HasAnalyzed);
        Assert.Equal(0, viewModel.Packages.TotalPairCount);
        Assert.Contains("没有发现跨音效包的重复音频", viewModel.Packages.StatusText, StringComparison.Ordinal);
        Assert.Equal(string.Empty, viewModel.Packages.SummaryText);

        // 而且分析是只读的：再跑一次结果一样，不会累积出重复行。
        await viewModel.Packages.AnalyzeAsync();
        Assert.Equal(0, viewModel.Packages.TotalPairCount);
    }

    // ================================================================
    // 二、包视图 / 包对视图
    // ================================================================

    [Fact]
    public async Task PackageView_ListsPackages_AndThePartnersOfTheSelectedOne()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = fixture.CreateViewModel();
        await viewModel.Packages.AnalyzeAsync();

        var a1 = viewModel.Packages.Packages.Single(row => row.Name == "Pack_A1");

        // 包自己 3 个音频、其中 2 个跨包重复、2 个对手包。
        Assert.Equal(3, a1.FileCount);
        Assert.Equal(2, a1.DuplicateFileCount);
        Assert.Equal(2, a1.PartnerCount);

        // ⚠️ 汇总文字必须用「其中」把两个数字分开 ——
        // 写成「3 个音频 · 2 个重复」用户根本没法判断到底重复了多少。
        Assert.Contains("包内 3 个音频", a1.SummaryText, StringComparison.Ordinal);
        Assert.Contains("其中跨包重复 2 个", a1.SummaryText, StringComparison.Ordinal);

        // 还没选包时，对手列表是空的，提示文字说清楚要做什么。
        Assert.Empty(viewModel.Packages.Partners);
        Assert.Contains("先在左边选一个音效包", viewModel.Packages.PartnerHeaderText, StringComparison.Ordinal);

        viewModel.Packages.SelectedPackage = a1;

        // 选完就有 2 个对手：Pack_A2 和 Pack_B1。
        Assert.Equal(
            ["Pack_A2", "Pack_B1"],
            viewModel.Packages.Partners.Select(row => row.NameB).OrderBy(n => n, StringComparer.Ordinal));

        Assert.Contains("Pack_A1", viewModel.Packages.PartnerHeaderText, StringComparison.Ordinal);
        Assert.Contains("2 个包", viewModel.Packages.PartnerHeaderText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PairView_AndPackageView_AgreeOnTheSameRelations()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = fixture.CreateViewModel();
        await viewModel.Packages.AnalyzeAsync();

        // 默认是包视图。
        Assert.True(viewModel.Packages.IsPackageView);
        Assert.False(viewModel.Packages.IsPairView);

        viewModel.Packages.ViewMode = PackagePairViewMode.Pairs;

        Assert.False(viewModel.Packages.IsPackageView);
        Assert.True(viewModel.Packages.IsPairView);

        // 切过去之后列表里有东西（只有当前页被造成行对象，所以用总数断言）。
        Assert.Equal(69, viewModel.Packages.TotalPairCount);

        var row = PairRow(viewModel, "Pack_A1", "Pack_B1");

        // ⚠️ 「A 3 · B 2 · 共有重复 2 个音频」——
        // 三个数字各是各的，谁也不代替谁。
        Assert.Contains("A 3", row.SummaryText, StringComparison.Ordinal);
        Assert.Contains("B 2", row.SummaryText, StringComparison.Ordinal);
        Assert.Contains("共有重复 2 个音频", row.SummaryText, StringComparison.Ordinal);

        // 切回包视图也一样能用。
        viewModel.Packages.ViewMode = PackagePairViewMode.Packages;
        Assert.True(viewModel.Packages.IsPackageView);
    }

    [Fact]
    public async Task Filter_NarrowsTheVisibleList_WithoutTouchingTheAnalysis()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = fixture.CreateViewModel();
        await viewModel.Packages.AnalyzeAsync();

        viewModel.Packages.FilterText = "Pack_A";

        // 只影响显示。
        Assert.Equal(2, viewModel.Packages.VisiblePackageCount);

        // 分析结果一点没变 —— 汇总文字仍然是全量的 15 个包 / 69 对。
        Assert.Contains("15 个音效包", viewModel.Packages.SummaryText, StringComparison.Ordinal);
        Assert.Equal(69, viewModel.Packages.TotalPairCount);

        viewModel.Packages.FilterText = string.Empty;
        Assert.Equal(15, viewModel.Packages.VisiblePackageCount);
    }

    // ================================================================
    // 三、分页：12,952 个包对不会一次性变成界面行
    // ================================================================

    [Fact]
    public async Task Paging_MaterialisesOnlyTheCurrentPage()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = fixture.CreateViewModel();
        await viewModel.Packages.AnalyzeAsync();

        viewModel.Packages.PageSize = 10;

        // 共 69 对 → 7 页。当前页只有 10 行被造成界面对象。
        Assert.Equal(10, viewModel.Packages.Pairs.Count);
        Assert.Contains("第 1 / 7 页", viewModel.Packages.PairPageText, StringComparison.Ordinal);
        Assert.Contains("共 69 行", viewModel.Packages.PairPageText, StringComparison.Ordinal);

        Assert.False(viewModel.Packages.CanGoToPreviousPairPage);
        Assert.True(viewModel.Packages.CanGoToNextPairPage);

        viewModel.Packages.NextPairPage();
        Assert.Contains("第 2 / 7 页", viewModel.Packages.PairPageText, StringComparison.Ordinal);

        viewModel.Packages.LastPairPage();
        Assert.Contains("第 7 / 7 页", viewModel.Packages.PairPageText, StringComparison.Ordinal);

        // 最后一页只剩 9 行。
        Assert.Equal(9, viewModel.Packages.Pairs.Count);
        Assert.False(viewModel.Packages.CanGoToNextPairPage);
    }

    [Fact]
    public async Task Paging_WorksForThePackageViewToo()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = fixture.CreateViewModel();
        await viewModel.Packages.AnalyzeAsync();

        viewModel.Packages.PageSize = 10;

        // 15 个包 → 2 页。
        Assert.Equal(10, viewModel.Packages.Packages.Count);
        Assert.Contains("第 1 / 2 页", viewModel.Packages.PackagePageText, StringComparison.Ordinal);

        viewModel.Packages.LastPackagePage();
        Assert.Equal(5, viewModel.Packages.Packages.Count);

        // 一页最多 PageSize 行 —— 这一条就是「内存不随总记录数线性增长」。
        viewModel.Packages.PageSize = 50;
        Assert.Equal(15, viewModel.Packages.Packages.Count);
        Assert.Equal(50, viewModel.Packages.Pairs.Count);
    }

    // ================================================================
    // 四、对比结果页：四个分类 + 必须带方向的结论 + 未读取的 metadata 必须说实话
    //
    // 夹具里 A1 = a(31) b(32) c(33)、B1 = x(31) y(33)（括号里是文件内容的填充字节）。
    // 按内容配对之后：
    //   · a ↔ x 内容相同（路径不同）→ 相同
    //   · c ↔ y 内容相同（路径不同）→ 相同
    //   · b 只在 A1 里                → A 独有
    // 所以：相同 2 / A 独有 1 / B 独有 0 / 冲突 0 ⟹ 「A 完全包含 B」。
    // ================================================================

    [Fact]
    public async Task Comparison_ShowsBothSidesIndependently_AndSaysWhoContainsWhom()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();

        var pair = PairRow(viewModel, "Pack_A1", "Pack_B1");
        await viewModel.Packages.LoadComparisonForPairAsync(pair.Source);

        Assert.True(viewModel.Packages.HasComparison);

        // ---------- A 侧 ----------
        Assert.Equal("Pack_A1", viewModel.Packages.SideA.Name);
        Assert.Equal(fixture.PackagePath("LibraryA/Pack_A1"), viewModel.Packages.SideA.FullPath);
        Assert.Equal(3, viewModel.Packages.SideA.FileCount);
        Assert.Equal(3 * Stage9UiFixture.FileSize, viewModel.Packages.SideA.TotalSize);

        // ---------- B 侧 ----------
        Assert.Equal("Pack_B1", viewModel.Packages.SideB.Name);
        Assert.Equal(fixture.PackagePath("Somewhere/Else/LibraryB/Pack_B1"), viewModel.Packages.SideB.FullPath);
        Assert.Equal(2, viewModel.Packages.SideB.FileCount);
        Assert.Equal(2 * Stage9UiFixture.FileSize, viewModel.Packages.SideB.TotalSize);

        // 两侧确实是两个不同的包（不是同一个数字抄了两遍）。
        Assert.NotEqual(viewModel.Packages.SideA.TotalSize, viewModel.Packages.SideB.TotalSize);
        Assert.NotEqual(viewModel.Packages.SideA.FullPath, viewModel.Packages.SideB.FullPath);

        // ---------- 四个数字各说各的（需求 §二） ----------
        Assert.Contains("完全相同 2 个", viewModel.Packages.SummaryLineText, StringComparison.Ordinal);
        Assert.Contains("A 独有 1 个", viewModel.Packages.SummaryLineText, StringComparison.Ordinal);
        Assert.Contains("B 独有 0 个", viewModel.Packages.SummaryLineText, StringComparison.Ordinal);
        Assert.Contains("内容冲突 0 个", viewModel.Packages.SummaryLineText, StringComparison.Ordinal);

        // ---------- 结论必须说清方向（需求 §一） ----------
        Assert.Equal("A 完全包含 B", viewModel.Packages.RelationTitleText);
        Assert.Contains("A 与 B 共有 2 个相同文件", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);
        Assert.Contains("A 另外包含 1 个文件", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);
        Assert.Contains("B 中的内容在 A 中均已存在", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);

        // ---------- 四个分类摘要行 ----------
        Assert.Equal(4, viewModel.Packages.Categories.Count);
        Assert.Equal(
            [DiffCategory.Identical, DiffCategory.OnlyInA, DiffCategory.OnlyInB, DiffCategory.Conflict],
            viewModel.Packages.Categories.Select(row => row.Category));

        Assert.Equal(2, viewModel.Packages.Categories[0].Count);
        Assert.Equal(1, viewModel.Packages.Categories[1].Count);
        Assert.Equal(0, viewModel.Packages.Categories[2].Count);
        Assert.Equal(0, viewModel.Packages.Categories[3].Count);

        Assert.Equal("✓ 相同文件", viewModel.Packages.Categories[0].HeaderText);
        Assert.Equal("← A 独有", viewModel.Packages.Categories[1].HeaderText);
        Assert.Equal("→ B 独有", viewModel.Packages.Categories[2].HeaderText);
        Assert.Equal("⚠ 内容冲突", viewModel.Packages.Categories[3].HeaderText);
    }

    /// <summary>
    /// ⭐ 需求 §三：界面上【不许】再出现「一侧被完全覆盖」。
    ///
    /// 这句话没有方向 —— 用户看完不知道是 A 被 B 覆盖还是反过来，
    /// 而这恰恰是他决定「删哪一个、往哪个方向合并」的唯一依据。
    ///
    /// 这条测试把「这一串字不能再出现在任何一句给用户看的话里」钉死。
    /// </summary>
    [Fact]
    public async Task Comparison_NeverSaysOneSideIsFullyCovered()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();

        var pair = PairRow(viewModel, "Pack_A1", "Pack_B1");
        await viewModel.Packages.LoadComparisonForPairAsync(pair.Source);

        var everythingTheUserCanRead = string.Join(
            "\n",
            viewModel.Packages.ComparisonTitleText,
            viewModel.Packages.RelationTitleText,
            viewModel.Packages.RelationExplanationText,
            viewModel.Packages.SummaryLineText,
            viewModel.Packages.CompletenessText,
            viewModel.Packages.OverlapWarningText,
            viewModel.Packages.MetadataNoteText,
            viewModel.Packages.CertaintyNoteText,
            viewModel.Packages.ComparisonNoteText);

        Assert.DoesNotContain("一侧被完全覆盖", everythingTheUserCanRead, StringComparison.Ordinal);

        // 而且列表行上也不能出现 —— 那是用户第一眼看到的地方。
        Assert.All(
            viewModel.Packages.Pairs,
            row => Assert.DoesNotContain("一侧被完全覆盖", row.OverlapText, StringComparison.Ordinal));
    }

    /// <summary>
    /// ⭐ 需求 §二：默认【不】列出文件，点开某一类才列。
    ///
    /// 这条同时守住内存：真实库里一个包可以有几千个文件，
    /// 四个分类一次性造出上万个行对象正是这个项目一直在避免的事。
    /// </summary>
    [Fact]
    public async Task Categories_DoNotMaterialiseFilesUntilTheyAreExpanded()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();

        var pair = PairRow(viewModel, "Pack_A1", "Pack_B1");
        await viewModel.Packages.LoadComparisonForPairAsync(pair.Source);

        // 还没展开 → 一行文件对象都没有，但数量照样是真实的。
        Assert.All(viewModel.Packages.Categories, row =>
        {
            Assert.False(row.IsExpanded);
            Assert.Empty(row.Files);
        });

        var identical = viewModel.Packages.Categories.Single(row => row.Category == DiffCategory.Identical);
        Assert.Equal(2, identical.Count);

        identical.IsExpanded = true;

        Assert.Equal(2, identical.Files.Count);

        // 展开之后每行的字段：文件名 / 大小 / 相对路径 / 格式 / 时长 / Hash。
        var first = identical.Files[0];

        Assert.False(string.IsNullOrWhiteSpace(first.Filename));
        Assert.False(string.IsNullOrWhiteSpace(first.SizeText));
        Assert.False(string.IsNullOrWhiteSpace(first.RelativePathText));
        Assert.False(string.IsNullOrWhiteSpace(first.FormatText));
        Assert.False(string.IsNullOrWhiteSpace(first.DurationText));
        Assert.False(string.IsNullOrWhiteSpace(first.HashText));

        // 内容相同、路径不同 —— 这一行的备注必须说出来（需求 §八：那是重复文件，不是冲突）。
        Assert.Contains(identical.Files, row => row.NoteText.Contains("重复文件", StringComparison.Ordinal));

        // 收起再展开不会把行丢掉（也不会重复添加）。
        identical.IsExpanded = false;
        identical.IsExpanded = true;
        Assert.Equal(2, identical.Files.Count);
    }

    /// <summary>
    /// ⭐ 「音效包重复清理」是【音效包级】的页面：默认只显示四个数字，
    /// 而且分类行上【只有】「打开所在文件夹」这一个（只读的）动作。
    ///
    /// ============================================================
    /// 【这条测试在防什么】
    /// ============================================================
    /// 上一版实现把「音效包重复清理」做成了「精确重复」的另一种列表：
    /// 分类行上带着「复制到 B…」这种【动作】按钮，
    /// 而合并窗口里更是直接出现「保留 A / 保留 B / 两个都保留」——
    /// 那是在用【文件级】的手段解决【音效包级】的问题。
    ///
    /// 本页讨论的是「这两个音效包是什么关系」，
    /// 「某一个同名文件留哪一份」属于「精确重复」那一页。
    /// </summary>
    [Fact]
    public async Task OnlyInCategories_AreReadOnly_AndTheDetailsAreHiddenByDefault()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();

        var pair = PairRow(viewModel, "Pack_A1", "Pack_B1");
        await viewModel.Packages.LoadComparisonForPairAsync(pair.Source);

        // ---------- 默认【不】展开详情 ----------
        Assert.False(viewModel.Packages.ShowDetails);
        Assert.Equal("查看详情", viewModel.Packages.DetailsButtonText);
        Assert.True(viewModel.Packages.HasDetails);

        viewModel.Packages.ToggleDetails();

        Assert.True(viewModel.Packages.ShowDetails);
        Assert.Equal("收起详情", viewModel.Packages.DetailsButtonText);

        // ---------- 分类行上只有「打开所在文件夹」 ----------
        var onlyInA = viewModel.Packages.Categories.Single(row => row.Category == DiffCategory.OnlyInA);

        Assert.True(onlyInA.CanOpenFolder);
        Assert.Equal("打开 A 所在文件夹", onlyInA.OpenFolderText);
        Assert.Equal(fixture.PackagePath("LibraryA/Pack_A1"), onlyInA.OpenFolderPath);

        var onlyInB = viewModel.Packages.Categories.Single(row => row.Category == DiffCategory.OnlyInB);

        Assert.True(onlyInB.CanOpenFolder);
        Assert.Equal("打开 B 所在文件夹", onlyInB.OpenFolderText);
        Assert.Equal(fixture.PackagePath("Somewhere/Else/LibraryB/Pack_B1"), onlyInB.OpenFolderPath);

        // 「相同文件」和「内容冲突」上连「打开文件夹」都没有 ——
        // 它们不是「只在一侧」，打开哪一边都说不清。
        Assert.All(
            viewModel.Packages.Categories.Where(row => row.Category is DiffCategory.Identical or DiffCategory.Conflict),
            row => Assert.False(row.CanOpenFolder));

        // ---------- 冲突那一类的提示语【不许】让用户在本页做文件级决定 ----------
        var conflict = viewModel.Packages.Categories.Single(row => row.Category == DiffCategory.Conflict);

        Assert.Contains("精确重复", conflict.HintText, StringComparison.Ordinal);
        Assert.DoesNotContain("必须由你决定留哪一个", conflict.HintText, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⭐ 整理方向（A → B / B → A）只影响「整理方式」那一段，
    /// 而且文案必须说清「保留的是整个音效包」。
    /// </summary>
    [Fact]
    public async Task DirectionChoice_LivesOnThePanel_AndTalksAboutPackagesNotFiles()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();

        var pair = PairRow(viewModel, "Pack_A1", "Pack_B1");
        await viewModel.Packages.LoadComparisonForPairAsync(pair.Source);

        Assert.Equal(MergeDirection.AtoB, viewModel.Packages.MergeDirection);
        Assert.True(viewModel.Packages.IsMergeAtoB);
        Assert.False(viewModel.Packages.IsMergeBtoA);

        Assert.Contains("A → B", viewModel.Packages.DirectionSummaryText, StringComparison.Ordinal);
        Assert.Contains("Pack_B1", viewModel.Packages.DirectionSummaryText, StringComparison.Ordinal);
        Assert.Contains("独有的文件并进", viewModel.Packages.DirectionSummaryText, StringComparison.Ordinal);

        viewModel.Packages.IsMergeBtoA = true;

        Assert.Equal(MergeDirection.BtoA, viewModel.Packages.MergeDirection);
        Assert.Contains("B → A", viewModel.Packages.DirectionSummaryText, StringComparison.Ordinal);
        Assert.Contains("Pack_A1", viewModel.Packages.DirectionSummaryText, StringComparison.Ordinal);

        // 造出来的合并窗口用的就是页面上选的那个方向。
        var merge = viewModel.Packages.CreateMergeViewModel();

        Assert.Equal(MergeDirection.BtoA, merge.Direction);
    }

    /// <summary>
    /// ⭐ 需求 §三：「文件完整度」这一段必须由代码生成，而且四种情况各不相同。
    /// </summary>
    [Fact]
    public async Task Completeness_SaysWhichSideIsMoreComplete()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();

        var pair = PairRow(viewModel, "Pack_A1", "Pack_B1");
        await viewModel.Packages.LoadComparisonForPairAsync(pair.Source);

        Assert.Equal("文件完整度", viewModel.Packages.CompletenessTitleText);
        Assert.Contains("A 完全包含 B，并额外包含 1 个文件", viewModel.Packages.CompletenessText, StringComparison.Ordinal);
        Assert.Contains("A 是内容更完整的音效包", viewModel.Packages.CompletenessText, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⭐ metadata 还没读的时候，界面上【不许】出现「属性一致」。
    ///
    /// 本夹具里的文件不是合法音频（就是一堆字节），所以一个属性都读不出来。
    /// 这时候正确的说法是「未读取」—— 也就是「不知道」。
    /// 说成「属性一致」是一句看起来很确定、实际上是空话的结论。
    /// </summary>
    [Fact]
    public async Task DiffRows_SayNotRead_RatherThanPretendingToKnowTheAttributes()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();

        var pair = PairRow(viewModel, "Pack_A1", "Pack_B1");
        await viewModel.Packages.LoadComparisonForPairAsync(pair.Source);

        var identical = viewModel.Packages.Categories.Single(row => row.Category == DiffCategory.Identical);
        identical.IsExpanded = true;

        Assert.NotEmpty(identical.Files);

        Assert.All(
            identical.Files,
            row =>
            {
                Assert.Equal("未读取", row.DurationText);

                // ⚠️ 格式退回【扩展名】：扩展名是从文件名来的，永远知道，
                // 而且它是真话（.wav 就是 .wav）。把明明知道的扩展名
                // 也写成「未读取」同样是在藏信息。
                Assert.Equal(".wav", row.FormatText);
            });

        // 而且要在界面上明确说出来，不能只是默默显示「未读取」。
        Assert.True(viewModel.Packages.HasMetadataNote);
        Assert.Contains("未读取", viewModel.Packages.MetadataNoteText, StringComparison.Ordinal);
    }

    /// <summary>
    /// 反过来：真的读过 metadata 之后，显示的必须是【具体的】值。
    ///
    /// 这一条和上一条是一对：只有上一条的话，把格式和时长
    /// 写死成「未读取」也能全绿 —— 那同样是在骗用户。
    /// </summary>
    [Fact]
    public void DiffRow_WithRealMetadata_ShowsTheConcreteValues()
    {
        var attributes = new AudioAttributes(
            Duration: 1.0,
            SampleRate: 44100,
            BitDepth: 16,
            Channels: 2,
            Format: "WAV",
            Bitrate: 1411);

        var side = new FileSideInfo(
            RelativePath: "Impact_01.wav",
            FullPath: @"X:\A\Impact_01.wav",
            Filename: "Impact_01.wav",
            FileSize: 2048,
            FileHash: new string('a', 64),
            Attributes: attributes);

        var row = DiffFileRow.From(new DiffEntry(DiffCategory.OnlyInA, side, null));

        Assert.Equal("WAV", row.FormatText);
        Assert.Equal("1.00 s", row.DurationText);
        Assert.Equal("2 KB", row.SizeText);
        Assert.Equal("Impact_01.wav", row.Filename);
        Assert.Equal("Impact_01.wav", row.RelativePathText);

        // Hash 只显示前 16 位 —— 界面上不是给开发者看的。
        Assert.Equal(new string('a', 16) + "…", row.HashText);
        Assert.Equal(new string('a', 64), row.FullHash);

        // 「只在 A 里有」不是冲突，所以没有任何备注。
        Assert.Equal(string.Empty, row.NoteText);
    }

    /// <summary>
    /// ⭐ 只补读了一边的时候，必须说「未读取」，不能说「属性一致」。
    ///
    /// ============================================================
    /// 【为什么这一条比「两边都没读」更要紧】
    /// ============================================================
    /// 「补读音频信息」要跑一两个小时，用户很可能中途停下来。
    /// 那时候库里就是「一边有属性、一边没有」的状态 ——
    /// 而这恰恰是最容易被判成「属性一致」的时候。
    ///
    /// 说「属性一致」的后果是：用户以为两个文件在技术规格上确认相同，
    /// 于是放心地删掉一个 —— 而其实另一个的文件头【根本没读过】。
    /// </summary>
    [Fact]
    public void DiffRow_MetadataOnOneSideOnly_StillSaysNotRead()
    {
        var read = new AudioAttributes(
            Duration: 1.0,
            SampleRate: 44100,
            BitDepth: 16,
            Channels: 2,
            Format: "WAV",
            Bitrate: 1411);

        // 同一条路径、内容不同 —— 这就是一个「内容冲突」。
        // A 侧读到了文件头，B 侧还没读（补读跑了一半的真实状态）。
        var conflict = DiffFileRow.From(new DiffEntry(
            DiffCategory.Conflict,
            new FileSideInfo(
                "Impact_03.wav", @"X:\A\Impact_03.wav", "Impact_03.wav", 2048, new string('c', 64), read),
            new FileSideInfo(
                "Impact_03.wav", @"X:\B\Impact_03.wav", "Impact_03.wav", 2048, new string('d', 64), AudioAttributes.Empty)));

        // 冲突行展示的是【A 侧】的属性（A 侧优先），而 A 侧确实读到了 ——
        // 所以这里必须显示真实值，不能因为「有一边没读」就把这一边也藏起来。
        Assert.Equal("WAV", conflict.FormatText);
        Assert.Equal("1.00 s", conflict.DurationText);

        // 但「没算过 Hash」这种情况必须说出来。
        var unhashed = DiffFileRow.From(new DiffEntry(
            DiffCategory.Conflict,
            new FileSideInfo(
                "Impact_04.wav", @"X:\A\Impact_04.wav", "Impact_04.wav", 2048, null, AudioAttributes.Empty),
            new FileSideInfo(
                "Impact_04.wav", @"X:\B\Impact_04.wav", "Impact_04.wav", 2048, new string('e', 64), AudioAttributes.Empty)));

        Assert.Equal("未计算", unhashed.HashText);
        Assert.Contains("还没算过 Hash", unhashed.NoteText, StringComparison.Ordinal);
        Assert.Equal("未读取", unhashed.DurationText);
    }

    // ================================================================
    // 五、整包删除：计划 → 确认窗口 → 真的删
    // ================================================================

    [Fact]
    public async Task DeletePlan_DescribesTheWholePackageAndTheOverlap()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();
        await SelectPairAsync(viewModel, fixture, "LibraryA/Pack_A1", "Somewhere/Else/LibraryB/Pack_B1");

        var plan = viewModel.Packages.BuildDeletePlan(viewModel.Packages.SideA);

        Assert.False(plan.IsEmpty);
        Assert.Equal(1, plan.TotalPackages);

        var entry = Assert.Single(plan.Entries);

        // ---------- 包名称 / 完整路径 / 文件数量 / 总大小 ----------
        Assert.Equal("A", entry.SideLabel);
        Assert.Equal("音效包 A", entry.SideTitle);
        Assert.Equal("Pack_A1", entry.Name);
        Assert.Equal(fixture.PackagePath("LibraryA/Pack_A1"), entry.FullPath);
        Assert.Equal(3, entry.FileCount);
        Assert.Equal(3 * Stage9UiFixture.FileSize, entry.TotalSize);
        Assert.Equal("6 KB", entry.TotalSizeText);

        // ---------- 与对方包共有多少重复文件 ----------
        Assert.Equal("音效包 B", entry.PartnerTitle);
        Assert.Equal("Pack_B1", entry.PartnerName);
        Assert.Equal(2, entry.SharedFileCount);
        Assert.Equal(2 * Stage9UiFixture.FileSize, entry.SharedBytes);
        Assert.Contains("共有 2 个重复音频", entry.SharedText, StringComparison.Ordinal);

        // ---------- 其中最要命的那一句：不重复的也会一起走 ----------
        Assert.Equal(1, entry.UnsharedFileCount);
        Assert.True(entry.HasUnsharedFiles);
        Assert.Contains("没有】重复", entry.UnsharedImpactText, StringComparison.Ordinal);
        Assert.Contains("也会一起被移入回收站", entry.UnsharedImpactText, StringComparison.Ordinal);

        // ---------- 动作范围一句话写死 ----------
        Assert.Equal("删除整个音效包 A", plan.ConfirmButtonText);
        Assert.Contains("整个文件夹及其内容移入回收站", plan.ScopeText, StringComparison.Ordinal);

        // ---------- 只读：磁盘上什么都没少 ----------
        Assert.True(Directory.Exists(entry.FullPath));
    }

    [Fact]
    public async Task DeletePlan_ForSideB_NamesSideBAndItsPartner()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();
        await SelectPairAsync(viewModel, fixture, "LibraryA/Pack_A1", "Somewhere/Else/LibraryB/Pack_B1");

        var plan = viewModel.Packages.BuildDeletePlan(viewModel.Packages.SideB);

        var entry = Assert.Single(plan.Entries);

        Assert.Equal("B", entry.SideLabel);
        Assert.Equal("Pack_B1", entry.Name);
        Assert.Equal("音效包 A", entry.PartnerTitle);
        Assert.Equal("Pack_A1", entry.PartnerName);
        Assert.Equal("删除整个音效包 B", plan.ConfirmButtonText);
    }

    [Fact]
    public async Task DeletePlan_IsEmpty_WhenNoPairIsSelected()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = fixture.CreateViewModel();
        await viewModel.Packages.AnalyzeAsync();

        // 一对包都没选 → 不能删任何东西。
        var plan = viewModel.Packages.BuildDeletePlan(viewModel.Packages.SideA);

        Assert.True(plan.IsEmpty);
        Assert.False(viewModel.Packages.CanStartDelete);
    }

    [Fact]
    public async Task DeletePackage_RemovesTheWholeFolder_AndRecordsTheCleanupSession()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();
        await SelectPairAsync(viewModel, fixture, "LibraryA/Pack_A1", "Somewhere/Else/LibraryB/Pack_B1");

        var packagePath = fixture.PackagePath("LibraryA/Pack_A1");
        var plan = viewModel.Packages.BuildDeletePlan(viewModel.Packages.SideA);

        var result = await viewModel.Packages.DeletePackageAsync(plan);

        // ---------- 目录真的不在了（进的是假回收站，不是真回收站） ----------
        Assert.False(Directory.Exists(packagePath));
        Assert.Contains(packagePath, fixture.Bin.DirectoryCalls);

        Assert.Equal(1, result.DeletedPackages);
        Assert.Equal(3, result.DeletedFiles);

        // ---------- 状态文字没被后面的刷新冲掉 ----------
        Assert.Contains("已删除 1 个音效包", viewModel.Packages.DeleteStatusText, StringComparison.Ordinal);
        Assert.Contains("批次", viewModel.Packages.DeleteStatusText, StringComparison.Ordinal);

        // ---------- 分析结果被重算了，列表里不会留着一个已经不存在的包 ----------
        Assert.DoesNotContain(
            viewModel.Packages.Packages,
            row => row.Name == "Pack_A1");

        // ---------- 写进 CleanupSession（= Operations 里的一个 BatchId） ----------
        var sessions = fixture.Services.Database.GetCleanupSessions();

        var session = Assert.Single(sessions, candidate => candidate.BatchId == result.BatchId);

        Assert.True(session.IsPackageCleanup);
        Assert.Equal(3, session.FileCount);
        Assert.Equal(3 * Stage9UiFixture.FileSize, session.TotalBytes);
        Assert.Contains(session.Packages, package => package.Name == "Pack_A1");
    }

    [Fact]
    public async Task DeletePackage_WhenTheRecycleBinRefuses_SaysNothingWasDeleted()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();
        await SelectPairAsync(viewModel, fixture, "LibraryA/Pack_A1", "Somewhere/Else/LibraryB/Pack_B1");

        var packagePath = fixture.PackagePath("LibraryA/Pack_A1");

        // 这个包里的每一个文件都回收失败。
        fixture.Bin.FailFiles(
            Directory.EnumerateFiles(packagePath, "*", SearchOption.AllDirectories));

        var plan = viewModel.Packages.BuildDeletePlan(viewModel.Packages.SideA);
        var result = await viewModel.Packages.DeletePackageAsync(plan);

        // 一个都没删掉 —— 目录必须原封不动地留在磁盘上。
        Assert.True(Directory.Exists(packagePath));
        Assert.Equal(0, result.DeletedPackages);
        Assert.Equal(0, result.DeletedFiles);

        Assert.Contains("没有删除任何东西", viewModel.Packages.DeleteStatusText, StringComparison.Ordinal);
    }

    // ================================================================
    // 六、视觉树：按钮必须带着正确的路径 / 正确的动作
    // ================================================================

    /// <summary>
    /// 「打开文件夹 ↗」按钮必须把那一侧的【完整路径】带在 Tag 上。
    ///
    /// 这一条只能在真实的视觉树上测：XAML 里那个 <c>Tag="{Binding FullPath}"</c>
    /// 一旦被改坏（比如两侧绑到了同一个属性），按钮照样在、照样能点，
    /// 只是会打开一个错误的路径 —— 编译期和视图模型层面都看不出来。
    ///
    /// 测试【不点】这个按钮（那会真的拉起资源管理器），只验证它带着正确的路径。
    ///
    /// ⚠️ 按钮上的「↗」是 Stage 9.3 加的：它是【打开文件夹】这个动作的
    /// 「会跳到资源管理器」提示，属于按钮文字的一部分，所以这里按整串匹配。
    /// 换名字的时候要连着改 —— 否则这条测试会以「一个都没找到」的形式变红。
    /// </summary>
    [Fact]
    public async Task OpenFolderButtons_CarryEachSidesOwnPath()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();
        await SelectPairAsync(viewModel, fixture, "LibraryA/Pack_A1", "Somewhere/Else/LibraryB/Pack_B1");

        StaTestHost.RunOnStaThread(() =>
        {
            var window = Show(viewModel);

            try
            {
                var tags = StaTestHost
                    .FindAll<ButtonBase>(window)
                    .Where(button => button.Content is string text && text == "打开文件夹 ↗")
                    .Select(button => button.Tag)
                    .OfType<string>()
                    .OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // A 侧一个、B 侧一个。
                Assert.Equal(2, tags.Count);

                Assert.Equal(
                    [
                        fixture.PackagePath("LibraryA/Pack_A1"),
                        fixture.PackagePath("Somewhere/Else/LibraryB/Pack_B1"),
                    ],
                    tags);

                Assert.All(tags, tag => Assert.True(Directory.Exists(tag), $"Tag 指向一个不存在的目录：{tag}"));
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 两个删除按钮的文字必须各说各的，而且各自绑着自己那一侧的包。
    ///
    /// 「删 A」和「删 B」如果都绑到了 <c>SideA</c>，界面上完全看不出来 ——
    /// 用户点「删除整个音效包 B」结果删掉了 A。
    /// </summary>
    [Fact]
    public async Task DeleteButtons_NameTheirOwnSide_AndAreDisabledUntilAPairIsSelected()
    {
        using var fixture = new Stage9UiFixture();

        // ---------- 先看「还没选包」的状态 ----------
        var blank = fixture.CreateViewModel();
        await blank.Packages.AnalyzeAsync();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = Show(blank);

            try
            {
                var deleteA = StaTestHost.FindButtonByContent(window, "删除整个音效包 A");
                var deleteB = StaTestHost.FindButtonByContent(window, "删除整个音效包 B");

                // 一对包都没选 → 两个都不能点。
                Assert.False(deleteA.IsEnabled);
                Assert.False(deleteB.IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });

        // ---------- 再看「选好了一对」的状态 ----------
        var viewModel = await fixture.CreateAnalyzedViewModelAsync();
        await SelectPairAsync(viewModel, fixture, "LibraryA/Pack_A1", "Somewhere/Else/LibraryB/Pack_B1");

        StaTestHost.RunOnStaThread(() =>
        {
            var window = Show(viewModel);

            try
            {
                var deleteA = StaTestHost.FindButtonByContent(window, "删除整个音效包 A");
                var deleteB = StaTestHost.FindButtonByContent(window, "删除整个音效包 B");

                Assert.True(deleteA.IsEnabled);
                Assert.True(deleteB.IsEnabled);

                var sideA = Assert.IsType<PackageSideViewModel>(deleteA.Tag);
                var sideB = Assert.IsType<PackageSideViewModel>(deleteB.Tag);

                Assert.Equal("A", sideA.SideLabel);
                Assert.Equal("Pack_A1", sideA.Name);
                Assert.Equal("B", sideB.SideLabel);
                Assert.Equal("Pack_B1", sideB.Name);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 需求 §十五 + §19：确认窗口必须说清「删的是整个文件夹，而不是几个重复音频」，
    /// 而且【不许】出现「删除 WAV」这种把单个音频当成操作对象的东西。
    ///
    /// 这条测试读确认窗口上的每一段文字逐条检查 —— 文案是最后一道闸门，
    /// 它写错了，前面所有代码都白搭。
    /// </summary>
    [Fact]
    public async Task ConfirmWindow_SaysItDeletesWholeFolders_NotIndividualAudioFiles()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = await fixture.CreateAnalyzedViewModelAsync();
        await SelectPairAsync(viewModel, fixture, "LibraryA/Pack_A1", "Somewhere/Else/LibraryB/Pack_B1");

        var plan = viewModel.Packages.BuildDeletePlan(viewModel.Packages.SideA);
        var entry = plan.Entries[0];

        StaTestHost.RunOnStaThread(() =>
        {
            var window = new PackageCleanupConfirmWindow(plan);

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(400));

                var text = string.Join(
                    "\n",
                    StaTestHost.FindAll<TextBlock>(window).Select(block => block.Text));

                // ---------- 说清楚了删的是文件夹 ----------
                Assert.Contains("整个文件夹", text, StringComparison.Ordinal);
                Assert.Contains("音效包文件夹", text, StringComparison.Ordinal);

                // ---------- 包名称 / 完整路径 ----------
                Assert.Contains(entry.Name, text, StringComparison.Ordinal);
                Assert.Contains(entry.FullPath, text, StringComparison.Ordinal);

                // ---------- 文件数量 / 总大小 ----------
                Assert.Contains("文件数量", text, StringComparison.Ordinal);
                Assert.Contains(entry.TotalSizeText, text, StringComparison.Ordinal);

                // ---------- 与对方包共有多少重复文件 ----------
                Assert.Contains("共有 2 个重复音频", text, StringComparison.Ordinal);
                Assert.Contains("Pack_B1", text, StringComparison.Ordinal);

                // ---------- 其中最要命的那一句 ----------
                //
                // ⚠️ 只断言「这段文字在视觉树里」是不够的：把一段文字
                // Visibility 设成 Collapsed，它照样留在视觉树上、照样能被找到，
                // 只是用户一个字都看不见。所以这里必须断言它【真的可见】——
                // 否则「不重复的那部分也会被删掉」这句提醒可以静默消失，
                // 而测试还是绿的。
                var unsharedImpact = StaTestHost
                    .FindAll<TextBlock>(window)
                    .Single(block => block.Text.Contains("也会一起被移入回收站", StringComparison.Ordinal));

                Assert.Equal(Visibility.Visible, unsharedImpact.Visibility);
                Assert.Contains("没有】重复", unsharedImpact.Text, StringComparison.Ordinal);

                // ---------- 动作范围一句话写死 ----------
                Assert.Contains("整个文件夹及其内容移入回收站", text, StringComparison.Ordinal);

                // ---------- 按钮文字必须和真实动作一致 ----------
                var confirm = StaTestHost.FindByName<Button>(window, "ConfirmPackageCleanupButton");

                Assert.Equal("删除整个音效包 A", confirm.Content as string);

                // 回车不该执行一个动用户文件的操作。
                Assert.False(confirm.IsDefault);

                // ---------- §19：不能出现「删除某个 WAV」这种主要操作 ----------
                Assert.DoesNotContain(".wav", text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("删除 WAV", text, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task ViewModeRadioButtons_AreBoundToTheViewMode()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = fixture.CreateViewModel();
        await viewModel.Packages.AnalyzeAsync();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = Show(viewModel);

            try
            {
                var packageRadio = StaTestHost.FindByName<RadioButton>(window, "PackageViewRadio");
                var pairRadio = StaTestHost.FindByName<RadioButton>(window, "PairViewRadio");

                // 默认是包视图。
                Assert.True(packageRadio.IsChecked);
                Assert.False(pairRadio.IsChecked);

                // 而且绑的确实是那两个属性，不是别的。
                Assert.Equal(
                    "Packages.IsPackageView",
                    BindingOperations.GetBindingExpression(packageRadio, ToggleButton.IsCheckedProperty)!
                        .ParentBinding.Path.Path);

                Assert.Equal(
                    "Packages.IsPairView",
                    BindingOperations.GetBindingExpression(pairRadio, ToggleButton.IsCheckedProperty)!
                        .ParentBinding.Path.Path);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ================================================================
    // 七、空文件夹清理（Stage 9 原有功能，必须保持能用）
    // ================================================================

    /// <summary>
    /// 需求 §7 明确要求界面上有「取消扫描」。
    ///
    /// ============================================================
    /// 【为什么这条测试是确定性的，而不是在赌时间】
    /// ============================================================
    /// <c>ScanEmptyFoldersAsync</c> 把 <c>IsScanningEmptyFolders</c> 置为 true
    /// 这一步发生在它调用 <c>ScanAsync</c>【之前】，而且是同步的。
    /// 所以在那个 PropertyChanged 里按下「取消扫描」，取消一定发生在
    /// 扫描真正开始之前 —— 不需要「建一棵足够大的树，指望扫描还没跑完」。
    /// </summary>
    [Fact]
    public async Task EmptyFolderScan_CanBeCancelledFromTheUi()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = fixture.CreateViewModel();
        viewModel.EmptyRootPath = fixture.AudioDirectory;

        // 还没开始扫：按钮是灰的。
        Assert.False(viewModel.CanCancelEmptyFolderScan);

        var cancelHappened = false;
        var couldCancel = false;

        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(Stage9ViewModel.IsScanningEmptyFolders)
                || !viewModel.IsScanningEmptyFolders
                || cancelHappened)
            {
                return;
            }

            cancelHappened = true;
            couldCancel = viewModel.CanCancelEmptyFolderScan;

            // 这就是界面上「取消扫描」按钮按下去时发生的事。
            viewModel.CancelEmptyFolderScan();
        };

        await viewModel.ScanEmptyFoldersAsync();

        // 确实走到了「扫描中」那一步，而且那一刻按钮是可点的。
        Assert.True(cancelHappened, "扫描从未进入「正在扫描」状态，测试没有测到东西。");
        Assert.True(couldCancel, "扫描进行中时「取消扫描」按钮却是灰的。");

        // 取消真的传到了扫描器：扫描带着【部分结果】正常返回，
        // 状态文字里明确写出「已取消」—— 而不是假装扫完了。
        Assert.Contains("已取消", viewModel.EmptyStatusText, StringComparison.Ordinal);

        // 扫完之后按钮回到灰色，不会留下一个点了没反应的按钮。
        Assert.False(viewModel.CanCancelEmptyFolderScan);
    }

    /// <summary>
    /// 没有扫描在跑的时候按「取消」必须是安全的空操作。
    ///
    /// 用户完全可能连点两下，或者点完之后扫描刚好结束 ——
    /// 那时候取消源已经释放了，不挡住就会抛 <c>ObjectDisposedException</c>，
    /// 用户看到的是「点个取消还报错」。
    /// </summary>
    [Fact]
    public void CancellingWhenNothingIsScanning_IsAHarmlessNoOp()
    {
        using var fixture = new Stage9UiFixture();

        var viewModel = fixture.CreateViewModel();

        // 一次都不该抛。
        viewModel.CancelEmptyFolderScan();
        viewModel.CancelEmptyFolderScan();

        Assert.False(viewModel.IsScanningEmptyFolders);
        Assert.False(viewModel.CanCancelEmptyFolderScan);
    }

    /// <summary>
    /// 视觉树上必须真的有这个按钮，而且它绑的是 <c>CanCancelEmptyFolderScan</c>。
    ///
    /// 视图模型上有这个能力、XAML 里却忘了放按钮（或者把 IsEnabled 绑到了
    /// 别的属性上），编译期一样不报错 —— 所以只能在真实的视觉树上验证。
    ///
    /// ⚠️ Stage 9.6：空文件夹已经搬出 Stage9View，所以这里开的是
    ///    EmptyFolderView（也就是「⋯ 更多 → 工具 → 空文件夹」打开的那一页）。
    /// </summary>
    [Fact]
    public void EmptyFolderScan_CancelButton_ExistsAndIsBoundToTheScanState()
    {
        using var fixture = new Stage9UiFixture();

        StaTestHost.RunOnStaThread(() =>
        {
            var viewModel = fixture.CreateViewModel();
            var window = ShowEmptyFolders(viewModel);

            try
            {
                var button = StaTestHost.FindButtonByContent(window, "取消扫描");

                // 没在扫描 → 按钮是灰的。绑错了属性时这里会是 true。
                Assert.False(viewModel.CanCancelEmptyFolderScan);
                Assert.False(button.IsEnabled);

                // 而且它绑的确实是「能不能取消」那个属性，不是别的。
                var binding = BindingOperations.GetBindingExpression(button, UIElement.IsEnabledProperty);

                Assert.NotNull(binding);
                Assert.Equal(
                    nameof(Stage9ViewModel.CanCancelEmptyFolderScan),
                    binding!.ParentBinding.Path.Path);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 空文件夹列表里的「打开」按钮同样要带对路径。
    /// 它和音效包那边的按钮走的是同一个处理器，但绑定是分开写的 ——
    /// 所以必须各测一遍。
    ///
    /// ⚠️ Stage 9.6：开的是 EmptyFolderView（空文件夹工具页）。
    /// </summary>
    [Fact]
    public void EmptyFolderOpenButton_CarriesTheFolderPath()
    {
        using var fixture = new Stage9UiFixture();

        StaTestHost.RunOnStaThread(() =>
        {
            var viewModel = fixture.CreateViewModel();

            var empty = Path.Combine(fixture.DataRoot, "empty-one");
            Directory.CreateDirectory(empty);

            viewModel.EmptyFolders.Add(new EmptyFolderRowViewModel(new EmptyFolder(empty, "empty-one")));

            var window = ShowEmptyFolders(viewModel);

            try
            {
                var button = StaTestHost.FindButtonByContent(window, "打开");

                Assert.Equal(empty, button.Tag as string);
                Assert.True(Directory.Exists(button.Tag as string));
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ================================================================
    // 工具
    // ================================================================

    /// <summary>
    /// 在当前这一页的包对里找 Pack_A ↔ Pack_B 那一行。
    ///
    /// 只在这一页里找是【故意】的：它顺便证明「要找的那一对确实出现在
    /// 当前这一页上」—— 如果哪天排序改了、把它挤到第 5 页去了，
    /// 这个测试会立刻变红，而不是悄悄去找一条用户根本看不到的行。
    /// </summary>
    private static PackagePairRow PairRow(Stage9ViewModel viewModel, string nameA, string nameB)
    {
        var row = viewModel.Packages.Pairs.FirstOrDefault(
            candidate => candidate.NameA == nameA && candidate.NameB == nameB);

        Assert.NotNull(row);
        return row;
    }

    /// <summary>按两个包目录的完整路径选中一对包，并等对照读完。</summary>
    private static async Task SelectPairAsync(
        Stage9ViewModel viewModel,
        Stage9UiFixture fixture,
        string relativePathA,
        string relativePathB)
    {
        var found = await viewModel.Packages.SelectPairAsync(
            fixture.PackagePath(relativePathA),
            fixture.PackagePath(relativePathB));

        Assert.True(found, $"分析结果里找不到这一对包：{relativePathA} ↔ {relativePathB}");
    }

    /// <summary>把面板开起来（视觉树测试共用）。</summary>
    private static Window Show(Stage9ViewModel viewModel)
    {
        var window = new Window
        {
            Content = new Stage9View { DataContext = viewModel },
            Width = 1500,
            Height = 900,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None,
            ShowActivated = false,
        };

        window.Show();
        StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(600));

        return window;
    }

    /// <summary>
    /// 把「空文件夹」工具页单独开一个窗口显示出来。
    ///
    /// ============================================================
    /// 【为什么需要第二个 Show】
    /// ============================================================
    /// Stage 9.6 工作区重构之后，「空文件夹」【不在】Stage9View 里了。
    ///
    /// 它原来挤在「音效包重复清理」页面右边那一条 330px 的窄栏里；
    /// 现在它是 App/EmptyFolderView.xaml，入口是主窗口的
    /// 「⋯ 更多 → 工具 → 空文件夹」。
    ///
    /// 所以凡是断言它【界面】的测试，都必须换成这个入口 ——
    /// 继续用 Show(viewModel) 的话，视觉树里根本没有那些控件，
    /// 测试会以一个「找不到名为 XXX 的控件」的异常失败，
    /// 而那个异常看上去像是界面坏了，其实只是测试站错了地方。
    /// </summary>
    private static Window ShowEmptyFolders(Stage9ViewModel viewModel)
    {
        var window = new Window
        {
            Content = new EmptyFolderView { DataContext = viewModel },
            Width = 1100,
            Height = 700,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None,
            ShowActivated = false,
        };

        window.Show();
        StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(600));

        return window;
    }
}

/// <summary>
/// 界面测试用的「假回收站」：同时具备【文件】和【目录】两种回收能力，
/// 而且真的把东西搬进一个临时目录 —— 所以「删完之后目录真的不在了」可以断言。
///
/// ============================================================
/// 【它绝不碰用户的回收站】
/// ============================================================
/// 所有 $I / $R 都写在临时目录下的一个子目录里，测试结束整个删掉。
/// 用户的真实回收站和磁盘上的文件一个都不会被动到。
///
/// ============================================================
/// 【为什么目录要摊平】
/// ============================================================
/// 本机实测：Windows 把一个目录送进回收站时会把整棵树【摊平】——
/// 每个文件各自一对 $I/$R，每个目录各自一对（$R 是空目录）。
/// 这里照着做，所以「删除之后父目录/子目录真的空了」是真的。
/// </summary>
internal sealed class SimulatedDirectoryRecycleBin(string binFolder)
    : FakeRecycleBinService, IDirectoryRecycleBinService
{
    private readonly HashSet<string> _failures = new(StringComparer.OrdinalIgnoreCase);
    private int _counter;

    /// <summary>假回收站目录。</summary>
    public string BinFolder { get; } = binFolder;

    /// <summary>交给「目录回收」的路径，按顺序。</summary>
    public List<string> DirectoryCalls { get; } = [];

    /// <summary>让这几个路径的回收失败（文件和目录都算）。</summary>
    public void FailFiles(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        foreach (var path in paths)
        {
            _failures.Add(path);
        }
    }

    /// <inheritdoc />
    public override RecycleBinResult SendToRecycleBin(string fullPath)
    {
        Calls.Add(fullPath);

        if (_failures.Contains(fullPath))
        {
            return RecycleBinResult.Failure(RecycleFailureKind.AccessDenied, "（测试）这个文件被占用，没有删掉。");
        }

        if (!File.Exists(fullPath))
        {
            return RecycleBinResult.Failure(RecycleFailureKind.FileNotFound, "文件不存在");
        }

        try
        {
            var entry = RecycleBinFixture.WriteMetadataOnly(
                BinFolder,
                fullPath,
                new FileInfo(fullPath).Length,
                DateTime.Now,
                suffix: RecycleBinFixture.Suffix(_counter++));

            File.Move(fullPath, entry.DataPath);

            return RecycleBinResult.Success();
        }
        catch (Exception exception)
        {
            return RecycleBinResult.FromException(exception);
        }
    }

    /// <inheritdoc />
    public RecycleBinResult SendDirectoryToRecycleBin(string fullPath)
    {
        DirectoryCalls.Add(fullPath);

        if (_failures.Contains(fullPath))
        {
            return RecycleBinResult.Failure(RecycleFailureKind.RecycleBinFailed, "（测试）这个目录没能进回收站。");
        }

        if (!Directory.Exists(fullPath))
        {
            return RecycleBinResult.Failure(RecycleFailureKind.FileNotFound, "这个目录已经不存在了。");
        }

        try
        {
            Flatten(fullPath);

            // ⚠️ 真实 Windows 在这里【会抛 FileNotFoundException，尽管操作成功了】。
            // 所以判断成败只看后置条件 —— 生产代码也是这么写的。
            return Directory.Exists(fullPath)
                ? RecycleBinResult.Failure(RecycleFailureKind.RecycleBinFailed, "目录仍在原处。")
                : RecycleBinResult.Success();
        }
        catch (Exception exception)
        {
            return RecycleBinResult.FromException(exception);
        }
    }

    /// <summary>
    /// 照着真实回收站的做法，把一棵树摊平搬进回收站：
    /// 每个文件各自一对 $I/$R，每个目录各自一对（$R 是空目录）。
    /// </summary>
    private void Flatten(string root)
    {
        var when = DateTime.Now;

        // 先收集再搬：边枚举边搬会在枚举过程中改动目录内容。
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToList();

        foreach (var file in files)
        {
            var entry = RecycleBinFixture.WriteMetadataOnly(
                BinFolder,
                file,
                new FileInfo(file).Length,
                when,
                suffix: RecycleBinFixture.Suffix(_counter++));

            File.Move(file, entry.DataPath);
        }

        var directories = Directory
            .EnumerateDirectories(root, "*", SearchOption.AllDirectories)
            .OrderByDescending(path => path.Count(ch => ch == '\\' || ch == '/'))
            .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        directories.Add(root);

        foreach (var directory in directories)
        {
            // 目录条目的 $I 里大小恒为 0（实测），$R 是一个空目录。
            var entry = RecycleBinFixture.WriteMetadataOnly(
                BinFolder,
                directory,
                0,
                when,
                suffix: RecycleBinFixture.Suffix(_counter++));

            // 用 Move 而不是「建目录 + 删原目录」：这正是 Windows 做的（同卷改名）。
            Directory.Move(directory, entry.DataPath);
        }
    }
}

/// <summary>
/// 「音效包重复清理」界面测试的夹具。
///
/// ============================================================
/// 【数据形状（每一步都算得清）】
/// ============================================================
///   LibraryA/Pack_A1   a.wav(31) b.wav(32) c.wav(33)   3 个音频
///   LibraryA/Pack_A2   a.wav(31)                        1 个音频
///   LibraryB/Pack_B1   x.wav(31) y.wav(33)              2 个音频
///   LibraryC/Pack_C1..C12  c1.wav(40) .. c12.wav(40)   各 1 个音频
///
/// 于是：
///   · 包对 = A 组 3 对（A1-A2 / A1-B1 / A2-B1）+ C 组 C(12,2)=66 对 = 69 对；
///   · 包   = 15 个；
///   · A1 ↔ B1 共有 2 个重复（fill 31 和 fill 33），而 A1 自己 3 个音频 ——
///     正好是「部分重叠」这个最需要提醒用户的情况。
///
/// 括号里的数字是文件内容的填充字节：相同的 fill = 逐字节相同 = 重复。
///
/// ⚠️ 这些文件【不是合法音频】（就是一堆字节），所以一个 metadata 都读不出来 ——
/// 这正是「未读取」那几条测试要的状态。
///
/// 回收站是假的，所有东西都只在临时目录里；跑完用户磁盘上不会少任何文件。
/// </summary>
internal sealed class Stage9UiFixture : IDisposable
{
    /// <summary>每个音频文件的字节数。</summary>
    public const int FileSize = 2048;

    private readonly TempDataRoot _data = new();

    /// <param name="createAudio">false 时只建一个空库（用来测「没有重复」）。</param>
    public Stage9UiFixture(bool createAudio = true)
    {
        DataRoot = _data.Root;
        AudioDirectory = Path.Combine(DataRoot, "audio");
        Directory.CreateDirectory(AudioDirectory);

        BinFolder = Path.Combine(DataRoot, "fake-recycle-bin");
        Directory.CreateDirectory(BinFolder);

        Bin = new SimulatedDirectoryRecycleBin(BinFolder);

        // 目录回收能力也指向同一个假实现：
        // 生产的 WindowsRecycleBinService 本来就是一个类同时实现两个接口，
        // 测试里也保持同一个形状，免得「文件能删、目录不能删」这种差异
        // 在测试里被掩盖过去。
        Services = AppServices.Create(
            new AppPaths(DataRoot),
            Bin,
            new FixedRecycleBinLocator(BinFolder),
            Bin,
            TempDataRoot.JournalMode);

        _data.Database = Services.Database;

        Library = Services.Libraries.AddLibrary("测试音频库", AudioDirectory);

        if (!createAudio)
        {
            return;
        }

        CreatePackage("LibraryA/Pack_A1", [("a.wav", 31), ("b.wav", 32), ("c.wav", 33)]);
        CreatePackage("LibraryA/Pack_A2", [("a.wav", 31)]);
        CreatePackage("Somewhere/Else/LibraryB/Pack_B1", [("x.wav", 31), ("y.wav", 33)]);

        for (var index = 1; index <= 12; index++)
        {
            CreatePackage($"LibraryC/Pack_C{index}", [($"c{index}.wav", 40)]);
        }

        // 建完就扫 + 算 Hash —— 包对完全来自 Files 表，不扫就没有任何东西。
        Rescan();
    }

    /// <summary>
    /// 往音频目录里再建一个音效包（合并测试要造自己的数据形状）。
    ///
    /// ⚠️ 建完必须调 <see cref="Rescan"/>：包清单完全来自 Files 表，
    /// 不扫、不算 Hash 的话新文件在数据库里根本不存在。
    /// </summary>
    /// <param name="relativePath">相对音频库根目录的路径。</param>
    /// <param name="files">文件名 + 内容填充字节（相同的填充 = 逐字节相同 = 重复）。</param>
    public void AddPackage(string relativePath, params (string Name, byte Fill)[] files) =>
        CreatePackage(relativePath, files);

    /// <summary>重新扫描 + 算 Hash。</summary>
    public void Rescan()
    {
        Services.Scanner.ScanAsync(new ScanRequest { LibraryId = Library.Id }).GetAwaiter().GetResult();
        Services.Hasher.HashAsync(new HashRequest { LibraryId = Library.Id }).GetAwaiter().GetResult();
    }

    public string DataRoot { get; }

    /// <summary>注册的音频库根目录。</summary>
    public string AudioDirectory { get; }

    /// <summary>假回收站目录。</summary>
    public string BinFolder { get; }

    /// <summary>假回收站（文件 + 目录两种能力）。</summary>
    public SimulatedDirectoryRecycleBin Bin { get; }

    public AppServices Services { get; }

    public LibraryModel Library { get; }

    /// <summary>建一个面板视图模型。</summary>
    public Stage9ViewModel CreateViewModel() => new(Services);

    /// <summary>建一个面板视图模型，并且已经跑完分析。</summary>
    public async Task<Stage9ViewModel> CreateAnalyzedViewModelAsync()
    {
        var viewModel = CreateViewModel();
        await viewModel.Packages.AnalyzeAsync();
        return viewModel;
    }

    /// <summary>
    /// 某个包目录的完整路径。
    ///
    /// ⚠️ 必须走 <see cref="Path.GetFullPath(string)"/>：它会把 <c>/</c> 规整成 <c>\</c>。
    /// 用 <c>Path.Combine(root, "LibraryA/Pack_A1")</c> 得到的是混合分隔符的
    /// <c>...\audio\LibraryA/Pack_A1</c> —— 磁盘操作照样能跑，
    /// 但和数据库里 / 回收站调用里那种全反斜杠的路径【字符串不相等】，
    /// 于是断言会以一个看不出原因的方式失败。
    /// </summary>
    public string PackagePath(string relativePath) =>
        Path.GetFullPath(Path.Combine(AudioDirectory, relativePath));

    private void CreatePackage(string relativePath, IReadOnlyList<(string Name, byte Fill)> files)
    {
        foreach (var (name, fill) in files)
        {
            var path = Path.Combine(AudioDirectory, relativePath, name);

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, Enumerable.Repeat(fill, FileSize).ToArray());
        }
    }

    public void Dispose() => _data.Dispose();
}

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using WENSoundCleaner.App;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Merge;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 「合并音效包」界面的测试（Stage 9.2，需求 §四–§八）。
///
/// ============================================================
/// 【这一层是【音效包级】的 —— 这一条是整组测试的主线】
/// ============================================================
/// 它回答的问题是「这两个音效包是什么关系、要不要并成一个」。
/// 「某一个同名文件留哪一份」属于【文件级】，是「精确重复」那一页的事。
///
/// 所以这一组里【没有任何】「保留 A / 保留 B」的测试 ——
/// 那些按钮在类型系统里就已经表达不出来了（见 <see cref="MergeAction"/>）。
/// 同名的冲突文件一律【两边都不动】。
///
/// ============================================================
/// 【这一组还在守什么】
/// ============================================================
///   · 默认就勾上「合并完成后删除源音效包」（用户没要求，源包却没了）；
///   · 有内容冲突时仍然删源包（目标包里没有那些文件的对应物 → 用户的东西丢了）；
///   · 目标位置已经有同名文件时把它盖掉（用户的东西直接消失）；
///   · 合并失败/取消却仍然删掉源包（把用户的东西弄丢）。
///
/// 所以这里逐条钉死，而且尽量钉在【真实数据链路】上：
/// 建文件 → 扫描 → 算 Hash → 真的算计划 → 真的复制 → 假的回收站。
///
/// 回收站是 <see cref="SimulatedDirectoryRecycleBin"/>：
/// 它真的把东西搬进一个临时目录，所以「源包真的走了」可以断言；
/// 而用户磁盘上、用户真实回收站里一个文件都不会多也不会少。
/// </summary>
public sealed class MergeUiTests
{
    // ================================================================
    // 一、预览：动手之前先把会发生什么说清楚（需求 §七）
    // ================================================================

    [Fact]
    public async Task MergeWindow_Preview_TellsExactlyWhatWillHappen()
    {
        using var fixture = new MergeUiFixture();

        var viewModel = await fixture.CreateLoadedWindowAsync();

        // ---------- 准备执行：A → B ----------
        Assert.Equal(MergeDirection.AtoB, viewModel.Direction);
        Assert.True(viewModel.IsAtoB);
        Assert.False(viewModel.IsBtoA);

        Assert.Equal("准备执行：A → B", viewModel.TitleText);
        Assert.Equal("PackA", viewModel.SourceName);
        Assert.Equal("PackB", viewModel.TargetName);

        Assert.Contains("源音效包（A）：PackA", viewModel.SourceText, StringComparison.Ordinal);
        Assert.Contains("目标音效包（B）：PackB", viewModel.TargetText, StringComparison.Ordinal);

        // 「最终以它为准」这句话必须在 —— 用户得知道文件往哪边去。
        Assert.Contains("以它为准", viewModel.TargetText, StringComparison.Ordinal);

        // ---------- 预览的三个数字（需求 §七） ----------
        //
        // 夹具：A = hit(10) only_a(11) shared(12)；B = hit(20) only_b(21) shared(12)。
        //   · only_a 只在 A 里        → 将复制 1 个
        //   · shared 两边内容相同      → 将跳过 1 个
        //   · hit 同名但内容不同       → 内容冲突 1 个
        //   · only_b 只在 B 里         → 目标包独有 1 个
        Assert.Equal("将复制：1 个文件（2 KB）", viewModel.WillCopyText);
        Assert.Equal(
            "将跳过：1 个文件（内容已经在目标音效包里，不需要重复复制）",
            viewModel.WillSkipText);
        Assert.Equal("内容冲突：1 个文件（同名但内容不同，合并不会动它们）", viewModel.ConflictText);
        Assert.Equal("目标包独有（不需要动）：1 个文件", viewModel.TargetOnlyText);

        Assert.False(viewModel.HasNothingToDo);
    }

    /// <summary>
    /// ⭐ 需求 §六：「合并完成后删除源音效包」【默认不能勾】。
    ///
    /// 合并本身已经完成了用户想做的事。删源是另一件事，
    /// 必须由他单独决定 —— 默认替他决定，等于默认删他的东西。
    ///
    /// ⚠️ 这条用的是【没有冲突】的那一对包：有冲突时这个框本来就不可勾
    /// （见 <see cref="MergeWindow_ConflictsAreReadOnly_AndDoNotBlockTheMerge"/>）。
    /// </summary>
    [Fact]
    public async Task MergeWindow_DoesNotDeleteTheSourceByDefault()
    {
        using var fixture = new MergeUiFixture();

        var viewModel = await fixture.CreateLoadedCleanWindowAsync();

        Assert.False(viewModel.DeleteSourceAfterMerge);
        Assert.True(viewModel.CanDeleteSource);

        // 而且旁边那句话必须说清楚「源包会留着」。
        Assert.Contains("原样保留", viewModel.DeleteSourceNoteText, StringComparison.Ordinal);
        Assert.Contains("CleanA", viewModel.DeleteSourceNoteText, StringComparison.Ordinal);

        // 勾上之后，说明也要跟着变，而且必须说清「走回收站、可以撤销」。
        viewModel.DeleteSourceAfterMerge = true;

        Assert.Contains("回收站", viewModel.DeleteSourceNoteText, StringComparison.Ordinal);
        Assert.Contains("撤销", viewModel.DeleteSourceNoteText, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⭐⭐ 内容冲突在本层【只被展示】，没有任何决定入口 ——
    /// 而且它【不阻止】合并（该复制的那部分照样复制）。
    ///
    /// ============================================================
    /// 【这条测试在防什么】
    /// ============================================================
    /// 上一版实现把「保留 A / 保留 B / 两个都保留」放进了合并窗口，
    /// 还要求用户逐个决定完才允许开始 —— 那是把【文件级】的问题
    /// 塞进了【音效包级】的界面。
    ///
    /// 现在冲突只做两件事：让用户看见、以及拦住「删源包」。
    /// </summary>
    [Fact]
    public async Task MergeWindow_ConflictsAreReadOnly_AndDoNotBlockTheMerge()
    {
        using var fixture = new MergeUiFixture();

        var viewModel = await fixture.CreateLoadedWindowAsync();

        var conflict = Assert.Single(viewModel.Conflicts);

        Assert.Equal("hit.wav", conflict.Filename);
        Assert.Equal("hit.wav", conflict.RelativePath);

        // 这一行必须说清「两边都不会被动」，并且把用户指到正确的那一页去。
        Assert.Contains("合并不会动这两个文件", conflict.NoteText, StringComparison.Ordinal);
        Assert.Contains("精确重复", conflict.NoteText, StringComparison.Ordinal);

        // 有冲突【不拦】合并。
        Assert.True(viewModel.CanExecute);

        // 但它会拦住「删源包」—— 判据是结构性的，不是「用户勾没勾」。
        Assert.False(viewModel.CanDeleteSource);
        Assert.False(viewModel.CanChangeDeleteSource);

        Assert.Contains("同名但内容不同", viewModel.ConflictNoteText, StringComparison.Ordinal);
        Assert.Contains("不能删除源音效包", viewModel.ConflictNoteText, StringComparison.Ordinal);
        Assert.Contains("精确重复", viewModel.DeleteSourceNoteText, StringComparison.Ordinal);
    }

    /// <summary>
    /// 冲突行必须把 A 和 B 两侧【并排】摆出来（需求 §八）：
    /// 路径 / 大小 / 时长 / 采样率 / 位深 / Hash。
    ///
    /// 只给一个 Hash 让用户自己去比对，等于让他自己解决冲突。
    /// </summary>
    [Fact]
    public async Task ConflictRow_ShowsBothSidesSideBySide()
    {
        using var fixture = new MergeUiFixture();

        var viewModel = await fixture.CreateLoadedWindowAsync();

        var conflict = Assert.Single(viewModel.Conflicts);

        foreach (var text in new[] { conflict.AText, conflict.BText })
        {
            Assert.Contains("路径：hit.wav", text, StringComparison.Ordinal);
            Assert.Contains("大小：2 KB", text, StringComparison.Ordinal);
            Assert.Contains("时长：", text, StringComparison.Ordinal);
            Assert.Contains("采样率：", text, StringComparison.Ordinal);
            Assert.Contains("位深：", text, StringComparison.Ordinal);
            Assert.Contains("Hash：", text, StringComparison.Ordinal);
        }

        // 两边的 Hash 不一样 —— 这正是「内容冲突」的定义。
        Assert.NotEqual(conflict.AText, conflict.BText);

        Assert.Contains("内容不同", conflict.DifferenceText, StringComparison.Ordinal);
    }

    // ================================================================
    // 二、内容冲突：两边都不动（需求 §八 第 3 条）
    // ================================================================

    /// <summary>
    /// ⭐ 同名的冲突文件【一个字节都不动】：目标那一份保持原样，
    /// 源那一份也不会被复制过去，而且谁都没进回收站。
    /// </summary>
    [Fact]
    public async Task Conflict_LeavesBothSidesUntouched()
    {
        using var fixture = new MergeUiFixture();

        var viewModel = await fixture.CreateLoadedWindowAsync();

        var sourceHit = fixture.FileInA("hit.wav");
        var targetHit = fixture.FileInB("hit.wav");

        await viewModel.ExecuteAsync();

        Assert.True(viewModel.IsFinished);

        // 两边都还是原来那一份。
        Assert.Equal(MergeUiFixture.FillA, fixture.ReadFill(sourceHit));
        Assert.Equal(MergeUiFixture.Fill, fixture.ReadFill(targetHit));

        // 而且根本没有碰过回收站 —— 本层不会删任何单个文件。
        Assert.Empty(fixture.Bin.Calls);
        Assert.Empty(fixture.Bin.DirectoryCalls);

        // 结果里如实写「已跳过」。
        Assert.Contains(
            viewModel.ResultItems,
            row => row.OutcomeText == "已跳过" && row.TargetPath.EndsWith("hit.wav", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// ⭐⭐ 就算用户勾了「合并完成后删除源音效包」，只要有内容冲突就【不删】。
    ///
    /// ============================================================
    /// 【为什么这一条最要紧】
    /// ============================================================
    /// 冲突的含义是「源包里有一份内容，目标包里没有对应物」。
    /// 这时候删掉源包，就等于把那些只存在于源包里的内容一起送走 ——
    /// 而合并【从来没有】把它们复制过去（因为同名，复制会失败）。
    /// </summary>
    [Fact]
    public async Task Conflict_BlocksDeletingTheSource_EvenIfTheBoxWasTicked()
    {
        using var fixture = new MergeUiFixture();

        var viewModel = await fixture.CreateLoadedWindowAsync();

        // 勾不动 —— 界面上那个框是灰的。
        viewModel.DeleteSourceAfterMerge = true;

        Assert.False(viewModel.DeleteSourceAfterMerge);

        await viewModel.ExecuteAsync();

        // 该复制的那一份照样复制了。
        Assert.True(File.Exists(fixture.FileInB("only_a.wav")));

        // 但源包必须原样留着。
        Assert.True(Directory.Exists(fixture.PathA));
        Assert.True(File.Exists(fixture.FileInA("hit.wav")));
        Assert.Empty(fixture.Bin.DirectoryCalls);
    }

    // ================================================================
    // 三、方向（需求 §四）
    // ================================================================

    /// <summary>
    /// ⭐ 换方向必须【整体反过去】：源变目标、要复制的文件换成另一侧独有的那些。
    ///
    /// 这条测试的价值在于：方向反了的话界面完全看不出来 ——
    /// 「A → B」和「B → A」的文字都对，只是文件往反方向走了。
    /// </summary>
    [Fact]
    public async Task SwitchingDirection_FlipsSourceAndTarget()
    {
        using var fixture = new MergeUiFixture();

        var viewModel = await fixture.CreateLoadedWindowAsync();

        Assert.Equal("将复制：1 个文件（2 KB）", viewModel.WillCopyText);
        Assert.Equal("目标包独有（不需要动）：1 个文件", viewModel.TargetOnlyText);

        await viewModel.SetDirectionAsync(MergeDirection.BtoA);

        Assert.Equal(MergeDirection.BtoA, viewModel.Direction);
        Assert.False(viewModel.IsAtoB);
        Assert.True(viewModel.IsBtoA);

        Assert.Equal("准备执行：B → A", viewModel.TitleText);
        Assert.Equal("PackB", viewModel.SourceName);
        Assert.Equal("PackA", viewModel.TargetName);

        // 现在要复制的是 B 独有的 only_b.wav，A 里的 only_a.wav 成了「目标包独有」。
        Assert.Equal("将复制：1 个文件（2 KB）", viewModel.WillCopyText);
        Assert.Equal("目标包独有（不需要动）：1 个文件", viewModel.TargetOnlyText);

        // 冲突集合跟方向无关（同一条相对路径），而且照样不拦合并。
        var conflict = Assert.Single(viewModel.Conflicts);

        Assert.Equal("hit.wav", conflict.RelativePath);
        Assert.True(viewModel.CanExecute);
    }

    // ================================================================
    // 四、真的执行：复制 + 登记 + 绝不覆盖
    // ================================================================

    [Fact]
    public async Task Execute_CopiesTheSourceOnlyFiles_AndRegistersThemInTheDatabase()
    {
        using var fixture = new MergeUiFixture();

        var viewModel = await fixture.CreateLoadedWindowAsync();

        await viewModel.ExecuteAsync();

        // ---------- 文件真的到了目标包 ----------
        var copied = fixture.FileInB("only_a.wav");

        Assert.True(File.Exists(copied));
        Assert.Equal(MergeUiFixture.FillOnlyA, fixture.ReadFill(copied));

        // ---------- 源包一个字节都没少 ----------
        Assert.True(File.Exists(fixture.FileInA("only_a.wav")));
        Assert.True(File.Exists(fixture.FileInA("hit.wav")));

        // ---------- 结果文字说清了发生了什么 ----------
        Assert.Contains("已复制 1 个文件", viewModel.ResultSummaryText, StringComparison.Ordinal);
        Assert.Contains("已登记 1 个到数据库", viewModel.ResultSummaryText, StringComparison.Ordinal);

        // ---------- 数据库里真的多了一条 ACTIVE 记录 ----------
        var record = fixture.FindFile(copied);

        Assert.NotNull(record);
        Assert.Equal(FileStatuses.Active, record!.Status);
        Assert.Equal(MergeUiFixture.FileSize, record.FileSize);

        // ⚠️ 复用的是源文件的 Hash，【没有】重算一遍 ——
        // 重算意味着用户每合并一次就要等一次全量 Hash。
        Assert.Equal(fixture.FindFile(fixture.FileInA("only_a.wav"))!.FileHash, record.FileHash);
    }

    /// <summary>
    /// ⭐ 目标位置已经有同名文件时，复制【一定失败】，绝不覆盖。
    ///
    /// ============================================================
    /// 【这条测试在防什么】
    /// ============================================================
    /// 算计划的时候目标位置还没有这个文件，但用户可能在这中间
    /// 往目标包里放了一个同名的东西。执行时如果直接 <c>File.Copy(..., true)</c>，
    /// 那个文件就无声无息地没了。
    ///
    /// 所以 Core 用的是 <c>overwrite: false</c>，本测试把这个行为钉死。
    /// </summary>
    [Fact]
    public async Task Execute_NeverOverwrites_AFileThatAppearedAfterThePlan()
    {
        using var fixture = new MergeUiFixture();

        var viewModel = await fixture.CreateLoadedWindowAsync();

        // 计划算好之后、执行之前，往目标包里塞一个同名文件。
        var intruder = fixture.FileInB("only_a.wav");

        File.WriteAllBytes(intruder, Enumerable.Repeat(MergeUiFixture.Fill, MergeUiFixture.FileSize).ToArray());

        await viewModel.ExecuteAsync();

        // ---------- 那个文件必须原封不动 ----------
        Assert.Equal(MergeUiFixture.Fill, fixture.ReadFill(intruder));

        // ---------- 而且必须如实报告「失败」，不能假装成功 ----------
        Assert.Contains("失败 1 个", viewModel.ResultSummaryText, StringComparison.Ordinal);
        Assert.Contains(
            viewModel.ResultItems,
            row => row.OutcomeText == "失败" && row.Note.Contains("已经有同名文件", StringComparison.Ordinal));
    }

    // ================================================================
    // 五、删除源包：只在核对通过之后，而且走回收站（需求 §五.4、§六）
    // ================================================================

    /// <summary>
    /// 勾了「合并完成后删除源音效包」时：源包走【既有的整包回收站流程】，
    /// 不是永久删除，随时能从「撤销」里拿回来。
    /// </summary>
    [Fact]
    public async Task DeleteSourceAfterMerge_GoesThroughTheRecycleBin()
    {
        using var fixture = new MergeUiFixture();

        var viewModel = await fixture.CreateLoadedCleanWindowAsync();

        viewModel.DeleteSourceAfterMerge = true;

        await viewModel.ExecuteAsync();

        // ---------- 源包目录真的不在了 ----------
        Assert.False(Directory.Exists(fixture.CleanA));

        // ---------- 而且是被【目录回收】拿走的，不是被 rm -rf ----------
        Assert.Contains(fixture.CleanA, fixture.Bin.DirectoryCalls);

        // ---------- 状态文字必须说清「可以撤销」 ----------
        Assert.Contains("回收站", viewModel.StatusText, StringComparison.Ordinal);
        Assert.Contains("撤销", viewModel.StatusText, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⭐ 没勾的时候源包必须【一个字节都不动】。
    /// </summary>
    [Fact]
    public async Task WithoutTheFlag_TheSourcePackageIsUntouched()
    {
        using var fixture = new MergeUiFixture();

        var before = fixture.Tree(fixture.CleanA);

        var viewModel = await fixture.CreateLoadedCleanWindowAsync();

        await viewModel.ExecuteAsync();

        Assert.Equal(before, fixture.Tree(fixture.CleanA));
        Assert.Empty(fixture.Bin.DirectoryCalls);
        Assert.Contains("没有删除", viewModel.StatusText, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⭐⭐ 复制失败时【绝不能删源包】。
    ///
    /// ============================================================
    /// 【为什么这一条是整个 Stage 9.2 最要紧的一条】
    /// ============================================================
    /// 合并失败还把源删掉，等于把用户的东西弄丢：目标包里没有，
    /// 源包里也没有了。
    ///
    /// 所以 Core 在删源之前有三道闸门：用户勾了 + 核对通过 + 没有冲突。
    /// 这条测试用一个「永远失败」的复制器把【核对】那道闸门踩下去。
    /// </summary>
    [Fact]
    public async Task WhenCopyingFails_TheSourcePackageIsNeverDeleted()
    {
        using var fixture = new MergeUiFixture();

        var merge = new MergeService(
            fixture.Services.Database,
            new AlwaysFailingCopier(),
            fixture.Services.PackageCleanup,
            fixture.Services.Operations);

        var viewModel = new MergeWindowViewModel(merge, fixture.CleanA, fixture.CleanB, MergeDirection.AtoB);

        await viewModel.LoadAsync();

        viewModel.DeleteSourceAfterMerge = true;

        await viewModel.ExecuteAsync();

        // ---------- 源包必须还在 ----------
        Assert.True(Directory.Exists(fixture.CleanA));
        Assert.True(File.Exists(Path.Combine(fixture.CleanA, "only_a2.wav")));
        Assert.Empty(fixture.Bin.DirectoryCalls);

        // ---------- 而且必须【说清楚为什么没删】 ----------
        Assert.Contains("失败 1 个", viewModel.ResultSummaryText, StringComparison.Ordinal);
        Assert.Contains("核对没有通过", viewModel.StatusText, StringComparison.Ordinal);
        Assert.Contains("没有删除源音效包", viewModel.StatusText, StringComparison.Ordinal);
    }

    // ================================================================
    // 五点五、合并删掉的源包必须能【整包撤销】回来
    // ================================================================

    /// <summary>
    /// ⭐⭐ 需求 §五.4 + §六，也是交付清单里的「回收站撤销」那一条。
    ///
    /// ============================================================
    /// 【这条测试在防什么】
    /// ============================================================
    /// 合并删源包走的是既有的 <c>IPackageCleanupService</c>（整包回收站），
    /// 所以「撤销」那边应该认得它 —— 但这件事【没有任何编译期保证】：
    /// 只要哪天合并改成自己删目录，或者写 Operation 时漏了
    /// <c>FileStatus = DELETED</c>，界面上的「撤销」列表就会静默地少一批，
    /// 而合并照样报告成功、磁盘上的包却再也回不来了。
    ///
    /// 所以这里从【真实的合并】一路走到【真实的撤销】，中间不换任何实现：
    ///   合并（勾了删源包）→ 撤销候选里自己出现这一批 → 算计划 → 真的搬回来 →
    ///   A 包连同它的文件原样回到磁盘上，内容一个字节都没变。
    /// </summary>
    [Fact]
    public async Task Merge_DeletesTheSourcePackage_AndTheExistingUndoBringsItBackWhole()
    {
        using var fixture = new MergeUiFixture();

        var viewModel = await fixture.CreateLoadedCleanWindowAsync();

        viewModel.DeleteSourceAfterMerge = true;

        await viewModel.ExecuteAsync();

        // ---------- 合并这一步：源包真的走了回收站 ----------
        Assert.True(viewModel.IsFinished);
        Assert.False(Directory.Exists(fixture.CleanA));
        Assert.Contains(fixture.CleanA, fixture.Bin.DirectoryCalls);
        Assert.Contains("回收站", viewModel.StatusText, StringComparison.Ordinal);

        // ---------- 撤销候选：这一批【自己】出现在既有的撤销列表里 ----------
        var batches = await fixture.Services.Restore.FindUndoableBatchesAsync();

        var batch = Assert.Single(batches);

        // 2 个文件 + 1 个目录（包目录本身）。包级汇总行不算进来。
        Assert.Equal(3, batch.FileCount);
        Assert.Equal(2 * MergeUiFixture.FileSize, batch.TotalBytes);

        // ---------- 撤销计划：每一条都是 Ready ----------
        var plan = await fixture.Services.Restore.BuildPlanAsync(new RestoreRequest(batch.BatchId));

        Assert.True(plan.ContainsDirectoryOperations);
        Assert.Equal(3, plan.TotalCount);
        Assert.Equal(3, plan.ReadyCount);
        Assert.Null(plan.DescribeBlocked());

        // ---------- 真的撤销 ----------
        var restored = await fixture.Services.Restore.ExecuteAsync(plan);

        Assert.True(restored.AllRestored, DescribeRestore(restored));

        // ---------- A 包整棵回来了，而且内容一个字节都没变 ----------
        Assert.True(Directory.Exists(fixture.CleanA));
        Assert.Equal(MergeUiFixture.FillKick, fixture.ReadFill(Path.Combine(fixture.CleanA, "kick.wav")));
        Assert.Equal(MergeUiFixture.FillOnlyA2, fixture.ReadFill(Path.Combine(fixture.CleanA, "only_a2.wav")));

        // ---------- 数据库状态也跟着回到了 ACTIVE ----------
        Assert.Equal(
            FileStatuses.Active,
            fixture.FindFile(Path.Combine(fixture.CleanA, "only_a2.wav"))!.Status);

        // ---------- 撤完之后这一批不再出现在候选里 ----------
        Assert.Empty(await fixture.Services.Restore.FindUndoableBatchesAsync());
    }

    /// <summary>撤销没成功时把每一行摊开，免得只看到一句「AllRestored 是 false」。</summary>
    private static string DescribeRestore(RestoreResult result) => string.Join(
        Environment.NewLine,
        result.Items.Select(item => $"{item.Outcome} / {item.Reason} / {item.OriginalPath}"));

    // ================================================================
    // 六、视觉树：按钮必须在、必须绑对、而且【不许有文件级按钮】
    // ================================================================

    /// <summary>
    /// 窗口上必须真的有：方向两个单选、开始合并、取消、以及那个默认不勾的复选框。
    ///
    /// ⚠️ 有内容冲突时「开始合并」必须是【亮的】—— 冲突不拦合并；
    /// 而「删除源音效包」那个框必须是【灰的】。
    /// </summary>
    [Fact]
    public void MergeWindow_HasTheDirectionChoice_AndTheBoxIsDisabledWhenConflictsExist()
    {
        using var fixture = new MergeUiFixture();

        StaTestHost.RunOnStaThread(() =>
        {
            var viewModel = fixture.CreateWindow();

            var window = new MergeWindow(viewModel);

            try
            {
                window.Show();
                StaTestHost.WaitUntil(
                    () => viewModel.IsPlanningPhase && !viewModel.IsPlanning && viewModel.Conflicts.Count > 0,
                    "合并计划没有算出来");

                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                // ---------- 方向 ----------
                var aToB = StaTestHost.FindByName<RadioButton>(window, "DirectionAtoBRadio");
                var bToA = StaTestHost.FindByName<RadioButton>(window, "DirectionBtoARadio");

                Assert.True(aToB.IsChecked);
                Assert.False(bToA.IsChecked);

                // ---------- 开始合并：有内容冲突也要能点 ----------
                var start = StaTestHost.FindByName<Button>(window, "StartMergeButton");

                Assert.True(start.IsEnabled);
                Assert.Equal("开始合并", start.Content as string);

                // ---------- 「删除源包」默认不勾，而且有冲突时是灰的 ----------
                var deleteSource = StaTestHost.FindByName<CheckBox>(window, "DeleteSourceCheckBox");

                Assert.False(deleteSource.IsChecked);
                Assert.False(deleteSource.IsEnabled);

                // ---------- 按钮文字必须说清「删的是整个源音效包」 ----------
                Assert.Contains(
                    "合并完成后删除源音效包",
                    deleteSource.Content as string ?? string.Empty,
                    StringComparison.Ordinal);

                // ---------- 冲突清单必须真的显示出来（只读） ----------
                var conflictList = StaTestHost.FindByName<ListBox>(window, "ConflictList");

                Assert.Single(conflictList.Items);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// ⭐⭐⭐ 【本次重构最重要的一条回归】「音效包重复清理」页面和
    /// 「合并音效包」窗口里，都【不许】出现任何文件级的「保留」按钮。
    ///
    /// ============================================================
    /// 【这条测试在防什么】
    /// ============================================================
    /// 上一版实现的核心问题不是「对比信息不够详细」，
    /// 而是把两个不同层级的功能混在了一起：
    ///   · 精确重复（文件级）：决定删除哪一个文件 —— 这里才有「保留 A / 保留 B」；
    ///   · 音效包重复清理（音效包级）：判断两个音效包是什么关系。
    ///
    /// 于是「音效包重复清理」页面上出现了「复制到 B…」，
    /// 合并窗口里出现了「保留 A / 保留 B / 两个都保留」——
    /// 用户第一眼看到的是「这里有两个文件，你选择保留哪一个」，
    /// 而不是「这两个音效包到底是什么关系」。
    ///
    /// 这条测试遍历【真实视觉树】，把这一类按钮彻底钉死。
    /// 它遍历的是渲染出来的元素，所以以后有人加回一个这样的按钮，
    /// 无论加在哪一层模板里，这里都会红。
    /// </summary>
    [Fact]
    public async Task PackagePanel_AndMergeWindow_NeverExposeAnyFileLevelKeepButton()
    {
        using var fixture = new MergeUiFixture();

        // ---------- ① 音效包重复清理面板 ----------
        var panel = new Stage9ViewModel(fixture.Services);

        await panel.Packages.AnalyzeAsync();

        Assert.True(await panel.Packages.SelectPairAsync(fixture.PathA, fixture.PathB));

        // 连「详情」展开之后也不许出现 —— 展开的只是只读的文件清单。
        panel.Packages.ToggleDetails();

        StaTestHost.RunOnStaThread(() =>
        {
            var window = new Window
            {
                Content = new Stage9View { DataContext = panel },
                Width = 1500,
                Height = 900,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
                ShowActivated = false,
            };

            try
            {
                window.Show();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(600));

                AssertNoFileLevelActionButtons(window, "「音效包重复清理」页面");
            }
            finally
            {
                window.Close();
            }
        });

        // ---------- ② 合并音效包窗口 ----------
        StaTestHost.RunOnStaThread(() =>
        {
            var viewModel = fixture.CreateWindow();
            var window = new MergeWindow(viewModel);

            try
            {
                window.Show();
                StaTestHost.WaitUntil(
                    () => !viewModel.IsPlanning && viewModel.Conflicts.Count > 0,
                    "合并计划没有算出来");

                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                AssertNoFileLevelActionButtons(window, "「合并音效包」窗口");
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 视觉树里不许有「保留 / 两个都保留 / 复制到…」这类【文件级】动作。
    ///
    /// 注意这里连 RadioButton 一起查 —— 「保留 A」也可以被实现成一个单选框，
    /// 只查按钮会漏掉那种写法。
    /// </summary>
    private static void AssertNoFileLevelActionButtons(DependencyObject root, string where)
    {
        var forbidden = new[] { "保留", "两个都", "复制到" };

        var offenders = StaTestHost
            .FindAll<ButtonBase>(root)
            .Select(element => element.Content as string ?? string.Empty)
            .Where(text => forbidden.Any(word => text.Contains(word, StringComparison.Ordinal)))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            $"{where}里出现了文件级的动作按钮：{string.Join(" / ", offenders)}"
            + "。本页/本窗口讨论的是「两个音效包的关系」，"
            + "「某一个文件留哪一份」属于「精确重复」那一页。");
    }

    // ================================================================
    // 七、和对比结果页接起来
    // ================================================================

    /// <summary>
    /// 从「音效包重复清理」面板一路走到合并：选中一对包 → 合并 A → B →
    /// 界面重新分析，数字全部从数据库重算。
    /// </summary>
    [Fact]
    public async Task PackagePairPanel_MergesAndThenRecomputesEverything()
    {
        using var fixture = new MergeUiFixture();

        var panel = new Stage9ViewModel(fixture.Services);

        await panel.Packages.AnalyzeAsync();

        var found = await panel.Packages.SelectPairAsync(fixture.PathA, fixture.PathB);

        Assert.True(found, "合并夹具里的两个包没有出现在「有重复关系的一对」里");

        // 合并之前：A 独有 1 个、B 独有 1 个、冲突 1 个、相同 1 个。
        Assert.Contains("完全相同 1 个", panel.Packages.SummaryLineText, StringComparison.Ordinal);
        Assert.Contains("A 独有 1 个", panel.Packages.SummaryLineText, StringComparison.Ordinal);
        Assert.Contains("内容冲突 1 个", panel.Packages.SummaryLineText, StringComparison.Ordinal);
        Assert.Equal("存在内容冲突", panel.Packages.RelationTitleText);
        Assert.True(panel.Packages.CanMerge);

        // ---------- 真的合并一次 ----------
        // ⚠️ 方向在页面上选，合并窗口里【没有】「保留哪一份」这种决定。
        var merge = panel.Packages.CreateMergeViewModel();

        Assert.Equal(MergeDirection.AtoB, merge.Direction);

        await merge.LoadAsync();
        await merge.ExecuteAsync();

        await panel.Packages.RefreshAfterMergeAsync(merge.ResultSummaryText);

        // ---------- 合并之后：only_a.wav 两边都有了，A 不再独有 ----------
        Assert.Contains("A 独有 0 个", panel.Packages.SummaryLineText, StringComparison.Ordinal);
        Assert.Contains("完全相同 2 个", panel.Packages.SummaryLineText, StringComparison.Ordinal);

        // ⚠️ 冲突【还在】—— 合并从来没有动过它。这正是本层该有的行为。
        Assert.Contains("内容冲突 1 个", panel.Packages.SummaryLineText, StringComparison.Ordinal);
        Assert.Equal("存在内容冲突", panel.Packages.RelationTitleText);

        // 所以「谁更完整」这件事仍然说不清 —— 这正是需求 §三 要求的诚实说法。
        Assert.Contains("无法判断哪一方更完整", panel.Packages.CompletenessText, StringComparison.Ordinal);

        // 而且结果文字没有被后面的刷新冲掉。
        Assert.Contains("已复制 1 个文件", panel.Packages.MergeStatusText, StringComparison.Ordinal);
    }

    /// <summary>还没选中一对包时，合并按钮必须是灰的。</summary>
    [Fact]
    public async Task MergeButton_IsDisabledUntilAPairIsSelected()
    {
        using var fixture = new MergeUiFixture();

        var panel = new Stage9ViewModel(fixture.Services);

        await panel.Packages.AnalyzeAsync();

        Assert.False(panel.Packages.CanMerge);

        // 而且这时候调它必须【明确失败】，不能悄悄拿两个空路径去合并。
        Assert.Throws<InvalidOperationException>(() => panel.Packages.CreateMergeViewModel());
    }
}

/// <summary>
/// 一个【永远失败】的复制器 —— 专门用来验证「复制失败时绝不删源包」。
///
/// 真实的 <see cref="MergeFileCopier"/> 只在目标位置已经有同名文件时才失败，
/// 那种情况在测试里很难稳定制造（而且它同时也证明了「绝不覆盖」）。
/// 这里直接让每一次复制都失败，把 Core 的「核对」那道闸门踩下去。
/// </summary>
internal sealed class AlwaysFailingCopier : IMergeFileCopier
{
    /// <inheritdoc />
    public MergeCopyResult Copy(string sourcePath, string targetPath) =>
        MergeCopyResult.Fail("（测试）磁盘满了，这一个没有复制成功。");
}

/// <summary>
/// 「合并音效包」界面测试的夹具。
///
/// ============================================================
/// 【两对包，各有各的用途】
/// ============================================================
/// 第一对（有内容冲突）—— 用来测「冲突只被标记、两边都不动」：
///
///   Merge/PackA   hit.wav(10)  only_a.wav(11)  shared.wav(12)
///   Merge/PackB   hit.wav(20)  only_b.wav(21)  shared.wav(12)
///
///   · shared.wav  同路径同内容   → 相同文件
///   · hit.wav     同路径不同内容 → 内容冲突
///   · only_a.wav  只在 A 里      → A 独有
///   · only_b.wav  只在 B 里      → B 独有
///
/// 第二对（完全干净，没有冲突）—— 用来测「删除源包」和「撤销」：
///
///   Merge/CleanA  kick.wav(30)  only_a2.wav(31)
///   Merge/CleanB  kick.wav(30)  only_b2.wav(32)
///
///   ⚠️ 为什么删源包要另用一对包：有内容冲突时 Core 会【结构性】地
///   拒绝删源包（目标包里没有那些文件的对应物）。用第一对包测「删源包」，
///   测出来的是那条禁令，而不是删除本身。
///
/// 括号里的数字是文件内容的填充字节：相同的填充 = 逐字节相同 = 重复。
/// ⚠️ 这些文件【不是合法音频】（就是一堆字节），所以一个 metadata 都读不出来。
///
/// 回收站是假的，所有东西都只在临时目录里；跑完用户磁盘上不会少任何文件。
/// </summary>
internal sealed class MergeUiFixture : IDisposable
{
    /// <summary>每个音频文件的字节数。</summary>
    public const int FileSize = 2048;

    /// <summary>A 侧 hit.wav 的填充字节。</summary>
    public const byte FillA = 10;

    /// <summary>A 独有的那个文件的填充字节。</summary>
    public const byte FillOnlyA = 11;

    /// <summary>两边内容相同的那个文件的填充字节。</summary>
    public const byte FillShared = 12;

    /// <summary>B 侧 hit.wav 的填充字节。</summary>
    public const byte Fill = 20;

    /// <summary>干净那一对里两边都有的文件的填充字节。</summary>
    public const byte FillKick = 30;

    /// <summary>干净那一对里 A 独有的文件的填充字节。</summary>
    public const byte FillOnlyA2 = 31;

    /// <summary>干净那一对里 B 独有的文件的填充字节。</summary>
    public const byte FillOnlyB2 = 32;

    private readonly Stage9UiFixture _inner = new(createAudio: false);

    /// <summary>建两对音效包（一对有冲突、一对完全干净）。</summary>
    public MergeUiFixture()
    {
        _inner.AddPackage(
            "Merge/PackA",
            ("hit.wav", FillA),
            ("only_a.wav", FillOnlyA),
            ("shared.wav", FillShared));

        _inner.AddPackage(
            "Merge/PackB",
            ("hit.wav", Fill),
            ("only_b.wav", 21),
            ("shared.wav", FillShared));

        _inner.AddPackage("Merge/CleanA", ("kick.wav", FillKick), ("only_a2.wav", FillOnlyA2));
        _inner.AddPackage("Merge/CleanB", ("kick.wav", FillKick), ("only_b2.wav", FillOnlyB2));

        // 建完必须重扫 —— 包清单完全来自 Files 表。
        _inner.Rescan();
    }

    /// <summary>底层的 Stage 9 夹具（数据库、扫描、Hash、假回收站）。</summary>
    public Stage9UiFixture Inner => _inner;

    public AppServices Services => _inner.Services;

    /// <summary>假回收站（文件 + 目录两种能力）。</summary>
    public SimulatedDirectoryRecycleBin Bin => _inner.Bin;

    /// <summary>A 包目录（有内容冲突的那一对）。</summary>
    public string PathA => _inner.PackagePath("Merge/PackA");

    /// <summary>B 包目录。</summary>
    public string PathB => _inner.PackagePath("Merge/PackB");

    /// <summary>干净那一对的 A 包目录。</summary>
    public string CleanA => _inner.PackagePath("Merge/CleanA");

    /// <summary>干净那一对的 B 包目录。</summary>
    public string CleanB => _inner.PackagePath("Merge/CleanB");

    /// <summary>A 包里的一个文件。</summary>
    public string FileInA(string name) => Path.Combine(PathA, name);

    /// <summary>B 包里的一个文件。</summary>
    public string FileInB(string name) => Path.Combine(PathB, name);

    /// <summary>建一个还没算计划的合并窗口视图模型（有冲突的那一对）。</summary>
    public MergeWindowViewModel CreateWindow(MergeDirection direction = MergeDirection.AtoB) =>
        new(Services.Merge, PathA, PathB, direction);

    /// <summary>建一个已经算好计划的合并窗口视图模型（有冲突的那一对）。</summary>
    public async Task<MergeWindowViewModel> CreateLoadedWindowAsync(MergeDirection direction = MergeDirection.AtoB)
    {
        var viewModel = CreateWindow(direction);

        await viewModel.LoadAsync();

        return viewModel;
    }

    /// <summary>建一个已经算好计划的合并窗口视图模型（干净的那一对）。</summary>
    public async Task<MergeWindowViewModel> CreateLoadedCleanWindowAsync(
        MergeDirection direction = MergeDirection.AtoB)
    {
        var viewModel = new MergeWindowViewModel(Services.Merge, CleanA, CleanB, direction);

        await viewModel.LoadAsync();

        return viewModel;
    }

    /// <summary>读一个文件的内容（只用来判断它是哪一份 —— 全部字节都一样）。</summary>
    public byte ReadFill(string path)
    {
        using var stream = File.OpenRead(path);

        return (byte)stream.ReadByte();
    }

    /// <summary>数据库里某个路径的记录（没有就是 null）。</summary>
    public FileModel? FindFile(string fullPath)
    {
        foreach (var library in Services.Database.GetLibraries())
        {
            foreach (var file in Services.Database.GetFilesUnderDirectory(library.RootPath))
            {
                if (string.Equals(file.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }
        }

        return null;
    }

    /// <summary>一棵目录树里所有文件的「相对路径 + 大小 + 内容首字节」，用来断言「一个字节都没动」。</summary>
    public string Tree(string directory) => string.Join(
        "\n",
        Directory
            .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path =>
            {
                var info = new FileInfo(path);

                return $"{Path.GetRelativePath(directory, path)}|{info.Length}|{ReadFill(path)}";
            }));

    public void Dispose() => _inner.Dispose();
}

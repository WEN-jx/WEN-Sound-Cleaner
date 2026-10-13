using System.IO;
using System.Windows;
using System.Windows.Controls;
using WENSoundCleaner.App;
using WENSoundCleaner.App.Services;
using WENSoundCleaner.App.ViewModels;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.FolderDiff;
using WENSoundCleaner.Core.Merge;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 「音效包重复清理」页面 Stage 9.3 的验收测试。
///
/// ============================================================
/// 【这一组在守什么】
/// ============================================================
/// Stage 9.3 把这个页面从「五段编号小节平铺」改成了
/// 「两个音效库 → 关系 → 差异统计 → 查看详情 → 最终行动」。
/// 界面怎么排是外观，但下面这四件事是【产品语义】，必须钉死：
///
///   1. 五种关系各有各的说法，而且【必须带方向】——
///      用户看「B 完全包含 A」和看「A 完全包含 B」要做出【相反】的决定；
///   2. 两个整理方向必须【整体反过去】（源变目标、要复制的文件换成另一侧独有的）；
///   3. 「删掉源音效包」是独立的一次决定，而且【有冲突时绝不允许】——
///      冲突的含义是「源包里有一份内容，目标包里没有对应物」，
///      这时候删源包就等于把那部分内容一起送走；
///   4. 这一次改版【没有】碰过精确重复 / 扫描 / 撤销这三条既有链路。
///
/// 第 4 条尤其重要：改的是界面，动的却是同一个 Core。所以这里
/// 从真实的文件、真实的数据库一路走到真实的结果，而不是断言几个字符串。
///
/// 回收站用的是 <see cref="SimulatedDirectoryRecycleBin"/>：
/// 它真的把东西搬进一个临时目录，所以「源包真的走了」可以断言；
/// 而用户磁盘上、用户真实回收站里一个文件都不会多也不会少。
/// </summary>
public sealed class Stage9RelationshipUiTests
{
    // ================================================================
    // 一、五种关系（需求 §「视觉中心 = 关系」）
    // ================================================================

    /// <summary>
    /// ⭐ ① 完全一致：两个音效库的文件一一对应、内容也相同。
    /// </summary>
    [Fact]
    public async Task Relationship_Identical_SaysTheTwoLibrariesMatch()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("a.wav", 1), ("b.wav", 2)], [("a.wav", 1), ("b.wav", 2)]);

        var viewModel = await OpenPairAsync(fixture);

        Assert.Equal("两个音效库内容一致", viewModel.Packages.RelationTitleText);
        Assert.Contains("共有 2 个相同文件。", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);

        // 四个数字：2 相同 / 0 / 0 / 0。
        Assert.Equal([2, 0, 0, 0], viewModel.Packages.Categories.Select(row => row.Count));

        // ⚠️ 完全一致时【不许】说「哪一方更完整」—— 没有哪一方更完整。
        Assert.Contains("没有哪一方更完整", viewModel.Packages.CompletenessText, StringComparison.Ordinal);

        // 也就没有任何独有文件 → 那句「不重复的也会一起走」的提醒不该出现。
        Assert.False(viewModel.Packages.HasOverlapWarning);
    }

    /// <summary>
    /// ⭐ ② B 完全包含 A：三句话各说一件事。
    /// </summary>
    [Fact]
    public async Task Relationship_BContainsA_NamesTheDirectionAndTheExtraCount()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("a.wav", 1), ("b.wav", 2)], [("a.wav", 1), ("b.wav", 2), ("c.wav", 3)]);

        var viewModel = await OpenPairAsync(fixture);

        Assert.Equal("B 完全包含 A", viewModel.Packages.RelationTitleText);
        Assert.Contains("B 与 A 共有 2 个相同文件", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);
        Assert.Contains("B 另外包含 1 个文件", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);
        Assert.Contains("A 中的内容在 B 中均已存在", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);

        Assert.Equal([2, 0, 1, 0], viewModel.Packages.Categories.Select(row => row.Count));

        // ⚠️ 「额外包含」只有在【整个内容都在对方那边】时才敢说。
        Assert.Contains("B 完全包含 A，并额外包含 1 个文件", viewModel.Packages.CompletenessText, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⭐ ③ A 完全包含 B：方向必须反过来说，一个字都不能抄错。
    /// </summary>
    [Fact]
    public async Task Relationship_AContainsB_IsNotTheSameSentenceAsTheOtherWayRound()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("a.wav", 1), ("b.wav", 2), ("c.wav", 3)], [("a.wav", 1), ("b.wav", 2)]);

        var viewModel = await OpenPairAsync(fixture);

        Assert.Equal("A 完全包含 B", viewModel.Packages.RelationTitleText);
        Assert.Contains("A 与 B 共有 2 个相同文件", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);
        Assert.Contains("A 另外包含 1 个文件", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);
        Assert.Contains("B 中的内容在 A 中均已存在", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);

        Assert.Equal([2, 1, 0, 0], viewModel.Packages.Categories.Select(row => row.Count));

        // 方向和上一条【相反】—— 这两句话要是抄反了，用户会往反方向合并。
        Assert.NotEqual("B 完全包含 A", viewModel.Packages.RelationTitleText);
        Assert.DoesNotContain("B 另外包含", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⭐ ④ 双方都有独有：两句独有分开写，最后才敢说「无法互相完全包含」。
    /// </summary>
    [Fact]
    public async Task Relationship_BothHaveUnique_SaysNeitherContainsTheOther()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("a.wav", 1), ("b.wav", 2)], [("a.wav", 1), ("c.wav", 3)]);

        var viewModel = await OpenPairAsync(fixture);

        Assert.Equal("两个音效库存在差异", viewModel.Packages.RelationTitleText);
        Assert.Contains("A 有 1 个独有文件", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);
        Assert.Contains("B 有 1 个独有文件", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);
        Assert.Contains(
            "两个音效库均包含对方没有的内容，因此无法互相完全包含。",
            viewModel.Packages.RelationExplanationText,
            StringComparison.Ordinal);

        Assert.Equal([1, 1, 1, 0], viewModel.Packages.Categories.Select(row => row.Count));

        // ⚠️ 「谁更全」推不出来 —— 只能说不知道。
        Assert.Contains("无法判断哪一方更完整", viewModel.Packages.CompletenessText, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⭐ ⑤ 有内容冲突：标题直接说「存在内容冲突」，而且【不拦】合并。
    ///
    /// 冲突的含义是「同一条路径、两边内容不同」——
    /// A 的那一份其实并没有出现在 B 里，所以这时候
    /// 既不能说「B 包含 A」也不能说「A 包含 B」。
    /// </summary>
    [Fact]
    public async Task Relationship_HasConflict_SaysSoInsteadOfNamingAContainer()
    {
        using var fixture = new RelationshipFixture();
        fixture.BuildWithConflict();

        var viewModel = await OpenPairAsync(fixture);

        Assert.Equal("存在内容冲突", viewModel.Packages.RelationTitleText);
        Assert.Contains(
            "有 1 个文件名称相同，但文件内容不同。",
            viewModel.Packages.RelationExplanationText,
            StringComparison.Ordinal);

        // 冲突把包含关系【彻底阻断】—— 标题里一个字都不许说成「包含」。
        Assert.DoesNotContain("完全包含", viewModel.Packages.RelationTitleText, StringComparison.Ordinal);

        // 1 相同 / 1 A 独有 / 0 B 独有 / 1 冲突。
        Assert.Equal([1, 1, 0, 1], viewModel.Packages.Categories.Select(row => row.Count));

        // ⚠️ 有冲突【不拦】合并：该复制的那部分照样复制。
        Assert.True(viewModel.Packages.CanMerge);

        // ⚠️ 冲突也【不许】被说成「哪一方更完整」。
        Assert.Contains("无法判断哪一方更完整", viewModel.Packages.CompletenessText, StringComparison.Ordinal);

        // ⭐ 而且「为什么合并之后不能删源音效包」必须在【页面上】就说清楚 ——
        //    不说的话，用户会在合并预览窗口里遇到一个灰掉的复选框，
        //    却看不到任何原因（「我明明只想留一个包，为什么点不动？」）。
        Assert.True(viewModel.Packages.HasConflictBlockNote);
        Assert.Contains(
            "暂时不能删除源音效包",
            viewModel.Packages.ConflictBlockNoteText,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// ⭐ ⑥ 无冲突：标题里不能出现「冲突」两个字，冲突那张卡片必须是 0。
    /// </summary>
    [Fact]
    public async Task Relationship_WithoutConflict_NeverMentionsConflict()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("a.wav", 1), ("b.wav", 2)], [("a.wav", 1), ("b.wav", 2), ("c.wav", 3)]);

        var viewModel = await OpenPairAsync(fixture);

        Assert.DoesNotContain("冲突", viewModel.Packages.RelationTitleText, StringComparison.Ordinal);
        Assert.DoesNotContain("内容不同", viewModel.Packages.RelationExplanationText, StringComparison.Ordinal);

        // 没有冲突 → 那句「因此暂时不能删源音效包」不该出现（它是废话，还会吓人）。
        Assert.False(viewModel.Packages.HasConflictBlockNote);

        var conflict = viewModel.Packages.Categories.Single(row => row.Category == DiffCategory.Conflict);

        Assert.Equal(0, conflict.Count);

        // 统计卡片上的四个字段（这一版新加的）也必须各就各位。
        Assert.Equal("内容冲突", conflict.TitleText);
        Assert.Equal("文件内容不同", conflict.CaptionText);
        Assert.Equal("0", conflict.CountDisplay);
        Assert.Equal("Danger", conflict.AccentKey);
    }

    // ================================================================
    // 二、整理方向（需求 §四）
    // ================================================================

    /// <summary>
    /// ⭐ ⑦ A → B：A 独有的文件被复制到 B，B 独有的文件【留在原地】。
    /// </summary>
    [Fact]
    public async Task Direction_AtoB_CopiesTheSourceOnlyFilesIntoB()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("kick.wav", 1), ("only_a.wav", 2)], [("kick.wav", 1), ("only_b.wav", 3)]);

        var viewModel = await OpenPairAsync(fixture);

        Assert.Equal(MergeDirection.AtoB, viewModel.Packages.MergeDirection);

        var merge = viewModel.Packages.CreateMergeViewModel();

        Assert.Equal(MergeDirection.AtoB, merge.Direction);
        Assert.Equal("PackA", merge.SourceName);
        Assert.Equal("PackB", merge.TargetName);

        await merge.LoadAsync();
        await merge.ExecuteAsync();

        Assert.True(File.Exists(fixture.FileInB("only_a.wav")));

        // B 独有的文件【没有】被搬过去 —— 合并是单向的。
        Assert.False(File.Exists(fixture.FileInA("only_b.wav")));

        // 源包一个字节都没少（没勾「删除源音效包」）。
        Assert.True(File.Exists(fixture.FileInA("only_a.wav")));
    }

    /// <summary>
    /// ⭐ ⑧ B → A：整体反过去。方向反了的话界面上完全看不出来 ——
    /// 「A → B」和「B → A」的文字都对，只是文件往反方向走了。
    /// </summary>
    [Fact]
    public async Task Direction_BtoA_CopiesTheOtherWayRound()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("kick.wav", 1), ("only_a.wav", 2)], [("kick.wav", 1), ("only_b.wav", 3)]);

        var viewModel = await OpenPairAsync(fixture);

        // 用户点的是页面上那张「B → A」的卡片。
        viewModel.Packages.IsMergeBtoA = true;

        Assert.Equal(MergeDirection.BtoA, viewModel.Packages.MergeDirection);

        var merge = viewModel.Packages.CreateMergeViewModel();

        Assert.Equal(MergeDirection.BtoA, merge.Direction);
        Assert.Equal("PackB", merge.SourceName);
        Assert.Equal("PackA", merge.TargetName);

        await merge.LoadAsync();
        await merge.ExecuteAsync();

        Assert.True(File.Exists(fixture.FileInA("only_b.wav")));

        // 反过来那一份【没有】被复制过去。
        Assert.False(File.Exists(fixture.FileInB("only_a.wav")));
    }

    // ================================================================
    // 三、源音效包（需求 §五.4、§六）
    // ================================================================

    /// <summary>
    /// ⭐ ⑨ 默认【不删】源音效包：整个文件夹逐字节不动，Operations 一行都不写。
    /// </summary>
    [Fact]
    public async Task Source_NotTicked_LeavesTheSourcePackageByteIdentical()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("kick.wav", 1), ("only_a.wav", 2)], [("kick.wav", 1), ("only_b.wav", 3)]);

        var viewModel = await OpenPairAsync(fixture);

        var beforeA = fixture.Tree(fixture.PathA);
        var beforeB = fixture.Tree(fixture.PathB);

        var merge = viewModel.Packages.CreateMergeViewModel();

        await merge.LoadAsync();

        // 「合并完成后删除源音效包」默认【不勾】。
        Assert.False(merge.DeleteSourceAfterMerge);
        Assert.True(merge.CanDeleteSource);

        await merge.ExecuteAsync();

        // B 里多了一个文件，A 一个字节都没变。
        Assert.True(File.Exists(fixture.FileInB("only_a.wav")));
        Assert.Equal(beforeA, fixture.Tree(fixture.PathA));
        Assert.NotEqual(beforeB, fixture.Tree(fixture.PathB));

        // 而且根本没有碰过回收站。
        Assert.Empty(fixture.Bin.Calls);
        Assert.Empty(fixture.Bin.DirectoryCalls);
        Assert.Empty(fixture.Services.Database.GetCleanupSessions());
    }

    /// <summary>
    /// ⭐ ⑩ 勾了「合并完成后删除源音效包」：源包【整个文件夹】消失。
    /// </summary>
    [Fact]
    public async Task Source_Ticked_RemovesTheWholeSourcePackage()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("kick.wav", 1), ("only_a.wav", 2)], [("kick.wav", 1), ("only_b.wav", 3)]);

        var viewModel = await OpenPairAsync(fixture);

        var merge = viewModel.Packages.CreateMergeViewModel();

        await merge.LoadAsync();

        merge.DeleteSourceAfterMerge = true;

        await merge.ExecuteAsync();

        // 源包整个不在了，而且内容确实都在目标包里。
        Assert.False(Directory.Exists(fixture.PathA));
        Assert.True(File.Exists(fixture.FileInB("only_a.wav")));
        Assert.True(File.Exists(fixture.FileInB("kick.wav")));

        // 目标包本身一个文件都没少。
        Assert.True(Directory.Exists(fixture.PathB));
    }

    /// <summary>
    /// ⭐ ⑪ 源包走的是【回收站】，不是永久删除 —— 而且批次记录得进 Operations。
    /// </summary>
    [Fact]
    public async Task Source_Ticked_GoesThroughTheRecycleBin_NotPermanentDelete()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("kick.wav", 1), ("only_a.wav", 2)], [("kick.wav", 1), ("only_b.wav", 3)]);

        var viewModel = await OpenPairAsync(fixture);

        var merge = viewModel.Packages.CreateMergeViewModel();

        await merge.LoadAsync();

        merge.DeleteSourceAfterMerge = true;

        await merge.ExecuteAsync();

        // ---------- 是被【目录回收】拿走的 ----------
        Assert.Contains(fixture.PathA, fixture.Bin.DirectoryCalls);

        // ---------- 而且写进了 Operations（按 BatchId 分组的一次清理会话） ----------
        var session = Assert.Single(fixture.Services.Database.GetCleanupSessions());

        Assert.True(session.IsPackageCleanup);
        Assert.Equal(2, session.FileCount);
        Assert.Equal(2 * Stage9UiFixture.FileSize, session.TotalBytes);
        Assert.Contains(session.Packages, package => package.Name == "PackA");

        // ---------- 界面上必须说清「可以撤销」 ----------
        Assert.Contains("回收站", merge.StatusText, StringComparison.Ordinal);
        Assert.Contains("撤销", merge.StatusText, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⭐⭐ ⑫ 复制失败时【绝不】删源包。
    ///
    /// ============================================================
    /// 【为什么这一条是整个 Stage 9.2 / 9.3 最要紧的一条】
    /// ============================================================
    /// 合并失败还把源删掉，等于把用户的东西弄丢：
    /// 目标包里没有，源包里也没有了。
    ///
    /// Core 在删源之前有四道闸门：用户勾了 + 没有取消 + 核对通过 + 没有冲突。
    /// 这条测试用一个「永远失败」的复制器把【核对】那道闸门踩下去。
    /// </summary>
    [Fact]
    public async Task Source_WhenCopyingFails_IsNeverDeleted()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("kick.wav", 1), ("only_a.wav", 2)], [("kick.wav", 1), ("only_b.wav", 3)]);

        var merge = new MergeService(
            fixture.Services.Database,
            new AlwaysFailingCopier(),
            fixture.Services.PackageCleanup,
            fixture.Services.Operations);

        var viewModel = new MergeWindowViewModel(merge, fixture.PathA, fixture.PathB, MergeDirection.AtoB);

        await viewModel.LoadAsync();

        viewModel.DeleteSourceAfterMerge = true;

        await viewModel.ExecuteAsync();

        // ---------- 源包必须还在 ----------
        Assert.True(Directory.Exists(fixture.PathA));
        Assert.True(File.Exists(fixture.FileInA("only_a.wav")));
        Assert.Empty(fixture.Bin.DirectoryCalls);

        // ---------- 而且必须【说清楚为什么没删】 ----------
        Assert.Contains("失败 1 个", viewModel.ResultSummaryText, StringComparison.Ordinal);
        Assert.Contains("核对没有通过", viewModel.StatusText, StringComparison.Ordinal);
        Assert.Contains("没有删除源音效包", viewModel.StatusText, StringComparison.Ordinal);
    }

    /// <summary>
    /// ⭐⭐ ⑬ 有内容冲突时【不能】删源音效包 —— 就算用户勾了也不行。
    ///
    /// 判据是【结构性的】（目标包里有没有源包的全部内容），
    /// 不是「用户勾没勾」。
    /// </summary>
    [Fact]
    public async Task Source_WithConflicts_CannotBeDeletedEvenWhenTheUserAsks()
    {
        using var fixture = new RelationshipFixture();
        fixture.BuildWithConflict();

        var viewModel = await OpenPairAsync(fixture);

        var merge = viewModel.Packages.CreateMergeViewModel();

        await merge.LoadAsync();

        // ---------- 界面上那个框本来就是灰的 ----------
        Assert.False(merge.CanDeleteSource);
        Assert.False(merge.CanChangeDeleteSource);

        // ---------- 就算绕过界面强行写 true，也只会被压回 false ----------
        merge.DeleteSourceAfterMerge = true;

        Assert.False(merge.DeleteSourceAfterMerge);

        await merge.ExecuteAsync();

        // ---------- 该复制的那一份照样复制了 ----------
        // （冲突只拦「删源包」，不拦「把源包独有的内容并过去」。）
        Assert.True(File.Exists(fixture.FileInB("only_a.wav")));

        // ---------- 但源包原样留着 ----------
        Assert.True(Directory.Exists(fixture.PathA));
        Assert.True(File.Exists(fixture.FileInA("hit.wav")));
        Assert.Empty(fixture.Bin.DirectoryCalls);

        // ---------- 而且冲突文件【两边都没被动】 ----------
        // 本层没有任何文件级的处理能力：A 的那一份还是 2，B 的那一份还是 3。
        Assert.Equal(2, fixture.ReadFill(fixture.FileInA("hit.wav")));
        Assert.Equal(3, fixture.ReadFill(fixture.FileInB("hit.wav")));
    }

    /// <summary>
    /// ⭐ ⑭ 用户取消：窗口关掉，什么都没执行 —— 磁盘上一切照旧。
    /// </summary>
    [Fact]
    public async Task Source_WhenTheUserCancels_NothingHappensOnDisk()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("kick.wav", 1), ("only_a.wav", 2)], [("kick.wav", 1), ("only_b.wav", 3)]);

        var viewModel = await OpenPairAsync(fixture);

        var beforeA = fixture.Tree(fixture.PathA);
        var beforeB = fixture.Tree(fixture.PathB);

        var merge = viewModel.Packages.CreateMergeViewModel();

        await merge.LoadAsync();

        // 用户勾了删源包，然后……按了「取消」。
        merge.DeleteSourceAfterMerge = true;

        // 「取消」就是关掉窗口 —— 页面靠 IsFinished 判断该不该刷新。
        Assert.False(merge.IsFinished);

        // ---------- 磁盘、回收站、数据库全都原封不动 ----------
        Assert.Equal(beforeA, fixture.Tree(fixture.PathA));
        Assert.Equal(beforeB, fixture.Tree(fixture.PathB));
        Assert.Empty(fixture.Bin.Calls);
        Assert.Empty(fixture.Bin.DirectoryCalls);
        Assert.Empty(fixture.Services.Database.GetCleanupSessions());
    }

    // ================================================================
    // 四、UI 回归：这次改版没有碰过别的链路（需求 §「优先级」）
    // ================================================================

    /// <summary>
    /// ⭐ ⑮ 精确重复不受影响。
    ///
    /// 这一页和「精确重复」共用同一个数据库、同一批 Hash。
    /// 改界面的过程里最容易悄悄弄坏的就是这条查询链路 ——
    /// 而它坏了以后「音效包重复清理」照样能跑（它有自己的一套聚合），
    /// 只有「精确重复」那一页会变成空的。
    /// </summary>
    [Fact]
    public async Task Regression_ExactDuplicateLayerIsUntouched()
    {
        using var fixture = new Stage9UiFixture();

        // 夹具：31 有三份（A1/a、A2/a、B1/x）、33 有两份（A1/c、B1/y）、40 有十二份。
        var summary = await fixture.Services.Files.GetDuplicateSummaryAsync();

        Assert.Equal(3L, summary.GroupCount);
        Assert.Equal(17L, summary.FileCount);
        Assert.Equal(14L * Stage9UiFixture.FileSize, summary.RecoverableBytes);

        // 分组本身也照样查得出来（不是只有一个总数）。
        var page = await fixture.Services.Files.GetDuplicateGroupsAsync(1, 100);

        Assert.Equal(3L, page.TotalCount);
        Assert.Equal(3, page.Items.Count);

        // ⚠️ 重复检测【故意跨音频库】—— 这一条是产品语义，不许被「优化」掉。
        var biggest = page.Items.Single(group => group.CopyCount == 12);

        // ⚠️ WastedBytes 是 (份数 - 1) × 大小，不是份数 × 大小 ——
        //    留一份不算浪费。写成 12 × 大小的话这条测试会【看起来更严格】，
        //    其实是在断言一个错的公式。
        Assert.Equal(11L * Stage9UiFixture.FileSize, biggest.WastedBytes);
    }

    /// <summary>
    /// ⭐ ⑯ 扫描不受影响：增量扫描照旧 —— 新文件能被发现，重扫不会写出重复记录。
    /// </summary>
    [Fact]
    public async Task Regression_ScanIsUntouched()
    {
        using var fixture = new Stage9UiFixture();

        var before = fixture.Services.Database.GetFilesUnderDirectory(fixture.AudioDirectory).Count;

        // 往磁盘上放一个新文件，重扫 —— 增量扫描必须认出来。
        var added = Path.Combine(fixture.AudioDirectory, "LibraryC", "Pack_C1", "new.wav");

        File.WriteAllBytes(added, Enumerable.Repeat((byte)99, Stage9UiFixture.FileSize).ToArray());

        fixture.Rescan();

        var after = fixture.Services.Database.GetFilesUnderDirectory(fixture.AudioDirectory);

        Assert.Equal(before + 1, after.Count);

        var record = after.Single(file => string.Equals(file.FullPath, added, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(FileStatuses.Active, record.Status);
        Assert.Equal(Stage9UiFixture.FileSize, record.FileSize);
        Assert.False(string.IsNullOrWhiteSpace(record.FileHash));

        // 再扫一次：路径 + 大小 + 修改时间都没变 → 跳过，不会写出第二条记录。
        fixture.Rescan();

        Assert.Equal(
            before + 1,
            fixture.Services.Database.GetFilesUnderDirectory(fixture.AudioDirectory).Count);
    }

    /// <summary>
    /// ⭐ ⑰ 撤销不受影响：从页面删掉的整个音效包，照旧能从「撤销」里整包拿回来。
    ///
    /// 这条路【没有任何编译期保证】：只要哪天整包删除改成自己删目录，
    /// 或者写 Operation 时漏了 <c>FileStatus = DELETED</c>，
    /// 界面上的「撤销」列表就会静默地少一批，而删除照样报告成功。
    /// </summary>
    [Fact]
    public async Task Regression_UndoStillBringsBackAWholeDeletedPackage()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("kick.wav", 1), ("only_a.wav", 2)], [("kick.wav", 1), ("only_b.wav", 3)]);

        var viewModel = await OpenPairAsync(fixture);

        // ---------- 从页面删掉整个 A 包 ----------
        var plan = viewModel.Packages.BuildDeletePlan(viewModel.Packages.SideA);

        Assert.False(plan.IsEmpty);

        var result = await viewModel.Packages.DeletePackageAsync(plan);

        Assert.Equal(1, result.DeletedPackages);
        Assert.False(Directory.Exists(fixture.PathA));

        // ---------- 撤销候选：这一批【自己】出现在既有的撤销列表里 ----------
        var batch = Assert.Single(await fixture.Services.Restore.FindUndoableBatchesAsync());

        var restorePlan = await fixture.Services.Restore.BuildPlanAsync(new RestoreRequest(batch.BatchId));

        Assert.True(restorePlan.ContainsDirectoryOperations);
        Assert.Equal(restorePlan.TotalCount, restorePlan.ReadyCount);
        Assert.Null(restorePlan.DescribeBlocked());

        // ---------- 真的撤销：整棵树连同内容一起回来 ----------
        var restored = await fixture.Services.Restore.ExecuteAsync(restorePlan);

        Assert.True(
            restored.AllRestored,
            string.Join(
                Environment.NewLine,
                restored.Items.Select(item => $"{item.Outcome} / {item.Reason} / {item.OriginalPath}")));

        Assert.True(Directory.Exists(fixture.PathA));
        Assert.Equal(2, fixture.ReadFill(fixture.FileInA("only_a.wav")));
        Assert.Equal(1, fixture.ReadFill(fixture.FileInA("kick.wav")));

        Assert.Equal(
            FileStatuses.Active,
            FindFile(fixture.Services, fixture.FileInA("only_a.wav"))!.Status);
    }

    // ================================================================
    // 五、版式：视觉中心是「关系」，四个数字默认可见，文件清单默认不出现
    // ================================================================

    /// <summary>
    /// ⭐ 版式验收：四个数字必须【默认就看得见】，文件清单必须【默认不出现】。
    ///
    /// 这一条只能在真实的视觉树上测：
    ///   · <c>StatCards</c> 绑的是 <c>Packages.Categories</c>，
    ///     一旦有人把它挪进「查看详情」里面，用户就再也看不到「差多少」了；
    ///   · <c>CategoryList</c> 的可见性绑的是 <c>Packages.ShowDetails</c>，
    ///     一旦绑错（比如绑成 HasDetails），一进页面就是一屏文件。
    ///
    /// ⚠️ 注意断言的是 <c>Visibility</c> 而不是「找不找得到」——
    /// Visibility=Collapsed 的元素【照样】留在视觉树上、照样能被找到，
    /// 只是用户一个字都看不见。
    /// </summary>
    [Fact]
    public async Task Layout_ShowsTheRelationshipAndTheFourNumbers_ButHidesTheFileLists()
    {
        using var fixture = new RelationshipFixture();
        fixture.Build([("a.wav", 1), ("b.wav", 2)], [("a.wav", 1), ("b.wav", 2), ("c.wav", 3)]);

        var viewModel = await OpenPairAsync(fixture);

        StaTestHost.RunOnStaThread(() =>
        {
            var window = Show(viewModel);

            try
            {
                // ---------- ① 关系是一行大字，而且真的可见 ----------
                var relation = StaTestHost.FindByName<TextBlock>(window, "RelationTitleText");

                Assert.Equal(Visibility.Visible, relation.Visibility);
                Assert.Equal("B 完全包含 A", relation.Text);

                // ---------- ② 四个数字：默认就完整可见 ----------
                var statCards = StaTestHost.FindByName<ItemsControl>(window, "StatCards");

                Assert.Equal(Visibility.Visible, statCards.Visibility);
                Assert.Equal(4, statCards.Items.Count);

                var cards = statCards.Items.Cast<DiffCategoryRow>().ToList();

                Assert.Equal("相同文件", cards[0].TitleText);
                Assert.Equal("2", cards[0].CountDisplay);
                Assert.Equal("两边都有", cards[0].CaptionText);

                Assert.Equal("A 独有", cards[1].TitleText);
                Assert.Equal("0", cards[1].CountDisplay);
                Assert.Equal("仅存在于 A", cards[1].CaptionText);

                Assert.Equal("B 独有", cards[2].TitleText);
                Assert.Equal("1", cards[2].CountDisplay);
                Assert.Equal("仅存在于 B", cards[2].CaptionText);

                Assert.Equal("内容冲突", cards[3].TitleText);
                Assert.Equal("0", cards[3].CountDisplay);
                Assert.Equal("文件内容不同", cards[3].CaptionText);

                // ---------- ③ 文件清单：默认【不出现】 ----------
                var categoryList = StaTestHost.FindByName<ItemsControl>(window, "CategoryList");

                Assert.Equal(Visibility.Collapsed, categoryList.Visibility);

                // 这一对没有内容冲突 → 「因此暂时不能删源音效包」那句话不出现。
                var conflictNote = StaTestHost.FindByName<TextBlock>(window, "ConflictBlockNoteText");

                Assert.Equal(Visibility.Collapsed, conflictNote.Visibility);
                Assert.True(string.IsNullOrEmpty(conflictNote.Text));

                var toggle = StaTestHost.FindByName<Button>(window, "ToggleDetailsButton");

                Assert.Equal("查看详情", toggle.Content as string);

                // ---------- ④ 点开之后才出现，而且只是只读清单 ----------
                viewModel.Packages.ToggleDetails();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                Assert.Equal(Visibility.Visible, categoryList.Visibility);
                Assert.Equal("收起详情", toggle.Content as string);

                // ---------- ⑤ 两个「打开文件夹 ↗」各自带自己那一侧的路径 ----------
                var openTags = StaTestHost
                    .FindAll<Button>(window)
                    .Where(button => button.Content is string text && text == "打开文件夹 ↗")
                    .Select(button => button.Tag)
                    .OfType<string>()
                    .OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                Assert.Equal([fixture.PathA, fixture.PathB], openTags);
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

    /// <summary>跑完分析并选中 Rel/PackA ↔ Rel/PackB 这一对。</summary>
    private static async Task<Stage9ViewModel> OpenPairAsync(RelationshipFixture fixture)
    {
        var viewModel = fixture.CreateViewModel();

        await viewModel.Packages.AnalyzeAsync();

        var found = await viewModel.Packages.SelectPairAsync(fixture.PathA, fixture.PathB);

        Assert.True(found, "分析结果里找不到 Rel/PackA ↔ Rel/PackB 这一对。");

        return viewModel;
    }

    /// <summary>数据库里某个路径的记录（没有就是 null）。</summary>
    private static FileModel? FindFile(AppServices services, string fullPath)
    {
        foreach (var library in services.Database.GetLibraries())
        {
            foreach (var file in services.Database.GetFilesUnderDirectory(library.RootPath))
            {
                if (string.Equals(file.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }
        }

        return null;
    }

    /// <summary>把面板开起来（视觉树测试用）。</summary>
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
}

/// <summary>
/// 「两个音效包的关系」测试用的夹具。
///
/// ============================================================
/// 【为什么要单独做一个，而不是直接用 Stage9UiFixture】
/// ============================================================
/// <see cref="Stage9UiFixture"/> 一上来就建了 15 个包、69 对，
/// 那是给「列表 / 分页 / 过滤」用的。关系这一组需要的是
/// 【一对】形状完全可控的包 —— A 有几个、B 有几个、
/// 哪个文件名一样内容不一样，全都要能一眼算清。
///
/// 所以这里先建一个空库（<c>createAudio: false</c>），
/// 再按每个测试的需要现场摆两个包出来。
///
/// 括号里的数字是文件内容的填充字节：相同的填充 = 逐字节相同 = 重复。
/// ⚠️ 这些文件【不是合法音频】（就是一堆字节），所以一个 metadata 都读不出来 ——
/// 这正是「未读取」那几条断言要的状态。
///
/// 回收站是假的，所有东西都只在临时目录里；跑完用户磁盘上不会少任何文件。
/// </summary>
internal sealed class RelationshipFixture : IDisposable
{
    private readonly Stage9UiFixture _inner = new(createAudio: false);

    /// <summary>建两个音效包（Rel/PackA 与 Rel/PackB）并重新扫描 + 算 Hash。</summary>
    /// <param name="a">A 包里的文件：文件名 + 内容填充字节。</param>
    /// <param name="b">B 包里的文件。</param>
    public void Build((string Name, byte Fill)[] a, (string Name, byte Fill)[] b)
    {
        _inner.AddPackage("Rel/PackA", a);
        _inner.AddPackage("Rel/PackB", b);

        // ⚠️ 建完必须重扫 —— 包清单完全来自 Files 表，
        // 不扫、不算 Hash 的话新文件在数据库里根本不存在。
        _inner.Rescan();
    }

    /// <summary>
    /// 建一对【有内容冲突】的包，而且 A 里还有一个只属于它自己的文件。
    ///
    ///   A  shared.wav(1)  hit.wav(2)  only_a.wav(4)
    ///   B  shared.wav(1)  hit.wav(3)
    ///
    ///   · shared.wav  同路径同内容   → 相同文件 1
    ///   · hit.wav     同路径不同内容 → 内容冲突 1
    ///   · only_a.wav  只在 A 里      → A 独有 1
    ///
    /// ⚠️ 为什么一定要放一个 only_a.wav：只有冲突、没有任何独有文件的话，
    /// 合并会「一个文件都不用复制」—— 那样就分不清「合并没有跑」
    /// 和「合并跑了但被冲突拦住了」。有了它，`only_a.wav` 出现在 B 里
    /// 就证明【合并确实跑了】，而源包还在就证明【删源被冲突拦住了】。
    /// </summary>
    public void BuildWithConflict() => Build(
        [("shared.wav", 1), ("hit.wav", 2), ("only_a.wav", 4)],
        [("shared.wav", 1), ("hit.wav", 3)]);

    public AppServices Services => _inner.Services;

    /// <summary>假回收站（文件 + 目录两种能力）。</summary>
    public SimulatedDirectoryRecycleBin Bin => _inner.Bin;

    public string PathA => _inner.PackagePath("Rel/PackA");

    public string PathB => _inner.PackagePath("Rel/PackB");

    /// <summary>A 包里的一个文件。</summary>
    public string FileInA(string name) => Path.Combine(PathA, name);

    /// <summary>B 包里的一个文件。</summary>
    public string FileInB(string name) => Path.Combine(PathB, name);

    public Stage9ViewModel CreateViewModel() => _inner.CreateViewModel();

    /// <summary>读一个文件的内容（只用来判断它是哪一份 —— 全部字节都一样）。</summary>
    public byte ReadFill(string path)
    {
        using var stream = File.OpenRead(path);

        return (byte)stream.ReadByte();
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

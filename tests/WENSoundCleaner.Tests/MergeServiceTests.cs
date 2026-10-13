using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Duplicates;
using WENSoundCleaner.Core.FolderDiff;
using WENSoundCleaner.Core.Merge;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 一个会在指定文件上失败的复制器，用来测「合并中途失败」。
/// </summary>
internal sealed class FailingMergeCopier(IMergeFileCopier inner, Func<string, bool> shouldFail)
    : IMergeFileCopier
{
    /// <summary>被要求失败的源文件路径，按顺序。</summary>
    public List<string> FailedSources { get; } = [];

    /// <inheritdoc />
    public MergeCopyResult Copy(string sourcePath, string targetPath)
    {
        if (shouldFail(sourcePath))
        {
            FailedSources.Add(sourcePath);
            return MergeCopyResult.Fail("（测试）模拟复制失败。");
        }

        return inner.Copy(sourcePath, targetPath);
    }
}

/// <summary>
/// 合并测试夹具：真的临时目录 + 真的扫描 / Hash + 真的复制 + 假回收站。
///
/// 只有「调用 Windows 回收站 API」和「回收站目录在哪」两步是假的。
/// 全程只在临时目录里，绝不碰真实音频库，也不会往用户真实的回收站里放东西。
/// </summary>
public sealed class MergeFixture : IDisposable
{
    private readonly Stage9Fixture _stage9 = new();

    public MergeFixture() => Merge = Build(new MergeFileCopier());

    /// <summary>用指定的复制器建一个合并服务（测失败路径时用）。</summary>
    public MergeService Build(IMergeFileCopier copier) =>
        new(_stage9.Db, copier, _stage9.PackageCleanup, _stage9.Gate)
        {
            ProgressInterval = TimeSpan.Zero,
        };

    public MergeService Merge { get; private set; }

    public Stage9Fixture Stage9 => _stage9;

    public DatabaseService Db => _stage9.Db;

    public TempDirectory Directory => _stage9.Directory;

    /// <summary>A 包的完整路径。</summary>
    public string PackageA => Directory.Combine("PackA");

    /// <summary>B 包的完整路径。</summary>
    public string PackageB => Directory.Combine("PackB");

    /// <summary>建一个包目录，返回完整路径。</summary>
    public string CreatePackage(string name) => Directory.CreateSubdirectory(name);

    /// <summary>在包里写一个音频文件。不同的 fill = 不同的内容 = 不同的 Hash。</summary>
    public string Write(string package, string name, byte fill, int size = 2048) =>
        Directory.CreateFile($@"{package}\{name}", size, fill: fill);

    /// <summary>
    /// 造一份合并请求。
    ///
    /// ⚠️ 这里【没有】「每个冲突怎么处理」这种参数 —— 本层是音效包级的，
    /// 它没有、也不该有文件级的选择。
    /// </summary>
    public MergeRequest Request(MergeDirection direction, bool deleteSource = false) =>
        new(PackageA, PackageB, direction, deleteSource);

    /// <summary>走真实链路：扫描 → 算 Hash。</summary>
    public async Task IndexAsync()
    {
        await _stage9.ScanAsync();
        await _stage9.HashAsync();
    }

    /// <summary>按路径取数据库记录。</summary>
    public FileModel? RecordOf(string fullPath) => _stage9.RecordOf(fullPath);

    /// <summary>当前两个包之间的关系（走真实 SQL）。</summary>
    public FolderRelation Relation() => Db.GetFolderComparison(PackageA, PackageB).Relation;

    /// <summary>某个目录下磁盘上现在有哪些文件（相对路径，排序）。</summary>
    public static IReadOnlyList<string> FilesIn(string directory) =>
        System.IO.Directory.Exists(directory)
            ? [.. System.IO.Directory
                .EnumerateFiles(directory, "*", System.IO.SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(directory, path))
                .OrderBy(text => text, StringComparer.OrdinalIgnoreCase)]
            : [];

    public void Dispose() => _stage9.Dispose();
}

/// <summary>
/// 「合并音效包」这一层的测试（需求 §四–§八）。
///
/// ============================================================
/// 【这一层是【音效包级】的，不是文件级的】
/// ============================================================
/// 它回答的问题是「这两个音效包是什么关系、要不要并成一个」。
/// 它【没有】「某一个同名文件留哪一份」这个概念 ——
/// 同名的冲突文件两边都不动（见 <see cref="MergeAction"/>）。
/// 「留哪一份具体文件」属于「精确重复」那一层。
///
/// ============================================================
/// 【为什么这里走真实链路，而 FolderComparisonTests 直接写数据库】
/// ============================================================
/// 合并会【真的写文件】—— 复制、删源包。这些行为只能在真实文件系统上验证。
/// 所以这里：真的建文件、真的扫描、真的算 Hash、真的复制，
/// 只有回收站 API 是假的。
/// </summary>
public class MergeServiceTests
{
    // ============================================================
    // 0. 需求里点名的十种情况（前六种）
    //
    //    ① 两个音效包完全一致   ② A 完全包含 B   ③ B 完全包含 A
    //    ④ 双方各有独有文件     ⑤ 同名同 Hash    ⑥ 同名不同 Hash
    //    （⑦⑧⑨⑩ 见后面「合并」与「撤销」两节）
    // ============================================================

    /// <summary>① 两个音效包完全一致：一个文件都不用复制。</summary>
    [Fact]
    public async Task Case01_IdenticalPackages_HaveNothingToCopy()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "kick.wav", fill: 1);
        fixture.Write("PackA", "snare.wav", fill: 2);
        fixture.Write("PackB", "kick.wav", fill: 1);
        fixture.Write("PackB", "snare.wav", fill: 2);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));

        Assert.Equal(0, plan.CopyCount);
        Assert.Equal(2, plan.SkipCount);
        Assert.Equal(0, plan.ConflictCount);
        Assert.True(plan.HasNothingToCopy);

        Assert.Equal(FolderRelationKind.Identical, fixture.Relation().Kind);
    }

    /// <summary>② A 完全包含 B：A → B 时要把 A 多出来的那些复制过去。</summary>
    [Fact]
    public async Task Case02_AContainsB_CopiesAExtraFilesIntoB()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "kick.wav", fill: 1);
        fixture.Write("PackA", "extra1.wav", fill: 2);
        fixture.Write("PackA", "extra2.wav", fill: 3);
        fixture.Write("PackB", "kick.wav", fill: 1);

        await fixture.IndexAsync();

        var relation = fixture.Relation();

        Assert.Equal(FolderRelationKind.AContainsB, relation.Kind);
        Assert.Equal("A 完全包含 B", relation.Title);

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));

        Assert.Equal(2, plan.CopyCount);
        Assert.Equal(1, plan.SkipCount);

        await fixture.Merge.ExecuteAsync(plan);

        Assert.Equal(
            new[] { "extra1.wav", "extra2.wav", "kick.wav" },
            MergeFixture.FilesIn(fixture.PackageB));
    }

    /// <summary>③ B 完全包含 A：A → B 时一个文件都不用复制。</summary>
    [Fact]
    public async Task Case03_BContainsA_NothingToCopyWhenMergingAIntoB()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "kick.wav", fill: 1);
        fixture.Write("PackB", "kick.wav", fill: 1);
        fixture.Write("PackB", "extra1.wav", fill: 2);
        fixture.Write("PackB", "extra2.wav", fill: 3);

        await fixture.IndexAsync();

        var relation = fixture.Relation();

        Assert.Equal(FolderRelationKind.BContainsA, relation.Kind);
        Assert.Equal("B 完全包含 A", relation.Title);
        Assert.Contains("B 与 A 共有 1 个相同文件。", relation.Explanation, StringComparison.Ordinal);
        Assert.Contains("B 另外包含 2 个文件。", relation.Explanation, StringComparison.Ordinal);
        Assert.Contains("A 中的内容在 B 中均已存在。", relation.Explanation, StringComparison.Ordinal);

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));

        Assert.Equal(0, plan.CopyCount);
        Assert.Equal(2, plan.TargetOnlyCount);
    }

    /// <summary>④ 双方各有独有文件：两个方向都各有一批文件要复制。</summary>
    [Fact]
    public async Task Case04_BothSidesHaveUniqueFiles()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "shared.wav", fill: 1);
        fixture.Write("PackA", "only_a.wav", fill: 2);
        fixture.Write("PackB", "shared.wav", fill: 1);
        fixture.Write("PackB", "only_b.wav", fill: 3);

        await fixture.IndexAsync();

        var relation = fixture.Relation();

        Assert.Equal(FolderRelationKind.Differ, relation.Kind);
        Assert.Equal("两个音效库存在差异", relation.Title);
        Assert.Contains("A 有 1 个独有文件。", relation.Explanation, StringComparison.Ordinal);
        Assert.Contains("B 有 1 个独有文件。", relation.Explanation, StringComparison.Ordinal);
        Assert.Contains(
            "两个音效库均包含对方没有的内容，因此无法互相完全包含。",
            relation.Explanation,
            StringComparison.Ordinal);

        var forward = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));

        Assert.Equal(1, forward.CopyCount);
        Assert.Equal("only_a.wav", forward.Items.Single(item => item.WritesFile).RelativePath);

        var backward = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.BtoA));

        Assert.Equal(1, backward.CopyCount);
        Assert.Equal("only_b.wav", backward.Items.Single(item => item.WritesFile).RelativePath);
    }

    /// <summary>⑤ 同名同 Hash：算「相同」，不算冲突。</summary>
    [Fact]
    public async Task Case05_SameNameSameHash_IsIdenticalNotConflict()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "hit.wav", fill: 1);
        fixture.Write("PackB", "hit.wav", fill: 1);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));

        Assert.Equal(0, plan.ConflictCount);
        Assert.Equal(1, plan.SkipCount);
        Assert.Equal(0, plan.CopyCount);
    }

    /// <summary>
    /// ⑥ 同名不同 Hash：算「内容冲突」，而且【两边都不动】。
    ///
    /// ⚠️ 这是本次重构最要紧的一条：本层【没有】「保留 A / 保留 B」，
    /// 所以它也不可能替用户覆盖任何一边。
    /// </summary>
    [Fact]
    public async Task Case06_SameNameDifferentHash_IsAConflictAndNothingIsTouched()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "hit.wav", fill: 1);
        fixture.Write("PackB", "hit.wav", fill: 2);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));

        Assert.Equal(1, plan.ConflictCount);
        Assert.Equal(0, plan.CopyCount);

        var item = Assert.Single(plan.Items);

        Assert.Equal(MergeItemReason.Conflict, item.Reason);
        Assert.Equal(MergeAction.Skip, item.Action);
        Assert.False(item.WritesFile);
        Assert.NotNull(item.ExistingTarget);

        var result = await fixture.Merge.ExecuteAsync(plan);

        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(0, result.CopiedCount);
        Assert.Equal(0, result.FailedCount);

        // 两边都是【原来那一份】。
        Assert.Equal(new byte[] { 1 }, ContentsOf(fixture.PackageA, "hit.wav"));
        Assert.Equal(new byte[] { 2 }, ContentsOf(fixture.PackageB, "hit.wav"));

        // 而且一个文件都没有被送进回收站。
        Assert.Empty(fixture.Stage9.Bin.FileCalls);
    }

    /// <summary>
    /// ⭐ 有冲突就【不许】删源音效包 —— 目标包里没有那些文件的对应物，
    /// 删掉源包会连它们一起丢掉。判据是结构性的，不是「用户勾没勾」。
    /// </summary>
    [Fact]
    public async Task Conflict_BlocksDeletingTheSourcePackage_EvenWhenTheUserAsked()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "hit.wav", fill: 1);
        fixture.Write("PackA", "only_a.wav", fill: 3);
        fixture.Write("PackB", "hit.wav", fill: 2);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(
            fixture.Request(MergeDirection.AtoB, deleteSource: true));

        Assert.False(plan.CanDeleteSource, "还有冲突时结构上就不允许删源包。");

        var result = await fixture.Merge.ExecuteAsync(plan);

        // 该复制的那一份照样复制了。
        Assert.Equal(1, result.CopiedCount);

        // 但源包必须原样留着。
        Assert.False(result.SourceDeleted);
        Assert.True(System.IO.Directory.Exists(fixture.PackageA));
        Assert.Contains("同名但内容不同", result.SourceDeletionNote, StringComparison.Ordinal);
        Assert.Empty(fixture.Stage9.Bin.DirectoryCalls);
    }

    // ============================================================
    // 1. 计划：复制什么、跳过什么
    // ============================================================

    [Fact]
    public async Task Plan_CopiesOnlyTheSourceUniqueFiles_AndSkipsIdenticalOnes()
    {
        using var fixture = new MergeFixture();

        // A：kick + snare + 只有 A 有的 impact
        fixture.Write("PackA", "kick.wav", fill: 1);
        fixture.Write("PackA", "snare.wav", fill: 2);
        fixture.Write("PackA", "impact_only_a.wav", fill: 3);

        // B：kick + snare + 只有 B 有的 whoosh
        fixture.Write("PackB", "kick.wav", fill: 1);
        fixture.Write("PackB", "snare.wav", fill: 2);
        fixture.Write("PackB", "whoosh_only_b.wav", fill: 4);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));

        Assert.Equal(1, plan.CopyCount);
        Assert.Equal(2, plan.SkipCount);
        Assert.Equal(0, plan.ConflictCount);
        Assert.Equal(1, plan.TargetOnlyCount);
        Assert.True(plan.CanExecute);
        Assert.Equal("A → B", plan.DirectionText);
        Assert.Equal("B", plan.TargetSideLabel);
        Assert.Equal("A", plan.SourceSideLabel);

        var copy = plan.Items.Single(item => item.WritesFile);

        Assert.Equal("impact_only_a.wav", copy.RelativePath);
    }

    [Fact]
    public async Task Plan_DifferentNameSameContent_IsNotAConflict()
    {
        using var fixture = new MergeFixture();

        // 需求 §八：路径不同但内容一致 = 重复文件，不是冲突。
        fixture.Write("PackA", "Impact_01.wav", fill: 1);
        fixture.Write("PackB", "冲击01.wav", fill: 1);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));

        Assert.Equal(0, plan.ConflictCount);
        Assert.Equal(1, plan.SkipCount);
        Assert.Equal(0, plan.CopyCount);
    }

    /// <summary>
    /// ⭐ 有冲突【不阻止】合并 —— 该复制的那部分照样应该复制过去。
    /// 冲突只是被标记出来（并且拦住「删源包」）。
    /// </summary>
    [Fact]
    public async Task Plan_ConflictsDoNotBlockTheMerge()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "hit.wav", fill: 1);
        fixture.Write("PackA", "only_a.wav", fill: 3);
        fixture.Write("PackB", "hit.wav", fill: 2);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));

        Assert.Equal(1, plan.ConflictCount);
        Assert.Equal(1, plan.CopyCount);
        Assert.True(plan.CanExecute);
    }

    // ============================================================
    // 2. 合并 A → B / B → A（需求里点名的第 ⑦⑧ 种情况）
    // ============================================================

    [Fact]
    public async Task Case07_Execute_AtoB_CopiesTheUniqueFileAndRegistersIt()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "kick.wav", fill: 1);
        fixture.Write("PackA", "impact_only_a.wav", fill: 3);
        fixture.Write("PackB", "kick.wav", fill: 1);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));
        var result = await fixture.Merge.ExecuteAsync(plan);

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.CopiedCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(1, result.RegisteredFileCount);
        Assert.True(result.VerificationPassed);

        // 磁盘上 B 现在有两个文件。
        Assert.Equal(
            new[] { "impact_only_a.wav", "kick.wav" },
            MergeFixture.FilesIn(fixture.PackageB));

        // 数据库里也登记了，而且 Hash 直接沿用源文件（没有重算）。
        var copied = fixture.RecordOf(Path.Combine(fixture.PackageB, "impact_only_a.wav"));

        Assert.NotNull(copied);
        Assert.Equal(FileStatuses.Active, copied!.Status);

        var source = fixture.RecordOf(Path.Combine(fixture.PackageA, "impact_only_a.wav"));

        Assert.Equal(source!.FileHash, copied.FileHash);

        // 源包还在（没勾「删除源」）。
        Assert.True(System.IO.Directory.Exists(fixture.PackageA));
    }

    [Fact]
    public async Task Case08_Execute_BtoA_CopiesTheOtherWayRound()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "kick.wav", fill: 1);
        fixture.Write("PackB", "kick.wav", fill: 1);
        fixture.Write("PackB", "whoosh_only_b.wav", fill: 4);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.BtoA));

        Assert.Equal("B → A", plan.DirectionText);
        Assert.Equal("A", plan.TargetSideLabel);
        Assert.Equal(1, plan.CopyCount);

        var result = await fixture.Merge.ExecuteAsync(plan);

        Assert.True(result.Succeeded);
        Assert.Equal(
            new[] { "kick.wav", "whoosh_only_b.wav" },
            MergeFixture.FilesIn(fixture.PackageA));

        // 源包（B）原样不动 —— 没勾「删除源」时它一个字节都不该变。
        Assert.Equal(
            new[] { "kick.wav", "whoosh_only_b.wav" },
            MergeFixture.FilesIn(fixture.PackageB));
    }

    // ============================================================
    // 3. 绝不覆盖
    // ============================================================

    [Fact]
    public void Copier_RefusesToOverwriteAnExistingTarget()
    {
        using var fixture = new MergeFixture();

        var source = fixture.Write("PackA", "a.wav", fill: 1);
        var target = fixture.Write("PackB", "b.wav", fill: 2);

        var result = new MergeFileCopier().Copy(source, target);

        Assert.False(result.Succeeded);
        Assert.Contains("未覆盖", result.FailureMessage!, StringComparison.Ordinal);

        // 目标一个字节都没变。
        Assert.Equal(new byte[] { 2 }, ContentsOf(fixture.PackageB, "b.wav"));
    }

    [Fact]
    public async Task Execute_NeverOverwrites_EvenIfTheTargetAppearedAfterThePlan()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "impact_only_a.wav", fill: 3);
        fixture.Write("PackB", "kick.wav", fill: 1);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));

        Assert.Equal(1, plan.CopyCount);

        // 计划算完之后，目标位置被人放了一个同名文件。
        fixture.Write("PackB", "impact_only_a.wav", fill: 7);

        var result = await fixture.Merge.ExecuteAsync(plan);

        // 复制必须失败，而不是把那个文件盖掉。
        Assert.Equal(1, result.FailedCount);
        Assert.Equal(0, result.CopiedCount);
        Assert.Equal(new byte[] { 7 }, ContentsOf(fixture.PackageB, "impact_only_a.wav"));
    }

    [Fact]
    public void Copier_CreatesMissingTargetDirectories()
    {
        using var fixture = new MergeFixture();

        var source = fixture.Write("PackA", "deep.wav", fill: 1);
        var target = Path.Combine(fixture.PackageB, "Sub", "Deeper", "deep.wav");

        var result = new MergeFileCopier().Copy(source, target);

        Assert.True(result.Succeeded, result.FailureMessage);
        Assert.True(File.Exists(target));
    }

    // ============================================================
    // 4. 合并中途失败：源包一个字节都不许动
    // ============================================================

    [Fact]
    public async Task Execute_MidwayFailure_DoesNotDeleteTheSource()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "a_only.wav", fill: 1);
        fixture.Write("PackA", "b_only.wav", fill: 2);
        fixture.Write("PackB", "kick.wav", fill: 9);

        await fixture.IndexAsync();

        var failing = new FailingMergeCopier(
            new MergeFileCopier(),
            source => source.EndsWith("b_only.wav", StringComparison.OrdinalIgnoreCase));

        var merge = fixture.Build(failing);

        var plan = await merge.BuildPlanAsync(
            fixture.Request(MergeDirection.AtoB, deleteSource: true));

        var result = await merge.ExecuteAsync(plan);

        Assert.Equal(1, result.FailedCount);
        Assert.Equal(1, result.CopiedCount);
        Assert.False(result.VerificationPassed);

        // 【关键】合并失败时源包绝不能删。
        Assert.False(result.SourceDeleted);
        Assert.True(System.IO.Directory.Exists(fixture.PackageA));
        Assert.Equal(
            new[] { "a_only.wav", "b_only.wav" },
            MergeFixture.FilesIn(fixture.PackageA));
    }

    [Fact]
    public async Task Execute_MidwayFailure_ReportsWhyTheSourceWasKept()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "a_only.wav", fill: 1);
        fixture.Write("PackB", "kick.wav", fill: 9);

        await fixture.IndexAsync();

        var merge = fixture.Build(new FailingMergeCopier(new MergeFileCopier(), _ => true));

        var plan = await merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB, deleteSource: true));
        var result = await merge.ExecuteAsync(plan);

        Assert.False(result.SourceDeleted);
        Assert.Contains("没有删除源音效包", result.SourceDeletionNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_SourceChangedSinceScan_IsSkippedNotCopied()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "a_only.wav", fill: 1, size: 2048);
        fixture.Write("PackB", "kick.wav", fill: 9);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));

        Assert.Equal(1, plan.CopyCount);

        // 计划算完之后源文件被改大了。
        fixture.Write("PackA", "a_only.wav", fill: 1, size: 4096);

        var result = await fixture.Merge.ExecuteAsync(plan);

        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(0, result.CopiedCount);
        Assert.Contains("已经变化", result.Items[0].Note, StringComparison.Ordinal);
        Assert.Equal(new[] { "kick.wav" }, MergeFixture.FilesIn(fixture.PackageB));
    }

    [Fact]
    public async Task Execute_MissingSourceFile_IsFailedNotCopied()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "a_only.wav", fill: 1);
        fixture.Write("PackB", "kick.wav", fill: 9);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));

        // 源文件从磁盘上消失了。
        File.Move(
            Path.Combine(fixture.PackageA, "a_only.wav"),
            Path.Combine(fixture.Directory.Root, "moved-away.wav"));

        var result = await fixture.Merge.ExecuteAsync(plan);

        Assert.Equal(1, result.FailedCount);
        Assert.Contains("已经不存在", result.Items[0].Note, StringComparison.Ordinal);
    }

    // ============================================================
    // 5. 删除源包：必须排在核对【之后】（需求里点名的第 ⑨ 种情况）
    // ============================================================

    [Fact]
    public async Task Case09_Execute_DeleteSourceAfterMerge_RemovesItViaTheRecycleBin()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "kick.wav", fill: 1);
        fixture.Write("PackA", "impact_only_a.wav", fill: 3);
        fixture.Write("PackB", "kick.wav", fill: 1);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(
            fixture.Request(MergeDirection.AtoB, deleteSource: true));

        Assert.True(plan.CanDeleteSource);

        var result = await fixture.Merge.ExecuteAsync(plan);

        Assert.True(result.VerificationPassed);
        Assert.True(result.SourceDeleted);

        // 源包走了，目标包两个文件都在。
        Assert.False(System.IO.Directory.Exists(fixture.PackageA));
        Assert.Equal(
            new[] { "impact_only_a.wav", "kick.wav" },
            MergeFixture.FilesIn(fixture.PackageB));

        // 走的是【回收站】，不是永久删除。
        Assert.Contains(fixture.PackageA, fixture.Stage9.Bin.DirectoryCalls);
    }

    [Fact]
    public async Task Execute_WithoutDeleteSource_KeepsTheSource()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "kick.wav", fill: 1);
        fixture.Write("PackB", "kick.wav", fill: 1);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));
        var result = await fixture.Merge.ExecuteAsync(plan);

        Assert.False(result.SourceDeleted);
        Assert.True(System.IO.Directory.Exists(fixture.PackageA));
        Assert.Contains("保留源音效包", result.SourceDeletionNote, StringComparison.Ordinal);
    }

    // ============================================================
    // 6. 取消
    // ============================================================

    [Fact]
    public async Task Execute_Cancelled_StopsAndNeverDeletesTheSource()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "a_only.wav", fill: 1);
        fixture.Write("PackB", "kick.wav", fill: 9);

        await fixture.IndexAsync();

        var plan = await fixture.Merge.BuildPlanAsync(
            fixture.Request(MergeDirection.AtoB, deleteSource: true));

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var result = await fixture.Merge.ExecuteAsync(plan, progress: null, cancellation.Token);

        Assert.True(result.Cancelled);
        Assert.False(result.SourceDeleted);
        Assert.True(System.IO.Directory.Exists(fixture.PackageA));
    }

    // ============================================================
    // 7. 合并之后：结论应该变成「目标完全包含源」
    // ============================================================

    [Fact]
    public async Task AfterMerge_TheTargetContainsTheSource()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "kick.wav", fill: 1);
        fixture.Write("PackA", "impact_only_a.wav", fill: 3);
        fixture.Write("PackB", "kick.wav", fill: 1);
        fixture.Write("PackB", "whoosh_only_b.wav", fill: 4);

        await fixture.IndexAsync();

        Assert.Equal(FolderRelationKind.Differ, fixture.Relation().Kind);

        var plan = await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB));
        var result = await fixture.Merge.ExecuteAsync(plan);

        Assert.True(result.Succeeded);

        var after = fixture.Relation();

        // B 现在包含 A 的全部内容 —— 而且句子必须说出方向。
        Assert.Equal(FolderRelationKind.BContainsA, after.Kind);
        Assert.Equal("B 完全包含 A", after.Title);
        Assert.Equal(0, after.OnlyInACount);
    }

    /// <summary>
    /// ⭐ 合并完之后「删源包」这件事才真的能成立 ——
    /// 也就是说「能不能删源包」这个判据会随着内容变化而变，它不是一次性的。
    /// </summary>
    [Fact]
    public async Task AfterMerge_DeletingTheSourceBecomesAllowed()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "kick.wav", fill: 1);
        fixture.Write("PackA", "only_a.wav", fill: 3);
        fixture.Write("PackB", "kick.wav", fill: 2);

        await fixture.IndexAsync();

        // 合并前：有冲突 ⇒ 不许删源包。
        var before = await fixture.Merge.BuildPlanAsync(
            fixture.Request(MergeDirection.AtoB, deleteSource: true));

        Assert.False(before.CanDeleteSource);

        // 把 B 里那个冲突文件拿走（这一步是「精确重复」那一层的事，
        // 这里手工模拟一下），冲突就没了。
        File.Move(
            Path.Combine(fixture.PackageB, "kick.wav"),
            Path.Combine(fixture.Directory.Root, "kick-away.wav"));

        await fixture.IndexAsync();

        var after = await fixture.Merge.BuildPlanAsync(
            fixture.Request(MergeDirection.AtoB, deleteSource: true));

        Assert.Equal(0, after.ConflictCount);
        Assert.True(after.CanDeleteSource);

        var result = await fixture.Merge.ExecuteAsync(after);

        Assert.True(result.SourceDeleted);
        Assert.False(System.IO.Directory.Exists(fixture.PackageA));
    }

    [Fact]
    public async Task MergePlan_IsReadOnly_NothingOnDiskChangesUntilExecute()
    {
        using var fixture = new MergeFixture();

        fixture.Write("PackA", "a_only.wav", fill: 1);
        fixture.Write("PackB", "kick.wav", fill: 9);

        await fixture.IndexAsync();

        await fixture.Merge.BuildPlanAsync(fixture.Request(MergeDirection.AtoB, deleteSource: true));

        // 算计划不碰任何文件。
        Assert.Equal(new[] { "a_only.wav" }, MergeFixture.FilesIn(fixture.PackageA));
        Assert.Equal(new[] { "kick.wav" }, MergeFixture.FilesIn(fixture.PackageB));
        Assert.Empty(fixture.Stage9.Bin.FileCalls);
        Assert.Empty(fixture.Stage9.Bin.DirectoryCalls);
    }

    /// <summary>
    /// ⭐ 合并这一层【没有任何文件级的决定】—— 它连表达都表达不出来。
    ///
    /// 这条测试守的是类型本身：<see cref="MergeAction"/> 只有「复制」和
    /// 「什么都不做」两种取值，没有「覆盖目标那一份」这种动作。
    /// 有人以后想加回「保留源」时，这条会先红。
    /// </summary>
    [Fact]
    public void MergeAction_HasNoWayToExpressKeepingOneParticularFile()
    {
        var actions = Enum.GetNames<MergeAction>();

        Assert.Equal(2, actions.Length);
        Assert.Contains(nameof(MergeAction.Copy), actions);
        Assert.Contains(nameof(MergeAction.Skip), actions);

        // 而且没有任何「替换 / 覆盖 / 保留某一侧」的动作。
        foreach (var name in actions)
        {
            Assert.DoesNotContain("Replace", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Overwrite", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Keep", name, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ============================================================
    // 夹具
    // ============================================================

    /// <summary>读一个文件的内容里出现过哪些字节（用来验证「到底复制的是哪一份」）。</summary>
    private static byte[] ContentsOf(string package, string name)
    {
        var bytes = File.ReadAllBytes(Path.Combine(package, name));

        return [.. bytes.Distinct()];
    }
}

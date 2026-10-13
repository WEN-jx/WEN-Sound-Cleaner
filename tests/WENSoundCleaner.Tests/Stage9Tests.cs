using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Directories;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Packages;
using WENSoundCleaner.Core.Restore;

namespace WENSoundCleaner.Tests;

/// <summary>
/// Stage 9：音效包（文件夹级）管理与空文件夹清理。
///
/// ============================================================
/// 【这一组测试在守什么】
/// ============================================================
/// 只有一条，但它决定了整个功能是对的还是灾难性的：
///
///   <b>被删除的东西永远是【文件夹】，不是「某几个重复的 WAV」。</b>
///
/// 所以这里的断言几乎全部落在【磁盘上还剩什么】和【数据库里状态是什么】，
/// 而不是「服务返回了什么」。返回一个 Deleted 却把文件留在磁盘上，
/// 或者反过来——报告失败却已经删掉了——这两种错都必须被测出来。
///
/// 第二件事是撤销：删掉一个包之后，撤销必须把【整棵树】恢复回来，
/// 包括子目录、非音频文件（封面图 / 说明文档）、空子目录，
/// 而不是只把几个音频捞回来。
/// </summary>
public sealed class Stage9Tests
{
    // ================================================================
    // 1. 删整包：删的是文件夹，不是音频
    // ================================================================

    [Fact]
    public async Task PackageDelete_RemovesTheWholeFolder_NotJustTheDuplicateAudio()
    {
        using var fixture = new Stage9Fixture();

        var packagePath = fixture.CreatePackage(
            Path.Combine("SFX_A", "Pack_A"),
            audioCount: 3,
            extraFiles: ["cover.jpg", "readme.txt"],
            subdirectory: "SubFolder",
            emptySubdirectory: "EmptySub");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        // 包目录里现在有 3 个音频 + 2 个非音频 + 子目录里 1 个音频 = 6 个文件。
        Assert.True(Directory.Exists(packagePath));
        Assert.Equal(6, Directory.GetFiles(packagePath, "*", System.IO.SearchOption.AllDirectories).Length);
        Assert.Equal(2, Directory.GetDirectories(packagePath).Length);

        var packages = await fixture.Packages.GetPackagesAsync(fixture.Directory.Root);
        var target = packages.Single(p => PathHelper.AreSame(p.FullPath, packagePath));

        var result = await fixture.PackageCleanup.ExecuteAsync(
            new PackageCleanupRequest(Stage9Fixture.ToItems([target]), fixture.ProtectedRoots));

        // ---------- 结果 ----------
        Assert.Equal(1, result.DeletedPackages);
        Assert.Equal(0, result.FailedPackages);
        Assert.Equal(0, result.SkippedPackages);

        var item = Assert.Single(result.Items);
        Assert.Equal(PackageCleanupOutcome.Deleted, item.Outcome);

        // 4 个文件（3 个音频 + 1 个子目录里的音频）+ 2 个非音频 = 6 个文件
        Assert.Equal(6, item.DeletedFiles);

        // 包目录 + SubFolder + EmptySub = 3 个目录
        Assert.Equal(3, item.DeletedDirectories);

        // ---------- 磁盘 ----------
        // 整个文件夹没了 —— 不只是那几个「重复的」音频。
        Assert.False(Directory.Exists(packagePath));
        Assert.False(File.Exists(Path.Combine(packagePath, "cover.jpg")));
        Assert.False(File.Exists(Path.Combine(packagePath, "SubFolder", "nested.wav")));

        // ---------- 数据库 ----------
        // 包里的每一个音频都变成了 DELETED。
        foreach (var index in Enumerable.Range(0, 3))
        {
            var audio = Path.Combine(packagePath, $"audio_{index}.wav");
            Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(audio));
        }

        Assert.Equal(FileStatuses.Deleted, fixture.StatusOfPath(Path.Combine(packagePath, "SubFolder", "nested.wav")));

        // ---------- 记录 ----------
        // 一次点击 = 一个批次。成功 / 失败 / 跳过都会留一行。
        var operations = fixture.OperationsOf(result.BatchId);

        Assert.Equal(6, operations.Count(o => o.OperationType == OperationTypes.MoveToRecycleBin));
        Assert.Equal(3, operations.Count(o => o.OperationType == OperationTypes.MoveDirectoryToRecycleBin));

        // 只有确认成功的那几行才允许写 DELETED —— 它是撤销的开关。
        Assert.All(
            operations.Where(o => o.OperationType == OperationTypes.MoveToRecycleBin),
            o => Assert.Equal(FileStatuses.Deleted, o.FileStatus));

        Assert.All(
            operations.Where(o => o.OperationType == OperationTypes.MoveToRecycleBin),
            o => Assert.Equal(FileStatuses.Deleted, o.FileStatus));

        // 目录行：FileSize 写 0（不是 null），状态同样是 DELETED。
        Assert.All(
            operations.Where(o => o.OperationType == OperationTypes.MoveDirectoryToRecycleBin),
            o =>
            {
                Assert.Equal(0L, o.FileSize);
                Assert.Equal(FileStatuses.Deleted, o.FileStatus);
            });
    }

    // ================================================================
    // 1b. 整包删除必须留下【一条包级汇总行】（需求 §十六）
    //
    //     没有它，「本次清理回收站」只能看到一堆目录路径 ——
    //     包目录和包子目录在数据上长得一模一样，一个包会被显示成十几个包。
    // ================================================================

    [Fact]
    public async Task PackageDelete_WritesOnePackageSummaryRow_ThatTheCleanupSessionCanRead()
    {
        using var fixture = new Stage9Fixture();

        var packagePath = fixture.CreatePackage(
            Path.Combine("Lib", "Pack_Summary"),
            audioCount: 3,
            fill: 5,
            subdirectory: "SubFolder",
            emptySubdirectory: "EmptySub");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var packages = await fixture.Packages.GetPackagesAsync(fixture.Directory.Root);
        var target = packages.Single(p => PathHelper.AreSame(p.FullPath, packagePath));

        var result = await fixture.PackageCleanup.ExecuteAsync(
            new PackageCleanupRequest(Stage9Fixture.ToItems([target]), fixture.ProtectedRoots));

        Assert.Equal(1, result.DeletedPackages);

        // ---------- 恰好一条汇总行，而且写的是【包】而不是某个子目录 ----------
        var operations = fixture.OperationsOf(result.BatchId);
        var summary = Assert.Single(
            operations,
            o => o.OperationType == OperationTypes.MovePackageToRecycleBin);

        Assert.Equal(packagePath, summary.OriginalPath);
        Assert.Equal(FileStatuses.Deleted, summary.FileStatus);

        // FileCount 记的是【确实被删掉的音频数】（3 个音频 + 1 个非音频 = 4 个文件）
        Assert.Equal(4, summary.FileCount);

        // ---------- 汇总行不能污染撤销的候选（否则文件数会翻倍） ----------
        Assert.DoesNotContain(OperationTypes.MovePackageToRecycleBin, OperationTypes.AllRecycle);

        // 真实条目 = 4 个文件（3 个音频 + SubFolder/nested.wav）+ 3 个目录
        // （包根 + SubFolder + EmptySub）= 7 条。
        // 如果包级汇总行混进了 AllRecycle，这里会变成 8 —— 那就是「一个包凭空多一条」。
        Assert.Equal(7, fixture.Db.CountUndoableRecycleOperations(result.BatchId));

        // 顺带确认这一批确实出现在「可撤销批次」里（汇总行没有把它挤掉）
        var batches = await fixture.Restore.FindUndoableBatchesAsync();
        Assert.Contains(batches, b => b.BatchId == result.BatchId);

        // ---------- 「本次清理回收站」能看到这个包 ----------
        var session = fixture.Db.GetCleanupSessions().Single(s => s.BatchId == result.BatchId);

        Assert.True(session.IsPackageCleanup);
        var package = Assert.Single(session.Packages);
        Assert.Equal(packagePath, package.PackagePath);
        Assert.Equal("Pack_Summary", package.Name);
        Assert.Equal(4, package.FileCount);
    }

    // ================================================================
    // 2. 包内部分重复，仍然删整个包
    // ================================================================

    [Fact]
    public async Task PackageDelete_StillRemovesTheWholePackage_WhenOnlySomeAudioIsDuplicate()
    {
        using var fixture = new Stage9Fixture();

        // A 包：3 个音频，其中 2 个和 B 包内容相同（fill = 7），1 个是独有的（fill = 9）。
        var packA = fixture.CreatePackage(Path.Combine("Lib", "Pack_A"), audioCount: 2, fill: 7);

        fixture.Directory.CreateFile(Path.Combine("Lib", "Pack_A", "unique.wav"), 2048, fill: 9);

        // B 包：和 A 重复的那两个。
        fixture.CreatePackage(Path.Combine("Lib", "Pack_B"), audioCount: 2, fill: 7);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var duplicateHash = fixture.RecordOf(Path.Combine(packA, "audio_0.wav"))!.FileHash!;
        Assert.NotNull(duplicateHash);

        // 确认「部分重复」这个前提真的成立：A 里既有重复音频，也有独有音频。
        var packages = await fixture.Packages.GetPackagesAsync(fixture.Directory.Root);
        var target = packages.Single(p => PathHelper.AreSame(p.FullPath, packA));

        Assert.True(target.HasDuplicates, "这个包应当有重复音频。");

        var result = await fixture.PackageCleanup.ExecuteAsync(
            new PackageCleanupRequest(Stage9Fixture.ToItems([target]), fixture.ProtectedRoots));

        Assert.Equal(1, result.DeletedPackages);

        // ---------- 关键断言 ----------
        // 整个包都没了 —— 包括那个【不重复】的 unique.wav。
        // 「因为某个 WAV 重复，就只删这个 WAV」在本项目里是禁止的设计。
        Assert.False(Directory.Exists(packA));

        Assert.Equal(
            FileStatuses.Deleted,
            fixture.StatusOfPath(Path.Combine(packA, "unique.wav")));

        // 另一边：B 包一个字节都没动过。删包只删被勾选的那些包。
        Assert.True(Directory.Exists(Path.Combine(fixture.Directory.Root, "Lib", "Pack_B")));
        Assert.Equal(
            FileStatuses.Active,
            fixture.StatusOfPath(Path.Combine(fixture.Directory.Root, "Lib", "Pack_B", "audio_0.wav")));
    }

    // ================================================================
    // 3. 删除后撤销：整棵树完整恢复
    // ================================================================

    [Fact]
    public async Task UndoAfterPackageDelete_RestoresTheWholeTree_IncludingSubfoldersAndNonAudioFiles()
    {
        using var fixture = new Stage9Fixture();

        var packagePath = fixture.CreatePackage(
            Path.Combine("SFX_A", "Pack_A"),
            audioCount: 3,
            extraFiles: ["cover.jpg", "readme.txt"],
            subdirectory: "SubFolder",
            emptySubdirectory: "EmptySub");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        // 删除【之前】先把整棵树拍下来 —— 撤销之后必须一个字节不差地长回来。
        var before = Stage9Fixture.TreeSnapshot(packagePath);
        Assert.Contains("cover.jpg", before, StringComparison.Ordinal);
        Assert.Contains("readme.txt", before, StringComparison.Ordinal);
        Assert.Contains("SubFolder", before, StringComparison.Ordinal);
        Assert.Contains("EmptySub", before, StringComparison.Ordinal);

        var hashBefore = HashFingerprint(fixture);

        var packages = await fixture.Packages.GetPackagesAsync(fixture.Directory.Root);
        var target = packages.Single(p => PathHelper.AreSame(p.FullPath, packagePath));

        var deleted = await fixture.PackageCleanup.ExecuteAsync(
            new PackageCleanupRequest(Stage9Fixture.ToItems([target]), fixture.ProtectedRoots));

        Assert.Equal(1, deleted.DeletedPackages);
        Assert.False(Directory.Exists(packagePath));

        // ---------- 找可撤销的批次 ----------
        var batches = await fixture.Restore.FindUndoableBatchesAsync();
        var batch = batches.Single(b => b.BatchId == deleted.BatchId);

        // 这个批次里既有文件也有目录 —— 它必须被认出来。
        // 整包删除的批次里，包目录和子目录在 Files 表里【永远】没有记录，
        // 老版本的候选查询会因为「路径不在 Files 的 DELETED 里」而整批看不见。
        Assert.True(batch.FileCount > 0);

        // ---------- 生成计划 ----------
        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(batch.BatchId));

        Assert.True(plan.ContainsDirectoryOperations, "整包删除的批次必须被识别为「含目录操作」。");

        // 6 个文件 + 3 个目录 = 9 条，全部可恢复。
        Assert.Equal(9, plan.TotalCount);
        Assert.Equal(9, plan.ReadyCount);
        Assert.False(plan.WasTruncated);

        // ---------- 执行 ----------
        var restored = await fixture.Restore.ExecuteAsync(plan);

        Assert.False(restored.Cancelled);

        // 【关键】一个都不能跳过。
        // 如果目录排在文件后面，文件恢复时会把父目录顺手补建出来，
        // 于是目录那一行就会撞上「原位置已经有同名目录」而被跳过 ——
        // 磁盘上的树看着是完整的，报出来却是「跳过 2 个」，
        // 而且那两条目录的 $I/$R 会永远留在回收站里没人认领。
        Assert.True(
            restored.Skipped == 0,
            Describe(restored));

        Assert.True(
            restored.Failed == 0,
            Describe(restored));

        Assert.Equal(0, restored.NotProcessed);
        Assert.Equal(9, restored.Restored);
        Assert.True(restored.AllRestored);

        static string Describe(RestoreResult result) =>
            "有东西没恢复成功：" + Environment.NewLine + string.Join(
                Environment.NewLine,
                result.Items
                    .Where(item => item.Outcome != RestoreItemOutcome.Restored)
                    .Select(item => $"{item.Outcome} | {item.OriginalPath} | {item.Reason}"));

        // ---------- 磁盘：整棵树回来了 ----------
        Assert.True(Directory.Exists(packagePath));
        Assert.Equal(before, Stage9Fixture.TreeSnapshot(packagePath));

        // 非音频文件也回来了 —— 它们从来没进过 Files 表，靠的是「整目录删除」这条规则。
        Assert.Equal(64, new FileInfo(Path.Combine(packagePath, "cover.jpg")).Length);
        Assert.Equal(64, new FileInfo(Path.Combine(packagePath, "readme.txt")).Length);

        // 子目录里的音频也回来了。
        Assert.Equal(4096, new FileInfo(Path.Combine(packagePath, "SubFolder", "nested.wav")).Length);

        // 空子目录也回来了。
        Assert.True(Directory.Exists(Path.Combine(packagePath, "EmptySub")));

        // ---------- 数据库 ----------
        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(Path.Combine(packagePath, "audio_0.wav")));
        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(Path.Combine(packagePath, "SubFolder", "nested.wav")));

        // 撤销【绝不】重算 Hash。
        Assert.Equal(hashBefore, HashFingerprint(fixture));

        // ---------- 回收站 ----------
        // 每个 $R（真正的数据）都被搬回去了 —— 没有留下「明明已经撤销了、
        // 却还躺在回收站里」的空目录条目。
        Assert.Equal(0, fixture.Bin.DataCount());

        // $I 会留下：本项目【不许】出现任何 File.Delete，撤销只搬 $R，不删元数据。
        // 这是 Stage 8 就定下的行为，这里把它写死，免得哪天有人"顺手清理一下"。
        Assert.Equal(9, fixture.Bin.MetadataCount());

        // ---------- 撤销之后不再可撤销 ----------
        var afterUndo = await fixture.Restore.FindUndoableBatchesAsync();
        Assert.DoesNotContain(afterUndo, b => b.BatchId == deleted.BatchId);
    }

    [Fact]
    public async Task UndoAfterPackageDelete_BringsBackTheEmptySubdirectory_NotJustTheAudio()
    {
        using var fixture = new Stage9Fixture();

        var packagePath = fixture.CreatePackage(Path.Combine("SFX_A", "Pack_A"), audioCount: 1);

        // 一个只有目录的空壳：Pack_OnlyDirs\Deep\Leaf
        fixture.Directory.CreateSubdirectory(Path.Combine("SFX_A", "Pack_OnlyDirs", "Deep", "Leaf"));

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var packages = await fixture.Packages.GetPackagesAsync(fixture.Directory.Root);
        var target = packages.Single(p => PathHelper.AreSame(p.FullPath, packagePath));

        var deleted = await fixture.PackageCleanup.ExecuteAsync(
            new PackageCleanupRequest(Stage9Fixture.ToItems([target]), fixture.ProtectedRoots));

        Assert.Equal(1, deleted.DeletedPackages);

        // 只有目录、没有音频的那个包不算「音效包」（包里没有音频），
        // 所以它不在包清单里 —— 它属于「空文件夹清理」的范畴。
        // 这里手工把它的三个目录当成空文件夹清理掉，验证撤销能重建多层目录。
        var scan = await fixture.EmptyFolders.ScanAsync(
            new EmptyFolderScanRequest(Path.Combine(fixture.Directory.Root, "SFX_A")));

        var leaf = scan.Folders.Single(f => f.Name == "Leaf");

        var cleaned = await fixture.EmptyFolderCleanup.ExecuteAsync(
            new EmptyFolderCleanupRequest([leaf], Path.Combine(fixture.Directory.Root, "SFX_A")));

        Assert.Equal(1, cleaned.DeletedCount);
        Assert.False(Directory.Exists(Path.Combine(fixture.Directory.Root, "SFX_A", "Pack_OnlyDirs", "Deep", "Leaf")));

        // ---------- 撤销空文件夹清理 ----------
        var batches = await fixture.Restore.FindUndoableBatchesAsync();
        var batch = batches.Single(b => b.BatchId == cleaned.BatchId);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(batch.BatchId));

        Assert.True(plan.ContainsDirectoryOperations);
        Assert.Equal(1, plan.ReadyCount);
        Assert.True(plan.ReadyItems[0].IsDirectory, "这一条必须被认成【目录】，不是 0 字节的文件。");

        var dataBeforeUndo = fixture.Bin.DataCount();

        var restored = await fixture.Restore.ExecuteAsync(plan);

        Assert.Equal(1, restored.Restored);
        Assert.Equal(0, restored.Failed);

        // 目录真的回来了（父目录由搬运器补建）。
        Assert.True(Directory.Exists(Path.Combine(fixture.Directory.Root, "SFX_A", "Pack_OnlyDirs", "Deep", "Leaf")));

        // 回收站里那个目录条目被消费掉了（少了一个 $R）。
        // 注意不是「清零」—— 前面删 Pack_A 留下的文件条目还在。
        Assert.Equal(dataBeforeUndo - 1, fixture.Bin.DataCount());
    }

    // ================================================================
    // 4. 失败 / 跳过绝不写 DELETED
    // ================================================================

    [Fact]
    public async Task PackageDelete_NeverMarksAFailedFileAsDeleted()
    {
        using var fixture = new Stage9Fixture();

        var packagePath = fixture.CreatePackage(Path.Combine("SFX_A", "Pack_A"), audioCount: 3);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var stubborn = Path.Combine(packagePath, "audio_1.wav");
        fixture.Bin.FailFiles([stubborn]);

        var packages = await fixture.Packages.GetPackagesAsync(fixture.Directory.Root);
        var target = packages.Single(p => PathHelper.AreSame(p.FullPath, packagePath));

        var result = await fixture.PackageCleanup.ExecuteAsync(
            new PackageCleanupRequest(Stage9Fixture.ToItems([target]), fixture.ProtectedRoots));

        // 包没能删干净 —— 因为有一个文件死活删不掉。
        var item = Assert.Single(result.Items);
        Assert.Equal(PackageCleanupOutcome.Failed, item.Outcome);

        // ---------- 数据库：那个文件【必须还是 ACTIVE】 ----------
        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(stubborn));

        // 而且它还在磁盘上。
        Assert.True(File.Exists(stubborn));

        // 它的操作记录里【绝不能】出现 DELETED —— 撤销的候选查询只认 DELETED，
        // 写错了就等于宣称「一个其实没删掉的文件可以撤销」。
        // 记录里写的是它【真实的】状态（ACTIVE）。
        var operations = fixture.OperationsOf(result.BatchId);
        var row = operations.Single(o => PathHelper.AreSame(o.OriginalPath!, stubborn));

        Assert.NotEqual(FileStatuses.Deleted, row.FileStatus);
        Assert.Equal(FileStatuses.Active, row.FileStatus);
        Assert.Contains("失败", row.Note!, StringComparison.Ordinal);

        // 而且它【不会】出现在撤销计划里 —— 撤销的候选只认「确实进过回收站」的条目。
        // 这一批里另外两个文件确实删掉了，所以批次本身还是可撤销的（部分撤销）。
        var batches = await fixture.Restore.FindUndoableBatchesAsync();
        Assert.Contains(batches, b => b.BatchId == result.BatchId);

        var plan = await fixture.Restore.BuildPlanAsync(new RestoreRequest(result.BatchId));

        Assert.DoesNotContain(plan.Items, item => PathHelper.AreSame(item.OriginalPath, stubborn));
    }

    /// <summary>
    /// 这一条守的是整包删除里最容易出事的地方：
    /// 回收站的目录删除是【递归】的，所以生产代码必须【只对空目录】调用它。
    ///
    /// 一旦对着一个还有内容的目录调用，它会把刚刚判定为「失败、没删掉」的
    /// 文件一起带走 —— 数据库里那个文件还停在 ACTIVE，磁盘上却已经没了。
    /// </summary>
    [Fact]
    public async Task PackageDelete_OnlyEverHandsEmptyDirectoriesToTheRecycler()
    {
        using var fixture = new Stage9Fixture();

        var packagePath = fixture.CreatePackage(
            Path.Combine("SFX_A", "Pack_A"),
            audioCount: 3,
            subdirectory: "SubFolder");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        // 让其中一个文件删不掉 —— 于是包目录永远不可能变空。
        fixture.Bin.FailFiles([Path.Combine(packagePath, "audio_0.wav")]);

        var packages = await fixture.Packages.GetPackagesAsync(fixture.Directory.Root);
        var target = packages.Single(p => PathHelper.AreSame(p.FullPath, packagePath));

        await fixture.PackageCleanup.ExecuteAsync(
            new PackageCleanupRequest(Stage9Fixture.ToItems([target]), fixture.ProtectedRoots));

        // 空目录（SubFolder）可以被交出去；有内容的包目录绝对不行。
        Assert.All(
            fixture.Bin.DirectoryCallDetails,
            call => Assert.True(
                call.WasEmpty,
                $"生产代码把一个还有内容的目录交给了回收站：{call.FullPath} —— "
                + "递归删除会连带删掉判定为失败的文件。"));

        Assert.False(
            fixture.Bin.DirectoryCalls.Any(path => PathHelper.AreSame(path, packagePath)),
            "包目录里还有没删掉的文件，绝不允许把它交给回收站。");

        // 那个文件真的还在。
        Assert.True(File.Exists(Path.Combine(packagePath, "audio_0.wav")));
    }

    // ================================================================
    // 5. 根目录保护
    // ================================================================

    [Fact]
    public async Task PackageDelete_RefusesToDeleteTheLibraryRootItself()
    {
        using var fixture = new Stage9Fixture();

        // 音频【直接放在库根目录下】—— 按「包 = 直接父目录」的规则，
        // 这个库根目录本身就成了一个「包」。
        fixture.Directory.CreateFile("loose.wav", 1024, fill: 3);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var root = fixture.Directory.Root;
        var request = new PackageCleanupRequest(
            [new PackageCleanupItem(root, "库根目录", 1, 1024)],
            fixture.ProtectedRoots);

        var result = await fixture.PackageCleanup.ExecuteAsync(request);

        var item = Assert.Single(result.Items);

        Assert.Equal(PackageCleanupOutcome.Skipped, item.Outcome);
        Assert.Equal(0, item.DeletedFiles);
        Assert.Equal(0, item.DeletedDirectories);

        // 磁盘上什么都没少。
        Assert.True(Directory.Exists(root));
        Assert.True(File.Exists(Path.Combine(root, "loose.wav")));

        // 连回收站都没被碰过。
        Assert.Empty(fixture.Bin.FileCalls);
        Assert.Empty(fixture.Bin.DirectoryCalls);

        Assert.Contains("根目录", item.Reason!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackageDelete_RefusesToDeleteADriveRoot()
    {
        using var fixture = new Stage9Fixture();

        var driveRoot = Path.GetPathRoot(fixture.Directory.Root)!;

        var result = await fixture.PackageCleanup.ExecuteAsync(
            new PackageCleanupRequest(
                [new PackageCleanupItem(driveRoot, driveRoot, 0, 0)],
                fixture.ProtectedRoots));

        var item = Assert.Single(result.Items);

        Assert.Equal(PackageCleanupOutcome.Skipped, item.Outcome);
        Assert.Contains("盘符根目录", item.Reason!, StringComparison.Ordinal);

        Assert.Empty(fixture.Bin.FileCalls);
        Assert.Empty(fixture.Bin.DirectoryCalls);
    }

    [Fact]
    public void EmptyFolderGuard_TreatsScanRootAndDriveRootAsProtected()
    {
        Assert.True(EmptyFolderGuard.IsDriveRoot(@"C:\"));
        Assert.True(EmptyFolderGuard.IsDriveRoot(@"D:\"));
        Assert.True(EmptyFolderGuard.IsDriveRoot(@"H:\"));
        Assert.True(EmptyFolderGuard.IsDriveRoot(@"E:\"));

        Assert.False(EmptyFolderGuard.IsDriveRoot(@"E:\SFX"));
        Assert.False(EmptyFolderGuard.IsDriveRoot(@"E:\SFX\Pack_A"));

        // 扫描根目录本身受保护，即使它真的是空的。
        Assert.True(EmptyFolderGuard.IsProtected(@"E:\SFX", @"E:\SFX"));

        // 尾部分隔符不影响判断。
        Assert.True(EmptyFolderGuard.IsProtected(@"E:\SFX\", @"E:\SFX"));

        // ⚠️ 前缀相同但不是同一个目录 —— 绝不能误伤。
        // 这是「按字符串 StartsWith 判断」会犯的经典错误。
        Assert.False(EmptyFolderGuard.IsProtected(@"E:\SFX2", @"E:\SFX"));
        Assert.False(EmptyFolderGuard.IsProtected(@"E:\SFX\Pack_A", @"E:\SFX"));

        // 盘符根目录在任何扫描根下都受保护。
        Assert.True(EmptyFolderGuard.IsProtected(@"E:\", @"E:\SFX"));
    }

    // ================================================================
    // 6. 空文件夹：扫描
    // ================================================================

    [Fact]
    public async Task EmptyFolderScan_FindsEmptyFolders_AndIgnoresFoldersWithHiddenFiles()
    {
        using var fixture = new Stage9Fixture();

        var root = fixture.Directory.CreateSubdirectory("tree");

        // 空的
        System.IO.Directory.CreateDirectory(Path.Combine(root, "empty1"));
        System.IO.Directory.CreateDirectory(Path.Combine(root, "nested", "empty2"));

        // 不空：有文件
        fixture.Directory.CreateFile(Path.Combine("tree", "hasfile", "a.wav"), 128, fill: 1);

        // 不空：只有隐藏文件 —— 【不算】空。
        // 用户特意放的 .gitkeep / 素材说明就在这一类里，误判成垃圾会删掉它们。
        var hidden = fixture.Directory.CreateFile(Path.Combine("tree", "hidden", ".gitkeep"), 8, fill: 2);
        File.SetAttributes(hidden, FileAttributes.Hidden);

        // 不空：有子目录（而且那个子目录里有东西，免得它自己又变成「空文件夹」）
        fixture.Directory.CreateFile(Path.Combine("tree", "hasdir", "child", "a.wav"), 64, fill: 6);

        var result = await fixture.EmptyFolders.ScanAsync(new EmptyFolderScanRequest(root));

        Assert.False(result.Cancelled);
        Assert.Equal(0, result.SkippedDirectories);

        var names = result.Folders.Select(f => f.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();

        Assert.Equal(["empty1", "empty2"], names);

        // 隐藏文件那个目录【不在】结果里。
        Assert.DoesNotContain(result.Folders, f => f.Name == "hidden");

        // 根目录本身受保护，即使它是空的也不会被列进来。
        Assert.DoesNotContain(result.Folders, f => PathHelper.AreSame(f.FullPath, root));

        // 「已检查目录」这个数要有 —— 界面上的进度就靠它。
        Assert.True(result.ScannedDirectories >= 5);
    }

    [Fact]
    public async Task EmptyFolderScan_FindsEmptyFoldersAtEveryLevel()
    {
        using var fixture = new Stage9Fixture();

        var root = fixture.Directory.CreateSubdirectory("deep");

        // 多层：L1 里有内容（所以 L1 不空），L1\L2 里只有 L2\L3，L2\L3 是空的。
        System.IO.Directory.CreateDirectory(Path.Combine(root, "L1", "L2", "L3"));
        fixture.Directory.CreateFile(Path.Combine("deep", "L1", "keep.wav"), 64, fill: 5);

        // 另一条链：A\B\C 全空
        System.IO.Directory.CreateDirectory(Path.Combine(root, "A", "B", "C"));

        var result = await fixture.EmptyFolders.ScanAsync(new EmptyFolderScanRequest(root));

        var paths = result.Folders
            .Select(f => Path.GetRelativePath(root, f.FullPath))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        // L3 空；L2 因为「只含一个空子目录」所以不空 —— 这是对的：
        // 严格定义就是「没有任何文件 且 没有任何子目录」。
        // A\B\C 里 C 空、B 因为含 C 所以不空、A 因为含 B 所以不空。
        Assert.Equal([Path.Combine("A", "B", "C"), Path.Combine("L1", "L2", "L3")], paths);
    }

    [Fact]
    public async Task EmptyFolderScan_KeepsGoing_WhenADirectoryCannotBeRead()
    {
        using var fixture = new Stage9Fixture();

        var root = fixture.Directory.CreateSubdirectory("perm");

        // 扫描对象长这样：
        //   perm/
        //     GoodA/      a.wav    —— 有内容，不是空目录
        //     Bad/                 —— 扫描进行到一半时【读不到】
        //     GoodB/      b.wav    —— 有内容，不是空目录
        //     StillEmpty/          —— 真正的空目录，必须仍然被扫到
        fixture.Directory.CreateFile(Path.Combine("perm", "GoodA", "a.wav"), 128, fill: 1);
        fixture.Directory.CreateFile(Path.Combine("perm", "GoodB", "b.wav"), 128, fill: 2);
        fixture.Directory.CreateSubdirectory(Path.Combine("perm", "StillEmpty"));

        var bad = Path.Combine(root, "Bad");
        System.IO.Directory.CreateDirectory(bad);

        // ============================================================
        // 怎么让一个目录「读不到」，而且【与运行账户的权限无关】
        // ============================================================
        // 这条测试以前是用 icacls /inheritance:r 把目录的权限摘掉来制造的。
        // 那个做法在【提权进程】里根本不起作用 —— 管理员绕过 ACL，
        // 目录照样枚举得出来，于是这条测试在提权环境下【必然失败】。
        // 也就是说，它过去真正测的是「当前进程是不是管理员」，而不是扫描器。
        //
        // 现在改成：让这个目录在【扫描进行到一半时】消失。
        // 这是真实会发生的情况（用户一边扫一边把文件夹删了 / 挪走了），
        // 而且与权限【完全无关】，任何账户、任何机器上结果都一样。
        //
        // ⚠️ 时机不是靠 sleep 撞运气，而是由扫描器【自己的进度回调】给出：
        //    扫描器每处理完一个目录就同步回调一次，而第一次回调必然发生在
        //    「根目录已经枚举完、子目录已经入栈」之后，
        //    但在「任何子目录被枚举」之前。
        //    在那一刻把 Bad 删掉，稍后扫描器去枚举 Bad 时必然拿到
        //    DirectoryNotFoundException —— 确定性，可重复。
        //
        //    （本机实测过：没有任何【不动权限】的办法能让一个「已存在、
        //      属性正常」的目录枚举失败 —— 独占句柄拦不住 FindFirstFile，
        //      超长路径两边都成功，junction / 符号链接会被重解析点判断直接跳过，
        //      目录里塞非法名字的条目也照样枚举得出来。所以让它在扫描途中
        //      消失是唯一确定性的做法。）
        // ============================================================
        var sabotage = new InlineProgress<EmptyFolderScanProgress>(progress =>
        {
            if (progress.CurrentDirectory is not null
                && PathHelper.AreSame(progress.CurrentDirectory, root))
            {
                System.IO.Directory.Delete(bad, recursive: true);
            }
        });

        var result = await fixture.EmptyFolders.ScanAsync(
            new EmptyFolderScanRequest(root),
            sabotage);

        // ---------- 关键：整个扫描没有失败 ----------
        Assert.False(result.Cancelled);

        // 根 + GoodA + Bad + GoodB + StillEmpty，五个目录一个不少地走过了。
        // 如果某个目录的异常把任务炸掉，这个数字到不了 5。
        Assert.Equal(5, result.ScannedDirectories);

        // 读不到的目录被跳过并计数，而不是让任务炸掉（需求 §16）。
        Assert.Equal(1, result.SkippedDirectories);

        var skipped = Assert.Single(result.Skipped);
        Assert.True(PathHelper.AreSame(skipped.FullPath, bad));

        // 原因必须是【这一类失败的真实原因】，不能是笼统的「未知错误」。
        Assert.Contains("不存在", skipped.Reason, StringComparison.Ordinal);

        // 别的目录照常扫到了 —— 一个坏目录不会让后面的目录被漏掉。
        Assert.Contains(result.Folders, f => f.Name == "StillEmpty");

        // 读不到的那个目录不会被当成「空」——
        // 「读不到」和「是空的」是两件事，混淆的后果是删掉一个装不下东西的目录。
        Assert.DoesNotContain(result.Folders, f => f.Name == "Bad");

        // 有内容的目录当然也不算空。
        Assert.DoesNotContain(result.Folders, f => f.Name == "GoodA");
        Assert.DoesNotContain(result.Folders, f => f.Name == "GoodB");

        // ⚠️ 「因为存在错误，所以不能执行全库 MarkMissing」守的是【音频扫描】
        //    那一边（EmptyFolderScanner 根本没有 MarkMissing 这个概念），
        //    由 LocalScanTests.FullScan_WithErrors_DoesNotPerformMissingCheck 覆盖。
    }

    // ================================================================
    // 7. 空文件夹：清理 + 根目录保护
    // ================================================================

    [Fact]
    public async Task EmptyFolderCleanup_RemovesOnlyTheSelectedFolders_AndProtectsTheScanRoot()
    {
        using var fixture = new Stage9Fixture();

        var root = fixture.Directory.CreateSubdirectory("clean");

        System.IO.Directory.CreateDirectory(Path.Combine(root, "empty1"));
        System.IO.Directory.CreateDirectory(Path.Combine(root, "empty2"));
        System.IO.Directory.CreateDirectory(Path.Combine(root, "empty3"));

        var scan = await fixture.EmptyFolders.ScanAsync(new EmptyFolderScanRequest(root));
        Assert.Equal(3, scan.Folders.Count);

        // 用户只勾了其中两个。
        var selected = scan.Folders.Where(f => f.Name != "empty2").ToList();

        var result = await fixture.EmptyFolderCleanup.ExecuteAsync(
            new EmptyFolderCleanupRequest(selected, root));

        Assert.Equal(2, result.DeletedCount);
        Assert.Equal(0, result.FailedCount);

        Assert.False(Directory.Exists(Path.Combine(root, "empty1")));
        Assert.False(Directory.Exists(Path.Combine(root, "empty3")));

        // 没勾的那个还在。
        Assert.True(Directory.Exists(Path.Combine(root, "empty2")));

        // 扫描根目录本身绝不允许删。
        Assert.True(Directory.Exists(root));

        // ---------- 把剩下的那个也清掉，让 root 真的变空 ----------
        var remaining = scan.Folders.Single(f => f.Name == "empty2");

        var second = await fixture.EmptyFolderCleanup.ExecuteAsync(
            new EmptyFolderCleanupRequest([remaining], root));

        Assert.Equal(1, second.DeletedCount);

        // 现在 root 里【真的一个条目都没有了】。
        Assert.True(Directory.Exists(root));
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));

        // root 变空这件事【不该】被当成「新变空的父目录」——
        // 它是本次扫描的根，受保护，列出来只会误导用户以为可以删。
        Assert.Empty(second.NewlyEmptyParents);

        // ---------- 就算有人把扫描根硬塞进列表，也必须被挡住 ----------
        // ⚠️ 这时候 root 是【真空的】—— 唯一拦得住它的就是「扫描根目录受保护」这条规则。
        // 如果这里用的是「目录不空就跳过」那条检查，这条断言就什么都证明不了。
        var recycleCallsBefore = fixture.Bin.DirectoryCalls.Count;

        var protectedResult = await fixture.EmptyFolderCleanup.ExecuteAsync(
            new EmptyFolderCleanupRequest([new EmptyFolder(root, "clean")], root));

        var blocked = Assert.Single(protectedResult.Items);

        Assert.Equal(EmptyFolderCleanupOutcome.Skipped, blocked.Outcome);
        Assert.Equal(0, protectedResult.DeletedCount);
        Assert.Contains("根目录", blocked.Reason!, StringComparison.Ordinal);

        // 目录还在，而且【连回收站都没调用过】——
        // 这个判断发生在动任何东西之前。
        Assert.True(Directory.Exists(root));
        Assert.Equal(recycleCallsBefore, fixture.Bin.DirectoryCalls.Count);
    }

    [Fact]
    public async Task EmptyFolderCleanup_RefusesADirectoryThatGainedContentAfterTheScan()
    {
        using var fixture = new Stage9Fixture();

        var root = fixture.Directory.CreateSubdirectory("race");
        var target = System.IO.Directory.CreateDirectory(Path.Combine(root, "was-empty")).FullName;

        var scan = await fixture.EmptyFolders.ScanAsync(new EmptyFolderScanRequest(root));
        Assert.Contains(scan.Folders, f => PathHelper.AreSame(f.FullPath, target));

        // 扫描之后、清理之前，有人往里放了个东西。
        // 回收站的目录删除是【递归】的 —— 不重新确认的话，这个文件会被一起带走，
        // 而它从来没出现在用户的勾选列表里。
        fixture.Directory.CreateFile(Path.Combine("race", "was-empty", "surprise.wav"), 32, fill: 4);

        var result = await fixture.EmptyFolderCleanup.ExecuteAsync(
            new EmptyFolderCleanupRequest([new EmptyFolder(target, "was-empty")], root));

        var item = Assert.Single(result.Items);

        Assert.Equal(EmptyFolderCleanupOutcome.Skipped, item.Outcome);
        Assert.Equal(0, result.DeletedCount);

        // 目录和里面那个文件都还在。
        Assert.True(Directory.Exists(target));
        Assert.True(File.Exists(Path.Combine(target, "surprise.wav")));

        // 而且连回收站都没调用过。
        Assert.Empty(fixture.Bin.DirectoryCalls);
    }

    [Fact]
    public async Task EmptyFolderCleanup_DeletesDeepestFirst_WhenBothAParentAndItsChildAreSelected()
    {
        using var fixture = new Stage9Fixture();

        var root = fixture.Directory.CreateSubdirectory("order");
        System.IO.Directory.CreateDirectory(Path.Combine(root, "outer", "inner"));

        var outer = new EmptyFolder(Path.Combine(root, "outer"), "outer");
        var inner = new EmptyFolder(Path.Combine(root, "outer", "inner"), "inner");

        // 故意把父目录排在前面 —— 服务必须自己按深度重排。
        var result = await fixture.EmptyFolderCleanup.ExecuteAsync(
            new EmptyFolderCleanupRequest([outer, inner], root));

        Assert.Equal(2, result.DeletedCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.False(Directory.Exists(Path.Combine(root, "outer")));
    }

    // ================================================================
    // 8. 删包之后父目录变空：只识别，不自动删
    // ================================================================

    [Fact]
    public async Task PackageDelete_ReportsNewlyEmptyParent_ButNeverDeletesIt()
    {
        using var fixture = new Stage9Fixture();

        // 结构：SFX_A\Pack_A（要删），SFX_A 里没有别的东西。
        var packagePath = fixture.CreatePackage(Path.Combine("SFX_A", "Pack_A"), audioCount: 2);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var parent = Path.Combine(fixture.Directory.Root, "SFX_A");

        var packages = await fixture.Packages.GetPackagesAsync(fixture.Directory.Root);
        var target = packages.Single(p => PathHelper.AreSame(p.FullPath, packagePath));

        var result = await fixture.PackageCleanup.ExecuteAsync(
            new PackageCleanupRequest(Stage9Fixture.ToItems([target]), fixture.ProtectedRoots));

        Assert.Equal(1, result.DeletedPackages);

        // ---------- 父目录被【识别】出来了 ----------
        var newlyEmpty = Assert.Single(result.NewlyEmptyParents);
        Assert.True(PathHelper.AreSame(newlyEmpty.FullPath, parent));

        // ---------- 但它【没有被删】 ----------
        // 用户勾的是 Pack_A。把 SFX_A 一起删掉就是一个用户没批准过的删除动作，
        // 一路向上删更糟。需求 §11–§12 只要求识别 + 加入候选。
        Assert.True(Directory.Exists(parent));

        Assert.False(
            fixture.Bin.DirectoryCalls.Any(path => PathHelper.AreSame(path, parent)),
            "父目录绝不允许被自动删除。");
    }

    [Fact]
    public async Task PackageDelete_DoesNotReportAParentThatStillHasContent()
    {
        using var fixture = new Stage9Fixture();

        var packagePath = fixture.CreatePackage(Path.Combine("SFX_A", "Pack_A"), audioCount: 2);

        // 同一个父目录下还有一个兄弟目录 —— 删掉 Pack_A 之后父目录并不空。
        fixture.Directory.CreateFile(Path.Combine("SFX_A", "Pack_B", "other.wav"), 512, fill: 8);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var packages = await fixture.Packages.GetPackagesAsync(fixture.Directory.Root);
        var target = packages.Single(p => PathHelper.AreSame(p.FullPath, packagePath));

        var result = await fixture.PackageCleanup.ExecuteAsync(
            new PackageCleanupRequest(Stage9Fixture.ToItems([target]), fixture.ProtectedRoots));

        Assert.Equal(1, result.DeletedPackages);
        Assert.Empty(result.NewlyEmptyParents);
    }

    [Fact]
    public async Task PackageDelete_DoesNotReportTheLibraryRootAsNewlyEmpty()
    {
        using var fixture = new Stage9Fixture();

        // 包【直接放在库根目录下】。
        var packagePath = fixture.CreatePackage("Pack_A", audioCount: 2);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var packages = await fixture.Packages.GetPackagesAsync(fixture.Directory.Root);
        var target = packages.Single(p => PathHelper.AreSame(p.FullPath, packagePath));

        var result = await fixture.PackageCleanup.ExecuteAsync(
            new PackageCleanupRequest(Stage9Fixture.ToItems([target]), fixture.ProtectedRoots));

        Assert.Equal(1, result.DeletedPackages);

        // 库根目录即使变空了，也【不允许】进候选列表 ——
        // 它是受保护的根，列出来只会误导用户以为可以删。
        Assert.Empty(result.NewlyEmptyParents);
        Assert.True(Directory.Exists(fixture.Directory.Root));
    }

    // ================================================================
    // 9. A / B 双组：两边的包清单互相独立
    // ================================================================

    [Fact]
    public async Task Packages_TwoRootsAreListedIndependently()
    {
        using var fixture = new Stage9Fixture();

        fixture.CreatePackage(Path.Combine("LibA", "Pack_A1"), audioCount: 2, fill: 11);
        fixture.CreatePackage(Path.Combine("LibA", "Pack_A2"), audioCount: 1, fill: 12);

        fixture.CreatePackage(Path.Combine("LibB", "Pack_B1"), audioCount: 3, fill: 11);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var rootA = Path.Combine(fixture.Directory.Root, "LibA");
        var rootB = Path.Combine(fixture.Directory.Root, "LibB");

        var listA = await fixture.Packages.GetPackagesAsync(rootA);
        var listB = await fixture.Packages.GetPackagesAsync(rootB);

        Assert.Equal(["Pack_A1", "Pack_A2"], listA.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal(["Pack_B1"], listB.Select(p => p.Name));

        // 两栏不要求同一个父目录 —— 各自只列自己根目录下的包。
        Assert.DoesNotContain(listA, p => p.Name.StartsWith("Pack_B", StringComparison.Ordinal));
        Assert.DoesNotContain(listB, p => p.Name.StartsWith("Pack_A", StringComparison.Ordinal));

        // A1 有 2 个、B1 有 3 个内容相同的音频 —— 结果是【两两配对】，所以是 2×3 = 6 条。
        // 这份清单只是给用户看的判断依据（「这两个包里有 6 对同样的东西」），
        // 它本身不是删除指令 —— 用户勾的仍然是包。
        var shared = await fixture.Packages.GetSharedAudioAsync(
            listA.Single(p => p.Name == "Pack_A1").FullPath,
            listB.Single(p => p.Name == "Pack_B1").FullPath);

        Assert.Equal(6, shared.Count);
        Assert.Equal(2, shared.Select(s => s.FilenameInA).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(3, shared.Select(s => s.FilenameInB).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task SharedAudio_IsReadOnly_AndNeverBecomesADeleteTarget()
    {
        using var fixture = new Stage9Fixture();

        var packA = fixture.CreatePackage(Path.Combine("LibA", "Pack_A1"), audioCount: 2, fill: 21);
        fixture.CreatePackage(Path.Combine("LibB", "Pack_B1"), audioCount: 2, fill: 21);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var shared = await fixture.Packages.GetSharedAudioAsync(
            packA,
            Path.Combine(fixture.Directory.Root, "LibB", "Pack_B1"));

        Assert.NotEmpty(shared);

        // 查一遍「有哪些重复音频」不会动磁盘，也不会动数据库。
        Assert.True(File.Exists(Path.Combine(packA, "audio_0.wav")));
        Assert.Equal(FileStatuses.Active, fixture.StatusOfPath(Path.Combine(packA, "audio_0.wav")));
        Assert.Empty(fixture.Bin.FileCalls);
        Assert.Empty(fixture.Bin.DirectoryCalls);

        // 而且「要删的东西」这个类型里根本没有「音频」这个概念 ——
        // PackageCleanupItem 只有目录路径 / 名字 / 文件数 / 大小。
        var item = new PackageCleanupItem(packA, "Pack_A1", 2, 4096);
        Assert.Equal(packA, item.PackagePath);
    }

    // ================================================================
    // 10. 性能：大量目录的扫描
    // ================================================================

    /// <summary>
    /// 几百个目录的扫描要能扫对、扫完、有进度、而且不慢到离谱。
    ///
    /// ============================================================
    /// 【为什么这里只有几百个目录，而不是三十万个】
    /// ============================================================
    /// 本机实测（见 Stage 9 报告）：删掉【一个空目录】要 ~35–40 毫秒，
    /// 而且 <c>Directory.Delete</c> / 裸 <c>RemoveDirectoryW</c> /
    /// <c>cmd /c rd /s /q</c> 三种方式一样慢 —— 是这台机器上的安全软件
    /// 拦在了目录删除这一层。也就是说「建 3 万个目录」的测试，
    /// 光收尾就要 ~20 分钟，跑不动。
    ///
    /// 所以真实规模的验证放在独立的手动基准程序里
    /// （<c>tools/WENSoundCleaner.Benchmarks</c>，和 Stage 5～8 的做法一致），
    /// <c>dotnet test</c> 这一层负责的是【行为正确 + 没有退化】。
    ///
    /// 这个规模仍然有意义：它足以抓出「每处理一个目录就线性扫一遍已发现列表」
    /// 这类 O(n²) 退化 —— 撤销那边就真的踩过一次，而且没人发现。
    /// </summary>
    [Fact]
    public async Task EmptyFolderScan_HandlesHundredsOfDirectories_WithProgress()
    {
        using var fixture = new Stage9Fixture();

        var root = fixture.Directory.CreateSubdirectory("big");

        // 20 个父目录 × 20 个子目录。每个父目录里：
        //   child % 3 == 0 → 直接建一个空目录（7 个）
        //   其余           → 建 child\withcontent（child 不空，withcontent 空）（13 个）
        const int parents = 20;
        const int childrenPerParent = 20;
        const int emptyChildrenPerParent = 7;    // 0,3,6,9,12,15,18

        for (var parent = 0; parent < parents; parent++)
        {
            var parentPath = Path.Combine(fixture.Directory.Root, "big", $"p{parent:D2}");

            for (var child = 0; child < childrenPerParent; child++)
            {
                var childPath = Path.Combine(parentPath, $"c{child:D2}");

                if (child % 3 == 0)
                {
                    System.IO.Directory.CreateDirectory(childPath);
                }
                else
                {
                    System.IO.Directory.CreateDirectory(Path.Combine(childPath, "withcontent"));
                }
            }
        }

        var reports = new List<EmptyFolderScanProgress>();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var result = await fixture.EmptyFolders.ScanAsync(
            new EmptyFolderScanRequest(root),
            new InlineProgress<EmptyFolderScanProgress>(reports.Add));

        stopwatch.Stop();

        // ---------- 扫对了 ----------
        // 每个父目录贡献 7（空子目录）+ 13（withcontent）= 20 个空文件夹。
        Assert.Equal(parents * (emptyChildrenPerParent + (childrenPerParent - emptyChildrenPerParent)),
            result.Folders.Count);

        Assert.Equal(400, result.Folders.Count);
        Assert.Equal(0, result.SkippedDirectories);

        // 扫过的目录数：根 + 20 个父 + 400 个子 + 13×20 个 withcontent
        Assert.Equal(1 + parents + (childrenPerParent * parents) + ((childrenPerParent - emptyChildrenPerParent) * parents),
            result.ScannedDirectories);

        Assert.Equal(681, result.ScannedDirectories);

        // ---------- 有进度 ----------
        // 界面上的「已检查目录：… / 发现空文件夹：…」就是靠它。
        // 一个都不报的话，用户面对大目录树时就只能看着一个不动的界面。
        Assert.NotEmpty(reports);
        Assert.Equal(result.ScannedDirectories, reports[^1].ScannedDirectories);

        // ---------- 不慢到离谱 ----------
        // 宽到不会因为机器慢而假失败，但 O(n²) 会明显超过。
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(30),
            $"扫描 {result.ScannedDirectories} 个目录花了 {stopwatch.Elapsed.TotalSeconds:F1} 秒。");
    }

    /// <summary>
    /// 扫描必须是【流式】的：一次只拿一个条目，绝不一次性把整棵树物化成数组。
    ///
    /// 这一条用源码检查而不是靠跑大数据 —— 因为「内存里有没有整棵树」
    /// 在小规模上根本量不出来，而一旦量得出来，测试就要建几万个目录
    /// （本机删一个目录 40 毫秒，跑不动）。
    ///
    /// 判据很具体：出现 <c>AllDirectories</c> 就说明有人调了
    /// <c>GetDirectories(..., AllDirectories)</c> / <c>GetFiles(..., AllDirectories)</c>
    /// 这类「先返回整棵树」的方法 —— 那正是要避免的写法。
    /// </summary>
    [Fact]
    public void EmptyFolderScanner_IsStreaming_AndNeverMaterialisesTheWholeTree()
    {
        var root = SourceScanner.RepositoryRoot();
        var scanner = Path.Combine(
            root, "src", "WENSoundCleaner.Core", "Directories", "EmptyFolderScanner.cs");

        Assert.True(File.Exists(scanner), $"找不到扫描器实现：{scanner}");

        var code = SourceScanner.StripComments(File.ReadAllText(scanner));

        Assert.DoesNotContain("AllDirectories", code, StringComparison.Ordinal);
        Assert.DoesNotContain("GetDirectories(", code, StringComparison.Ordinal);
        Assert.DoesNotContain("GetFileSystemEntries(", code, StringComparison.Ordinal);

        // 正向断言：必须真的用了惰性枚举。
        // 只禁不立的话，把实现删空也能通过。
        Assert.Contains("EnumerateFileSystemEntries(", code, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyFolderScan_CanBeCancelled_AndReturnsPartialResults()
    {
        using var fixture = new Stage9Fixture();

        var root = fixture.Directory.CreateSubdirectory("cancel");

        for (var index = 0; index < 200; index++)
        {
            System.IO.Directory.CreateDirectory(
                Path.Combine(root, $"d{index:D3}", "leaf"));
        }

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var result = await fixture.EmptyFolders.ScanAsync(
            new EmptyFolderScanRequest(root),
            progress: null,
            cancellationToken: cancellation.Token);

        // 取消不抛异常 —— 调用方拿到的是【部分结果】。
        Assert.True(result.Cancelled);
    }

    // ================================================================
    // 11. 禁止的设计（§19）：不存在「删某个 WAV」这条路径
    // ================================================================

    /// <summary>
    /// 「因为某个 WAV 重复，就把那个 WAV 删掉」在本项目的类型系统里表达不出来：
    /// <see cref="PackageCleanupItem"/> 里只有一个目录路径，没有任何「要删哪些文件」的字段。
    ///
    /// 这条测试把属性集合【一个不差】地钉死 —— 谁要是加回来一个
    /// 「AudioFiles」或者「FilesToDelete」，它立刻变红。
    /// 光靠注释说「我们不会这么干」是不够的：注释不会阻止任何人加一个字段。
    /// </summary>
    [Fact]
    public void PackageCleanupItem_CannotExpressDeletingAnIndividualAudioFile()
    {
        var names = typeof(PackageCleanupItem)
            .GetProperties()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        // 唯一的「删除目标」就是那个目录；其余三个都只是给界面看的显示信息。
        Assert.Equal(["FileCount", "Name", "PackagePath", "TotalSize"], names);

        // 而且没有任何一个字段是「一堆音频」。
        Assert.DoesNotContain(
            typeof(PackageCleanupItem).GetProperties(),
            property => property.PropertyType.IsGenericType
                        || property.PropertyType.IsArray);
    }

    // ================================================================
    // 辅助
    // ================================================================

    private static string HashFingerprint(Stage9Fixture fixture)
    {
        using var connection = fixture.Db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COALESCE(GROUP_CONCAT(Id || '|' || COALESCE(FileHash, '-'), ';'), '') " +
            "FROM (SELECT Id, FileHash FROM Files ORDER BY Id);";

        return Convert.ToString(
            command.ExecuteScalar(),
            System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }
}

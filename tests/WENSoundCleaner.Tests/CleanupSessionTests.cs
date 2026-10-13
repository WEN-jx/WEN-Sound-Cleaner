using WENSoundCleaner.Core.Cleanup;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 「本次清理回收站」的测试（需求 §十六–§二十）。
///
/// 和 <see cref="PackagePairTests"/> 一样直接写数据库：
/// 被测代码是【只读 SQL】，它不碰磁盘，也不重算任何东西 ——
/// 所以测试里最有价值的是「Operations / Files 表里有什么」。
///
/// 真实链路（真的删包 → 真的写库）在 Stage9Tests 里端到端跑过。
/// </summary>
public class CleanupSessionTests
{
    private const string Root = @"H:\Lib";

    // ============================================================
    // 1. 空库
    // ============================================================
    [Fact]
    public void Sessions_OnEmptyDatabase_ReturnsNothing()
    {
        using var db = new TempDatabase();
        db.Service.Initialize();

        Assert.Empty(db.Service.GetCleanupSessions());
    }

    // ============================================================
    // 2. 一次整包删除
    // ============================================================
    [Fact]
    public void Sessions_DescribeAWholePackageDeletion()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        var packagePath = $@"{Root}\Rain";

        // 包里 2 个音频（含一个子目录里的）
        AddFile(db, library, $@"{packagePath}\kick.wav", size: 1_000, status: FileStatuses.Deleted);
        AddFile(db, library, $@"{packagePath}\Sub\snare.wav", size: 2_000, status: FileStatuses.Deleted);

        var batch = "20260930-120000-AAAAAA";

        // 包根 + 子目录各一条目录行
        AddOperation(db, batch, OperationTypes.MoveDirectoryToRecycleBin, packagePath, null, FileStatuses.Deleted, null);
        AddOperation(db, batch, OperationTypes.MoveDirectoryToRecycleBin, $@"{packagePath}\Sub", null, FileStatuses.Deleted, null);

        // 每个音频一条文件行
        AddOperation(db, batch, OperationTypes.MoveToRecycleBin, $@"{packagePath}\kick.wav", 1_000, FileStatuses.Deleted, null);
        AddOperation(db, batch, OperationTypes.MoveToRecycleBin, $@"{packagePath}\Sub\snare.wav", 2_000, FileStatuses.Deleted, null);

        // 包级汇总行 —— 它让「一个包」不会被显示成「两个目录」
        AddOperation(db, batch, OperationTypes.MovePackageToRecycleBin, packagePath, null, FileStatuses.Deleted, fileCount: 2);

        var session = Assert.Single(db.Service.GetCleanupSessions());

        Assert.Equal(batch, session.BatchId);
        Assert.True(session.IsPackageCleanup);
        Assert.Equal("音效包", session.KindText);

        var package = Assert.Single(session.Packages);
        Assert.Equal(packagePath, package.PackagePath);
        Assert.Equal("Rain", package.Name);
        Assert.Equal(2, package.FileCount);
        Assert.Equal(3_000, package.TotalBytes);

        // 【关键】文件数与条目数【不含】包级汇总行 ——
        // 否则这里会变成 3 个音频 / 5 项，凭空多出来一条。
        Assert.Equal(2, session.FileCount);
        Assert.Equal(3_000, session.TotalBytes);
        Assert.Equal(4, session.EntryCount);

        Assert.True(session.IsUndoable);
        Assert.False(session.IsFullyRestored);
        Assert.False(session.IsPartiallyRestored);
        Assert.Equal("可恢复", session.StatusText);
    }

    // ============================================================
    // 3. 全部恢复之后 → 已全部恢复
    // ============================================================
    [Fact]
    public void Sessions_AfterAFullRestore_ReportFullyRestored()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);
        var packagePath = $@"{Root}\Rain";

        AddFile(db, library, $@"{packagePath}\kick.wav", size: 1_000, status: FileStatuses.Active);
        AddFile(db, library, $@"{packagePath}\snare.wav", size: 2_000, status: FileStatuses.Active);

        var batch = "20260930-120000-BBBBBB";
        AddOperation(db, batch, OperationTypes.MoveDirectoryToRecycleBin, packagePath, null, FileStatuses.Deleted, null);
        AddOperation(db, batch, OperationTypes.MoveToRecycleBin, $@"{packagePath}\kick.wav", 1_000, FileStatuses.Deleted, null);
        AddOperation(db, batch, OperationTypes.MoveToRecycleBin, $@"{packagePath}\snare.wav", 2_000, FileStatuses.Deleted, null);
        AddOperation(db, batch, OperationTypes.MovePackageToRecycleBin, packagePath, null, FileStatuses.Deleted, fileCount: 2);

        // 恢复：写 RESTORE 行（FileStatus = ACTIVE），Files 也回到 ACTIVE
        AddOperation(db, batch, OperationTypes.Restore, packagePath, null, FileStatuses.Active, null);
        AddOperation(db, batch, OperationTypes.Restore, $@"{packagePath}\kick.wav", 1_000, FileStatuses.Active, null);
        AddOperation(db, batch, OperationTypes.Restore, $@"{packagePath}\snare.wav", 2_000, FileStatuses.Active, null);

        var session = Assert.Single(db.Service.GetCleanupSessions());

        Assert.Equal(3, session.EntryCount);
        Assert.Equal(0, session.UndoableCount);
        Assert.False(session.IsUndoable);
        Assert.True(session.IsFullyRestored);
        Assert.Equal("已全部恢复", session.StatusText);
    }

    // ============================================================
    // 4. 只恢复了一部分 → 说清「还能恢复几项」
    //    需求 §十八：部分恢复之后【不许】再整批恢复，
    //    所以界面上必须能看出「这是一次部分恢复」。
    // ============================================================
    [Fact]
    public void Sessions_AfterAPartialRestore_ReportHowManyRemain()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);
        var packagePath = $@"{Root}\Rain";

        // kick 已经恢复（ACTIVE），snare 还在回收站（DELETED）
        AddFile(db, library, $@"{packagePath}\kick.wav", size: 1_000, status: FileStatuses.Active);
        AddFile(db, library, $@"{packagePath}\snare.wav", size: 2_000, status: FileStatuses.Deleted);

        var batch = "20260930-120000-CCCCCC";
        AddOperation(db, batch, OperationTypes.MoveDirectoryToRecycleBin, packagePath, null, FileStatuses.Deleted, null);
        AddOperation(db, batch, OperationTypes.MoveToRecycleBin, $@"{packagePath}\kick.wav", 1_000, FileStatuses.Deleted, null);
        AddOperation(db, batch, OperationTypes.MoveToRecycleBin, $@"{packagePath}\snare.wav", 2_000, FileStatuses.Deleted, null);

        AddOperation(db, batch, OperationTypes.Restore, $@"{packagePath}\kick.wav", 1_000, FileStatuses.Active, null);

        var session = Assert.Single(db.Service.GetCleanupSessions());

        Assert.Equal(3, session.EntryCount);

        // 目录行 + 还在回收站的那个文件
        Assert.Equal(2, session.UndoableCount);
        Assert.True(session.IsUndoable);
        Assert.True(session.IsPartiallyRestored);
        Assert.Equal("可恢复（2 / 3 项）", session.StatusText);
    }

    // ============================================================
    // 5. 一次【彻底失败】的清理
    //
    //    失败的行写的是原来的状态（ACTIVE），所以「确实送进回收站」的条目是 0。
    //    这里【必须】说「没有成功清理任何项目」，
    //    而不是「已不可恢复」—— 后者会让用户以为东西删了但捞不回来。
    // ============================================================
    [Fact]
    public void Sessions_ForAFailedCleanup_SayNothingWasCleaned()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, $@"{Root}\Rain\kick.wav", size: 1_000, status: FileStatuses.Active);

        var batch = "20260930-120000-DDDDDD";
        AddOperation(db, batch, OperationTypes.MoveToRecycleBin, $@"{Root}\Rain\kick.wav", 1_000, FileStatuses.Active, null);

        var session = Assert.Single(db.Service.GetCleanupSessions());

        Assert.Equal(0, session.FileCount);
        Assert.Equal(0, session.EntryCount);
        Assert.Equal(0, session.UndoableCount);
        Assert.False(session.IsFullyRestored);
        Assert.Equal("没有成功清理任何项目", session.StatusText);
    }

    // ============================================================
    // 6. 老批次：文件级清理（没有包汇总行）
    // ============================================================
    [Fact]
    public void Sessions_ForAFileCleanup_HaveNoPackages()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        AddFile(db, library, $@"{Root}\Rain\kick copy.wav", size: 500, status: FileStatuses.Deleted);

        var batch = "20260930-120000-EEEEEE";
        AddOperation(db, batch, OperationTypes.MoveToRecycleBin, $@"{Root}\Rain\kick copy.wav", 500, FileStatuses.Deleted, null);

        var session = Assert.Single(db.Service.GetCleanupSessions());

        Assert.False(session.IsPackageCleanup);
        Assert.Empty(session.Packages);
        Assert.Equal("重复文件", session.KindText);
        Assert.Equal(1, session.FileCount);
        Assert.Equal(500, session.TotalBytes);
    }

    // ============================================================
    // 7. 只删过空文件夹的批次
    // ============================================================
    [Fact]
    public void Sessions_ForAnEmptyFolderCleanup_ReportZeroFiles()
    {
        using var db = new TempDatabase();
        Prepare(db);

        var batch = "20260930-120000-FFFFFF";
        AddOperation(db, batch, OperationTypes.MoveDirectoryToRecycleBin, $@"{Root}\Empty", null, FileStatuses.Deleted, null);

        var session = Assert.Single(db.Service.GetCleanupSessions());

        Assert.Equal("空文件夹", session.KindText);
        Assert.Equal(0, session.FileCount);
        Assert.Equal(1, session.EntryCount);
        Assert.True(session.IsUndoable);
    }

    // ============================================================
    // 8. 【关键】包大小只统计【这个包里的】文件
    //
    //    包路径里出现下划线是很常见的，而下划线是 SQL LIKE 的单字符通配符。
    //    如果前缀匹配用 LIKE 写，`H:\Lib\P_ck\` 会连 `H:\Lib\PXck\` 一起匹配上，
    //    于是这个包的大小会凭空多出别人的文件 —— 而且【不会报任何错】。
    // ============================================================
    [Fact]
    public void Sessions_PackageSize_DoesNotLeakAcrossSimilarPaths()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        var underscorePackage = $@"{Root}\P_ck";
        var decoyPackage = $@"{Root}\PXck";

        AddFile(db, library, $@"{underscorePackage}\a.wav", size: 100, status: FileStatuses.Deleted);
        AddFile(db, library, $@"{decoyPackage}\b.wav", size: 999, status: FileStatuses.Deleted);

        var batch = "20260930-120000-GGGGGG";
        AddOperation(db, batch, OperationTypes.MoveToRecycleBin, $@"{underscorePackage}\a.wav", 100, FileStatuses.Deleted, null);
        AddOperation(db, batch, OperationTypes.MoveToRecycleBin, $@"{decoyPackage}\b.wav", 999, FileStatuses.Deleted, null);
        AddOperation(db, batch, OperationTypes.MovePackageToRecycleBin, underscorePackage, null, FileStatuses.Deleted, fileCount: 1);

        var session = Assert.Single(db.Service.GetCleanupSessions());
        var package = Assert.Single(session.Packages);

        Assert.Equal(underscorePackage, package.PackagePath);
        Assert.Equal(100, package.TotalBytes);
        Assert.Equal("P_ck", package.Name);
    }

    // ============================================================
    // 9. 多个批次：最近的在前面；包只挂在自己的批次上
    // ============================================================
    [Fact]
    public void Sessions_AreOrderedNewestFirst_AndPackagesStayWithTheirBatch()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);

        var older = "20260929-100000-HHHHHH";
        var newer = "20260930-100000-IIIIII";

        var olderPackage = $@"{Root}\OldPack";
        var newerPackage = $@"{Root}\NewPack";

        AddFile(db, library, $@"{olderPackage}\a.wav", size: 10, status: FileStatuses.Deleted);
        AddFile(db, library, $@"{newerPackage}\b.wav", size: 20, status: FileStatuses.Deleted);

        AddOperation(db, older, OperationTypes.MoveToRecycleBin, $@"{olderPackage}\a.wav", 10, FileStatuses.Deleted, null, new DateTime(2026, 9, 29, 10, 0, 0));
        AddOperation(db, older, OperationTypes.MovePackageToRecycleBin, olderPackage, null, FileStatuses.Deleted, 1, new DateTime(2026, 9, 29, 10, 0, 0));

        AddOperation(db, newer, OperationTypes.MoveToRecycleBin, $@"{newerPackage}\b.wav", 20, FileStatuses.Deleted, null, new DateTime(2026, 9, 30, 10, 0, 0));
        AddOperation(db, newer, OperationTypes.MovePackageToRecycleBin, newerPackage, null, FileStatuses.Deleted, 1, new DateTime(2026, 9, 30, 10, 0, 0));

        var sessions = db.Service.GetCleanupSessions();

        Assert.Equal(2, sessions.Count);
        Assert.Equal(newer, sessions[0].BatchId);
        Assert.Equal(older, sessions[1].BatchId);

        // 每个批次只拿到自己的那个包
        Assert.Equal("NewPack", Assert.Single(sessions[0].Packages).Name);
        Assert.Equal("OldPack", Assert.Single(sessions[1].Packages).Name);
    }

    // ============================================================
    // 10. limit
    // ============================================================
    [Fact]
    public void Sessions_RespectTheLimit()
    {
        using var db = new TempDatabase();
        Prepare(db);

        for (var index = 0; index < 5; index++)
        {
            AddOperation(
                db,
                $"2026093{index}-120000-KKKKKK",
                OperationTypes.MoveDirectoryToRecycleBin,
                $@"{Root}\Empty{index}",
                null,
                FileStatuses.Deleted,
                null,
                new DateTime(2026, 9, 30, 12, 0, index));
        }

        Assert.Equal(2, db.Service.GetCleanupSessions(limit: 2).Count);
        Assert.Equal(5, db.Service.GetCleanupSessions(limit: 100).Count);

        // 病态输入要夹住，不能返回空、也不能全量返回
        Assert.Single(db.Service.GetCleanupSessions(limit: 0));
        Assert.Equal(5, db.Service.GetCleanupSessions(limit: 100_000).Count);
    }

    // ============================================================
    // 11. 只读：查两次结果一样，而且不动数据库
    // ============================================================
    [Fact]
    public void Sessions_AreReadOnlyAndRepeatable()
    {
        using var db = new TempDatabase();
        var library = Prepare(db);
        var packagePath = $@"{Root}\Rain";

        AddFile(db, library, $@"{packagePath}\kick.wav", size: 1_000, status: FileStatuses.Deleted);

        var batch = "20260930-120000-LLLLLL";
        AddOperation(db, batch, OperationTypes.MoveToRecycleBin, $@"{packagePath}\kick.wav", 1_000, FileStatuses.Deleted, null);
        AddOperation(db, batch, OperationTypes.MovePackageToRecycleBin, packagePath, null, FileStatuses.Deleted, fileCount: 1);

        var first = db.Service.GetCleanupSessions();
        var second = db.Service.GetCleanupSessions();

        Assert.Equal(first.Count, second.Count);
        Assert.Equal(first[0].BatchId, second[0].BatchId);
        Assert.Equal(first[0].UndoableCount, second[0].UndoableCount);
        Assert.Equal(first[0].Packages[0].TotalBytes, second[0].Packages[0].TotalBytes);
    }

    // ================================================================
    // 辅助
    // ================================================================

    private static long Prepare(TempDatabase db)
    {
        db.Service.Initialize();

        return db.Service.AddLibrary(new LibraryModel
        {
            Name = "测试库",
            RootPath = Root,
            CreatedTime = new DateTime(2026, 1, 1),
            UpdatedTime = new DateTime(2026, 1, 1),
        });
    }

    private static void AddFile(TempDatabase db, long libraryId, string fullPath, long size, string status)
    {
        db.Service.AddFile(new FileModel
        {
            LibraryId = libraryId,
            FullPath = fullPath,

            // 不变量：Filename 必须恰好是 FullPath 的最后一段
            Filename = Path.GetFileName(fullPath),
            Extension = Path.GetExtension(fullPath).ToLowerInvariant(),
            FileSize = size,
            ModifiedTime = new DateTime(2026, 1, 2),
            FileHash = "hash-" + Path.GetFileName(fullPath),
            Status = status,
            CreatedTime = new DateTime(2026, 1, 1),
            UpdatedTime = new DateTime(2026, 1, 1),
        });
    }

    private static void AddOperation(
        TempDatabase db,
        string batchId,
        string operationType,
        string originalPath,
        long? fileSize,
        string? fileStatus,
        int? fileCount,
        DateTime? operatedTime = null)
    {
        db.Service.AddOperation(new OperationModel
        {
            BatchId = batchId,
            OperationType = operationType,
            OperatedTime = operatedTime ?? new DateTime(2026, 9, 30, 12, 0, 0),
            OriginalPath = originalPath,
            FileSize = fileSize,
            FileStatus = fileStatus,
            FileCount = fileCount,
        });
    }
}

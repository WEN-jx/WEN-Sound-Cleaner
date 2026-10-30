using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Scanner;
using WENSoundCleaner.Core.Workflows;
using WEN.Audio.Contracts;

namespace WENSoundCleaner.Tests.PlatformIntegration;

/// <summary>
/// 资产身份映射在【真实生产调用链】上的验收测试。
///
/// ============================================================
/// 【这一组和 AssetIdentityTests 的区别】
/// ============================================================
/// <see cref="AssetIdentityTests"/> 测的是「映射表这个方法本身对不对」：
/// 它主动调 GetOrCreateAssetId / BackfillMappings 去造映射。
///
/// 本组测的是另一件事，而且是上一版真正断掉的那件事：
///   **不做任何手工调用，只走用户真实会走的动作（扫描 / 改名 / 移动 / 重启），
///   身份映射会不会自己出现、会不会保持不变。**
///
/// 所以这里的每一条都从「磁盘上有一个文件」开始，走真实的服务对象：
///   · <see cref="AudioScanService"/> —— 扫描（真目录、真文件、真 SQLite 文件库）；
///   · <see cref="FileMoveWorkflow"/> —— 移动 / 改名（真的会搬磁盘上的文件）；
///   · <see cref="AudioHashService"/> —— 算 Hash（真的读文件字节）；
///   · <see cref="FileAssetMapStore"/> —— 身份读写。
/// 没有一条是「往空表里插一行再查出来」。
///
/// ⚠️ 全部落在系统临时目录 + 临时数据库文件上，绝不碰
///    <c>E:\WEN Sound Cleaner Data</c> 下的任何东西。
/// </summary>
public sealed class AssetMappingProductionTests
{
    // ============================================================
    // ① 新素材首次注册 → 应当自动建立映射
    // ============================================================

    [Fact]
    public async Task Scan_FirstRegistration_CreatesIdentityAutomatically()
    {
        using var fixture = new PlatformMoveFixture();
        var path = fixture.Directory.CreateFile(@"lib\rain.wav", fill: 7);

        // 扫描之前：一条身份都没有。
        Assert.Equal(0, CountMappings(fixture.Db));

        var scan = await ScanAsync(fixture);

        Assert.Equal(1, scan.AddedCount);

        // ⭐ 没有任何人调过 GetOrCreateAssetId —— 身份是扫描自己建立的。
        var fileId = FindFileId(fixture.Db, path);
        var mapping = ReadMapping(fixture.Db, fileId);

        Assert.NotNull(mapping.AssetId);
        Assert.True(
            AssetIdentity.IsValidAssetId(mapping.AssetId),
            $"扫描建立的身份不是合法 AssetId：{mapping.AssetId}");

        // 还没接入 Platform，所以平台侧身份必须是空的（绝不替用户去 Platform 上建资产）。
        Assert.Null(mapping.PlatformAssetId);

        // 扫描不读内容，所以内容身份也必须是空的（等算 Hash 才回填）。
        Assert.Null(mapping.ContentId);
    }

    [Fact]
    public async Task Scan_ExistingFile_ReusesTheSameIdentity()
    {
        using var fixture = new PlatformMoveFixture();
        fixture.Directory.CreateFile(@"lib\wind.wav", fill: 9);

        await ScanAsync(fixture);
        var fileId = FindSingleFileId(fixture.Db);
        var first = ReadMapping(fixture.Db, fileId).AssetId;

        // 再扫三次：文件没变，应该全部跳过。
        for (var i = 0; i < 3; i++)
        {
            var again = await ScanAsync(fixture);

            Assert.Equal(0, again.AddedCount);
            Assert.Equal(0, again.IdentityMappedCount);
        }

        // ⭐ 身份一个字节都没变，也没有多出第二行。
        Assert.Equal(1, CountMappings(fixture.Db));
        Assert.Equal(first, ReadMapping(fixture.Db, fileId).AssetId);
    }

    [Fact]
    public async Task Scan_RepeatRegistration_NeverCreatesDuplicateRows()
    {
        using var fixture = new PlatformMoveFixture();
        fixture.Directory.CreateFile(@"lib\a.wav");
        fixture.Directory.CreateFile(@"lib\b.wav");
        fixture.Directory.CreateFile(@"lib\c.wav");

        await ScanAsync(fixture);
        await ScanAsync(fixture);
        await ScanAsync(fixture);

        // 三个文件，永远只有三行身份。
        Assert.Equal(3, CountMappings(fixture.Db));
        Assert.Equal(3, CountFiles(fixture.Db));

        // 每一条都是唯一的 —— 不同素材绝不能共享身份。
        var ids = ReadAllAssetIds(fixture.Db);
        Assert.Equal(3, ids.Count);
        Assert.Equal(3, ids.Distinct(StringComparer.Ordinal).Count());
    }

    // ============================================================
    // ② 已有记录（升级前就在库里）→ 扫描结束时补齐
    // ============================================================

    [Fact]
    public async Task Scan_BackfillsIdentitiesForRecordsThatPredateTheFeature()
    {
        using var fixture = new PlatformMoveFixture();

        // 模拟「升级前就存在的记录」：直接往 Files 里插，不建立任何身份。
        // 这正是真实库 537,953 条记录的处境。
        var legacy = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            legacy.Add(fixture.Db.AddFile(new FileModel
            {
                LibraryId = fixture.Library.Id,
                FullPath = Path.Combine(fixture.Library.RootPath, $"legacy{i}.wav"),
                Filename = $"legacy{i}.wav",
                Extension = ".wav",
                FileSize = 1024,
                ModifiedTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local),
            }));
        }

        Assert.Equal(0, CountMappings(fixture.Db));

        // 磁盘上确实存在这些文件（否则它们会被标 MISSING，虽然不影响本测试）。
        foreach (var i in Enumerable.Range(0, 5))
        {
            fixture.Directory.CreateFile($"legacy{i}.wav");
        }

        var scan = await ScanAsync(fixture);

        // ⭐ 5 条历史记录在收尾时被补齐（新文件本来就当场建好了，不走这个数）。
        Assert.Equal(5, scan.IdentityMappedCount);
        Assert.Equal(5, CountMappings(fixture.Db));

        foreach (var fileId in legacy)
        {
            Assert.NotNull(ReadMapping(fixture.Db, fileId).AssetId);
        }

        // 再扫一次：已经没有可补的了。
        var second = await ScanAsync(fixture);
        Assert.Equal(0, second.IdentityMappedCount);
        Assert.Equal(5, CountMappings(fixture.Db));
    }

    // ============================================================
    // ③ 改名 / 移动 → 身份必须保持
    // ============================================================

    [Fact]
    public async Task Rename_KeepsTheSameIdentity()
    {
        using var fixture = new PlatformMoveFixture();
        var source = fixture.Directory.CreateFile(@"lib\Rain.wav", fill: 3);

        await ScanAsync(fixture);
        var sourceFileId = FindFileId(fixture.Db, source);
        var identity = ReadMapping(fixture.Db, sourceFileId).AssetId;

        Assert.NotNull(identity);

        // 同一个目录里换个名字 —— 这就是「重命名」。
        var target = Path.Combine(Path.GetDirectoryName(source)!, "HeavyRain.wav");

        var result = await MoveAsync(fixture, source, target);

        Assert.True(result.FileWasMoved, result.Message);
        Assert.Equal(sourceFileId, result.Move.SourceFileId);

        var targetFileId = result.Move.TargetFileId!.Value;

        // ⭐ 核心断言：改名之后，新记录拿到的还是原来那个身份。
        Assert.Equal(identity, ReadMapping(fixture.Db, targetFileId).AssetId);

        // 而且身份是「搬走」不是「复制」—— 老记录上不再有身份。
        Assert.Null(ReadMapping(fixture.Db, sourceFileId).AssetId);

        // 事件语义也要对：同目录 = 改名，不是移动。
        Assert.Equal(1, fixture.Events.CountOf(nameof(IPlatformEventSink.PublishFileRenamed)));
        Assert.Equal(0, fixture.Events.CountOf(nameof(IPlatformEventSink.PublishFileMoved)));
        Assert.Equal(targetFileId, fixture.Events.First(nameof(IPlatformEventSink.PublishFileRenamed))!.FileId);
    }

    [Fact]
    public async Task Move_KeepsTheSameIdentity()
    {
        using var fixture = new PlatformMoveFixture();
        var source = fixture.Directory.CreateFile(@"lib\Ambience\Rain.wav", fill: 4);

        await ScanAsync(fixture);
        var sourceFileId = FindFileId(fixture.Db, source);
        var identity = ReadMapping(fixture.Db, sourceFileId).AssetId;

        var targetDirectory = fixture.Directory.CreateSubdirectory(@"lib\Weather");
        var target = Path.Combine(targetDirectory, "Rain.wav");

        var result = await MoveAsync(fixture, source, target);

        Assert.True(result.FileWasMoved, result.Message);

        var targetFileId = result.Move.TargetFileId!.Value;

        // ⭐ 换了目录，身份不变。
        Assert.Equal(identity, ReadMapping(fixture.Db, targetFileId).AssetId);
        Assert.Null(ReadMapping(fixture.Db, sourceFileId).AssetId);

        // 跨目录 = 移动，不是改名。
        Assert.Equal(1, fixture.Events.CountOf(nameof(IPlatformEventSink.PublishFileMoved)));
        Assert.Equal(0, fixture.Events.CountOf(nameof(IPlatformEventSink.PublishFileRenamed)));
    }

    [Fact]
    public async Task Move_ThenScanBack_DoesNotForgeANewIdentity()
    {
        using var fixture = new PlatformMoveFixture();
        var source = fixture.Directory.CreateFile(@"lib\one\kick.wav", fill: 5);

        await ScanAsync(fixture);
        var identity = ReadMapping(fixture.Db, FindFileId(fixture.Db, source)).AssetId;

        var targetDirectory = fixture.Directory.CreateSubdirectory(@"lib\two");
        var target = Path.Combine(targetDirectory, "kick.wav");

        var result = await MoveAsync(fixture, source, target);
        Assert.True(result.FileWasMoved, result.Message);

        // 完整再扫一遍整个库 —— 最容易「因为换了个路径就当新文件」的时刻。
        await ScanAsync(fixture);

        var targetFileId = FindFileId(fixture.Db, target);

        Assert.Equal(identity, ReadMapping(fixture.Db, targetFileId).AssetId);

        // 全库身份数 == 全库文件数，一多一少都说明身份重复或丢失。
        Assert.Equal(CountFiles(fixture.Db), CountMappings(fixture.Db));
    }

    [Fact]
    public async Task DifferentFiles_NeverShareAnIdentity()
    {
        using var fixture = new PlatformMoveFixture();

        // 两份内容【完全一样】的文件：内容身份会相同，实例身份必须不同。
        fixture.Directory.CreateFile(@"lib\copy-a.wav", fill: 6);
        fixture.Directory.CreateFile(@"lib\copy-b.wav", fill: 6);

        await ScanAsync(fixture);

        var ids = ReadAllAssetIds(fixture.Db);

        Assert.Equal(2, ids.Count);
        Assert.NotEqual(ids[0], ids[1]);
    }

    // ============================================================
    // ④ Platform 资产 ID 的写入
    // ============================================================

    [Fact]
    public void BindPlatformAssetId_WorksWhenNoMappingRowExistsYet()
    {
        using var fixture = new PlatformTaskFixture();

        // 直接插一条文件记录：此时 FileAssetMap 里【一行都没有】。
        // 这正是上一版 SetPlatformAssetId 的死亡现场 —— 纯 UPDATE，更新 0 行。
        var fileId = fixture.Db.AddFile(new FileModel
        {
            LibraryId = fixture.LibraryId,
            FullPath = @"C:\lib\bare.wav",
            Filename = "bare.wav",
            Extension = ".wav",
            FileSize = 2048,
            ModifiedTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local),
        });

        Assert.Equal(0, fixture.AssetMap.CountMappings());

        var platformAssetId = AssetId.New().ToString();

        Assert.True(
            fixture.AssetMap.BindPlatformAssetId(fileId, platformAssetId),
            "没有映射行时，绑定必须自己把行建出来，而不是更新 0 行后返回 false。");

        var mapping = ReadMapping(fixture.Db, fileId);

        // 平台侧身份写进去了……
        Assert.Equal(platformAssetId, mapping.PlatformAssetId);

        // ……本地稳定身份也一并建好了（而且两者不是同一个值、也没有互相污染）。
        Assert.NotNull(mapping.AssetId);
        Assert.NotEqual(platformAssetId, mapping.AssetId);
        Assert.True(AssetIdentity.IsValidAssetId(mapping.AssetId));
    }

    [Fact]
    public void BindPlatformAssetId_IsIdempotent_AndRefusesToOverwriteAnotherIdentity()
    {
        using var fixture = new PlatformTaskFixture();
        var (fileId, localAssetId) = fixture.AddMappedFile(@"C:\lib\idem.wav");

        var first = AssetId.New().ToString();
        var second = AssetId.New().ToString();

        Assert.True(fixture.AssetMap.BindPlatformAssetId(fileId, first));

        // 重复绑定同一个值：幂等成功，不算失败。
        Assert.True(fixture.AssetMap.BindPlatformAssetId(fileId, first));
        Assert.Equal(first, ReadMapping(fixture.Db, fileId).PlatformAssetId);

        // 换成另一个资产：必须拒绝，而且库里一个字节都不改。
        Assert.False(fixture.AssetMap.BindPlatformAssetId(fileId, second));
        Assert.Equal(first, ReadMapping(fixture.Db, fileId).PlatformAssetId);

        // 本地身份从头到尾没被动过。
        Assert.Equal(localAssetId, ReadMapping(fixture.Db, fileId).AssetId);

        // 只有明确要求「覆盖」时才允许替换（Platform 侧数据被重建时的人工修复入口）。
        Assert.True(fixture.AssetMap.BindPlatformAssetId(fileId, second, replaceExisting: true));
        Assert.Equal(second, ReadMapping(fixture.Db, fileId).PlatformAssetId);
        Assert.Equal(localAssetId, ReadMapping(fixture.Db, fileId).AssetId);
    }

    [Fact]
    public void BindPlatformAssetId_RejectsMalformedIds_WithoutTouchingData()
    {
        using var fixture = new PlatformTaskFixture();
        var (fileId, localAssetId) = fixture.AddMappedFile(@"C:\lib\bad.wav");

        Assert.Throws<ArgumentException>(() => fixture.AssetMap.BindPlatformAssetId(fileId, "not-an-asset-id"));

        var mapping = ReadMapping(fixture.Db, fileId);

        Assert.Null(mapping.PlatformAssetId);
        Assert.Equal(localAssetId, mapping.AssetId);
    }

    [Fact]
    public void BindPlatformAssetId_ReturnsFalse_ForUnknownFile()
    {
        using var fixture = new PlatformTaskFixture();

        Assert.False(fixture.AssetMap.BindPlatformAssetId(999_999, AssetId.New().ToString()));
        Assert.Equal(0, fixture.AssetMap.CountMappings());
    }

    // ============================================================
    // ⑤ 重启之后映射还在
    // ============================================================

    [Fact]
    public async Task Identity_SurvivesRestart()
    {
        using var fixture = new PlatformMoveFixture();
        var path = fixture.Directory.CreateFile(@"lib\persist.wav", fill: 8);

        await ScanAsync(fixture);

        var fileId = FindFileId(fixture.Db, path);
        var before = ReadMapping(fixture.Db, fileId);

        // 「重启」：用同一个数据库文件另开一个全新的服务实例
        // （新的连接、新的对象图，等价于下次启动程序时看到的东西）。
        // ⚠️ DatabaseService 不是 IDisposable —— 连接由内部的 CommandScope 逐条开合，
        //    真正需要显式回收的只有连接池（TempDatabase 释放时会按连接串清掉）。
        var restarted = new DatabaseService(
            fixture.Database.DatabaseFilePath,
            TempDatabase.JournalMode);

        restarted.Initialize();

        var store = new FileAssetMapStore(restarted);
        var after = store.TryGetAssetId(fileId);

        Assert.Equal(before.AssetId, after);

        // 反查也依然成立：AssetId → 文件记录。
        Assert.Equal(fileId, store.TryGetFileId(before.AssetId!));
    }

    // ============================================================
    // ⑥ 内容身份（算 Hash 之后回填，且绝不动实例身份）
    // ============================================================

    [Fact]
    public async Task HashCompletion_FillsContentIdentity_AndLeavesAssetIdentityAlone()
    {
        using var fixture = new PlatformMoveFixture();
        var path = fixture.Directory.CreateFile(@"lib\content.wav", fill: 11);

        await ScanAsync(fixture);
        var fileId = FindFileId(fixture.Db, path);

        var before = ReadMapping(fixture.Db, fileId);
        Assert.Null(before.ContentId);

        var hasher = new AudioHashService(fixture.Db, fixture.Gate);
        var result = await hasher.HashAsync(
            new HashRequest { LibraryId = fixture.Library.Id }, null, CancellationToken.None);

        Assert.Equal(1, result.HashedCount);

        var after = ReadMapping(fixture.Db, fileId);

        // ⭐ 内容身份建立起来了（sha256: + 64 位小写 hex）。
        Assert.NotNull(after.ContentId);
        Assert.StartsWith("sha256:", after.ContentId);
        Assert.True(AssetIdentity.IsValidContentId(after.ContentId));

        // ⭐ 实例身份一个字节都没变 —— 算哈希不是「换了一个资产」。
        Assert.Equal(before.AssetId, after.AssetId);
    }

    // ============================================================
    // ⑦ 数据库异常 → 不能留下半完成状态
    // ============================================================

    [Fact]
    public void WorkspaceWithoutCommit_RollsBackBothTheFileRowAndItsIdentity()
    {
        using var fixture = new PlatformMoveFixture();

        // 直接开一个扫描工作区，写一条文件记录 + 它的身份，然后【不提交】就释放。
        // 这正是「扫描跑到一半被强杀 / 断电」时发生的事。
        using (var workspace = fixture.Db.CreateScanWorkspace(fixture.Library.Id))
        {
            var fileId = workspace.InsertNew(
                Path.Combine(fixture.Library.RootPath, "ghost.wav"),
                "ghost.wav",
                ".wav",
                1024,
                new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local));

            Assert.True(workspace.InsertAssetIdentity(fileId, AssetIdentity.NewAssetId()));

            // ⚠️ 刻意不调 Flush()：模拟「事务还没提交，进程就没了」。
        }

        // ⭐ 两条一起消失：不会留下「有文件没身份」或者「有身份没文件」。
        Assert.Equal(0, CountFiles(fixture.Db));
        Assert.Equal(0, CountMappings(fixture.Db));
    }

    [Fact]
    public void WorkspaceWithCommit_PersistsTheFileRowAndItsIdentityTogether()
    {
        using var fixture = new PlatformMoveFixture();

        long fileId;

        using (var workspace = fixture.Db.CreateScanWorkspace(fixture.Library.Id))
        {
            fileId = workspace.InsertNew(
                Path.Combine(fixture.Library.RootPath, "kept.wav"),
                "kept.wav",
                ".wav",
                2048,
                new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local));

            Assert.True(workspace.InsertAssetIdentity(fileId, AssetIdentity.NewAssetId()));
            workspace.Flush();
        }

        Assert.Equal(1, CountFiles(fixture.Db));
        Assert.Equal(1, CountMappings(fixture.Db));

        // 同一个 file_id 再建一次身份：必须被忽略，不会改掉已有的那一个。
        using (var workspace = fixture.Db.CreateScanWorkspace(fixture.Library.Id))
        {
            Assert.False(workspace.InsertAssetIdentity(fileId, AssetIdentity.NewAssetId()));
            workspace.Flush();
        }

        Assert.Equal(1, CountMappings(fixture.Db));
    }

    [Fact]
    public async Task Scan_CancelledMidway_NeverLeavesAFileWithoutIdentity()
    {
        using var fixture = new PlatformMoveFixture();

        // 400 个文件：足够跨过好几个提交批次（每 1000 次写提交一次）。
        for (var i = 0; i < 400; i++)
        {
            fixture.Directory.CreateFile($@"lib\c{i:D3}.wav", fill: (byte)(i % 7 + 1));
        }

        var cancelled = false;
        IScanSession? session = null;

        session = fixture.Scanner.StartScan(
            new ScanRequest { LibraryId = fixture.Library.Id },
            new InlineProgress<ScanProgress>(_ =>
            {
                if (cancelled || session is null)
                {
                    return;
                }

                // 已经处理了 50 个以上就取消 —— 那时前面几批应该已经提交落盘了。
                if (CountFiles(fixture.Db) >= 50)
                {
                    cancelled = true;
                    session.Cancel();
                }
            }));

        var result = await session!.Completion;

        Assert.True(cancelled, "测试没能在扫描中途取消。");
        Assert.Equal(JobStatus.Cancelled, result.Status);

        // ⭐ 核心不变量：取消之后，【已经落盘】的每一条文件记录都必须已经有身份。
        //    「有文件、没身份」= 半完成状态，正是这一轮要消灭的东西。
        //    （收尾的批量补齐在取消路径上根本不会跑，所以这里没有任何兜底。）
        var files = CountFiles(fixture.Db);
        var mappings = CountMappings(fixture.Db);

        Assert.True(files > 0, "取消前应当至少有一批记录已经提交。");
        Assert.Equal(files, mappings);
    }

    // ============================================================
    // ⑦ 启动时的后台补齐（生产里由 App 调用）
    // ============================================================

    [Fact]
    public void Maintenance_FillsMissingIdentities_AndIsIdempotent()
    {
        using var fixture = new PlatformTaskFixture();
        var gate = new OperationGate();

        for (var i = 0; i < 3; i++)
        {
            fixture.Db.AddFile(new FileModel
            {
                LibraryId = fixture.LibraryId,
                FullPath = $@"C:\lib\maint{i}.wav",
                Filename = $"maint{i}.wav",
                Extension = ".wav",
                FileSize = 1024,
                ModifiedTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local),
            });
        }

        var first = AssetIdentityMaintenance.TryRun(fixture.AssetMap, gate);

        Assert.NotNull(first);
        Assert.Equal(3, first!.NewlyMapped);
        Assert.Equal(3, fixture.AssetMap.CountMappings());

        // 再跑一遍：什么都不新增（否则每次启动都会给同一批文件重发身份）。
        var second = AssetIdentityMaintenance.TryRun(fixture.AssetMap, gate);

        Assert.NotNull(second);
        Assert.Equal(0, second!.NewlyMapped);
        Assert.Equal(3, fixture.AssetMap.CountMappings());
    }

    [Fact]
    public void Maintenance_DoesNothing_WhenAnotherTaskHoldsTheGate()
    {
        using var fixture = new PlatformTaskFixture();
        var gate = new OperationGate();

        fixture.Db.AddFile(new FileModel
        {
            LibraryId = fixture.LibraryId,
            FullPath = @"C:\lib\busy.wav",
            Filename = "busy.wav",
            Extension = ".wav",
            FileSize = 1024,
            ModifiedTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local),
        });

        // 模拟「用户一启动就点了扫描」：闸门被扫描占着。
        using var scan = gate.TryEnter(OperationGate.ScopeScan);
        Assert.NotNull(scan);

        var result = AssetIdentityMaintenance.TryRun(fixture.AssetMap, gate);

        // ⭐ 拿不到闸门 ⇒ 立刻放弃（返回 null），一行都不写，也绝不排队等扫描跑完。
        Assert.Null(result);
        Assert.Equal(0, fixture.AssetMap.CountMappings());
    }

    // ============================================================
    // 工具
    // ============================================================

    private static Task<ScanResult> ScanAsync(PlatformMoveFixture fixture) =>
        fixture.Scanner.ScanAsync(
            new ScanRequest { LibraryId = fixture.Library.Id }, null, CancellationToken.None);

    private static async Task<FileMoveWorkflowResult> MoveAsync(
        PlatformMoveFixture fixture,
        string source,
        string target)
    {
        var plan = fixture.Workflow.BuildPlan(
            new FileMoveRequest(source, target, fixture.Library.Id));

        return await fixture.Workflow.ExecuteAsync(plan, CancellationToken.None);
    }

    private static long FindSingleFileId(DatabaseService database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id FROM Files LIMIT 1;";
        return Convert.ToInt64(command.ExecuteScalar()!);
    }

    private static long FindFileId(DatabaseService database, string fullPath)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id FROM Files WHERE FullPath = $path COLLATE NOCASE LIMIT 1;";
        command.Parameters.AddWithValue("$path", fullPath);
        return Convert.ToInt64(command.ExecuteScalar()!);
    }

    private static long CountFiles(DatabaseService database) => Scalar(database, "SELECT COUNT(*) FROM Files;");

    private static long CountMappings(DatabaseService database) =>
        Scalar(database, "SELECT COUNT(*) FROM FileAssetMap;");

    private static long Scalar(DatabaseService database, string sql)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is null or DBNull ? 0 : Convert.ToInt64(value);
    }

    /// <summary>读一行身份映射；没有这一行时三个字段都是 null。</summary>
    private static (string? AssetId, string? PlatformAssetId, string? ContentId) ReadMapping(
        DatabaseService database,
        long fileId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT asset_id, platform_asset_id, content_id
            FROM FileAssetMap
            WHERE file_id = $fileId;
            """;
        command.Parameters.AddWithValue("$fileId", fileId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return (null, null, null);
        }

        return (
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private static IReadOnlyList<string> ReadAllAssetIds(DatabaseService database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT asset_id FROM FileAssetMap ORDER BY file_id;";

        var ids = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }
}

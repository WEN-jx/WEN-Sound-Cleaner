using System.IO;
using WENSoundCleaner.Core;
using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Files;
using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.Tests;

/// <summary>
/// V1.6 Step 2：安全文件移动（<see cref="FileMoveService"/>）的行为测试。
///
/// 覆盖需求 §二十二 的 Test 1–19。每一条测试上面的注释都写着它对应哪一号，
/// 方便和交付报告对照。
///
/// ⚠️ 这些测试会【真的移动磁盘上的文件】—— 但移动的永远是
/// <see cref="TempDirectory"/> 造出来的临时文件，跑完整个临时目录被删掉。
/// 真实音频库（E:\WEN Sound Cleaner Data）一个字节都不会被碰。
/// </summary>
public class FileMoveServiceTests
{
    // ================================================================
    // Test 1 / 2 / 3：正常移动的完整链路
    // ================================================================

    /// <summary>Test 1：文件真的到了新位置，而且旧位置确实没有了。</summary>
    [Fact]
    public async Task Move_PutsTheFileAtTheTargetAndLeavesNothingBehind()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", sizeInBytes: 512, fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var result = await fixture.MoveAsync(source, target);

        Assert.Equal(FileMoveOutcomeKind.Moved, result.Outcome);
        Assert.True(result.Succeeded);

        // ⭐ 判据是【磁盘上的事实】，不是返回值。
        Assert.True(File.Exists(target), "目标位置应该有这个文件。");
        Assert.False(File.Exists(source), "源位置不应该再有这个文件。");

        // 内容一个字节都没变
        Assert.Equal(512, new FileInfo(target).Length);
    }

    /// <summary>
    /// Test 2：数据库同步 —— 新路径 ACTIVE、旧路径 MISSING，
    /// 而且【旧记录没有被删掉】（需求 §九）。
    /// </summary>
    [Fact]
    public async Task Move_MarksTheOldRecordMissingAndCreatesTheNewOne()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var before = fixture.RecordOf(source)!;
        Assert.Equal(1, fixture.CountFiles());

        var result = await fixture.MoveAsync(source, target);

        var oldRecord = fixture.RecordOf(source);
        var newRecord = fixture.RecordOf(target);

        // 旧记录【还在】，只是状态变了
        Assert.NotNull(oldRecord);
        Assert.Equal(before.Id, oldRecord!.Id);
        Assert.Equal(FileStatuses.Missing, oldRecord.Status);

        // 新记录在，而且是 ACTIVE
        Assert.NotNull(newRecord);
        Assert.NotEqual(before.Id, newRecord!.Id);
        Assert.Equal(FileStatuses.Active, newRecord.Status);

        // ⭐⭐ 新记录的「大小 + 修改时间」必须和源记录【逐位相同】。
        //
        // 移动不改变文件内容，同卷 rename 也不改变文件的时间戳 ——
        // 所以这两列的值只能原样搬过来。一旦差了哪怕 1 毫秒，
        // 下一次局部扫描就会判定「这个文件变了」，走 UpdateChanged
        // 把 FileHash 清成 NULL —— 一次搬家就把内容指纹弄丢了，而且不报错。
        //
        // 这条断言守的是一个【真实踩过的坑】：移动之后【立刻】重新读磁盘的
        // LastWriteTime 会读到错的值（实测比真实值晚约 1 秒），
        // 几毫秒之后才稳定。所以这两个值必须来自源记录，不能来自一次新的磁盘读取。
        Assert.Equal(before.FileSize, newRecord.FileSize);
        Assert.Equal(before.ModifiedTime, newRecord.ModifiedTime);

        // 两条记录：一条 MISSING 一条 ACTIVE —— 这正是「不删旧记录」的样子
        Assert.Equal(2, fixture.CountFiles());
        Assert.Equal(1, fixture.CountOperations());

        Assert.Equal(newRecord.Id, result.TargetFileId);
        Assert.Equal(before.Id, result.SourceFileId);
    }

    /// <summary>
    /// Test 2（续）：移动之后写库的「大小 + 修改时间」必须【沿用源记录】，
    /// 绝不能重新去问一次磁盘。
    ///
    /// 这里用 <see cref="TamperingTimestampMover"/> 把这条固定住 ——
    /// 它搬完之后会主动把目标文件的修改时间推到 1 小时以后，
    /// 模拟的是这台机器上实测到的真实行为：刚 <c>File.Move</c> 完的那一瞬间，
    /// 读目标文件的 <c>LastWriteTime</c> 会读到一个不是它真实值的数（晚约 1 秒），
    /// 几毫秒之后才稳定。那个现象是偶发的，所以这里做成确定性的。
    ///
    /// 一旦服务在移动之后重新读磁盘，数据库里就会写进那个被改掉的值，
    /// 新记录与源记录不再逐位相同 ⇒ 下一次局部扫描判「文件变了」⇒
    /// <c>UpdateChanged</c> 把 <c>FileHash</c> 清成 NULL ⇒ 一次搬家丢掉内容指纹。
    /// </summary>
    [Fact]
    public async Task Move_KeepsTheSourceSizeAndTime_WithoutReReadingTheDisk()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", sizeInBytes: 640, fill: 21);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var before = fixture.RecordOf(source)!;
        Assert.NotNull(before.FileHash);

        var service = new FileMoveService(fixture.Db, new TamperingTimestampMover(), fixture.Gate);
        var result = await service.ExecuteAsync(fixture.PlanFor(source, target));

        Assert.Equal(FileMoveOutcomeKind.Moved, result.Outcome);

        var after = fixture.RecordOf(target)!;

        // ⭐ 逐位相同 —— 哪怕磁盘上那个文件的修改时间被动了手脚
        Assert.Equal(before.FileSize, after.FileSize);
        Assert.Equal(before.ModifiedTime, after.ModifiedTime);
        Assert.Equal(before.FileHash, after.FileHash);

        // ⭐ 反证：磁盘上的值确实被改了。
        // 没有这一条，上面那些断言可能只是因为「搬运实现根本没动过手脚」而空转通过。
        Assert.NotEqual(before.ModifiedTime, File.GetLastWriteTime(target));
    }

    /// <summary>
    /// Test 3：新记录必须【继承】源记录的 Hash 与 metadata —— 一个都不许丢，
    /// 而且绝不允许为了它去重新读一遍文件算 SHA-256。
    /// </summary>
    [Fact]
    public async Task Move_CarriesOverHashAndMetadataWithoutRecomputing()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var before = fixture.RecordOf(source)!;
        Assert.NotNull(before.FileHash);

        // 手工给源记录填上 metadata（扫描和 Hash 都不写这几列）。
        fixture.Execute(
            "UPDATE Files SET Duration = 1.25, SampleRate = 44100, BitDepth = 16, "
            + "Channels = 2, Format = 'WAV', Bitrate = 1411 WHERE Id = " + before.Id + ";");

        var beforeWithMetadata = fixture.RecordOf(source)!;

        await fixture.MoveAsync(source, target);

        var after = fixture.RecordOf(target)!;

        Assert.Equal(beforeWithMetadata.FileHash, after.FileHash);
        Assert.Equal(beforeWithMetadata.Duration, after.Duration);
        Assert.Equal(beforeWithMetadata.SampleRate, after.SampleRate);
        Assert.Equal(beforeWithMetadata.BitDepth, after.BitDepth);
        Assert.Equal(beforeWithMetadata.Channels, after.Channels);
        Assert.Equal(beforeWithMetadata.Format, after.Format);
        Assert.Equal(beforeWithMetadata.Bitrate, after.Bitrate);
    }

    /// <summary>
    /// Test 4：一次移动【只】动两个路径。
    ///
    /// 库里放 60 个文件，搬走一个：文件记录 +1（旧的那条还在，只是变成 MISSING），
    /// 操作日志 +1，而【任何一条记录的 Hash 都不许变成 null】——
    /// 那正是「移动不会改变文件内容，所以不得因为移动而丢失 Hash」的可执行形式。
    /// </summary>
    [Fact]
    public async Task Move_TouchesOnlyTheTwoPathsInvolved()
    {
        using var fixture = new FileMoveFixture();

        for (var i = 0; i < 60; i++)
        {
            fixture.CreateAudio($"A/pack-{i:D3}.wav", sizeInBytes: 256, fill: (byte)(i + 1));
        }

        var source = fixture.CreateAudio("A/moving.wav", sizeInBytes: 512, fill: 99);
        var target = fixture.Directory.Combine(@"B\moving.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        Assert.Equal(61, fixture.CountFiles());
        Assert.Equal(0, CountNullHashes(fixture));

        await fixture.MoveAsync(source, target);

        // 一条旧记录（MISSING）+ 一条新记录（ACTIVE）
        Assert.Equal(62, fixture.CountFiles());
        Assert.Equal(1, fixture.CountOperations());

        // ⭐ 一条 Hash 都没丢
        Assert.Equal(0, CountNullHashes(fixture));

        Assert.Equal(FileStatuses.Missing, fixture.StatusOf(source));
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(target));

        // 其它 60 个文件一个都没被动过
        var untouched = fixture.RecordOf(fixture.Directory.Combine(@"A\pack-000.wav"))!;
        Assert.Equal(FileStatuses.Active, untouched.Status);
        Assert.NotNull(untouched.FileHash);
    }

    /// <summary>
    /// Test 4（续）：<c>Files/</c> 下的源码【不许】出现任何「整表级」的调用。
    ///
    /// 需求 §二十四 是硬性的：移动一个文件不得触发全库扫描、不得重算 Hash、
    /// 不得补读 metadata、不得跑 <c>GROUP BY FileHash</c>。
    /// 行为测试只能证明「我想到的那些路径没干这些事」，所以这里再守一道源码级断言。
    /// </summary>
    [Fact]
    public void FileMoveSource_NeverReachesForWholeTableOrHashingApis()
    {
        var root = SourceScanner.RepositoryRoot();
        var filesDirectory = Path.Combine(root, "src", "WENSoundCleaner.Core", "Files");

        Assert.True(Directory.Exists(filesDirectory), $"找不到源码目录：{filesDirectory}");

        string[] forbidden =
        [
            "GROUP BY",                    // 全表分组统计
            "GetDuplicateSummary",         // 全表重复汇总
            "GetDuplicateHashGroupsPaged",
            "CountDuplicateHashGroups",
            "GetFilesByLibrary",           // 把一个库的记录全读进内存
            "GetFilesPaged",
            "GetFilesUnderDirectory",
            "CountFiles(",
            "AudioHashService",            // 重新算 Hash
            "IHashService",
            "AudioMetadataBackfillService", // 补读 metadata
            "IMetadataBackfillService",
            "Analyze()",                   // 全库 ANALYZE
            "AudioScanService",            // 触发一次扫描
            "IScanService",
            "Directory.EnumerateFiles",    // 遍历目录
        ];

        var offenders = new List<string>();
        var concatenated = string.Empty;

        foreach (var file in SourceScanner.EnumerateSourceFiles(filesDirectory))
        {
            var code = SourceScanner.StripComments(File.ReadAllText(file));
            concatenated += code;

            foreach (var api in forbidden)
            {
                if (code.Contains(api, StringComparison.Ordinal))
                {
                    offenders.Add($"{Path.GetRelativePath(root, file)} → {api}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "文件移动的代码里出现了整表级 / Hash / 扫描相关的调用："
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));

        // ⭐ 只禁不立是不行的：如果哪天有人把实现清空，上面那一条照样绿。
        // 所以这里反过来确认「沿用源 Hash + metadata」的那条写库路径真的被用着。
        Assert.Contains("UpsertMergedFile", concatenated, StringComparison.Ordinal);
        Assert.Contains("OperationTypes.MoveFile", concatenated, StringComparison.Ordinal);
    }

    // ================================================================
    // Test 5–10：目标路径的各种拒绝
    // ================================================================

    /// <summary>Test 5：目标位置已经有同名文件 ⇒ 拒绝，而且两边都不许动。</summary>
    [Fact]
    public async Task Move_IsRejected_WhenTheTargetAlreadyExists()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", sizeInBytes: 512, fill: 7);
        var occupied = fixture.CreateAudio("B/kick.wav", sizeInBytes: 999, fill: 8);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var plan = fixture.PlanFor(source, occupied);

        Assert.False(plan.CanExecute);
        Assert.Equal(FileMoveBlockReason.TargetExists, plan.BlockReason);
        Assert.Equal(FileMoveMessages.TargetExists, plan.BlockMessage);

        // 计划就不允许执行 ⇒ 执行也只是被拒，磁盘一个字节都没动
        var result = await fixture.Move.ExecuteAsync(plan);

        Assert.Equal(FileMoveOutcomeKind.Rejected, result.Outcome);
        Assert.True(File.Exists(source));
        Assert.Equal(999, new FileInfo(occupied).Length);

        Assert.Equal(FileStatuses.Active, fixture.StatusOf(source));
        Assert.Equal(0, fixture.CountOperations());
    }

    /// <summary>Test 6：目标不在任何已注册的音频库内 ⇒ 拒绝。</summary>
    [Fact]
    public async Task Move_IsRejected_WhenTheTargetIsOutsideEveryLibrary()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);

        // 和音频库同一个卷，但在库外面 —— 这样才是在测「在不在库里」，
        // 而不是被「跨卷」那条先拦下来。
        var outside = Path.Combine(
            Path.GetPathRoot(fixture.Directory.Root)!,
            "v16-outside-any-library",
            "kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var plan = fixture.PlanFor(source, outside);

        Assert.False(plan.CanExecute);
        Assert.Equal(FileMoveBlockReason.TargetNotInAnyLibrary, plan.BlockReason);

        var result = await fixture.Move.ExecuteAsync(plan);
        Assert.Equal(FileMoveOutcomeKind.Rejected, result.Outcome);
        Assert.True(File.Exists(source));
    }

    /// <summary>Test 7：目标属于【另一个】音频库 ⇒ 拒绝（本版本不支持跨库移动）。</summary>
    [Fact]
    public async Task Move_IsRejected_WhenTheTargetBelongsToAnotherLibrary()
    {
        using var fixture = new FileMoveFixture();
        var (other, otherDirectory) = fixture.AddSecondLibrary("另一个音效库");

        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = Path.Combine(otherDirectory.Root, "kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var plan = fixture.PlanFor(source, target);

        Assert.False(plan.CanExecute);
        Assert.Equal(FileMoveBlockReason.TargetInDifferentLibrary, plan.BlockReason);
        Assert.Contains(other.Name, plan.BlockMessage!, StringComparison.Ordinal);

        var result = await fixture.Move.ExecuteAsync(plan);
        Assert.Equal(FileMoveOutcomeKind.Rejected, result.Outcome);
        Assert.True(File.Exists(source));
    }

    /// <summary>Test 8：目标就是源本身 ⇒ 拒绝。</summary>
    [Fact]
    public async Task Move_IsRejected_WhenTheTargetIsTheSource()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        // 大小写只差一点也算「同一个位置」（NTFS 不区分大小写）
        var plan = fixture.PlanFor(source, source.ToUpperInvariant());

        Assert.False(plan.CanExecute);
        Assert.Equal(FileMoveBlockReason.TargetIsSource, plan.BlockReason);
    }

    /// <summary>Test 9：目标路径用 <c>..</c> 逃出音频库 ⇒ 拒绝。</summary>
    [Fact]
    public async Task Move_IsRejected_WhenTheTargetEscapesTheLibraryWithDotDot()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var escaping = Path.Combine(fixture.Directory.Root, "..", "..", "v16-escaped", "kick.wav");
        var plan = fixture.PlanFor(source, escaping);

        Assert.False(plan.CanExecute);
        Assert.Equal(FileMoveBlockReason.TargetNotInAnyLibrary, plan.BlockReason);

        // 规范化之后的路径确实落在库外面（证明 ".." 被解析掉了，不是带着它去比较的）
        Assert.False(PathHelper.IsSameOrDescendantOf(plan.TargetPath, fixture.Directory.Root));
    }

    /// <summary>
    /// Test 10：跨卷 ⇒ 拒绝，而且必须是需求 §七 那一句原文。
    /// </summary>
    [Fact]
    public async Task Move_IsRejected_AcrossVolumes_WithTheDocumentedMessage()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var plan = fixture.PlanFor(source, OtherVolumePath(source));

        Assert.False(plan.CanExecute);
        Assert.Equal(FileMoveBlockReason.CrossVolume, plan.BlockReason);
        Assert.Equal("当前版本不支持跨磁盘移动。", plan.BlockMessage);
        Assert.Equal(FileMoveMessages.CrossVolume, plan.BlockMessage);

        var result = await fixture.Move.ExecuteAsync(plan);
        Assert.Equal(FileMoveOutcomeKind.Rejected, result.Outcome);
        Assert.True(File.Exists(source));
    }

    // ================================================================
    // Test 11–14：源文件的各种拒绝
    // ================================================================

    /// <summary>Test 11：数据库里没有这个源文件的记录 ⇒ 拒绝。</summary>
    [Fact]
    public async Task Move_IsRejected_WhenTheSourceHasNoRecord()
    {
        using var fixture = new FileMoveFixture();
        fixture.CreateAudio("A/kick.wav", fill: 7);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        // 扫描之后才出现的新文件：磁盘上有，数据库里没有
        var ghost = fixture.CreateAudio("A/ghost.wav", fill: 9);
        var target = fixture.Directory.Combine(@"B\ghost.wav");

        var plan = fixture.PlanFor(ghost, target);

        Assert.False(plan.CanExecute);
        Assert.Equal(FileMoveBlockReason.SourceNotInDatabase, plan.BlockReason);

        var result = await fixture.Move.ExecuteAsync(plan);
        Assert.Equal(FileMoveOutcomeKind.Rejected, result.Outcome);
        Assert.True(File.Exists(ghost));
    }

    /// <summary>Test 12：源记录不是 ACTIVE ⇒ 拒绝。</summary>
    [Fact]
    public async Task Move_IsRejected_WhenTheSourceRecordIsNotActive()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var record = fixture.RecordOf(source)!;
        fixture.Db.UpdateFileStatus(record.Id, FileStatuses.Missing);

        var plan = fixture.PlanFor(source, target);

        Assert.False(plan.CanExecute);
        Assert.Equal(FileMoveBlockReason.SourceNotActive, plan.BlockReason);
        Assert.Contains(FileStatuses.Missing, plan.BlockMessage!, StringComparison.Ordinal);

        var result = await fixture.Move.ExecuteAsync(plan);
        Assert.Equal(FileMoveOutcomeKind.Rejected, result.Outcome);
        Assert.True(File.Exists(source));
    }

    /// <summary>Test 13：源文件在磁盘上不存在 ⇒ 拒绝。</summary>
    [Fact]
    public async Task Move_IsRejected_WhenTheSourceIsMissingOnDisk()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        File.Delete(source);

        var plan = fixture.PlanFor(source, target);

        Assert.False(plan.CanExecute);
        Assert.Equal(FileMoveBlockReason.SourceMissingOnDisk, plan.BlockReason);
    }

    /// <summary>
    /// Test 14：源文件的大小 / 修改时间和数据库对不上 ⇒ 拒绝，
    /// 而且必须是需求 §五 那一句原文 —— 不许猜、不许自动刷新后继续。
    /// </summary>
    [Fact]
    public async Task Move_IsRejected_WhenTheSourceChangedOnDisk()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", sizeInBytes: 512, fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        // 扫描之后文件在磁盘上被改了（大小和修改时间都变了）
        fixture.Directory.CreateFile(@"A/kick.wav", 4096, fill: 7);

        var plan = fixture.PlanFor(source, target);

        Assert.False(plan.CanExecute);
        Assert.Equal(FileMoveBlockReason.SourceChanged, plan.BlockReason);
        Assert.Equal("源文件在操作前已经发生变化，请重新扫描后再处理。", plan.BlockMessage);
        Assert.Equal(FileMoveMessages.SourceChanged, plan.BlockMessage);

        var result = await fixture.Move.ExecuteAsync(plan);
        Assert.Equal(FileMoveOutcomeKind.Rejected, result.Outcome);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        Assert.Equal(0, fixture.CountOperations());
    }

    // ================================================================
    // Test 15–16：三种失败顺序
    // ================================================================

    /// <summary>
    /// Test 15（失败顺序 A）：文件系统移动失败 ⇒ 数据库一个字节都不写。
    /// </summary>
    [Fact]
    public async Task Move_WhenTheFileSystemMoveFails_WritesNothingToTheDatabase()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var mover = new FailingFileMover();
        var service = new FileMoveService(fixture.Db, mover, fixture.Gate);

        var result = await service.ExecuteAsync(fixture.PlanFor(source, target));

        Assert.Equal(1, mover.Calls);
        Assert.Equal(FileMoveOutcomeKind.Failed, result.Outcome);

        // 磁盘没变、数据库也没变
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(source));
        Assert.Null(fixture.RecordOf(target));
        Assert.Equal(0, fixture.CountOperations());
        Assert.Equal(1, fixture.CountFiles());
    }

    /// <summary>
    /// Test 15（失败顺序 B）：搬运实现【谎报成功】，磁盘上其实什么都没发生。
    ///
    /// 这是最危险的一种谎。如果代码只信返回值，就会把数据库改成一个
    /// 与磁盘完全不符的状态（旧记录 MISSING、新记录 ACTIVE，而文件还在老地方）。
    /// 所以判据必须是后置条件：源不在了吗？目标在了吗？
    /// </summary>
    [Fact]
    public async Task Move_WhenTheMoverLiesAboutSuccess_TrustsTheDiskAndWritesNothing()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var mover = new LyingFileMover();
        var service = new FileMoveService(fixture.Db, mover, fixture.Gate);

        var result = await service.ExecuteAsync(fixture.PlanFor(source, target));

        Assert.Equal(1, mover.Calls);
        Assert.Equal(FileMoveOutcomeKind.Failed, result.Outcome);
        Assert.Contains("结果与预期不符", result.Message, StringComparison.Ordinal);

        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(source));
        Assert.Null(fixture.RecordOf(target));
        Assert.Equal(0, fixture.CountOperations());
    }

    /// <summary>
    /// Test 16（失败顺序 C）：文件已经搬过去了，但数据库同步失败。
    ///
    /// 必须做到三件事，一件都不能少：
    ///   1. 【保留事实】：文件留在新位置，绝不反向搬回去；
    ///   2. 如实报告「文件系统与数据库暂时不一致」；
    ///   3. 【不写成功的 MOVE_FILE】。
    /// </summary>
    [Fact]
    public async Task Move_WhenTheDatabaseSyncFails_KeepsTheFileAndReportsInconsistency()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var hashBefore = fixture.RecordOf(source)!.FileHash;
        var plan = fixture.PlanFor(source, target);
        Assert.True(plan.CanExecute);

        // 制造一个「数据库写不进去」的状态：把操作日志表改名。
        // 前三步（读记录、校验、移动文件）都不碰这张表，所以会一路走到第③步才失败。
        fixture.Execute("ALTER TABLE Operations RENAME TO Operations_hidden;");

        var result = await fixture.Move.ExecuteAsync(plan);

        Assert.Equal(FileMoveOutcomeKind.MovedButNotSynced, result.Outcome);
        Assert.True(result.FileWasMoved);
        Assert.False(result.Succeeded);
        Assert.Contains("暂时不一致", result.Message, StringComparison.Ordinal);

        // ① 保留事实：文件在新位置，【没有】被搬回去
        Assert.True(File.Exists(target), "文件已经在磁盘上搬过去了，不许反向搬回来。");
        Assert.False(File.Exists(source));

        // ② 前面两步已经写进去了：旧记录 MISSING、新记录 ACTIVE 且 Hash 没丢
        Assert.Equal(FileStatuses.Missing, fixture.StatusOf(source));
        var newRecord = fixture.RecordOf(target);
        Assert.NotNull(newRecord);
        Assert.Equal(FileStatuses.Active, newRecord!.Status);
        Assert.Equal(hashBefore, newRecord.FileHash);

        // ③ 【没有】写成功的 MOVE_FILE
        Assert.Equal(0, fixture.ExecuteScalar("SELECT COUNT(*) FROM Operations_hidden;"));

        // 而且给出了「该扫哪两个目录」的指引
        Assert.Equal(2, result.SuggestedScanRoots.Count);
    }

    /// <summary>
    /// Test 16（续）：搬运实现直接抛异常时，服务仍然守住「不抛异常」的承诺。
    /// </summary>
    [Fact]
    public async Task Move_WhenTheMoverThrows_StillReturnsAResultInsteadOfThrowing()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var service = new FileMoveService(fixture.Db, new ThrowingFileMover(), fixture.Gate);
        var result = await service.ExecuteAsync(fixture.PlanFor(source, target));

        Assert.Equal(FileMoveOutcomeKind.Failed, result.Outcome);
        Assert.True(File.Exists(source));
        Assert.Equal(0, fixture.CountOperations());
    }

    // ================================================================
    // Test 17：移动之后的「最小范围」局部扫描
    // ================================================================

    /// <summary>
    /// Test 17：移动之后对【两个父目录】做一次局部扫描 ——
    /// Hash 不能丢，而且不能凭空多出一条重复记录。
    ///
    /// 这一条守的是需求 §十四：「局部扫描必须保留已有的 Hash/Metadata」。
    /// 如果移动写库时的大小 / 修改时间和磁盘差一点点，扫描就会认为「这个文件变了」，
    /// 于是走 <c>UpdateChanged</c> 把 FileHash 清成 NULL —— 一次搬家就把
    /// 这个文件的内容指纹弄丢了，而且不会有任何报错。
    /// </summary>
    [Fact]
    public async Task Move_ThenLocalScan_KeepsTheHashAndCreatesNoDuplicateRow()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", sizeInBytes: 768, fill: 7);
        var targetDirectory = fixture.Directory.CreateSubdirectory("B");
        var target = Path.Combine(targetDirectory, "kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var hashBefore = fixture.RecordOf(source)!.FileHash;
        Assert.NotNull(hashBefore);

        var moveResult = await fixture.MoveAsync(source, target);
        Assert.True(moveResult.Succeeded);

        // 移动之后这两个目录就是需要确认的最小范围
        Assert.Equal(
            new[] { fixture.Directory.CreateSubdirectory("A"), targetDirectory },
            moveResult.SuggestedScanRoots);

        Assert.Equal(2, fixture.CountFiles());

        var scan = await fixture.ScanRootsAsync(moveResult.SuggestedScanRoots);

        Assert.True(scan.IsLocalScan);
        Assert.True(scan.MissingCheckPerformed);
        Assert.Equal(0, scan.ErrorCount);

        // ⭐ 记录条数没有变成 3（扫描没有为同一个文件再造一条）
        Assert.Equal(2, fixture.CountFiles());

        // ⭐ Hash 一个都没丢
        Assert.Equal(hashBefore, fixture.RecordOf(target)!.FileHash);
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(target));
        Assert.Equal(FileStatuses.Missing, fixture.StatusOf(source));
    }

    /// <summary>
    /// Test 17（续）：同一个目录内的改名，两个父目录是同一个 ⇒ 只返回一个扫描起点。
    /// </summary>
    [Fact]
    public async Task Move_WithinTheSameDirectory_SuggestsOnlyOneScanRoot()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"A\kick-renamed.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var result = await fixture.MoveAsync(source, target);

        Assert.True(result.Succeeded);
        Assert.Single(result.SuggestedScanRoots);
        Assert.Equal(fixture.Directory.CreateSubdirectory("A"), result.SuggestedScanRoots[0]);

        var scan = await fixture.ScanRootsAsync(result.SuggestedScanRoots);

        Assert.True(scan.IsLocalScan);
        Assert.Equal(2, fixture.CountFiles());
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(target));
    }

    // ================================================================
    // Test 18：操作闸门（Core 层的互斥保护）
    // ================================================================

    /// <summary>
    /// Test 18：有文件操作在跑的时候，扫描【根本不会开始】，
    /// 而且磁盘和数据库都不会被改动。
    ///
    /// 这一条必须在 Core 层成立 —— 不能只靠界面把按钮灰掉。
    /// </summary>
    [Fact]
    public async Task Scan_DoesNotStart_WhileAFileOperationHoldsTheGate()
    {
        using var fixture = new FileMoveFixture();
        fixture.CreateAudio("A/kick.wav", fill: 7);

        using var lease = fixture.Gate.TryEnter(OperationGate.ScopeFileMove);
        Assert.NotNull(lease);
        Assert.True(fixture.Gate.IsBusy);
        Assert.Equal(OperationGate.ScopeFileMove, fixture.Gate.CurrentOperation);

        var result = await fixture.ScanAsync();

        Assert.Equal(JobStatus.Failed, result.Status);
        Assert.Contains("另一个文件操作正在进行中", result.Errors[0].Message, StringComparison.Ordinal);
        Assert.Contains(OperationGate.ScopeFileMove, result.Errors[0].Message, StringComparison.Ordinal);

        // 什么都没扫到：磁盘上的文件一条记录都没有
        Assert.Equal(0, fixture.CountFiles());
    }

    /// <summary>
    /// Test 18（续）：有扫描在跑的时候，移动会被【拒绝】，而且文件一步都不动。
    /// </summary>
    [Fact]
    public async Task Move_IsRejected_WhileAScanHoldsTheGate()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        using var lease = fixture.Gate.TryEnter(OperationGate.ScopeScan);

        var result = await fixture.MoveAsync(source, target);

        Assert.Equal(FileMoveOutcomeKind.Rejected, result.Outcome);
        Assert.Contains("另一个任务正在进行中", result.Message, StringComparison.Ordinal);
        Assert.Contains(OperationGate.ScopeScan, result.Message, StringComparison.Ordinal);

        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
        Assert.Equal(FileStatuses.Active, fixture.StatusOf(source));
        Assert.Equal(0, fixture.CountOperations());
    }

    /// <summary>Test 18（续）：任务跑完之后闸门必须被放掉，否则后面什么都做不了。</summary>
    [Fact]
    public async Task Gate_IsReleasedAfterAScanCompletes()
    {
        using var fixture = new FileMoveFixture();
        fixture.CreateAudio("A/kick.wav", fill: 7);

        await fixture.ScanAsync();

        Assert.False(fixture.Gate.IsBusy);
        Assert.Null(fixture.Gate.CurrentOperation);
    }

    /// <summary>Test 18（续）：闸门本身的行为 —— 拿不到就走，重复释放是安全的。</summary>
    [Fact]
    public void Gate_IsNonBlockingAndIdempotent()
    {
        var gate = new OperationGate();

        var first = gate.TryEnter(OperationGate.ScopeScan);
        Assert.NotNull(first);
        Assert.True(gate.IsBusy);

        // 第二个拿不到，而且【不会等】
        Assert.Null(gate.TryEnter(OperationGate.ScopeFileMove));
        Assert.Equal(OperationGate.ScopeScan, gate.CurrentOperation);

        first!.Dispose();

        Assert.False(gate.IsBusy);
        Assert.Null(gate.CurrentOperation);

        // 重复释放不许把计数顶到 2（那会让闸门永久失效，而且不报错）
        first.Dispose();

        var second = gate.TryEnter(OperationGate.ScopeFileMove);
        Assert.NotNull(second);
        Assert.True(gate.IsBusy);
        Assert.Null(gate.TryEnter(OperationGate.ScopeScan));
    }

    // ================================================================
    // Test 19：MOVE_FILE 不进撤销候选
    // ================================================================

    /// <summary>
    /// Test 19：移动写下的 MOVE_FILE 【不能】出现在「可撤销的清理」列表里。
    ///
    /// 撤销干的事是「把回收站里的 $R 搬回原路径」，而移动根本没进回收站。
    /// 混进去会让用户看到一条永远恢复不了的候选，还会以为是自己操作错了。
    /// </summary>
    [Fact]
    public async Task Move_DoesNotAppearAmongUndoableCleanups()
    {
        using var fixture = new FileMoveFixture();
        var source = fixture.CreateAudio("A/kick.wav", fill: 7);
        var target = fixture.Directory.Combine(@"B\kick.wav");

        await fixture.ScanAsync();
        await fixture.HashAsync();

        var result = await fixture.MoveAsync(source, target);
        Assert.True(result.Succeeded);

        var batchId = result.BatchId!;

        Assert.Equal(0, fixture.Db.CountUndoableRecycleOperations(batchId));

        var candidates = fixture.Db.GetUndoableRecycleBatches();

        Assert.DoesNotContain(candidates, candidate => candidate.BatchId == batchId);

        // 而且撤销候选的那条 SQL 只认回收站语义的两个类型
        Assert.DoesNotContain(OperationTypes.MoveFile, OperationTypes.AllRecycle);
    }

    // ================================================================
    // 辅助
    // ================================================================

    /// <summary>数一数有多少条记录的 FileHash 是 null（「丢 Hash」的可执行形式）。</summary>
    private static int CountNullHashes(FileMoveFixture fixture) =>
        fixture.ExecuteScalar("SELECT COUNT(*) FROM Files WHERE FileHash IS NULL;");

    /// <summary>
    /// 造一个「一定在另一个卷上」的目标路径。
    ///
    /// 不依赖这台机器上真的存在哪个盘：只要求盘符字母和源不一样。
    /// 计划阶段是纯路径判断，不会去碰磁盘，所以就算那个盘不存在也没关系。
    /// </summary>
    private static string OtherVolumePath(string sourcePath)
    {
        var root = Path.GetPathRoot(sourcePath)!;
        var letter = char.ToUpperInvariant(root[0]);
        var other = letter == 'Q' ? 'R' : 'Q';

        return $@"{other}:\v16-cross-volume-test\kick.wav";
    }
}

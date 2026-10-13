using System.IO;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Query;
using WENSoundCleaner.Core.Snapshot;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 阶段 6：音频库状态快照 + 启动变动检测。
///
/// ============================================================
/// 【这套测试守的是什么】
/// ============================================================
/// 变动检测只有一条真正危险的失败方式：**把「读不到」当成「没有了」**。
/// 用户拔掉一块移动硬盘、或者某个目录突然没权限 ——
/// 如果程序把这种情况报成「你的音效库被删了」，那是灾难性的误导。
///
/// 所以下面有两类测试格外重要（都标了 ⭐⭐）：
///   · 探测器：库根不可达 ⇒ 必须是 <c>Unconfirmed</c>，而且**消失清单必须为空**；
///   · 拍快照：库根不可达 ⇒ 必须存 <c>null</c>（没有基线），而**不是空列表**
///     （空列表的含义是「这个库现在确实是空的」，那会污染下一次比较）。
/// </summary>
public sealed class LibraryChangeDetectionTests
{
    // ============================================================
    // 探测器
    // ============================================================

    [Fact]
    public void Detect_WithoutSnapshot_ReportsNothing()
    {
        var report = new LibraryChangeDetector().Detect(null, [Library(1, "H:\\1")]);

        Assert.False(report.HasSnapshot);
        Assert.False(report.HasAnythingToReport);
        Assert.Empty(report.Summary);
    }

    [Fact]
    public void Detect_UnchangedTopLevel_ReportsUnchanged()
    {
        var snapshot = SnapshotOf(("H:\\1", ["a", "b"]));

        var report = new LibraryChangeDetector(_ => Available("a", "b"))
            .Detect(snapshot, [Library(1, "H:\\1")]);

        Assert.Equal(1, report.UnchangedCount);
        Assert.Equal(0, report.ChangedCount);
        Assert.False(report.HasAnythingToReport);
        Assert.Empty(report.Summary);
    }

    [Fact]
    public void Detect_AddedTopLevelEntry_IsReported()
    {
        var snapshot = SnapshotOf(("H:\\1", ["a", "b"]));

        var report = new LibraryChangeDetector(_ => Available("a", "b", "新素材包"))
            .Detect(snapshot, [Library(1, "H:\\1")]);

        var change = Assert.Single(report.Changes);
        Assert.Equal(LibraryChangeState.Changed, change.State);
        Assert.Equal(["新素材包"], change.AddedEntries);
        Assert.Empty(change.RemovedEntries);
        Assert.Contains("新增 1 项", report.Summary, StringComparison.Ordinal);
        Assert.Contains("新素材包", report.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Detect_RemovedTopLevelEntry_IsReported()
    {
        var snapshot = SnapshotOf(("H:\\1", ["a", "b"]));

        var report = new LibraryChangeDetector(_ => Available("a"))
            .Detect(snapshot, [Library(1, "H:\\1")]);

        var change = Assert.Single(report.Changes);
        Assert.Equal(LibraryChangeState.Changed, change.State);
        Assert.Empty(change.AddedEntries);
        Assert.Equal(["b"], change.RemovedEntries);
    }

    /// <summary>
    /// ⭐⭐ 最重要的一条：库根读不到时，必须是「无法确认」，
    /// 而且**绝不允许**把上一次记住的顶层条目报成「全部消失」。
    /// </summary>
    [Fact]
    public void Detect_UnreachableRoot_IsUnconfirmed_AndNeverReportsRemoval()
    {
        var snapshot = SnapshotOf(("H:\\1", ["a", "b"]));

        var report = new LibraryChangeDetector(
                _ => new TopLevelProbeResult(false, [], "目录不存在或暂时不可访问（可能是外置硬盘未连接）。"))
            .Detect(snapshot, [Library(1, "H:\\1")]);

        var change = Assert.Single(report.Changes);
        Assert.Equal(LibraryChangeState.Unconfirmed, change.State);
        Assert.Empty(change.AddedEntries);

        // ⭐ 这一条是这套测试的核心：不许出现「消失」。
        Assert.Empty(change.RemovedEntries);
        Assert.Contains("无法确认", report.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Detect_LibraryMissingFromSnapshot_IsNotRecorded()
    {
        var snapshot = SnapshotOf(("H:\\1", ["a"]));

        var report = new LibraryChangeDetector(_ => Available("a"))
            .Detect(snapshot, [Library(1, "H:\\1"), Library(2, "H:\\新库")]);

        Assert.Equal(1, report.NotRecordedCount);
        Assert.Contains("还没有确认过", report.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Detect_SnapshotEntryWithoutBaseline_IsUnconfirmed()
    {
        // 上次保存时该库就不可访问 ⇒ TopLevelEntries 是 null（没有基线）。
        var snapshot = new StateSnapshot
        {
            Libraries =
            [
                new LibraryStateSnapshot
                {
                    LibraryId = 1,
                    Name = "H:\\1",
                    RootPath = "H:\\1",
                    TopLevelEntries = null,
                },
            ],
        };

        var report = new LibraryChangeDetector(_ => Available("a"))
            .Detect(snapshot, [Library(1, "H:\\1")]);

        var change = Assert.Single(report.Changes);
        Assert.Equal(LibraryChangeState.Unconfirmed, change.State);
        Assert.Empty(change.RemovedEntries);
    }

    [Fact]
    public void Detect_TopLevelComparison_IsCaseInsensitive()
    {
        var snapshot = SnapshotOf(("H:\\1", ["Ambience"]));

        var report = new LibraryChangeDetector(_ => Available("ambience"))
            .Detect(snapshot, [Library(1, "H:\\1")]);

        Assert.Equal(1, report.UnchangedCount);
    }

    // ============================================================
    // 快照存取
    // ============================================================

    [Fact]
    public void Store_RoundTripsAllFields()
    {
        using var temp = new TempDirectory();
        var store = new LibraryStateStore(temp.Combine(@"Snapshot\latest.snapshot.json"));

        var original = new StateSnapshot
        {
            GeneratedAt = new DateTime(2026, 10, 12, 21, 30, 0),
            Reason = LibraryStateCapture.ReasonScanCompleted,
            Libraries =
            [
                new LibraryStateSnapshot
                {
                    LibraryId = 7,
                    Name = "SFX",
                    RootPath = @"H:\SFX",
                    ActiveFileCount = 123,
                    TotalBytes = 456_789,
                    TopLevelEntries = ["爆炸", "环境"],
                    ConfirmedAt = new DateTime(2026, 10, 12, 21, 30, 0),
                },
            ],
        };

        Assert.True(store.TrySave(original));

        var loaded = store.TryRead();

        Assert.NotNull(loaded);
        Assert.Equal(StateSnapshot.CurrentFormatVersion, loaded.FormatVersion);
        Assert.Equal(LibraryStateCapture.ReasonScanCompleted, loaded.Reason);

        var entry = Assert.Single(loaded.Libraries);
        Assert.Equal(7, entry.LibraryId);
        Assert.Equal("SFX", entry.Name);
        Assert.Equal(@"H:\SFX", entry.RootPath);
        Assert.Equal(123, entry.ActiveFileCount);
        Assert.Equal(456_789, entry.TotalBytes);
        Assert.Equal(["爆炸", "环境"], entry.TopLevelEntries);
    }

    [Fact]
    public void Store_MissingFile_ReturnsNull()
    {
        using var temp = new TempDirectory();
        var store = new LibraryStateStore(temp.Combine(@"Snapshot\latest.snapshot.json"));

        Assert.Null(store.TryRead());
    }

    [Fact]
    public void Store_CorruptJson_ReturnsNullInsteadOfThrowing()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine(@"Snapshot\latest.snapshot.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ 这不是合法 JSON");

        var store = new LibraryStateStore(path);

        Assert.Null(store.TryRead());
    }

    [Fact]
    public void Store_UnknownFormatVersion_ReturnsNull()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine(@"Snapshot\latest.snapshot.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{ "FormatVersion": 99, "Libraries": [] }""");

        var store = new LibraryStateStore(path);

        Assert.Null(store.TryRead());
    }

    [Fact]
    public void Store_SaveToUnwritablePath_ReturnsFalseWithoutThrowing()
    {
        // 用一个【文件】当目录名 ⇒ 建目录必然失败。
        using var temp = new TempDirectory();
        var blocker = temp.CreateFile("blocker");
        var store = new LibraryStateStore(Path.Combine(blocker, "sub", "latest.snapshot.json"));

        Assert.False(store.TrySave(new StateSnapshot()));
    }

    // ============================================================
    // 拍快照
    // ============================================================

    /// <summary>
    /// ⭐⭐ 库根不可达时，必须记 <c>null</c>（没有基线），
    /// 而**不是**空列表 —— 空列表会被下一次启动解读成「整个库被清空了」。
    /// </summary>
    [Fact]
    public void Capture_UnreachableRoot_StoresNullBaseline_NotEmptyList()
    {
        var snapshot = LibraryStateCapture.Capture(
            [Library(1, "H:\\离线库")],
            _ => null,
            LibraryStateCapture.ReasonScanCompleted,
            _ => new TopLevelProbeResult(false, [], "目录不存在或暂时不可访问。"),
            new DateTime(2026, 10, 12, 22, 0, 0));

        var entry = Assert.Single(snapshot.Libraries);

        Assert.Null(entry.TopLevelEntries);
        Assert.Equal(new DateTime(2026, 10, 12, 22, 0, 0), entry.ConfirmedAt);
    }

    [Fact]
    public void Capture_AvailableRoot_StoresSortedEntries()
    {
        var snapshot = LibraryStateCapture.Capture(
            [Library(1, "H:\\1")],
            _ => null,
            LibraryStateCapture.ReasonScanCompleted,
            _ => Available("zeta", "alpha", "middle"),
            new DateTime(2026, 10, 12, 22, 0, 0));

        var entry = Assert.Single(snapshot.Libraries);

        Assert.Equal(["alpha", "middle", "zeta"], entry.TopLevelEntries);
    }

    [Fact]
    public void Capture_CarriesLibrarySummaryStats()
    {
        var summary = new LibrarySummary
        {
            LibraryId = 1,
            TotalCount = 10,
            ActiveCount = 8,
            TotalSize = 4_096,
        };

        var snapshot = LibraryStateCapture.Capture(
            [Library(1, "H:\\1")],
            id => id == 1 ? summary : null,
            LibraryStateCapture.ReasonExit,
            _ => Available("a"),
            new DateTime(2026, 10, 12, 22, 0, 0));

        var entry = Assert.Single(snapshot.Libraries);

        Assert.Equal(8, entry.ActiveFileCount);
        Assert.Equal(4_096, entry.TotalBytes);
        Assert.Equal(LibraryStateCapture.ReasonExit, snapshot.Reason);
    }

    // ============================================================
    // 顶层探测（真实文件系统）
    // ============================================================

    [Fact]
    public void Probe_RealDirectory_ListsTopLevelEntriesSorted()
    {
        using var temp = new TempDirectory();
        temp.CreateSubdirectory("zeta");
        temp.CreateSubdirectory("alpha");
        temp.CreateFile("middle.wav", 16);

        var probed = TopLevelProbe.Probe(temp.Root);

        Assert.True(probed.Available);
        Assert.Equal(["alpha", "middle.wav", "zeta"], probed.Entries);
    }

    /// <summary>
    /// ⭐ 空目录必须被当成「可用、只是没有条目」，
    /// 而不是「读不到」—— 这两者含义完全相反。
    /// </summary>
    [Fact]
    public void Probe_EmptyDirectory_IsAvailableWithNoEntries()
    {
        using var temp = new TempDirectory();

        var probed = TopLevelProbe.Probe(temp.Root);

        Assert.True(probed.Available);
        Assert.Empty(probed.Entries);
        Assert.Null(probed.Error);
    }

    [Fact]
    public void Probe_MissingDirectory_IsUnavailable()
    {
        using var temp = new TempDirectory();

        var probed = TopLevelProbe.Probe(temp.Combine("从来没有这个目录"));

        Assert.False(probed.Available);
        Assert.NotNull(probed.Error);
    }

    // ============================================================
    // 辅助
    // ============================================================

    private static TopLevelProbeResult Available(params string[] entries) =>
        new(true, entries, null);

    private static LibraryModel Library(long id, string rootPath) => new()
    {
        Id = id,
        Name = rootPath,
        RootPath = rootPath,
    };

    private static StateSnapshot SnapshotOf(params (string RootPath, string[] Entries)[] libraries)
    {
        var snapshot = new StateSnapshot
        {
            GeneratedAt = new DateTime(2026, 10, 12, 20, 0, 0),
            Reason = LibraryStateCapture.ReasonScanCompleted,
        };

        for (var index = 0; index < libraries.Length; index++)
        {
            var (rootPath, entries) = libraries[index];

            snapshot.Libraries.Add(new LibraryStateSnapshot
            {
                LibraryId = index + 1,
                Name = rootPath,
                RootPath = rootPath,
                TopLevelEntries = [.. entries],
                ConfirmedAt = snapshot.GeneratedAt,
            });
        }

        return snapshot;
    }
}

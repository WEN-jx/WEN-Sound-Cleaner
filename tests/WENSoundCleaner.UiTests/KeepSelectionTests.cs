using WENSoundCleaner.App.ViewModels;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 「保留」选择表本身的测试。纯内存，不碰数据库、不碰磁盘。
///
/// 这一层只关心一件事：<b>一个组最多只能有一个保留</b>。
/// 界面（单选框）和视图模型都依赖这条不变式。
/// </summary>
public sealed class KeepSelectionTests
{
    private const string GroupA = "aaaa00000000000000000000000000000000000000000000000000000000000001";
    private const string GroupB = "bbbb00000000000000000000000000000000000000000000000000000000000002";

    [Fact]
    public void StartsEmpty()
    {
        var selection = new KeepSelection();

        Assert.Equal(0, selection.Count);
        Assert.True(selection.IsEmpty);
        Assert.Null(selection.GetKeptFileId(GroupA));
        Assert.False(selection.HasSelection(GroupA));
    }

    [Fact]
    public void Keep_RecordsTheFile()
    {
        var selection = new KeepSelection();

        Assert.True(selection.Keep(GroupA, 42));

        Assert.Equal(1, selection.Count);
        Assert.Equal(42, selection.GetKeptFileId(GroupA));
        Assert.True(selection.IsKept(GroupA, 42));
        Assert.True(selection.HasSelection(GroupA));
    }

    /// <summary>同一个组里再选一个，前一个必须被顶掉 —— 这是「最多一个」的核心。</summary>
    [Fact]
    public void Keep_ReplacesThePreviousFileInTheSameGroup()
    {
        var selection = new KeepSelection();

        selection.Keep(GroupA, 42);
        selection.Keep(GroupA, 99);

        Assert.Equal(1, selection.Count);
        Assert.Equal(99, selection.GetKeptFileId(GroupA));

        // 旧的那一份不再被认为是保留
        Assert.False(selection.IsKept(GroupA, 42));
        Assert.True(selection.IsKept(GroupA, 99));
    }

    /// <summary>重复选择同一份不算变化，界面可以据此少刷新一次。</summary>
    [Fact]
    public void Keep_OnTheSameFileReportsNoChange()
    {
        var selection = new KeepSelection();

        Assert.True(selection.Keep(GroupA, 42));
        Assert.False(selection.Keep(GroupA, 42));

        Assert.Equal(1, selection.Count);
    }

    /// <summary>不同组之间互不影响。</summary>
    [Fact]
    public void Keep_TracksEachGroupIndependently()
    {
        var selection = new KeepSelection();

        selection.Keep(GroupA, 42);
        selection.Keep(GroupB, 77);

        Assert.Equal(2, selection.Count);
        Assert.Equal(42, selection.GetKeptFileId(GroupA));
        Assert.Equal(77, selection.GetKeptFileId(GroupB));

        // 同一组的另一个文件仍然是未选择
        Assert.False(selection.IsKept(GroupA, 77));
        Assert.False(selection.IsKept(GroupB, 42));
    }

    [Fact]
    public void Clear_RemovesOnlyThatGroup()
    {
        var selection = new KeepSelection();

        selection.Keep(GroupA, 42);
        selection.Keep(GroupB, 77);

        Assert.True(selection.Clear(GroupA));

        Assert.Equal(1, selection.Count);
        Assert.Null(selection.GetKeptFileId(GroupA));
        Assert.Equal(77, selection.GetKeptFileId(GroupB));

        // 再清一次没有变化
        Assert.False(selection.Clear(GroupA));
    }

    [Fact]
    public void ClearAll_RemovesEverything()
    {
        var selection = new KeepSelection();

        selection.Keep(GroupA, 42);
        selection.Keep(GroupB, 77);

        Assert.True(selection.ClearAll());

        Assert.Equal(0, selection.Count);
        Assert.True(selection.IsEmpty);
        Assert.Null(selection.GetKeptFileId(GroupA));
        Assert.Null(selection.GetKeptFileId(GroupB));

        Assert.False(selection.ClearAll());
    }

    /// <summary>快照是只读副本：改它不会影响选择表。</summary>
    [Fact]
    public void Snapshot_IsAnIndependentCopy()
    {
        var selection = new KeepSelection();
        selection.Keep(GroupA, 42);

        var snapshot = selection.Snapshot;

        selection.Keep(GroupB, 77);

        Assert.Single(snapshot);
        Assert.Equal(2, selection.Count);
    }

    [Fact]
    public void EmptyGroupKey_IsRejected()
    {
        var selection = new KeepSelection();

        Assert.Throws<ArgumentException>(() => selection.Keep("   ", 1));
        Assert.Throws<ArgumentException>(() => selection.GetKeptFileId(string.Empty));
        Assert.Throws<ArgumentException>(() => selection.Clear(string.Empty));
    }
}

using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Core.Libraries;

/// <summary>音频库路径冲突的类型。</summary>
public enum LibraryConflictKind
{
    /// <summary>没有冲突。</summary>
    None = 0,

    /// <summary>这个文件夹已经是一个音频库了。</summary>
    Duplicate,

    /// <summary>新路径位于已有音频库的内部（已有的是父目录）。</summary>
    NewIsInsideExisting,

    /// <summary>已有音频库位于新路径的内部（新的是父目录）。</summary>
    ExistingIsInsideNew,
}

/// <summary>一次路径冲突检查的结果。</summary>
/// <param name="Kind">冲突类型。</param>
/// <param name="ExistingLibrary">与之冲突的已有音频库。</param>
public sealed record LibraryConflict(LibraryConflictKind Kind, LibraryModel ExistingLibrary);

/// <summary>
/// 添加音频库时发生路径冲突（重复或嵌套）时抛出。
/// </summary>
public sealed class LibraryConflictException : InvalidOperationException
{
    public LibraryConflictException(LibraryConflict conflict, string message)
        : base(message)
    {
        Conflict = conflict;
    }

    /// <summary>冲突详情。</summary>
    public LibraryConflict Conflict { get; }
}

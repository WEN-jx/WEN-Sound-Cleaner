namespace WENSoundCleaner.Core.Database;

/// <summary>
/// 文件状态的合法取值。这些字符串与数据库 Files.Status 字段的 CHECK 约束一一对应，
/// 不能随意改动，改动时必须同步修改 <see cref="DatabaseSchema"/>。
/// </summary>
public static class FileStatuses
{
    /// <summary>正常。文件存在，并且已经被成功分析。</summary>
    public const string Active = "ACTIVE";

    /// <summary>丢失。数据库中有记录，但磁盘上已经找不到该文件。</summary>
    public const string Missing = "MISSING";

    /// <summary>无法读取。文件存在，但格式不支持或已损坏，无法解析。</summary>
    public const string Unreadable = "UNREADABLE";

    /// <summary>已删除。文件被清理操作处理过。</summary>
    public const string Deleted = "DELETED";

    /// <summary>全部合法状态。</summary>
    public static IReadOnlyList<string> All { get; } = [Active, Missing, Unreadable, Deleted];
}

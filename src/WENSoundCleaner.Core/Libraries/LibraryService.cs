using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Core.Libraries;

/// <summary>
/// 音频库管理服务。
///
/// 负责音频库的添加、查询、移除，以及在添加前检查路径冲突。
///
/// 【重叠音频库策略：禁止嵌套】
/// 如果已经有 E:\SFX 这个音频库，就不允许再添加 E:\SFX\Guns；
/// 反过来，如果已经有 E:\SFX\Guns，也不允许再添加 E:\SFX。
///
/// 原因：同一个文件如果在两个音频库里各存一条记录，它们的内容 Hash 必然相同，
/// 到 Stage 5 查重时会被当成「重复文件」，但那其实是同一个物理文件，属于误报。
/// 从源头禁止嵌套，可以彻底避免这个问题。
/// </summary>
public sealed class LibraryService : ILibraryService
{
    private readonly DatabaseService _database;

    public LibraryService(DatabaseService database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <summary>查询全部已添加的音频库。</summary>
    public IReadOnlyList<LibraryModel> GetLibraries() => _database.GetLibraries();

    /// <summary>按 Id 查询音频库，不存在返回 null。</summary>
    public LibraryModel? GetLibraryById(long id) => _database.GetLibraryById(id);

    /// <summary>
    /// 检查一个路径能否作为新的音频库。
    /// 返回与之冲突的已有音频库；没有冲突时返回 null。
    /// </summary>
    public LibraryConflict? FindConflict(string rootPath)
    {
        var normalized = PathHelper.Normalize(rootPath);

        foreach (var existing in _database.GetLibraries())
        {
            var existingNormalized = PathHelper.Normalize(existing.RootPath);

            if (string.Equals(normalized, existingNormalized, StringComparison.OrdinalIgnoreCase))
            {
                return new LibraryConflict(LibraryConflictKind.Duplicate, existing);
            }

            if (PathHelper.IsSameOrDescendantOf(normalized, existingNormalized))
            {
                return new LibraryConflict(LibraryConflictKind.NewIsInsideExisting, existing);
            }

            if (PathHelper.IsSameOrDescendantOf(existingNormalized, normalized))
            {
                return new LibraryConflict(LibraryConflictKind.ExistingIsInsideNew, existing);
            }
        }

        return null;
    }

    /// <summary>判断这个路径是否已经是一个音频库。</summary>
    public bool Exists(string rootPath)
    {
        var conflict = FindConflict(rootPath);
        return conflict is not null && conflict.Kind == LibraryConflictKind.Duplicate;
    }

    /// <summary>
    /// 添加一个音频库。
    ///
    /// 保存到数据库里的是【规范化后的绝对路径】（去掉末尾多余分隔符）。
    /// 文件夹不存在、路径重复、与已有音频库嵌套时都会抛异常。
    /// </summary>
    /// <param name="name">显示名称。传空则用文件夹名。</param>
    /// <param name="rootPath">音频库根目录。</param>
    /// <returns>已写入数据库的音频库（含 Id 和规范化后的 RootPath）。</returns>
    public LibraryModel AddLibrary(string name, string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            throw new ArgumentException("音频库路径不能为空。", nameof(rootPath));
        }

        var normalized = PathHelper.Normalize(rootPath);

        if (!Directory.Exists(normalized))
        {
            throw new DirectoryNotFoundException($"文件夹不存在：{normalized}");
        }

        var conflict = FindConflict(normalized);
        if (conflict is not null)
        {
            throw new LibraryConflictException(conflict, BuildConflictMessage(conflict, normalized));
        }

        var displayName = string.IsNullOrWhiteSpace(name)
            ? Path.GetFileName(normalized)
            : name.Trim();

        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = normalized;
        }

        var library = new LibraryModel
        {
            Name = displayName,
            RootPath = normalized,
        };

        _database.AddLibrary(library);
        return library;
    }

    /// <summary>
    /// 移除一个音频库。
    ///
    /// 注意：本方法只删除【数据库里的记录】，包括该音频库下的文件记录（外键级联删除），
    /// 绝对不会删除、移动或修改磁盘上的任何音频文件。
    /// </summary>
    /// <returns>确实删除了返回 true；Id 不存在返回 false。</returns>
    public bool RemoveLibrary(long libraryId) => _database.DeleteLibrary(libraryId);

    private static string BuildConflictMessage(LibraryConflict conflict, string normalizedPath)
    {
        var existing = conflict.ExistingLibrary;

        return conflict.Kind switch
        {
            LibraryConflictKind.Duplicate =>
                $"这个文件夹已经是一个音频库了：\n{existing.RootPath}",

            LibraryConflictKind.NewIsInsideExisting =>
                $"这个文件夹位于已有音频库的内部，不能重复添加：\n" +
                $"新路径：{normalizedPath}\n" +
                $"已有音频库：{existing.RootPath}",

            LibraryConflictKind.ExistingIsInsideNew =>
                $"这个文件夹包含了已有的音频库，不能这样添加：\n" +
                $"新路径：{normalizedPath}\n" +
                $"其中已包含音频库：{existing.RootPath}\n" +
                $"请改为添加更具体的子文件夹。",

            _ => "音频库路径冲突。",
        };
    }
}

using WENSoundCleaner.Core.Models;

namespace WENSoundCleaner.Core.Libraries;

/// <summary>
/// 音频库管理服务。
///
/// 界面只认识这个接口，不直接碰数据库。
/// 以后换界面（甚至加一个命令行版本）只需要重新实现界面，这个接口不用动。
/// </summary>
public interface ILibraryService
{
    /// <summary>查询全部已添加的音频库。</summary>
    IReadOnlyList<LibraryModel> GetLibraries();

    /// <summary>按 Id 查询音频库，不存在返回 null。</summary>
    LibraryModel? GetLibraryById(long id);

    /// <summary>
    /// 检查一个路径能否作为新的音频库。
    /// 返回与之冲突的已有音频库；没有冲突时返回 null。
    /// </summary>
    LibraryConflict? FindConflict(string rootPath);

    /// <summary>判断这个路径是否已经是一个音频库。</summary>
    bool Exists(string rootPath);

    /// <summary>
    /// 添加一个音频库。文件夹不存在、路径重复、与已有音频库嵌套时都会抛异常。
    /// </summary>
    /// <param name="name">显示名称。传空则用文件夹名。</param>
    /// <param name="rootPath">音频库根目录。</param>
    LibraryModel AddLibrary(string name, string rootPath);

    /// <summary>
    /// 移除一个音频库（连同它下面的文件记录）。
    /// 只删数据库记录，绝对不动磁盘上的任何文件。
    /// </summary>
    bool RemoveLibrary(long libraryId);
}

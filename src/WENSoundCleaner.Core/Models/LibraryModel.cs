namespace WENSoundCleaner.Core.Models;

/// <summary>
/// 音频库。对应数据库中的 Libraries 表。
/// 一个音频库就是一个被用户选中的根文件夹。
/// </summary>
public sealed class LibraryModel
{
    /// <summary>主键。新增时由数据库生成，查询时回填。</summary>
    public long Id { get; set; }

    /// <summary>音频库名称（用户可读的显示名）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>音频库根目录的完整路径。</summary>
    public string RootPath { get; set; } = string.Empty;

    /// <summary>创建时间。</summary>
    public DateTime CreatedTime { get; set; }

    /// <summary>最后更新时间。</summary>
    public DateTime UpdatedTime { get; set; }
}

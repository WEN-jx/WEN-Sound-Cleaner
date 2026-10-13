using WENSoundCleaner.Core.Database;

namespace WENSoundCleaner.Core.Models;

/// <summary>
/// 音频文件记录。对应数据库中的 Files 表。
/// </summary>
public sealed class FileModel
{
    /// <summary>主键。新增时由数据库生成，查询时回填。</summary>
    public long Id { get; set; }

    /// <summary>所属音频库的主键，外键指向 Libraries.Id。</summary>
    public long LibraryId { get; set; }

    /// <summary>文件完整路径。</summary>
    public string FullPath { get; set; } = string.Empty;

    /// <summary>文件名（含扩展名）。</summary>
    public string Filename { get; set; } = string.Empty;

    /// <summary>扩展名，建议统一为小写并带点，例如 ".wav"。</summary>
    public string Extension { get; set; } = string.Empty;

    /// <summary>文件大小，单位字节。</summary>
    public long FileSize { get; set; }

    /// <summary>文件在磁盘上的修改时间。</summary>
    public DateTime ModifiedTime { get; set; }

    /// <summary>时长，单位秒。Stage 2 尚未接入音频解析，允许为 null。</summary>
    public double? Duration { get; set; }

    /// <summary>采样率，单位 Hz。Stage 2 尚未接入音频解析，允许为 null。</summary>
    public int? SampleRate { get; set; }

    /// <summary>位深。Stage 2 尚未接入音频解析，允许为 null。</summary>
    public int? BitDepth { get; set; }

    /// <summary>声道数。Stage 2 尚未接入音频解析，允许为 null。</summary>
    public int? Channels { get; set; }

    /// <summary>容器格式，例如 WAV / FLAC。允许为 null。</summary>
    public string? Format { get; set; }

    /// <summary>
    /// 比特率，单位 kbps。
    ///
    /// ⚠️ 这一列【本来就不存在】，是 Stage 9.1 才加的（结构版本 v1 → v2）。
    /// 原因是前面五列（时长 / 采样率 / 位深 / 声道 / 格式）当初建表时就预留了，
    /// 而比特率漏了 —— 偏偏它是界面「文件浏览」里要显示的一项。
    ///
    /// 语义上的注意点（MP3 尤其）：CBR 文件这是一个确定值；
    /// VBR 文件只能给「平均比特率」，算不出来时【保持 null】而不是猜一个数 ——
    /// 界面必须把 null 显示成「—」，绝不能伪造一个看起来很精确的数值。
    /// </summary>
    public int? Bitrate { get; set; }

    /// <summary>文件内容的 Hash。Stage 2 尚未计算，允许为 null。</summary>
    public string? FileHash { get; set; }

    /// <summary>
    /// 文件状态。取值见 <see cref="FileStatuses"/>，数据库层有 CHECK 约束保证合法。
    /// </summary>
    public string Status { get; set; } = FileStatuses.Active;

    /// <summary>本记录首次写入数据库的时间。</summary>
    public DateTime CreatedTime { get; set; }

    /// <summary>本记录最后更新时间。</summary>
    public DateTime UpdatedTime { get; set; }
}

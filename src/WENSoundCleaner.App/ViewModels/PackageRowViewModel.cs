using WENSoundCleaner.Core.Packages;

namespace WENSoundCleaner.App.ViewModels;

/// <summary>
/// A / B 两栏里的一行：一个音效包。
///
/// ============================================================
/// 【这个复选框勾的是「包」，不是「音频文件」】
/// ============================================================
/// <see cref="IsSelected"/> 的含义是「我打算删掉这个音效包文件夹」。
/// 它【不是】「我打算删掉这个包里某几个重复的 WAV」——
/// 那件事在本项目的界面上根本不存在入口。
///
/// 这一点从类型上就能看出来：这一行装的是一个 <see cref="SoundPackage"/>，
/// 里面没有「某一个文件」这样的东西。
/// </summary>
public sealed class PackageRowViewModel : ObservableObject
{
    private bool _isSelected;

    /// <param name="package">音效包。</param>
    public PackageRowViewModel(SoundPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        Package = package;
    }

    /// <summary>底层的包数据。</summary>
    public SoundPackage Package { get; }

    /// <summary>用户勾选了这个包（准备删除整个文件夹）。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>包名（只用于显示）。</summary>
    public string Name => Package.Name;

    /// <summary>包的完整路径。删除动作的唯一目标。</summary>
    public string FullPath => Package.FullPath;

    /// <summary>包内音频文件数。</summary>
    public int FileCount => Package.FileCount;

    /// <summary>包内音频文件总大小（字节）。</summary>
    public long TotalSize => Package.TotalSize;

    /// <summary>人类可读的大小。</summary>
    public string SizeText => ViewModels.SizeText.Format(TotalSize);

    /// <summary>包内属于重复组的音频文件数。</summary>
    public int DuplicateFileCount => Package.DuplicateFileCount;

    /// <summary>
    /// 「重复文件数」的显示文字。
    ///
    /// 需求 §4：重复音频只作为【选择依据】。所以这里说清楚它是什么 ——
    /// 一个包里有 0 个重复文件，说明删掉它省不下任何空间（用户多半不想删）；
    /// 有 12 个，说明它和别的包撞了 12 个文件。
    /// </summary>
    public string DuplicateText => DuplicateFileCount == 0
        ? "无重复"
        : $"{DuplicateFileCount} 个重复";

    /// <summary>这个包里的文件一个都不重复（界面上会灰一点，提示删它省不下空间）。</summary>
    public bool HasNoDuplicates => Package.HasNoDuplicates;

    /// <summary>显示用的摘要，例如「Cinematic Impacts · 42 个音频 · 1.2 GB · 8 个重复」。</summary>
    public string SummaryText =>
        $"{FileCount} 个音频 · {SizeText} · {DuplicateText}";
}

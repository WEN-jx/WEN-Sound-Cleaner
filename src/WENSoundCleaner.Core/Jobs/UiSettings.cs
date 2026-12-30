using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 界面上的少量偏好设置。目前只有一项：关闭窗口时的提示要不要再弹。
///
/// ============================================================
/// 【为什么单独一个文件，不塞进数据库】
/// ============================================================
/// 数据库里那三张表（Libraries / Files / Operations）是【素材库的事实】。
/// 「提示弹窗看过了」是【界面偏好】，和素材库毫无关系。
/// 把它写进数据库，就要为它加表或加列 —— 而本项目的铁律是
/// 「不为界面上的一点小事动数据模型」。
///
/// 所以它就是数据目录下的一个小 JSON 文件，坏了大不了重新弹一次提示。
/// 和 <see cref="JobCheckpointStore"/> 一样：读失败一律当默认值，【绝不抛异常】。
///
/// ============================================================
/// 【这里为什么【没有】辅助面板宽度】
/// ============================================================
/// V1.5 重构时曾经加过 libraryPanelWidth / fileListPanelWidth 两项，
/// 想把「抽屉宽度」记住（需求 §25.24 允许这么做）。
///
/// 后来发现它是一条【死配置】：两个辅助面板都是固定宽度的浮层，
/// 界面上既没有 GridSplitter 也没有 Thumb，用户【根本改不了】宽度 ——
/// 于是这两个属性只有读、没有写，写进设置文件也永远是默认值。
///
/// 一条永远不可能被写进去的配置，比没有它更糟：
/// 它让设置文件的 schema 在说谎。所以直接删掉。
/// 宽度现在就是 <c>ShellViewModel</c> 里的两个夹紧到
/// 220–280 / 300–420 的常量（需求 §25.25）。
/// </summary>
public sealed class UiSettings
{
    /// <summary>不再显示「关闭窗口只是最小化到托盘」这个提示。</summary>
    [JsonPropertyName("suppressCloseToTrayHint")]
    public bool SuppressCloseToTrayHint { get; set; }

    /// <summary>
    /// 外观主题偏好：FollowSystem / Dark / Light / WarmSlate / Midnight。
    /// 默认 Dark（黑夜工作室）。无效值会在界面层安全回退到 Dark。
    /// </summary>
    [JsonPropertyName("theme")]
    public string Theme { get; set; } = "Dark";

    /// <summary>默认设置。</summary>
    public static UiSettings Default => new();
}

/// <summary>
/// <see cref="UiSettings"/> 的读写。策略与任务快照一致：原子替换 + 永不抛异常。
/// </summary>
public sealed class UiSettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _filePath;

    public UiSettingsStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
    }

    /// <summary>设置文件的完整路径。</summary>
    public string FilePath => _filePath;

    private string TempFilePath => _filePath + ".tmp";

    /// <summary>读取设置。读不到就用默认值。</summary>
    public UiSettings Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return UiSettings.Default;
            }

            var json = File.ReadAllText(_filePath, Encoding.UTF8);

            if (string.IsNullOrWhiteSpace(json))
            {
                return UiSettings.Default;
            }

            return JsonSerializer.Deserialize<UiSettings>(json, SerializerOptions) ?? UiSettings.Default;
        }
        catch (Exception)
        {
            return UiSettings.Default;
        }
    }

    /// <summary>保存设置。成功返回 true。</summary>
    public bool Save(UiSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(settings, SerializerOptions);

            using (var stream = new FileStream(TempFilePath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, Encoding.UTF8))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(TempFilePath, _filePath, overwrite: true);

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

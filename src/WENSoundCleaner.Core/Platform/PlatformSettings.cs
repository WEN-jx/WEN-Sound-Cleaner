using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WENSoundCleaner.Core.Platform;

/// <summary>
/// Platform 接入的【用户配置】，持久化在 <c>Database\platform-settings.json</c>。
///
/// ============================================================
/// 【为什么必须有这个东西】
/// ============================================================
/// 施工单产品硬约束第 ③ 条：**用户未明确启用 Platform 时，不得连接真实 Host**。
/// 而 <see cref="PlatformIntegrationOptions.Enabled"/> 只是一个**内存里的开关**，
/// 程序每次启动都会重新构造它 —— 如果没有一份**持久化**的用户决定，
/// 那么「用户启用过」这件事在重启之后就丢了，程序只能一直保持关闭。
///
/// 所以「用户有没有启用」必须落盘。它就是这份文件。
///
/// ============================================================
/// 【默认关闭，而且是「读不到也关闭」】
/// ============================================================
///   · 文件不存在 → <see cref="Default"/>（Enabled = false）；
///   · 文件损坏 / 是空文件 / 字段缺失 → 同样是 false；
///   · 只有文件里【明确写着】<c>"enabled": true</c> 才启用。
///
/// 这三条合起来保证了一件事：**任何非预期情况都不会导致程序偷偷去连 Platform**。
/// 「连不上」是小事，「没经用户同意就连出去」是大事。
///
/// ============================================================
/// 【它和 UiSettings 的区别】
/// ============================================================
/// <see cref="Jobs.UiSettings"/> 存的是「提示弹窗看过了」这种界面偏好；
/// 本类存的是「这台机器要不要参与生态」。后者有安全含义，所以：
///   · 单独一个文件（不混进 ui-settings.json）；
///   · 字段只增不改语义（改名等于把用户的启用决定悄悄清掉）。
/// </summary>
public sealed class PlatformSettings
{
    /// <summary>
    /// 用户是否明确启用了 Platform 接入。默认 false。
    ///
    /// ⚠️ 只有这个字段为 true，程序才【尝试】连接；连接失败不影响单机功能。
    /// </summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    /// <summary>
    /// 管道名覆盖（可选）。
    ///
    /// 留空 = 用 Platform 冻结契约的默认值（<see cref="PlatformIntegrationOptions.DefaultPipeName"/>）。
    /// 一般不需要改；留着它是为了「本机同时跑多个 Platform 实例」这种调试场景。
    /// </summary>
    [JsonPropertyName("pipeName")]
    public string? PipeName { get; set; }

    /// <summary>
    /// Host 可执行文件路径（可选）。
    ///
    /// ⚠️ 留空 = 不自动拉起 Host。程序**不替用户决定**要不要起一个后台服务
    ///    （见 <see cref="PlatformIntegrationOptions.AutoStartHost"/>，默认为 false）。
    /// </summary>
    [JsonPropertyName("hostExecutablePath")]
    public string? HostExecutablePath { get; set; }

    /// <summary>默认设置：不接入。</summary>
    public static PlatformSettings Default => new();

    /// <summary>
    /// 转成网关能吃的 <see cref="PlatformIntegrationOptions"/>。
    ///
    /// ⚠️ 未填写的可选项一律回落到 <see cref="PlatformIntegrationOptions"/> 的默认值，
    ///    绝不在这里发明新的默认值 —— 协议相关的常量只有一处定义。
    /// </summary>
    public PlatformIntegrationOptions ToOptions()
    {
        var options = new PlatformIntegrationOptions { Enabled = Enabled };

        if (!string.IsNullOrWhiteSpace(PipeName))
        {
            options = options with { PipeName = PipeName.Trim() };
        }

        if (!string.IsNullOrWhiteSpace(HostExecutablePath))
        {
            options = options with { HostExecutablePath = HostExecutablePath.Trim() };
        }

        return options;
    }
}

/// <summary>
/// <see cref="PlatformSettings"/> 的读写。
///
/// 策略与 <see cref="Jobs.UiSettingsStore"/> / <see cref="Jobs.JobCheckpointStore"/> 一致：
/// **原子替换（先写 .tmp 再 Move）+ 任何异常都不抛**。
///
/// ⚠️ 「不抛」在这里比别处更重要：它是在**程序启动路径上**被读的，
///    一个因为配置文件损坏就起不来的程序，比一个「这次没接入」的程序糟得多。
/// </summary>
public sealed class PlatformSettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _filePath;

    public PlatformSettingsStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
    }

    /// <summary>配置文件完整路径。</summary>
    public string FilePath => _filePath;

    private string TempFilePath => _filePath + ".tmp";

    /// <summary>
    /// 读取配置。读不到 / 损坏 / 为空 → <see cref="PlatformSettings.Default"/>（= 不接入）。
    /// </summary>
    public PlatformSettings Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return PlatformSettings.Default;
            }

            var json = File.ReadAllText(_filePath, Encoding.UTF8);

            if (string.IsNullOrWhiteSpace(json))
            {
                return PlatformSettings.Default;
            }

            return JsonSerializer.Deserialize<PlatformSettings>(json, SerializerOptions)
                ?? PlatformSettings.Default;
        }
        catch (Exception)
        {
            // ⚠️ 这里【绝不】向上抛：启动路径上的一次读失败，
            //    结果只能是「这次不接入」，不能是「程序起不来」。
            return PlatformSettings.Default;
        }
    }

    /// <summary>保存配置。成功返回 true；失败返回 false（不抛）。</summary>
    public bool Save(PlatformSettings settings)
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

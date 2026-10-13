using System.Text;
using System.Text.Json;

namespace WENSoundCleaner.Core.Snapshot;

/// <summary>
/// 状态快照的读写。
///
/// ============================================================
/// 【和 JobCheckpointStore 用的是同一套「节流 + 原子写」姿势】
/// ============================================================
/// 「先写 <c>xxx.json.tmp</c> 并落盘 → 再原子替换到正式路径」。
/// 理由完全一样：这个文件存在的意义就是「程序可能被强杀」，
/// 直接覆盖写会留下半截 JSON，下次启动解析失败 —— 用户会以为软件坏了。
///
/// ⚠️ 读写【都不抛异常】：
///   · <see cref="TryRead"/> 失败一律返回 <c>null</c> ⇒ 调用方按「没有快照」正常启动；
///   · <see cref="TrySave"/> 失败返回 <c>false</c> ⇒ 如实上报，绝不谎报成功。
/// 快照是一份**派生数据**，它坏掉不该让程序起不来。
/// </summary>
public sealed class LibraryStateStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _filePath;

    /// <summary>用快照文件的完整路径创建。</summary>
    public LibraryStateStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
    }

    /// <summary>快照文件的完整路径。</summary>
    public string FilePath => _filePath;

    /// <summary>临时文件的完整路径（和正式文件同目录，保证替换是同卷原子操作）。</summary>
    private string TempFilePath => _filePath + ".tmp";

    /// <summary>
    /// 读取快照。文件不存在、读不了、内容不是合法 JSON、
    /// 或者格式版本不认识时，一律返回 null。
    /// </summary>
    public StateSnapshot? TryRead()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return null;
            }

            var json = File.ReadAllText(_filePath, Encoding.UTF8);

            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var snapshot = JsonSerializer.Deserialize<StateSnapshot>(json, SerializerOptions);

            // ⚠️ 版本不认识 ⇒ 当作没有快照。
            //    宁可「这次不做变动检测」，也不要拿一份字段含义已经变了的旧数据去判断。
            if (snapshot is null || snapshot.FormatVersion != StateSnapshot.CurrentFormatVersion)
            {
                return null;
            }

            return snapshot;
        }
        catch (Exception)
        {
            // JSON 坏了 / 文件被独占 / 权限不对 —— 一律当成「没有快照」。
            return null;
        }
    }

    /// <summary>
    /// 保存快照。成功返回 true；写不进去返回 false（同样【不抛异常】）。
    /// </summary>
    public bool TrySave(StateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(snapshot, SerializerOptions);

            // 1. 先写临时文件，并确保内容真的落到了盘上。
            using (var stream = new FileStream(
                       TempFilePath,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None))
            using (var writer = new StreamWriter(stream, Encoding.UTF8))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            // 2. 原子替换到正式路径。
            File.Move(TempFilePath, _filePath, overwrite: true);

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

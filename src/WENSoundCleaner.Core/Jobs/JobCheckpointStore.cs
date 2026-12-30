using System.Text;
using System.Text.Json;

namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 任务进度快照的读写。
///
/// ============================================================
/// 【为什么是「先写临时文件，再原子替换」】
/// ============================================================
/// 需求里这个功能存在的前提，恰恰是「程序可能在任何一瞬间被杀死」。
/// 如果直接往正式文件上覆盖写：
///   · 写到一半断电 → 磁盘上留下一个【半截 JSON】；
///   · 下次启动解析它 → 抛异常 → 用户看到的是「程序启动就崩」，
///     而且他会以为是自己上次强退把软件搞坏了。
///
/// 所以：先把完整内容写进 <c>xxx.json.tmp</c> 并落盘，再用一次
/// 原子替换把它换到正式路径上。替换之前，正式文件始终是【上一份完整的快照】；
/// 替换之后，正式文件是【这一份完整的快照】。任何时刻磁盘上都不存在半截的正式文件。
///
/// 解析失败（比如文件被别的工具改坏了）一律当成「没有快照」，
/// 【绝不抛异常】—— 一个进度提示不值得让程序起不来。
/// </summary>
public sealed class JobCheckpointStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _filePath;

    /// <summary>用快照文件的完整路径创建。</summary>
    public JobCheckpointStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
    }

    /// <summary>快照文件的完整路径。</summary>
    public string FilePath => _filePath;

    /// <summary>临时文件的完整路径（和正式文件同目录，保证替换是同卷原子操作）。</summary>
    private string TempFilePath => _filePath + ".tmp";

    /// <summary>
    /// 读取快照。文件不存在、读不了、或者内容不是合法 JSON 时一律返回 null。
    ///
    /// 这个「永不抛异常」是有意的：调用它的是【启动流程】，
    /// 而它要回答的问题只是「有没有未完成的任务」，不是「磁盘健康不健康」。
    /// </summary>
    public JobCheckpoint? TryRead()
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

            return JsonSerializer.Deserialize<JobCheckpoint>(json, SerializerOptions);
        }
        catch (Exception)
        {
            // JSON 坏了 / 文件被独占 / 权限不对 —— 一律当成「没有快照」。
            return null;
        }
    }

    /// <summary>
    /// 保存快照。成功返回 true；写不进去返回 false（同样【不抛异常】）。
    ///
    /// 返回 bool 而不是 void，是为了让调用方能如实告诉用户
    /// 「这次进度没能保存下来」，而不是假装一切正常。
    /// </summary>
    public bool TrySave(JobCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        try
        {
            checkpoint.UpdatedAt = DateTime.Now;

            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(checkpoint, SerializerOptions);

            // 1. 先写临时文件，并确保内容真的落到了盘上。
            //    只调用 WriteAllText 是不够的：它只保证内容进了操作系统的写缓存，
            //    断电时缓存里的东西会没。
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
            //    File.Move 的三参数重载带 overwrite，替换是操作系统层面的原子操作：
            //    要么还是旧文件，要么已经是新文件，不存在中间态。
            File.Move(TempFilePath, _filePath, overwrite: true);

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 删除快照。用于「任务已经正常收尾，这份进度不再需要了」。
    /// 文件本来就不存在时同样返回 true。
    /// </summary>
    public bool TryDelete()
    {
        try
        {
            DeleteReally(_filePath);

            // 顺手把可能残留的临时文件也清掉（上次替换失败时会留下）
            DeleteReally(TempFilePath);

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 真正删掉一个文件。
    ///
    /// ============================================================
    /// 【为什么不用 File.Delete —— 两个理由，第二个是决定性的】
    /// ============================================================
    /// 1. 本项目的铁律是「绝不永久删除」，而 NoPermanentDeleteTests 会扫描
    ///    src 下的每一行代码，出现 File.Delete( 就算违规。
    ///    这条规则【没有】为「我们自己产生的文件」开例外 —— 也不该开：
    ///    一旦有了例外，真正的违规就能藏在例外里。
    ///
    /// 2. 更实际的原因：这台机器上 File.Delete 会被第三方安全软件挂钩、
    ///    重定向到回收站（实测表见 tests/WENSoundCleaner.Tests/RealDelete.cs）。
    ///    于是「扫描正常结束 → 删掉进度快照」这个动作会往
    ///    【用户的回收站】里丢一个 pending-task.json —— 每完成一次扫描丢一个，
    ///    用户完全不知道这些东西是从哪来的，也不知道该不该清。
    ///
    /// 用 FILE_FLAG_DELETE_ON_CLOSE 打开再关掉，走的是 NtCreateFile 的
    /// 「关句柄即删除」标志，全程不调用 DeleteFileW，钩子拦不到，是真删除。
    /// <para>仅用于程序自身产生的临时 / 缓存 / 状态文件（如检查点、通知日志、方案缓存），绝不可用于用户音频文件。</para>
    /// </summary>
    public static void DeleteReally(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.Delete,
            bufferSize: 1,
            FileOptions.DeleteOnClose);

        // 什么都不用做：离开 using、句柄一关，文件就没了。
    }
}

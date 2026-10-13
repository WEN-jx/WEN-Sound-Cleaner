namespace WENSoundCleaner.Core.Platform;

/// <summary>
/// 接入层的日志出口。
///
/// ============================================================
/// 【为什么要单独定义一个接口】
/// ============================================================
/// 接入层的所有失败都是「静默降级」的 —— 不抛异常、不弹窗、不影响主流程。
/// 那么「出事了要能查」就成了唯一的可观测手段，所以日志出口必须可注入：
///   · 生产环境：App 层注入一个写到 Cleaner 数据目录的实现；
///   · 测试环境：注入一个「记下所有日志」的实现，用来断言降级路径确实发生了
///     （Stage 5 的 T5「降级」测试就依赖这一点）。
///
/// ⚠️ Cleaner 现有代码没有统一的日志抽象，本接口【只服务于接入层】，
///    不试图改造项目原有的错误处理方式（JobError / JobErrorCollector 保持原样）。
/// </summary>
public interface IPlatformLogger
{
    /// <summary>正常信息（连接成功、注册成功、任务完成……）。</summary>
    void Info(string message);

    /// <summary>降级 / 异常信息。接入层吞掉的异常都在这里留痕。</summary>
    void Warn(string message, Exception? exception = null);
}

/// <summary>
/// 什么都不做的日志实现。
///
/// ⚠️ 它是**默认值**：构造网关时不传 logger 就等于「不记日志」，
///    而不是「抛 NullReferenceException」。降级路径上不允许出现新的失败点。
/// </summary>
public sealed class NullPlatformLogger : IPlatformLogger
{
    public static NullPlatformLogger Instance { get; } = new();

    private NullPlatformLogger()
    {
    }

    public void Info(string message)
    {
    }

    public void Warn(string message, Exception? exception = null)
    {
    }
}

/// <summary>
/// 把日志收集到内存里的实现（测试用）。
///
/// 测试断言的是「发生了降级」这件事本身，而不是日志文案 ——
/// 所以这里同时保留消息与异常，供断言按需检查。
/// </summary>
public sealed class RecordingPlatformLogger : IPlatformLogger
{
    private readonly List<string> _info = [];
    private readonly List<(string Message, Exception? Exception)> _warnings = [];

    public IReadOnlyList<string> InfoMessages => _info;

    public IReadOnlyList<(string Message, Exception? Exception)> Warnings => _warnings;

    public void Info(string message) => _info.Add(message);

    public void Warn(string message, Exception? exception = null) => _warnings.Add((message, exception));
}

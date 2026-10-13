using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.Core.Scanner;

/// <summary>
/// 一次扫描的请求参数。
///
/// 现在只有两个字段，看起来有点多余。但把它单独做成一个类型，
/// 以后要加「只扫描某几个扩展名」「强制重算」之类的选项时，
/// 就不需要改 <see cref="IScanService"/> 的方法签名，界面代码不用跟着改。
/// </summary>
public sealed class ScanRequest
{
    /// <summary>要扫描的音频库 Id。</summary>
    public required long LibraryId { get; init; }

    /// <summary>
    /// 「接着上次继续」的起点。不续跑时为 null。
    ///
    /// ⚠️⚠️ 它【只影响界面显示】，绝不参与任何处理判断。
    /// 详见 <see cref="JobResumePoint"/> 上的长注释：
    /// 真正的「不重复处理」由数据库里本来就有的大小 + 修改时间增量逻辑保证，
    /// 和这个数字没有任何关系。
    ///
    /// 之所以不叫 ResumeFromFiles 之类，是为了让读代码的人一眼看出
    /// 它是个「点位描述」，不是「要跳过多少条」。
    /// </summary>
    public JobResumePoint? ResumeFrom { get; init; }

    /// <summary>
    /// 本次扫描的范围（局部扫描）。null 或空 = 整库扫描。
    ///
    /// ============================================================
    /// 【这是 V1.6「局部实时同步」的入口】
    /// ============================================================
    /// 用户处理完一个文件 / 一个音效包之后，只应该更新那几个目录，
    /// 而不是把 53 万个文件重新走一遍。传进来的路径会经过
    /// <see cref="ScanScope.Resolve"/> 校验：
    ///   · 必须规范化成绝对路径；
    ///   · 必须位于该音频库的根目录之内（含根目录自己）；
    ///   · 任何一条不满足 ⇒ 整个请求被【拒绝】，不会「自动修正成别的路径」。
    ///
    /// ⚠️ 局部扫描【绝不】执行库级的「缺失文件标记」——
    /// 否则没扫到的其它目录会被整片误标成 MISSING。
    /// 详见 <see cref="ScanScope.IsFullLibrary"/>。
    /// </summary>
    public IReadOnlyList<string>? ScanRoots { get; init; }
}

/// <summary>
/// 扫描任务的会话。界面拿到的就是这个对象。
/// </summary>
public interface IScanSession : IJobSession<ScanResult>
{
}

/// <summary>
/// 扫描服务。
///
/// 【为什么要有这个接口】
/// 界面只认识它：开始扫描、暂停、继续、取消，然后收进度。
/// 界面完全不知道「怎么遍历目录」「怎么写数据库」「怎么判断增量」。
/// 以后把 WPF 换成别的界面（甚至命令行、Web），只要还调用这套接口，扫描核心一行都不用改。
///
/// 【线程模型】
/// <see cref="StartScan"/> 立刻返回一个会话对象，真正的扫描在后台线程上进行。
/// 进度通过 <see cref="IProgress{T}"/> 回调送回（它等价于需求里提到的 IScanProgressReporter，
/// 是 .NET 里做这件事的标准接口，而且自带「切回界面线程」的能力，界面不需要自己写 Dispatcher）。
/// 最终结果 await 会话的 Completion 就能拿到。
/// </summary>
public interface IScanService
{
    /// <summary>
    /// 进度上报的最小间隔。默认 100 毫秒。
    ///
    /// 33 万个文件如果每个都上报一次，界面线程会被淹死。
    /// 测试里可以设为 <see cref="TimeSpan.Zero"/> 来让每个文件都上报，结果才是确定的。
    /// </summary>
    TimeSpan ProgressInterval { get; set; }

    /// <summary>
    /// 启动一次扫描。本方法立即返回，扫描在后台线程上进行。
    /// </summary>
    /// <param name="request">扫描请求。</param>
    /// <param name="progress">进度接收器，可以传 null。</param>
    /// <param name="cancellationToken">
    /// 外部取消令牌。传入后，外部取消（例如窗口关闭）也会让本次扫描停止。
    /// </param>
    IScanSession StartScan(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>启动扫描并直接等待结果。等价于 StartScan(...).Completion。</summary>
    Task<ScanResult> ScanAsync(
        ScanRequest request,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

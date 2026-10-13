using System.Diagnostics;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 收集 WPF 的「绑定错误」。
///
/// ============================================================
/// 【为什么需要它：绑定错误是不会让程序崩的】
/// ============================================================
/// 绑定路径写错（比如把 <c>Duplicates.SummaryText</c> 写成
/// <c>Duplicates.SummryText</c>）时，WPF【不会抛异常】——
/// 它只是安静地把这条记录写进 <see cref="PresentationTraceSources.DataBindingSource"/>，
/// 界面上那一格永远是空的。
///
/// 结果就是：「窗口能打开、不报错、所有单元测试通过」，但功能其实是坏的。
/// 这种问题比崩溃更难发现，因为它看起来一切正常。
///
/// 所以这里挂一个 TraceListener，把绑定错误一条不漏地收集起来，
/// 测试结束时断言「一条都没有」。
///
/// ============================================================
/// 【为什么级别是 Error 而不是 Warning】
/// ============================================================
/// WPF 会把一些无害的情况（例如「用默认转换器把字符串转成数字」）
/// 记成 Warning。全都当失败会让测试因为噪音而失去意义。
/// Error 级别对应的才是真正的绑定失败（路径找不到、类型转不过去、
/// 只读属性被双向绑定……），也就是「这一格的数据根本没显示出来」。
/// </summary>
internal sealed class BindingErrorCollector : IDisposable
{
    private readonly TraceListener _listener;
    private readonly SourceLevels _originalLevel;

    public BindingErrorCollector()
    {
        // 必须显式 Refresh 一次，否则拿到的是配置文件里的旧设置
        PresentationTraceSources.Refresh();

        var source = PresentationTraceSources.DataBindingSource;

        _originalLevel = source.Switch.Level;
        source.Switch.Level = SourceLevels.Error;

        _listener = new CollectingListener(Errors);
        source.Listeners.Add(_listener);
    }

    /// <summary>收集到的绑定错误（每行一条）。</summary>
    public List<string> Errors { get; } = [];

    public void Dispose()
    {
        var source = PresentationTraceSources.DataBindingSource;

        source.Listeners.Remove(_listener);
        source.Switch.Level = _originalLevel;

        _listener.Dispose();
    }

    private sealed class CollectingListener(List<string> sink) : TraceListener
    {
        public override void Write(string? message)
        {
            // WPF 是先 Write 片段再 WriteLine 收尾的，这里只在 WriteLine 里落地，
            // 免得把一条错误拆成好几行。
        }

        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                sink.Add(message);
            }
        }
    }
}

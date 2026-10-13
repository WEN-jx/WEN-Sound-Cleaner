namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 错误收集器。
///
/// 为什么要有上限：33 万个文件里如果有一大批读不了（比如整个目录权限不对），
/// 无上限地往列表里塞错误会把内存吃光。这里只保留前 <see cref="Limit"/> 条明细，
/// 总数照样准确统计。
/// </summary>
public sealed class JobErrorCollector(int limit = 1000)
{
    private readonly List<JobError> _errors = [];

    /// <summary>明细最多保留多少条。</summary>
    public int Limit { get; } = limit;

    /// <summary>错误总数（包含没有保留明细的那些）。</summary>
    public int Count { get; private set; }

    /// <summary>是否因为超过上限而丢弃过明细。</summary>
    public bool IsTruncated => Count > _errors.Count;

    /// <summary>保留下来的错误明细。</summary>
    public IReadOnlyList<JobError> Errors => _errors;

    /// <summary>记录一条错误。</summary>
    public void Add(JobError error)
    {
        ArgumentNullException.ThrowIfNull(error);

        Count++;

        if (_errors.Count < Limit)
        {
            _errors.Add(error);
        }
    }

    /// <summary>由异常记录一条错误。</summary>
    public void Add(string path, Exception exception) => Add(JobError.From(path, exception));
}

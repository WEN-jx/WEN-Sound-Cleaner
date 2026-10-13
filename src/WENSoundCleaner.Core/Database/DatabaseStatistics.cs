using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.Core.Database;

/// <summary>
/// 数据库统计信息的维护。
///
/// 单独抽出来，是因为「刷新统计信息」这件事在扫描和 Hash 两个服务里都要做，
/// 而且两者的失败策略完全一样（见下）。写两遍迟早会写歪一处。
/// </summary>
internal static class DatabaseStatistics
{
    /// <summary>
    /// 刷新 SQLite 的查询统计信息，让查询优化器能选对索引。
    ///
    /// ============================================================
    /// 【失败策略：记一条错误，但绝不让任务变成失败】
    /// ============================================================
    /// 调用这个方法的时候，扫描 / Hash 的数据【已经全部提交完成了】。
    /// 统计信息只是「让后续查询更快的辅助数据」，它失败了不影响已经写好的结果。
    /// 所以这里只把异常记进错误列表（界面上会显示「错误 1」，用户能看到），
    /// 而不是往外抛 —— 往外抛会让整个任务被标成 Failed，那才是真正的误导。
    ///
    /// 详见 <see cref="DatabaseService.Analyze"/> 里对 ANALYZE 重要性的说明。
    /// </summary>
    public static void Refresh(DatabaseService database, JobErrorCollector errors)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(errors);

        try
        {
            database.Analyze();
        }
        catch (Exception exception)
        {
            errors.Add(new JobError
            {
                Message = $"刷新数据库统计信息失败（不影响本次结果）：{exception.Message}",
            });
        }
    }
}

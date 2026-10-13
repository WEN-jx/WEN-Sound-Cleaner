using System.Globalization;

namespace WENSoundCleaner.Core.Database;

/// <summary>
/// SQLite 没有原生的日期时间类型，本项目统一用 TEXT 存储本地时间，
/// 格式为 yyyy-MM-dd HH:mm:ss.fff。
///
/// 选择这个格式的原因：
///   1. 用数据库工具打开时人能直接看懂；
///   2. 按字符串排序的结果与按时间排序一致。
/// </summary>
internal static class SqliteTime
{
    /// <summary>存储格式。</summary>
    public const string Format = "yyyy-MM-dd HH:mm:ss.fff";

    /// <summary>把时间转成数据库中的字符串。</summary>
    public static string ToDb(DateTime value) =>
        value.ToString(Format, CultureInfo.InvariantCulture);

    /// <summary>把可空时间转成数据库中的字符串，null 原样返回。</summary>
    public static string? ToDbOrNull(DateTime? value) =>
        value.HasValue ? ToDb(value.Value) : null;

    /// <summary>把数据库中的字符串转回时间。</summary>
    public static DateTime FromDb(string value) =>
        DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.None);

    /// <summary>把数据库中的字符串转回可空时间。</summary>
    public static DateTime? FromDbOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : FromDb(value);

    /// <summary>
    /// 把时间截断到毫秒。
    ///
    /// 数据库里的时间只保留到毫秒，而 NTFS 的时间精度是 100 纳秒。
    /// 不截断的话，读回来的时间和磁盘上的时间永远不相等 ——
    /// 增量扫描会每次都判定「文件变了」，清理前的安全检查也会误判。
    ///
    /// 这是「本项目里时间和毫秒怎么对齐」的【唯一实现】，
    /// 扫描和清理都必须走这里，不能各自抄一份。
    /// </summary>
    public static DateTime TruncateToMilliseconds(DateTime value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerMillisecond), value.Kind);
}

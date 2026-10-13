using System.Text;

namespace WENSoundCleaner.Core.Jobs;

/// <summary>
/// 系统托盘图标的悬停提示文字。
///
/// ============================================================
/// ⚠️ 为什么这个小小的字符串值得单独写一个类
/// ============================================================
/// Windows 对托盘图标的提示文字有一个【硬性长度上限】。
/// 超了不是被截断，而是【直接抛异常】（NotifyIcon.Text 会拒绝赋值），
/// 而抛出异常的那一刻，很可能正是后台任务在跑的时候。
/// 这是那种「测试很难想到、用户天天会碰到」的崩溃。
///
/// 上限值【实测】过（.NET 10 / Windows 11，见
/// <see cref="MaxLength"/> 上的注释），不是照着文档抄的 ——
/// 文档和记忆里流传的「63 个字符」是 .NET Framework 时代的旧限制，
/// 在当前的 .NET 上早就不对了。
///
/// 所以：长度上限在这里【单点】保证，调用方永远不需要去想这件事。
/// </summary>
public static class TrayTooltip
{
    /// <summary>
    /// 托盘提示文字的字符数上限。
    ///
    /// ============================================================
    /// 【实测记录】.NET 10 / Windows 11
    /// ============================================================
    ///   长度  60 / 62 / 63 / 64 / 65 / 127  → 全部 OK
    ///   长度 128                            → ArgumentOutOfRangeException
    ///                                         「文本长度必须少于 128 个字符。」
    ///   63 个汉字                            → OK
    ///
    /// 两个结论：
    ///   1. 上限是 <b>127</b>，不是流传很广的 63（那是 .NET Framework 的旧限制）；
    ///   2. 按【char 个数】算，一个汉字算 1 个，不是按字节算。
    ///
    /// 取 127 作为我们自己的上限，留出安全余量：将来若换成别的托盘实现，
    /// 也不会因为恰好卡在边界上而崩。
    /// </summary>
    public const int MaxLength = 127;

    /// <summary>
    /// 气泡通知【标题】的长度上限。
    ///
    /// 它比悬停提示的上限短得多：悬停提示走的是 <c>NotifyIcon.Text</c>（实测 127），
    /// 而气泡标题走的是 Win32 <c>NOTIFYICONDATA.szInfoTitle</c>，
    /// 那是 64 个字符的定长缓冲区，去掉结尾的 NUL 只剩 63 个可用。
    ///
    /// 本程序的标题都是固定短语（「音效库扫描完成」7 个字），远没到这个长度。
    /// 之所以还是裁一刀，是因为这类上限超了是【抛异常】而不是被截断，
    /// 而抛异常的时刻恰好是后台任务刚跑完的时候。
    /// </summary>
    public const int MaxBalloonTitleLength = 63;

    /// <summary>气泡通知【正文】的长度上限（同样是 Win32 定长缓冲区，256 - 1）。</summary>
    public const int MaxBalloonTextLength = 255;

    /// <summary>
    /// 产品名，提示文字的第一行。
    ///
    /// 直接引用 <see cref="AppInfo.Name"/> 而不是再写一遍字面量 ——
    /// 产品改名时，托盘提示不会变成唯一一处漏改的地方。
    /// </summary>
    public const string ProductName = AppInfo.Name;

    /// <summary>没有任务在跑时显示的文字。</summary>
    public const string Ready = "就绪";

    /// <summary>任务完成时显示的文字。</summary>
    public const string Completed = "任务完成";

    /// <summary>
    /// 拼出提示文字。超过上限时从【末尾】截断并加省略号。
    ///
    /// 从末尾截断而不是从中间，是因为最重要的信息（产品名 + 任务名 + 进度开头）
    /// 都在前面；把末尾的零头砍掉，用户仍然一眼能看到「在扫，扫到一万多了」。
    /// </summary>
    /// <param name="lines">提示的正文行，一行一个。</param>
    public static string Build(params string?[] lines)
    {
        var builder = new StringBuilder();
        builder.Append(ProductName);

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            builder.Append('\n').Append(line);
        }

        return Truncate(builder.ToString());
    }

    /// <summary>把任意文字裁到上限之内。</summary>
    public static string Truncate(string text) => Truncate(text, MaxLength);

    /// <summary>把任意文字裁到指定的上限之内。</summary>
    public static string Truncate(string text, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 1);

        if (text.Length <= maxLength)
        {
            return text;
        }

        // 留一个字符给省略号，保证结果长度严格不超过上限。
        return string.Concat(text.AsSpan(0, maxLength - 1), "…");
    }

    /// <summary>
    /// 「正在扫描：12,583 / 86,421」这样的一行。
    /// 总数未知（还在统计文件数量）时只显示已处理数量。
    /// </summary>
    public static string ProgressLine(string action, long processed, long? total) => total is long known
        ? $"{action}：{processed:N0} / {known:N0}"
        : $"{action}：{processed:N0}";
}

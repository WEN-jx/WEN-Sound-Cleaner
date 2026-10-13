using System.Globalization;

namespace WENSoundCleaner.Core.Database;

/// <summary>
/// 批次号的生成规则。
///
/// ============================================================
/// 【为什么清理和撤销必须共用同一个生成器】
/// ============================================================
/// 一次清理和一次撤销各自是一个批次，两者都写进 Operations.BatchId。
/// 如果两边的格式稍有不同（比如一边带秒、一边不带），
/// 以后想按 BatchId 排序看「这个文件被折腾过几次」就会错乱。
///
/// 所以格式只有一处实现：<c>yyyyMMdd-HHmmss-XXXXXX</c>，例如
/// <c>20260929-170548-A1B2C3</c>。
///
/// 用户点一次按钮 = 一个批次。后缀随机，
/// 保证同一秒内点两次也不会混成一批。
/// </summary>
public static class BatchId
{
    /// <summary>生成一个新的批次号。</summary>
    public static string New()
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var suffix = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

        return $"{stamp}-{suffix}";
    }
}

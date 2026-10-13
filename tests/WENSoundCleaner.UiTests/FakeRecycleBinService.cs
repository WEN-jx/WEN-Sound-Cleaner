using WENSoundCleaner.Core.Cleanup;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// 界面测试用的假回收站。
///
/// ============================================================
/// 【它绝不做的事】
/// ============================================================
/// 不碰磁盘。不删、不移、不进回收站。
/// 所以「把主窗口真的开起来点一遍」这种测试可以放心跑 ——
/// 跑完用户磁盘上一个文件都不会少，回收站里也不会多出东西。
///
/// ============================================================
/// 【它做的事】
/// ============================================================
/// 把每一次调用记下来，并按构造时给的规则返回结果。
/// 「点了执行清理然后取消 → 回收站一次都没被调用过」这种断言，
/// 靠的就是 <see cref="Calls"/>。
///
/// ============================================================
/// 【为什么不是 sealed】
/// ============================================================
/// Stage 8 的撤销流程测试需要「真的把文件搬进一个假回收站目录」的版本，
/// 见 <see cref="SimulatedRecycleBinService"/>。
/// 它继承本类，只把「搬文件」那一步换成真的 ——
/// 调用记录、断言写法全都保持不变，测试代码不用分两套。
/// </summary>
internal class FakeRecycleBinService : IRecycleBinService
{
    private readonly Func<string, RecycleBinResult> _behaviour;

    /// <param name="behaviour">
    /// 每个文件返回什么结果。传 null 表示一律成功。
    /// </param>
    public FakeRecycleBinService(Func<string, RecycleBinResult>? behaviour = null)
        => _behaviour = behaviour ?? (_ => RecycleBinResult.Success());

    /// <summary>被调用过的文件路径，按调用顺序。</summary>
    public List<string> Calls { get; } = [];

    /// <summary>被调用了几次。</summary>
    public int CallCount => Calls.Count;

    /// <inheritdoc />
    public virtual RecycleBinResult SendToRecycleBin(string fullPath)
    {
        Calls.Add(fullPath);
        return _behaviour(fullPath);
    }
}

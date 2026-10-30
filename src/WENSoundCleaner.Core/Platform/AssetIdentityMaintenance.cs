using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.Core.Platform;

/// <summary>
/// 身份映射的日常维护：把「还没有身份」的记录补齐。
///
/// ============================================================
/// 【为什么单独抽成一个类，而不是写在 App 里三行搞定】
/// ============================================================
/// 这段逻辑有两个必须成立的性质，而它们都【不能靠肉眼 review 保证】：
///   1. 它和扫描 / 哈希 / 移动互斥（同一时刻只允许一个任务大范围写库）；
///   2. 拿不到闸门时【立刻放弃】，绝不排队等 —— 否则用户关程序时会被它拖住。
///
/// 如果这两条直接写在 <c>App.StartAssetIdentityEnsure</c> 里，它们就永远
/// 只能靠人读代码来确认：<c>App</c> 一被实例化就会去碰真实数据目录，
/// 测试根本没法构造它（这是本项目的一条铁律）。
///
/// 抽出来之后，这段逻辑变成了一个可以用临时数据库直接断言的东西：
/// 「闸门被占 ⇒ 一行都不写」「闸门空闲 ⇒ 补齐并且可以重跑」。
/// </summary>
public static class AssetIdentityMaintenance
{
    /// <summary>
    /// 尝试补齐全部身份映射。
    ///
    /// ⚠️ 拿不到操作闸门时返回 null 而【不抛异常、不等待】：
    ///    那说明正好有扫描 / 哈希在跑 —— 扫描结束时会自己补齐（见
    ///    <c>AudioScanService</c> 收尾），别的任务跑完之后下次启动再补。
    ///    在这里排队等一个几分钟的扫描，只会让「关不掉程序」。
    /// </summary>
    /// <param name="store">身份映射存储。</param>
    /// <param name="gate">操作闸门（必须与扫描 / 移动共用同一个实例）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>补齐结果；闸门被别的任务占着时返回 null。</returns>
    public static AssetMapBackfillResult? TryRun(
        FileAssetMapStore store,
        OperationGate gate,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(gate);

        using var lease = gate.TryEnter(OperationGate.ScopeAssetIdentity);
        if (lease is null)
        {
            return null;
        }

        return store.EnsureMappings(ct: ct);
    }
}

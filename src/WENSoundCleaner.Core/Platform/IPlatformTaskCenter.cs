using WENSoundCleaner.Core.Platform.Tasks;

namespace WENSoundCleaner.Core.Platform;

/// <summary>
/// 「等待用户授权」这件事对界面暴露的入口（Stage 6-B）。
///
/// ============================================================
/// 【为什么单独一个窄接口，而不是塞进 IPlatformGateway】
/// ============================================================
/// 界面需要的只是三件事：**看有哪些在等、批准一个、拒绝一个**。
/// 它不需要（也不该）知道网关、连接、事件订阅、任务循环。
/// 接口越窄，界面能误用的东西越少 ——
/// 尤其是「批准」这个动作，它是唯一一条「用户点头之后才会动文件」的路径，
/// 必须只有一种走法。
///
/// ============================================================
/// 【⭐ 界面在这里【没有】的能力】
/// ============================================================
///   · 不能自己执行任务 —— 批准只是「把决定告诉任务循环」，执行仍然只有一条路径；
///   · 不能伪造任务 —— 清单里的每一条都来自 Platform 真实派发的任务；
///   · 不能「取消掉等待」而不留下痕迹 —— 拒绝会**如实回写** Platform 为 Cancelled。
///
/// 唯一一个纯界面动作是「先不管它」（把面板收起来），它**不改变任何状态**，
/// 任务继续留在清单里，下次还能看到。
/// </summary>
public interface IPlatformTaskCenter
{
    /// <summary>
    /// 当前等待用户授权的任务（按等待时间升序）。
    ///
    /// ⚠️ 未接入 Platform 时不会有这个对象；接入但**未连接**时这里仍然有内容
    ///    （清单是落盘的），只是「批准 / 拒绝」会失败 —— 因为两者都要回写 Platform。
    /// </summary>
    IReadOnlyList<PlatformAwaitingTask> AwaitingTasks { get; }

    /// <summary>待授权清单发生变化（新增 / 移除）。可能在后台线程上触发。</summary>
    event EventHandler? AwaitingTasksChanged;

    /// <summary>
    /// 批准执行。这是**唯一**一条「外部任务动了用户文件」的合法入口。
    ///
    /// ⚠️ 它会：重新从 Platform 读任务 → 确认它确实还在等 → 从清单移除（防重复点击）
    ///    → 走与轮询完全相同的执行链路 → 回写 Running / Completed。
    /// </summary>
    Task<PlatformAuthorizationDecision> ApproveAsync(string taskId, CancellationToken ct = default);

    /// <summary>
    /// 拒绝执行。会**如实回写** Platform 为 <c>Cancelled</c>（WaitingForUser → Cancelled 合法）。
    ///
    /// ⚠️ 绝不静默地「本地删掉就当没发生」—— 那样任务会在 Platform 上永远卡着。
    /// </summary>
    Task<PlatformAuthorizationDecision> RejectAsync(string taskId, CancellationToken ct = default);
}

/// <summary>用户对一条待授权任务做出决定之后的结果。</summary>
public enum PlatformAuthorizationOutcome
{
    /// <summary>已批准并执行完成（结果好坏都在 <see cref="PlatformAuthorizationDecision.Message"/> 里）。</summary>
    Executed,

    /// <summary>已拒绝，并已回写 Platform。</summary>
    Rejected,

    /// <summary>清单里没有这一条（可能刚被别处处理掉了）。</summary>
    NotFound,

    /// <summary>Platform 上这条任务已经不是「等待用户」了 —— 已对账并移出清单，没有执行。</summary>
    AlreadyDecided,

    /// <summary>当前没有连上 Platform，无法回写状态。</summary>
    Unavailable,

    /// <summary>回写或执行过程中出错（已如实记日志，没有静默吞掉）。</summary>
    Failed,
}

/// <summary>
/// 一次批准 / 拒绝的结果。**必须带上人类可读的说明** ——
/// 界面要如实转述给用户，不能只显示一个「失败」。
/// </summary>
public sealed record PlatformAuthorizationDecision(
    PlatformAuthorizationOutcome Outcome,
    string Message);

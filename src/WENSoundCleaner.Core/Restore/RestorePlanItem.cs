namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// 撤销计划里的一行：一个【本来进了回收站】的东西（文件或空目录），
/// 以及它现在能不能被恢复。
///
/// 注意这里的 <see cref="FileId"/> 是可空的，而且【有两种完全不同的情况】：
///
///   1. 这是一个【目录】。空目录和音效包目录在 Files 表里永远没有记录
///      （它们根本不是音频），所以 <see cref="FileId"/> 必然是 null。
///      这是正常的，不是问题 —— 恢复目录靠的是把那个空目录搬回去，
///      不需要改任何文件状态。
///
///   2. 这是一个【文件】，但 Files 记录已经不在了（例如用户删掉了那个音频库，
///      外键级联把记录带走了；或者它是随音效包一起删除的非音频文件，
///      从来就没进过 Files 表）。文件本身还能从回收站捞回来，
///      只是没有记录可以改状态。
///
/// 所以「FileId 是 null」本身【不是】不能恢复的理由 ——
/// 真正决定能不能恢复的是回收站里的条目还在不在、配对得对不对。
/// </summary>
/// <param name="FileId">Files 记录的 Id；目录、或记录不在了，都是 null。</param>
/// <param name="OriginalPath">回收【之前】的原始路径。</param>
/// <param name="TargetPath">实际要恢复到的路径。本阶段它永远等于 <paramref name="OriginalPath"/>。</param>
/// <param name="Filename">文件名（从 <paramref name="OriginalPath"/> 取，仅供界面显示）。</param>
/// <param name="FileSize">数据库里记录的文件大小；老数据可能没有，就是 null。目录恒为 0。</param>
/// <param name="BatchId">这一行属于哪个清理批次。</param>
/// <param name="RecycledTime">当初被清理的时间。</param>
/// <param name="State">当前状态。</param>
/// <param name="Reason">为什么是这个状态（中文短句）。</param>
/// <param name="RecycleBinItem">配对上的回收站条目；没配上就是 null。</param>
/// <param name="IsDirectory">
/// 这一条当初被删的是一个【目录】。
///
/// 恢复目录和恢复文件的动作不一样（一个是搬目录，一个是搬文件），
/// 而且校验的对象也不一样（文件要比对大小，目录不比 —— 空目录的 $I 里大小恒为 0）。
/// 所以它必须是一个显式字段，不能靠 FileSize == 0 去猜：
/// 0 字节的文件和空目录在数据上完全一样，而两者要做的动作正好相反。
/// </param>
public sealed record RestorePlanItem(
    long? FileId,
    string OriginalPath,
    string TargetPath,
    string Filename,
    long? FileSize,
    string BatchId,
    DateTime RecycledTime,
    RestorePlanItemState State,
    string? Reason,
    RecycleBinItem? RecycleBinItem,
    bool IsDirectory = false);

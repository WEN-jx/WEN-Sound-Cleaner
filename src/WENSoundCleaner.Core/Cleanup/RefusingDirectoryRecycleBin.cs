namespace WENSoundCleaner.Core.Cleanup;

/// <summary>
/// 一个【什么也不做】的目录回收实现：每一次调用都如实返回失败。
///
/// ============================================================
/// 【为什么需要这么一个东西，而不是干脆让接口可空】
/// ============================================================
/// <see cref="IDirectoryRecycleBinService"/> 的生产实现是 Windows 专有的
/// （<c>FileSystem.DeleteDirectory</c> + <c>RecycleOption.SendToRecycleBin</c>），
/// 它待在界面层。而 Core 里的服务（音效包清理、空文件夹清理）需要它才能构造。
///
/// 于是出现一个问题：测试里注入的假回收站通常只实现了
/// <see cref="IRecycleBinService"/>（文件那个），没有实现目录这个。
/// 如果此时让依赖变成 null，Core 的服务就得处处判空 ——
/// 而「判空失败」这种分支是最容易在真实使用中被漏掉的。
///
/// 更好的做法是给一个【默认就是拒绝】的实现：
///   · 服务永远能构造出来，不需要判空；
///   · 万一某个测试或某条路径真的走到了目录回收，得到的是一个
///     【明确的失败 + 一句能看懂的原因】，而不是 NullReferenceException，
///     更不是「静默地什么都没做然后报告成功」；
///   · 它【一个文件都不会动】—— 这是默认行为，最安全。
///
/// ⚠️ 它【不是】一个「假装成功」的实现。假装成功会让界面显示
/// 「已删除 3 个目录」而磁盘上什么都没变 —— 那是最坏的一种错误。
/// </summary>
public sealed class RefusingDirectoryRecycleBin : IDirectoryRecycleBinService
{
    /// <summary>拒绝执行时给出的原因。</summary>
    public const string DefaultReason =
        "当前环境没有提供目录回收能力，已拒绝执行（不会删除任何东西）。";

    /// <inheritdoc />
    public RecycleBinResult SendDirectoryToRecycleBin(string fullPath) =>
        RecycleBinResult.Failure(RecycleFailureKind.RecycleBinFailed, DefaultReason);
}

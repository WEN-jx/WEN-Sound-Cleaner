namespace WENSoundCleaner.Core.Hashing;

/// <summary>
/// Hash 会话的具体实现。和 <see cref="Scanner.ScanSession"/> 一样，
/// 这里没有任何业务逻辑，只把通用任务机制绑定到 Hash 的进度/结果类型上。
/// </summary>
internal sealed class HashSession(long libraryId, IProgress<HashProgress>? progress, TimeSpan progressInterval)
    : Jobs.JobSessionBase<HashProgress, HashResult>(libraryId, progress, progressInterval), IHashSession
{
}

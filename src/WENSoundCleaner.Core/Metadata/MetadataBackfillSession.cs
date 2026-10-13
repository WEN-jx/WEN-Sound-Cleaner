using WENSoundCleaner.Core.Jobs;

namespace WENSoundCleaner.Core.Metadata;

/// <summary>
/// 补读会话。和 <see cref="Hashing.HashSession"/> 一样，
/// 这里没有任何业务逻辑，只把通用任务机制（暂停 / 取消 / 进度节流）
/// 绑定到补读的进度与结果类型上。
/// </summary>
internal sealed class MetadataBackfillSession(
    long libraryId,
    IProgress<MetadataBackfillProgress>? progress,
    TimeSpan progressInterval)
    : JobSessionBase<MetadataBackfillProgress, MetadataBackfillResult>(
        libraryId, progress, progressInterval), IMetadataBackfillSession
{
}

/// <summary>补读会话的对外接口。</summary>
public interface IMetadataBackfillSession : IJobSession<MetadataBackfillResult>
{
}

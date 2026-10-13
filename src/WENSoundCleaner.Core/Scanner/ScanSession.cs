namespace WENSoundCleaner.Core.Scanner;

/// <summary>
/// 扫描会话的具体实现。
///
/// 这里【没有任何业务逻辑】—— 遍历目录、判断增量、写数据库全都在
/// <see cref="AudioScanService"/> 里。本类只负责把
/// <see cref="WENSoundCleaner.Core.Jobs.JobSessionBase{TProgress,TResult}"/>
/// 的通用机制绑定到扫描的进度类型和结果类型上。
/// </summary>
internal sealed class ScanSession(long libraryId, IProgress<ScanProgress>? progress, TimeSpan progressInterval)
    : Jobs.JobSessionBase<ScanProgress, ScanResult>(libraryId, progress, progressInterval), IScanSession
{
}

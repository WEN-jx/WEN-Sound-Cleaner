namespace WENSoundCleaner.Core.Database;

/// <summary>
/// 一条「待计算 Hash」的文件。只取真正需要的三个字段，
/// 比整条 FileModel 轻得多 —— 33 万条记录按批处理时，这个差别很实在。
/// </summary>
public readonly record struct PendingHashFile(long Id, string FullPath, long FileSize);

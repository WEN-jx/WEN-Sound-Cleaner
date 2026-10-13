namespace WENSoundCleaner.Core.Restore;

/// <summary>
/// 只读地解析 Windows 回收站的 $I 元数据文件。
///
/// 本接口【只做一件事】：把 $I 的字节变成 <see cref="RecycleBinItem"/>。
/// 它不移动、不删除、不修改任何东西，也不判断 $R 到底在不在 ——
/// 「能不能恢复」是 <see cref="RestoreService"/> 的判断，不是解析器的。
///
/// 这样切开以后，解析这一层可以拿【真实 dump 出来的字节】做纯单元测试，
/// 一个文件都不用碰。
/// </summary>
public interface IRecycleBinParser
{
    /// <summary>
    /// 解析一个 $I 文件。不抛异常 —— 所有失败都转成
    /// <see cref="RecycleBinParseResult"/>，因为「这个 $I 读不了」是正常情况。
    /// </summary>
    /// <param name="metadataPath">$I 文件的完整路径。</param>
    RecycleBinParseResult TryParse(string metadataPath);
}

namespace WENSoundCleaner.Core.Cleanup;

/// <summary>
/// 把【目录】送进 Windows 回收站的能力。
///
/// ============================================================
/// 【为什么和 IRecycleBinService 分成两个接口，而不是加一个方法】
/// ============================================================
/// 「删一个文件」和「删一个目录」在业务上是两件不同的事：
///
///   文件级（Stage 7 重复清理）：删掉的是重复的【副本】，
///       一个包里的其它文件原地不动；
///   目录级（Stage 9 音效包 / 空文件夹）：删掉的是【整个目录】，
///       连同里面所有文件、子目录、非音频文件一起走。
///
/// 分成两个接口之后，Stage 7 的 <see cref="CleanupService"/> 在类型上
/// 就【不可能】删掉一个目录 —— 它拿不到那个能力。这比写注释管用。
///
/// 两者由同一个类（<c>WindowsRecycleBinService</c>）实现，
/// 所以「本程序唯一会动用户文件的地方」依然是那一个文件，安全审计的口径没变。
///
/// ============================================================
/// 【绝对禁止的实现方式】
/// ============================================================
/// 实现里【不许】出现：
///   · <c>Directory.Delete</c> / <c>DirectoryInfo.Delete</c>（永久删除）
///   · <c>RecycleOption.DeletePermanently</c>
///   · 任何绕过回收站直接抹掉目录的 Win32 调用
/// 只能使用「发送到回收站」语义的 API。
/// （<c>NoPermanentDeleteTests</c> 会扫 src 下的源码来守这一条。）
/// </summary>
public interface IDirectoryRecycleBinService
{
    /// <summary>
    /// 把 <paramref name="fullPath"/> 指向的目录（连同它的全部内容）
    /// 发送到 Windows 回收站。
    ///
    /// 和 <see cref="IRecycleBinService.SendToRecycleBin"/> 一样，
    /// 本方法【不抛异常】—— 所有失败都转成 <see cref="RecycleBinResult"/>。
    /// 一个目录删不掉（被占用、没权限）不该让整批清理中断，
    /// 调用方按返回值逐个目录记账。
    /// </summary>
    /// <param name="fullPath">目录的完整路径。必须是数据库里的路径，不要自己拼接。</param>
    RecycleBinResult SendDirectoryToRecycleBin(string fullPath);
}

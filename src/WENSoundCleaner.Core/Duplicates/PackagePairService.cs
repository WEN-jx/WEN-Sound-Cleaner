using WENSoundCleaner.Core.FolderDiff;
using WENSoundCleaner.Core.Database;

namespace WENSoundCleaner.Core.Duplicates;

/// <summary>
/// 给界面用的「音效包重复」查询服务。
///
/// ============================================================
/// 【为什么又包一层，而不让界面直接调 DatabaseService】
/// ============================================================
/// 和 <c>IFileQueryService</c> / <c>IPackageService</c> 完全同一个理由：
/// <see cref="DatabaseService"/> 是同步的（Microsoft.Data.Sqlite 的驱动就是同步的，
/// 把它包成 async 只是假异步），诚实、好测试；
/// 但界面要的是「点一下按钮，界面不卡」，所以在这一层用 Task.Run
/// 把同步调用挪到线程池上 —— 这是真的把工作搬走了。
///
/// 界面 → 只认 IPackagePairService（异步，不会卡界面）
/// 引擎 → DatabaseService（同步，诚实、好测试）
///
/// ============================================================
/// 【这一层不做任何决策】
/// ============================================================
/// 它只回答「哪些包之间有重复关系」「这两个包具体哪些文件重复」。
/// 「删哪一个包」永远是用户在界面上点出来的 ——
/// 本服务、以及它下面所有的方法里，【没有任何一行代码会挑选或删除东西】。
/// </summary>
public interface IPackagePairService
{
    /// <summary>
    /// 从【已有的精确重复结果】算出所有有重复关系的音效包对。
    ///
    /// ⚠️ 它【不会】重新扫描磁盘，也【不会】重算任何 Hash ——
    /// 完全走 SQL，用的是「精确重复」页早就算好的结果。
    /// 真实库（537,937 行）实测约 5 秒，是一次性的分析动作。
    /// </summary>
    Task<PackagePairAnalysis> LoadAnalysisAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 两个音效包的逐行对照明细。
    ///
    /// ⚠️ 纯只读。结果里出现的音频【不会】被删除 ——
    /// 用户勾选的是包，删的也是包。
    /// </summary>
    Task<PackageComparison> GetComparisonAsync(
        string packagePathA,
        string packagePathB,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 两个音效包的【完整差异】—— 相同 / A 独有 / B 独有 / 内容冲突。
    ///
    /// 它和 <see cref="GetComparisonAsync"/> 的区别是「看全了」：
    /// 那个只取两边共有的重复文件（做清理用），这个把两个包摊开来逐条比，
    /// 所以能回答「谁包含谁」。也是合并的依据。
    ///
    /// ⚠️ 同样纯只读、不扫磁盘 —— 两侧文件清单全部来自数据库。
    /// </summary>
    Task<FolderComparison> GetFolderComparisonAsync(
        string packagePathA,
        string packagePathB,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="IPackagePairService"/> 的实现：把同步的 <see cref="DatabaseService"/>
/// 搬到线程池。
/// </summary>
public sealed class PackagePairService : IPackagePairService
{
    private readonly DatabaseService _database;

    /// <param name="database">数据库服务（同步）。</param>
    public PackagePairService(DatabaseService database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    /// <inheritdoc />
    public Task<PackagePairAnalysis> LoadAnalysisAsync(CancellationToken cancellationToken = default)
    {
        // 故意传 CancellationToken.None：取消由调用方在拿回结果后处理，
        // 这样不会在半途抛 TaskCanceledException 把已经算好的结果丢掉。
        // （和扫描 / Hash / 清理 / 撤销的做法一致。）
        return Task.Run(() => _database.LoadPackagePairAnalysis(), CancellationToken.None);
    }

    /// <inheritdoc />
    public Task<PackageComparison> GetComparisonAsync(
        string packagePathA,
        string packagePathB,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathA);
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathB);

        return Task.Run(
            () => _database.GetPackageComparison(packagePathA, packagePathB),
            CancellationToken.None);
    }

    /// <inheritdoc />
    public Task<FolderComparison> GetFolderComparisonAsync(
        string packagePathA,
        string packagePathB,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathA);
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePathB);

        return Task.Run(
            () => _database.GetFolderComparison(packagePathA, packagePathB),
            CancellationToken.None);
    }
}

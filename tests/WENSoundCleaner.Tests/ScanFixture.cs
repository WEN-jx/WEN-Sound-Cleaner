using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Query;
using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.Tests;

/// <summary>
/// 扫描 / Hash / 查询测试的公共夹具：临时数据库 + 临时目录 + 一个已添加好的音频库。
/// 所有服务都指向临时库，绝不会碰到 E:\WEN Sound Cleaner Data 下的真实数据。
/// </summary>
public sealed class ScanFixture : IDisposable
{
    public ScanFixture()
    {
        Database = new TempDatabase();
        Database.Service.Initialize();

        Directory = new TempDirectory();
        Libraries = new LibraryService(Database.Service);
        Library = Libraries.AddLibrary("测试音频库", Directory.Root);

        // R1：扫描和 Hash 共用【同一个】闸门 —— 这正是生产环境 AppServices 的做法。
        // 各造一个等于完全没有互斥保护（而且不会有任何报错）。
        Gate = new OperationGate();

        Scanner = new AudioScanService(Database.Service, gate: Gate)
        {
            // 测试里关掉进度节流，保证每个文件都能收到进度事件
            ProgressInterval = TimeSpan.Zero,
        };

        Hasher = new AudioHashService(Database.Service, Gate)
        {
            ProgressInterval = TimeSpan.Zero,
        };

        Files = new FileQueryService(Database.Service);
    }

    public TempDatabase Database { get; }

    public TempDirectory Directory { get; }

    public LibraryService Libraries { get; }

    public LibraryModel Library { get; }

    public OperationGate Gate { get; }

    public AudioScanService Scanner { get; }

    public AudioHashService Hasher { get; }

    public FileQueryService Files { get; }

    public DatabaseService Db => Database.Service;

    /// <summary>扫描当前音频库，直接等结果。</summary>
    public Task<ScanResult> ScanAsync(
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => Scanner.ScanAsync(new ScanRequest { LibraryId = Library.Id }, progress, cancellationToken);

    /// <summary>
    /// 【局部扫描】只扫给定的那几个目录，直接等结果。
    ///
    /// 故意不叫 ScanAsync 的重载：那样 <c>ScanAsync(null)</c> 会有歧义
    /// （到底是「不传进度」还是「不传范围」），读代码的人也得停下来想一秒。
    /// </summary>
    public Task<ScanResult> ScanRootsAsync(
        IReadOnlyList<string> scanRoots,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => Scanner.ScanAsync(
            new ScanRequest { LibraryId = Library.Id, ScanRoots = scanRoots },
            progress,
            cancellationToken);

    /// <summary>对当前音频库计算 Hash，直接等结果。</summary>
    public Task<HashResult> HashAsync(
        IProgress<HashProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => Hasher.HashAsync(new HashRequest { LibraryId = Library.Id }, progress, cancellationToken);

    public void Dispose()
    {
        Database.Dispose();
        Directory.Dispose();
    }
}

/// <summary>
/// 同步执行的进度接收器。
///
/// 框架自带的 Progress&lt;T&gt; 在没有同步上下文时会切到线程池异步执行，
/// 测试里这样会有竞态。这个实现直接在后台线程上同步调用回调，结果才是确定的。
/// </summary>
public sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}

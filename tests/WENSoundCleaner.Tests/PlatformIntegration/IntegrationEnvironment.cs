using WENSoundCleaner.Core.Database;
using WENSoundCleaner.Core.Hashing;
using WENSoundCleaner.Core.Jobs;
using WENSoundCleaner.Core.Libraries;
using WENSoundCleaner.Core.Models;
using WENSoundCleaner.Core.Platform;
using WENSoundCleaner.Core.Query;
using WENSoundCleaner.Core.Scanner;

namespace WENSoundCleaner.Tests.PlatformIntegration;

/// <summary>
/// 事件发布测试的运行环境：临时库 + 临时目录 + 接了事件出口的扫描 / 哈希服务。
///
/// ============================================================
/// 【为什么不用现成的 ScanFixture】
/// ============================================================
/// <see cref="ScanFixture"/> 构造的服务【没有】事件出口 —— 它代表「不接入 Platform」
/// 的那条路径，是回归测试的基线。这里要测的是「接入之后」的行为，
/// 必须在构造时就注入 <see cref="IPlatformEventSink"/>，所以另起一个环境。
///
/// ⚠️ 两者都用同一套 <see cref="TempDatabase"/> / <see cref="TempDirectory"/>，
///    真实库与真实音频库一律不参与。
/// </summary>
public sealed class IntegrationEnvironment : IDisposable
{
    public IntegrationEnvironment(out RecordingEventSink sink, bool connectEvents = true)
    {
        Database = new TempDatabase();
        Database.Service.Initialize();

        Directory = new TempDirectory();
        Libraries = new LibraryService(Database.Service);
        Library = Libraries.AddLibrary("接入事件测试库", Directory.Root);

        Gate = new OperationGate();

        sink = new RecordingEventSink();
        Sink = sink;

        IPlatformEventSink events = connectEvents ? sink : NullPlatformEventSink.Instance;

        Scanner = new AudioScanService(Database.Service, gate: Gate, events: events)
        {
            ProgressInterval = TimeSpan.Zero,
        };

        Hasher = new AudioHashService(Database.Service, Gate, events)
        {
            ProgressInterval = TimeSpan.Zero,
        };

        Queries = new FileQueryService(Database.Service);
    }

    public TempDatabase Database { get; }

    public TempDirectory Directory { get; }

    public LibraryService Libraries { get; }

    public LibraryModel Library { get; }

    public OperationGate Gate { get; }

    public RecordingEventSink Sink { get; }

    public AudioScanService Scanner { get; }

    public AudioHashService Hasher { get; }

    public FileQueryService Queries { get; }

    public DatabaseService Db => Database.Service;

    public Task<ScanResult> ScanAsync(CancellationToken ct = default)
        => Scanner.ScanAsync(new ScanRequest { LibraryId = Library.Id }, null, ct);

    public void Dispose()
    {
        Database.Dispose();
        Directory.Dispose();
    }
}

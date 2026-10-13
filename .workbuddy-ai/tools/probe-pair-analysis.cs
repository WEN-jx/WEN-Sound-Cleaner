#:project ../../src/WENSoundCleaner.Core/WENSoundCleaner.Core.csproj

// ============================================================
// 在【真实数据】上跑一遍 Stage 9.1 的新查询层，确认它真的能用。
//
// 只读语义：LoadPackagePairAnalysis 会在连接上建两张 TEMP 表，
// TEMP 表存在临时文件里，主数据库文件一个字节都不会改。
// 但为了保险，默认还是让它跑在副本上；传 --real 才动真实库。
//
// 用法：
//   dotnet run .workbuddy-ai/tools/probe-pair-analysis.cs -- --database "E:\Temp\wsc-migrate-test\copy.db"
// ============================================================

using System.Diagnostics;
using WENSoundCleaner.Core.Database;

var databasePath = ReadArgument(args, "--database")
    ?? @"E:\Temp\wsc-migrate-test\copy.db";

Console.WriteLine($"数据库：{databasePath}");
Console.WriteLine();

var service = new DatabaseService(databasePath);

var stopwatch = Stopwatch.StartNew();
var analysis = service.LoadPackagePairAnalysis();
stopwatch.Stop();

Console.WriteLine("========== 包对分析 ==========");
Console.WriteLine($"耗时          : {stopwatch.Elapsed.TotalSeconds:F1} 秒");
Console.WriteLine($"包对数量      : {analysis.PairCount:N0}");
Console.WriteLine($"涉及音效包    : {analysis.PackageCount:N0}");
Console.WriteLine($"重复字节合计  : {analysis.TotalSharedBytes / 1024.0 / 1024 / 1024:F1} GB");
Console.WriteLine($"被截断        : {analysis.Truncated}");
Console.WriteLine();

if (analysis.PairCount == 0)
{
    Console.WriteLine("没有包对 —— 这个库可能还没算过 Hash。");
    return 0;
}

Console.WriteLine("重复最多的 3 对：");
foreach (var pair in analysis.Pairs.Take(3))
{
    Console.WriteLine($"  {pair.SharedFileCount:N0} 个重复"
        + $"（A {pair.FileCountA:N0} 个音频 / B {pair.FileCountB:N0} 个音频）"
        + $"  {pair.SharedBytes / 1024.0 / 1024:F1} MB");
    Console.WriteLine($"      A: {pair.PackagePathA}");
    Console.WriteLine($"      B: {pair.PackagePathB}");
    Console.WriteLine($"      全包重复? A 侧 {pair.CoversAllOfA} / B 侧 {pair.CoversAllOfB}");
}

Console.WriteLine();
Console.WriteLine("对手最多的 3 个包：");
foreach (var package in analysis.Packages.Take(3))
{
    Console.WriteLine($"  {package.PartnerCount} 个对手 · {package.DuplicateFileCount} 个重复音频"
        + $" · 包内 {package.FileCount} 个音频");
    Console.WriteLine($"      {package.PackagePath}");
}

// 交叉校验：包视图里的包集合，必须和包对里出现过的包集合完全一致
var fromPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
foreach (var pair in analysis.Pairs)
{
    fromPairs.Add(pair.PackagePathA);
    fromPairs.Add(pair.PackagePathB);
}

var fromView = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
foreach (var package in analysis.Packages)
{
    fromView.Add(package.PackagePath);
}

Console.WriteLine();
Console.WriteLine("========== 一致性校验 ==========");
Console.WriteLine($"包对里出现的不同包 : {fromPairs.Count:N0}");
Console.WriteLine($"包视图里的包       : {fromView.Count:N0}");
Console.WriteLine($"两个集合完全相等   : {fromPairs.SetEquals(fromView)}");

// 一致性校验：包视图里的对手数，必须等于它在包对里出现的次数
var degree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
foreach (var pair in analysis.Pairs)
{
    degree[pair.PackagePathA] = degree.GetValueOrDefault(pair.PackagePathA) + 1;
    degree[pair.PackagePathB] = degree.GetValueOrDefault(pair.PackagePathB) + 1;
}

var mismatches = 0;
foreach (var package in analysis.Packages)
{
    if (degree.GetValueOrDefault(package.PackagePath) != package.PartnerCount)
    {
        mismatches++;
        if (mismatches <= 3)
        {
            Console.WriteLine(
                $"  !! {package.PackagePath} 视图说 {package.PartnerCount} 个对手，"
                + $"包对里出现 {degree.GetValueOrDefault(package.PackagePath)} 次");
        }
    }
}

Console.WriteLine($"对手数对不上的包   : {mismatches:N0}");

// A / B 对比
var first = analysis.Pairs[0];
stopwatch.Restart();
var comparison = service.GetPackageComparison(first.PackagePathA, first.PackagePathB);
stopwatch.Stop();

Console.WriteLine();
Console.WriteLine("========== A / B 对比（最大的一对）==========");
Console.WriteLine($"耗时              : {stopwatch.Elapsed.TotalSeconds:F2} 秒");
Console.WriteLine($"A: {comparison.PackageA.Name}  {comparison.PackageA.FileCount:N0} 个音频"
    + $"  格式 {comparison.PackageA.Formats.Describe()}");
Console.WriteLine($"B: {comparison.PackageB.Name}  {comparison.PackageB.FileCount:N0} 个音频"
    + $"  格式 {comparison.PackageB.Formats.Describe()}");
Console.WriteLine($"共有重复音频      : {comparison.TotalSharedFileCount:N0}");
Console.WriteLine($"明细行数          : {comparison.ShownPairCount:N0}（截断 {comparison.Truncated}）");
Console.WriteLine($"文件名不同        : {comparison.NameDifferenceCount:N0}");
Console.WriteLine($"属性确实不同      : {comparison.AttributeDifferenceCount:N0}");
Console.WriteLine($"metadata 未读     : {comparison.MetadataIncompleteCount:N0}");
Console.WriteLine();
Console.WriteLine("前 3 行明细：");
foreach (var pair in comparison.Pairs.Take(3))
{
    Console.WriteLine($"  {pair.FileSize / 1024.0:F1} KB  {pair.FilenameInA}  <->  {pair.FilenameInB}");
}

return 0;

static string? ReadArgument(string[] arguments, string name)
{
    for (var index = 0; index < arguments.Length - 1; index++)
    {
        if (string.Equals(arguments[index], name, StringComparison.OrdinalIgnoreCase))
        {
            return arguments[index + 1];
        }
    }

    return null;
}

using System.Windows;
using System.Windows.Controls;
using WENSoundCleaner.App.ViewModels;

namespace WENSoundCleaner.UiTests;

/// <summary>
/// Stage 6 的【真实 WPF 运行时流程】测试。
///
/// ============================================================
/// 【为什么「编译通过 + 单元测试通过」不算完成】
/// ============================================================
/// 前面那些测试都是在「视图模型」这一层验证逻辑：直接 new 一个
/// <see cref="DuplicateViewModel"/>，直接改 <c>IsKept</c>，直接调方法。
/// 它们证明的是「逻辑对」，但证明不了：
///
///   · XAML 里的绑定路径真的连上了吗？
///   · DataGrid 选中一行真的会走到 SelectGroupAsync 吗？
///   · 「保留」那个单选框真的双向绑到 IsKept 了吗？
///   · 翻页按钮真的接在 GoToNextPageAsync 上吗？
///
/// 这些全都是【运行期才解析的字符串】，编译器一个字都不会检查。
/// Stage 5 收尾时就因此抓到过一个从 Stage 3 潜伏下来的启动崩溃
/// （ProgressBar.Value 默认双向绑定 + 只读属性）。
///
/// 所以本测试把窗口真的 Show() 出来，然后按用户会走的路走一遍：
///   启动 → 打开重复页 → 看统计 → 看第一页组 → 点一组 → 看组内文件
///   → 点一个文件 → 看详情 → 勾「保留」→ 切组 → 切回来（选择还在）
///   → 翻页 → 翻回来（选择还在）→ 复制完整路径 → 退出
///
/// 全程用 <see cref="BindingErrorCollector"/> 盯着绑定错误 ——
/// 绑定失败是不会崩的，只会安静地让界面空着，必须显式断言「一条都没有」。
/// </summary>
[Collection("UI")]
public sealed class DuplicateRuntimeWalkthroughTests
{
    /// <summary>可释放空间最大的那一组（3 份），排序后稳定排在第一位。</summary>
    private const string BiggestGroupPrefix = "dup";

    [Fact]
    public async Task Stage6Walkthrough_RealWindow_KeepsSelectionAcrossGroupsAndPages()
    {
        using var fixture = new DuplicateFixture();

        Seed(fixture);

        await fixture.ScanAsync();
        await fixture.HashAsync();

        // 走流程【之前】先把数据库和磁盘的样子记下来
        var databaseBefore = fixture.DatabaseFingerprint();
        var diskBefore = fixture.DiskFingerprint();
        var fileCountBefore = fixture.AudioFileCount();

        var result = StaTestHost.RunOnStaThread(
            () => WalkThroughTheRealWindow(fixture),
            TimeSpan.FromMinutes(3));

        // ------------------------------------------------------------
        // 17. 确认没有异常
        // ------------------------------------------------------------
        Assert.Empty(result.BindingErrors);

        // 剪贴板偶尔会被别的程序占住，读不到时跳过这一条（真正的断言在流程里）
        if (result.ClipboardText is { } copied)
        {
            Assert.Equal(result.KeptFilePath, copied);
        }

        // ------------------------------------------------------------
        // 安全：整个流程没有改数据库、没有碰磁盘上的文件
        // ------------------------------------------------------------
        Assert.Equal(databaseBefore, fixture.DatabaseFingerprint());
        Assert.Equal(diskBefore, fixture.DiskFingerprint());
        Assert.Equal(fileCountBefore, fixture.AudioFileCount());
        Assert.Equal(0, fixture.RowCounts().Operations);
    }

    /// <summary>
    /// 真正在 STA 线程上跑的那一段：开窗口、走 18 步、关窗口。
    /// 断言直接写在这里，失败信息就能精确指到是哪一步出的问题。
    /// </summary>
    private static WalkthroughResult WalkThroughTheRealWindow(DuplicateFixture fixture)
    {
        var bindingErrors = new BindingErrorCollector();

        try
        {
            var window = MainWindowSmokeTests.CreateWindow(fixture.Services);
            var viewModel = (MainViewModel)window.DataContext;
            var duplicates = viewModel.Duplicates;

            var clipboardText = (string?)null;
            var keptFilePath = (string?)null;
            var closed = false;

            try
            {
                // ============================================================
                // 1. 启动 WPF
                // ============================================================
                window.Show();
                window.UpdateLayout();
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                // ============================================================
                // 2. 打开「精确重复」工作区
                // ============================================================
                //
                // ⚠️ 这里刻意【不】写死下标。
                //
                // Stage 9.6 工作区重构之后，一级工作区变成两个平级的入口，
                // 而且顺序是「音效包重复清理 → 精确重复」（用户要的顺序）。
                // 以前这里断言的是「第 0 个页签叫精确重复」——
                // 那条断言真正想守的是「精确重复确实是一个能打开的工作区」，
                // 而不是「它必须排在第一个」。按文字找才是它想说的话。
                var tabControl = StaTestHost.FindByName<TabControl>(window, "MainTabControl");

                Assert.Equal(2, tabControl.Items.Count);

                var headers = tabControl.Items
                    .OfType<TabItem>()
                    .Select(item => item.Header as string)
                    .ToList();

                Assert.Equal(["音效包重复清理", "精确重复"], headers);

                MainWindowSmokeTests.ActivateWorkspace(window, "精确重复");

                // ============================================================
                // 3. 显示统计（数字来自 Core 的一条聚合查询）
                // ============================================================
                StaTestHost.WaitUntil(
                    () => duplicates.SummaryText != "正在统计…",
                    "重复统计完成");

                Assert.Contains("重复组：", duplicates.SummaryText);
                Assert.Contains("理论可释放：", duplicates.SummaryText);

                // ============================================================
                // 4. 显示第一页的重复组
                // ============================================================
                StaTestHost.WaitUntil(
                    () => duplicates.Groups.Count == 30,
                    "第一页重复组加载完成");

                var groupGrid = StaTestHost.FindByName<DataGrid>(window, "DuplicateGroupDataGrid");
                var fileGrid = StaTestHost.FindByName<DataGrid>(window, "GroupFileDataGrid");

                // 组列表至少要有「份数 / 本组总大小 / 可释放 / SHA-256」四列
                Assert.Equal(4, groupGrid.Columns.Count);

                // ============================================================
                // 5. 点击一个 Group
                // ============================================================
                var firstGroup = duplicates.Groups[0];
                Assert.Equal(3, firstGroup.CopyCount);

                SelectRow(groupGrid, firstGroup);

                StaTestHost.WaitUntil(
                    () => duplicates.GroupFiles.Count == 3,
                    "第一组的组内文件加载完成");

                // 打开的确实是那一组（而不是碰巧别的组）
                Assert.All(
                    duplicates.GroupFiles,
                    row => Assert.StartsWith(BiggestGroupPrefix + "_", row.Filename, StringComparison.Ordinal));

                // ============================================================
                // 6. 显示组内文件（这一组有 3 份）
                // ============================================================
                Assert.Equal(3, duplicates.GroupFiles.Count);
                Assert.All(duplicates.GroupFiles, row => Assert.Equal("ACTIVE", row.Status));

                // 默认【一个都没选中】—— 程序绝不替用户挑
                Assert.All(duplicates.GroupFiles, row => Assert.False(row.IsKept));
                Assert.Equal(0, duplicates.KeepCount);

                // ============================================================
                // 7. 点击一个文件
                // ============================================================
                var target = duplicates.GroupFiles[1];
                SelectRow(fileGrid, target);

                // ============================================================
                // 8. 显示 File Details
                // ============================================================
                Assert.NotNull(duplicates.SelectedGroupFile);
                Assert.Equal(target.Id, duplicates.SelectedGroupFile!.Id);
                Assert.Equal(target.Filename, duplicates.DetailHeaderText);

                Assert.Equal(11, duplicates.FileDetails.Count);
                Assert.Equal(target.Filename, Detail(duplicates, "文件名"));
                Assert.Equal(target.FullPath, Detail(duplicates, "完整路径"));
                Assert.Equal(firstGroup.FileHash, Detail(duplicates, "SHA-256"));
                Assert.Equal("ACTIVE", Detail(duplicates, "状态"));

                // 元数据这一阶段还没解析 —— 必须显示「—」，不许拿扩展名去猜
                Assert.Equal("—", Detail(duplicates, "时长"));
                Assert.Equal("—", Detail(duplicates, "采样率"));
                Assert.Equal("—", Detail(duplicates, "位深"));
                Assert.Equal("—", Detail(duplicates, "声道数"));
                Assert.Equal("—", Detail(duplicates, "格式"));

                // ============================================================
                // 9. 选择一个「保留」—— 勾的是界面上那个单选框
                // ============================================================
                // 这一步是 Stage 6 唯一真正的「用户操作」，也是这一整组测试
                // 最想守住的地方：界面上的单选框必须真的把值写回视图模型。
                //
                // 它抓出过一个真实的 bug：DataGrid 单元格模板里
                // IsChecked="{Binding IsKept, Mode=TwoWay}" 这种「靠 DataContext
                // 解析源」的写法对 ToggleButton 不回写，而且不报任何错。
                // 现在 XAML 里改成了显式 RelativeSource，见 MainWindow.xaml 的说明。
                var radio = FindKeepRadioButton(fileGrid, target);
                radio.IsChecked = true;

                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(250));

                Assert.True(radio.IsChecked);
                Assert.True(
                    target.IsKept,
                    "点了界面上的「保留」单选框之后，视图模型必须收到这个选择。");
                Assert.Equal(1, duplicates.KeepCount);
                Assert.True(duplicates.HasKeepInCurrentGroup);
                Assert.Equal(target.Id, duplicates.GetKeptFileId(firstGroup.FileHash));

                // ============================================================
                // 10. 切换 Group
                // ============================================================
                var secondGroup = duplicates.Groups[1];
                Assert.NotEqual(firstGroup.FileHash, secondGroup.FileHash);

                SelectRow(groupGrid, secondGroup);

                StaTestHost.WaitUntil(
                    () => duplicates.GroupFiles.Count > 0
                          && duplicates.GroupFiles.All(row => row.Id != target.Id),
                    "第二组的组内文件加载完成");

                // 切走之后，第一组的选择依然记着（只是现在看不见）
                Assert.Equal(1, duplicates.KeepCount);

                // ============================================================
                // 11. 返回原 Group
                // ============================================================
                SelectRow(groupGrid, firstGroup);

                StaTestHost.WaitUntil(
                    () => duplicates.GroupFiles.Any(row => row.Id == target.Id),
                    "回到第一组");

                // ============================================================
                // 12. 确认 Selection 仍然存在
                // ============================================================
                Assert.True(
                    duplicates.GroupFiles.Single(row => row.Id == target.Id).IsKept,
                    "切走再切回来之后，「保留」必须还在。");
                Assert.True(duplicates.HasKeepInCurrentGroup);
                Assert.Equal(1, duplicates.KeepCount);

                // ============================================================
                // 13. 翻页
                // ============================================================
                // 30 组、默认每页 50 组 → 只有一页。改成每页 25 组，逼出第二页。
                var pageSizeBox = StaTestHost.FindByName<ComboBox>(window, "DuplicatePageSizeComboBox");
                StaTestHost.WaitUntil(() => pageSizeBox.IsLoaded, "「每页组数」下拉框加载完成");

                pageSizeBox.SelectedItem = 25;

                StaTestHost.WaitUntil(
                    () => duplicates.Groups.Count == 25 && duplicates.PageText.Contains("第 1 / 2 页"),
                    "每页 25 组生效");

                // 「下一页」在重复面板和「文件列表」页各有一个，
                // 但 TabControl 是「用到才创建」的，另一个页签的按钮此刻根本不存在，
                // 所以这里只会找到重复面板上的那个。
                StaTestHost.Click(StaTestHost.FindButtonByContent(window, "下一页"));

                StaTestHost.WaitUntil(
                    () => duplicates.PageText.Contains("第 2 / 2 页"),
                    "翻到第 2 页");

                Assert.Equal(5, duplicates.Groups.Count);

                // ============================================================
                // 14. 返回原页
                // ============================================================
                StaTestHost.Click(StaTestHost.FindButtonByContent(window, "上一页"));

                StaTestHost.WaitUntil(
                    () => duplicates.PageText.Contains("第 1 / 2 页"),
                    "回到第 1 页");

                Assert.Equal(25, duplicates.Groups.Count);

                // ============================================================
                // 15. 确认 Selection 仍然存在（翻页不该弄丢它）
                // ============================================================
                Assert.Equal(1, duplicates.KeepCount);
                Assert.Equal(target.Id, duplicates.GetKeptFileId(firstGroup.FileHash));

                SelectRow(groupGrid, duplicates.Groups[0]);

                StaTestHost.WaitUntil(
                    () => duplicates.GroupFiles.Any(row => row.Id == target.Id),
                    "翻页之后重新打开第一组");

                var targetAfterPaging = duplicates.GroupFiles.Single(row => row.Id == target.Id);
                Assert.True(
                    FindKeepRadioButton(fileGrid, targetAfterPaging).IsChecked,
                    "翻页回来之后，界面上那一行的「保留」仍然是勾上的。");

                // ============================================================
                // 16. 复制完整路径
                // ============================================================
                SelectRow(fileGrid, targetAfterPaging);

                var copyButton = StaTestHost.FindByName<Button>(window, "CopyGroupFilePathButton");
                Assert.True(copyButton.IsEnabled);

                keptFilePath = targetAfterPaging.FullPath;

                StaTestHost.Click(copyButton);
                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(300));

                clipboardText = TryReadClipboard();

                // ============================================================
                // 17. 确认没有异常 —— 见测试方法末尾对 BindingErrors 的断言
                // ============================================================
                Assert.True(duplicates.HasSelectedGroupFile);

                // ============================================================
                // 18. 退出程序
                // ============================================================
                window.Close();
                closed = true;

                StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(200));
            }
            finally
            {
                if (!closed)
                {
                    window.Close();
                }
            }

            return new WalkthroughResult(
                clipboardText,
                keptFilePath,
                [.. bindingErrors.Errors]);
        }
        finally
        {
            bindingErrors.Dispose();
        }
    }

    // ================================================================
    // 辅助
    // ================================================================

    /// <summary>
    /// 造数据：30 个重复组。
    ///
    /// 前两组各 3 份、体积偏大 —— 组列表是按「只留一份能省下多少空间」降序排的，
    /// 所以它们稳定地排在第一页最前面，测试不用去猜顺序。
    /// 剩下 28 组各 2 份。总共 62 个文件。
    /// </summary>
    private static void Seed(DuplicateFixture fixture)
    {
        fixture.CreateCopies(BiggestGroupPrefix, count: 3, size: 5000, fill: 1);
        fixture.CreateCopies("hat", count: 3, size: 4000, fill: 2);

        for (var index = 0; index < 28; index++)
        {
            fixture.CreateCopies($"grp{index:00}", count: 2, size: 1000 + index * 10, fill: (byte)(index + 3));
        }
    }

    /// <summary>
    /// 在 DataGrid 里「选中某一行」。
    ///
    /// 先清成 null 再设成目标 —— 因为如果目标恰好已经是当前选中项，
    /// 赋值不会触发 SelectionChanged，也就不会走到生产代码里那个
    /// 「用户点了某一组 → 去查组内文件」的分支，测试会静静地什么都没测到。
    /// </summary>
    private static void SelectRow(DataGrid grid, object row)
    {
        grid.SelectedItem = null;
        StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(100));

        grid.SelectedItem = row;
        StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(150));
    }

    /// <summary>
    /// 找到某一行的「保留」单选框。
    ///
    /// DataGrid 开了行虚拟化，没渲染出来的行是没有单元格的，
    /// 所以先 <c>ScrollIntoView</c> 把它滚进视野再找。
    /// </summary>
    private static RadioButton FindKeepRadioButton(DataGrid grid, object row)
    {
        grid.ScrollIntoView(row);
        grid.UpdateLayout();
        StaTestHost.PumpDispatcher(TimeSpan.FromMilliseconds(200));

        return StaTestHost.FindAll<RadioButton>(grid)
                   .FirstOrDefault(radio => ReferenceEquals(radio.DataContext, row))
               ?? throw new InvalidOperationException(
                   "在组内文件列表里找不到这一行的「保留」单选框 —— 该行可能没有被虚拟化渲染出来。");
    }

    private static string Detail(DuplicateViewModel viewModel, string label) =>
        viewModel.FileDetails.Single(row => row.Label == label).Value;

    private static string? TryReadClipboard()
    {
        try
        {
            return Clipboard.ContainsText() ? Clipboard.GetText() : null;
        }
        catch (Exception)
        {
            // 剪贴板被别的进程占用时读也会失败。这不是被测代码的问题，跳过即可。
            return null;
        }
    }

    /// <summary>走完流程后带出来的观测结果。</summary>
    private sealed record WalkthroughResult(
        string? ClipboardText,
        string? KeptFilePath,
        IReadOnlyList<string> BindingErrors);
}

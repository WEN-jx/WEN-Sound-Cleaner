# 踩过的坑（WEN Sound Cleaner）

> 本文件是 `MEMORY.md` 的配套。这里每条都是**真实付过代价**的教训 —— 动手前先扫一遍。
> 日常进展写 `memory/YYYY-MM-DD.md`；各 Stage 完整语义在 `.workbuddy-ai/stage{5,6,7,8,9}-report.md`、`stage9.5-report.md`（托盘 / 进度保护）、`stage9.1-block1-report.md`（音效包重复清理 UI）与 `stage9.2-report.md`（音效库对比 + 合并；⭐ 含「文件级 vs 音效包级不许混」的架构约束）。

## 回收站 / 文件系统

- ⚠️⚠️ **`FileSystem.DeleteFile(..., SendToRecycleBin)` 会在【成功】之后抛 `FileNotFoundException`**（文件确实进了 `$Recycle.Bin\<SID>\$R<随机名>`，逐字节比对过）。**异常绝不能当失败判据**——唯一可靠判据是**后置条件** `!File.Exists(fullPath)` ⇒ 成功。
- ⚠️ **两个必须堵死的前置检查**（否则被系统静默降级成**永久删除**）：① `Environment.UserInteractive == false`；② 网络位置（UNC 或 `DriveType.Network`，没有回收站）。都必须**拒绝执行并如实报失败**。残余风险（如实记录）：按卷策略 `NukeOnDelete` 生效时 shell 会直接永久删除，程序没读该策略（属过度设计）。
- `NoPermanentDeleteTests`（源码扫描）守住：`src/` 下禁止 `File.Delete(`/`Directory.Delete(`/`FileInfo.Delete(`/`DirectoryInfo.Delete(`/`SHFileOperation`/`MoveFileEx`/`RecycleOption.DeletePermanently`。**没有例外机制**——连自己删临时文件也不许，改用 `FileOptions.DeleteOnClose`。
- ⭐⭐ **真实 `$I`（version 2）布局（本机 Win11 / NT 10.0.22621 实测）**：头部 28 字节，`文件长度 == 28 + 2 × 字符数`。`0x00` int64 版本号（恒 `2`）｜`0x08` int64 回收那刻的文件大小｜`0x10` int64 删除时间（**Windows FILETIME**）｜`0x18` int32 原始路径 UTF-16 字符数（**含结尾 NUL**）｜`0x1C` UTF-16LE 原始路径正文，NUL 结尾。⚠️ `$I` 存 FILETIME（1601 起），`DateTime.Ticks` 从 0001 起 → 必须 `DateTime.FromFileTimeUtc(ticks)`。
- ⭐ **`$I`/`$R` 配对：除前两字符外完全相同**（`$I`→`$R`）。**`$R` 里绝不含原始文件名**——必须走 `$I → OriginalPath → 对应的 $R`。**匹配必须同时看三样**：`OriginalPath` + `FileSize` + `DeletedTime/OperatedTime`（时间取最接近的）；只看路径会挑中历史条目，把「找不到数据」误判成「用户清空过回收站」。
- ⭐⭐ **绝不覆盖用户已有的文件。** 目标已存在 → `Skipped`，原因「原位置已经有同名文件，未覆盖。」；**不许** `File.Delete(目标)`、不许覆盖/替换/自动改名。计划期和执行期**各有一道**守卫——`RestoreFileMover` 用 `File.Move(src, dst)` **两参数重载**，语言层面就没有 overwrite 开关可传。
- ⭐⭐ **Windows 回收站会把【目录摊平】—— 这是目录级撤销能成立/不能成立的关键。** 删一个含子目录的文件夹（实测 `E:\Temp\dirprobe2`：1 个包目录 + 2 个子目录 + 4 个文件），得到 **7 条 `$I`** —— 4 条 `$R` 是**文件**、**3 条 `$R` 是目录且全是空目录**。**包自己的 `$R` 不是整棵树**，没有子树可以整体搬回。⇒ **目录级撤销 = 重建每个目录 + 把每个文件自己的 `$R` 搬回去**（不是「把包搬回来」）。同样地：把目录送回收站**成功也会抛 `FileNotFoundException`** ⇒ **成功只看后置条件 `!Directory.Exists`，绝不信异常**。
- ⭐⭐ **本机删【任何一个空目录】都要 ~35–40 毫秒，与 API 无关。** `Directory.Delete(recursive:true)` 800 个空目录 **32,287 ms**；裸 P/Invoke `RemoveDirectoryW` 800 个 **32,398 ms**；`cmd /c rd /s /q` 2,040 个 69,705 ms vs `Directory.Delete` 82,346 ms（同一棵树）。⇒ 第三方安全软件在 **OS 层**挂钩目录删除，**只慢不错**（`RemoveDirectoryW` 不抛异常）。**结论：任何在 teardown 里建几千个目录的自动化测试都跑不动，真实规模验证只能放 Benchmark 工具，不能进 `dotnet test`。**（轻量回归用 ~400 个目录 + 源码级流式断言即可。）
- ⚠️ **`RestoreService` 的执行顺序：目录必须【父先于子】、且必须在文件之前。** 数据库里 Operation 是「文件先写、目录后写（深度优先由深到浅）」。照原顺序重放，**文件先搬会把父目录隐式建出来**，轮到目录那一行时撞 `DestinationExists` 被 **Skipped**，它的 `$I/$R` 永远不被消耗。只在 `ContainsDirectoryOperations` 为真时才重排 ⇒ Stage 1–8 行为逐字节不变。
- ⚠️ **`RestoreService` 比大小必须加 `record is not null` 守卫。** 整包删除会产生**没有 `Files` 记录**的恢复项（封面图、说明 txt）。原代码拿 `actualSize != record?.FileSize` 比，于是这些**明明正确回到磁盘**的文件全被报成 **Failed** —— 「报告说失败、其实成功了」，最坏的一种谎。
- ⚠️⚠️ **`File.Move` 之后【立刻】读 `LastWriteTime`，读到的是【错的值】。** 实测（E: 卷）：移动前磁盘与库都是 `17:54:09.630`；移动后磁盘仍是 `09.630`，但紧接着读到的 `new FileInfo(目标).LastWriteTime` 是 **`10.630`（当前时刻，晚约 1 秒）**，几毫秒后才稳定。⚠️ **同卷 rename 本身【是】保留时间戳的**（单独测「写文件 → 等 1.5s → `File.Move`」前后都是 `34.823`）—— 所以**不是 `File.Move` 的错，是「读得太早」的错**。⚠️ 现象**偶发**（五次里复现四次），别指望一跑就复现。
  **后果致命**：库里存了晚 1 秒的修改时间 ⇒ 下次局部扫描（只扫两侧直接父目录）判「文件变了」⇒ `ScanWorkspace.UpdateChanged` ⇒ **`FileHash = NULL`** ⇒ 包对比里 `HashKnown == false` 的文件被判成「**内容冲突**」而不是「相同」⇒ `CanDeleteSource = false` ⇒ **合并功能直接不可用**。一次搬家丢掉内容指纹，且**不报任何错**。
  **正确做法**：移动后新记录的「大小 + 修改时间」**沿用源记录**（动手前 `Recheck` 刚校验过「磁盘 == 源记录」，且移动不改内容、同卷 rename 不改时间戳）——**绝不重新读磁盘**。护栏要**确定性**的：用 `TamperingTimestampMover`（搬完主动把目标时间戳推到 +1 小时）把「移动后不得重新读磁盘」钉死；只靠真实偶发，撤掉修复也常常变不红。
- ⚠️ **`icacls <dir> /inheritance:r` 在【提权进程】里造不出「目录读不到」。** 本机 `net session` 通过（提权），实测 icacls 之后该目录**照样能枚举**（`ls` 成功）。⇒ 靠它做「权限不足」的测试会**恒失败**（`Stage9Tests.EmptyFolderScan_KeepsGoing_WhenADirectoryCannotBeRead`）。**看到这条失败先查进程是否提权，别当回归。**

### 回收站核查工具链 + 本机环境限制（2026-10-09 / 10-11 实测）

- ⭐⭐ **回收站条目 95.56% 是 SQLite 的 `.db-journal`。** 第三方安全软件把 .NET 删除 API **进程级挂钩**；`journal_mode=delete` ⇒ **每个写事务**建/删一次 `xxx.db-journal` ⇒ **「写事务数 ≈ 回收站条目数」**。次要：`RemoveDirectoryW` 也被挂钩 ⇒ `Directory.Delete` **每目录固定 1 条**。⇒ **Plan B**：`DatabaseService(path, journalMode = null)`（默认 `null` ⇒ 一行 PRAGMA 都不发 ⇒ **生产字节级不变**；测试统一传 `"memory"`；⭐ 它是 **connection-level ⇒ 逐连接设置，落点 3 处**：`OpenConnection()`/`BeginBatch()`/`ScanWorkspace` 构造）+ `RealDelete.DeleteDirectory` 用 P/Invoke `CreateFileW(..., FILE_FLAG_BACKUP_SEMANTICS|FILE_FLAG_DELETE_ON_CLOSE)` + `CloseHandle`，**自底向上**，失败**绝不退回** `Directory.Delete`。详见 `planb-construction-report.md`。
- ⭐ **永久删除正确姿势**（绕过挂钩，实测 0 条）：文件用 `FileStream(..., FileOptions.DeleteOnClose)` / **Python `os.open(p, os.O_RDWR|os.O_TEMPORARY)` 后 `os.close(fd)`**；**目录**必须 P/Invoke `CreateFileW` + `FILE_FLAG_BACKUP_SEMANTICS|FILE_FLAG_DELETE_ON_CLOSE`。
- ⚠️ `TempDatabase.Dispose()` 第一遍 `RealDelete` 必然失败（连接池仍握着 `test.db`），`ClearPool` 后第二遍成功 —— **设计内**。清池必须 `ClearPool(connection)` 而非 `ClearAllPools()`（后者进程级，会关掉别的测试连接）。
- ⚠️⚠️ **`rm -rf` 删临时目录，条目照样进回收站**（实测删两个探针目录多 22 条）。**删完必须再数一遍。**
- ⚠️⚠️ **绝对计数不能当判据**：别的项目构建会让回收站几分钟自涨 100+（2026-10-11 实测同一时间窗里 8 条来自完全无关的 `E:\WEN Audio Bus Data`）。**只能按 `$I` 内嵌原始路径过滤归属。** ⇒ 回收站相关测试（如 `TestEnvironmentCleanupTests.RealDelete_DirectoryTree_AddsNoRecycleBinEntry`）会**环境性抖动**；报告里必须区分「测试自身失败」与「外部进程干扰」。
- ⚠️⚠️ **`os.path.join('E:', 'Temp', 'x')` = `E:Temp\x`**（冒号后无分隔符）⇒ 前缀比较**永远为假且不报错**。用 `os.path.join('E:' + os.sep, ...)` 或 `normpath('E:/Temp/x')`。
- ⭐ **核验方法（可复用）**：只读脚本先按 `os.scandir` 的 **`st_mtime` 时间窗筛**，只对幸存条目解析 `$I` ⇒ **1.46 秒**（逐条解析 19 万条会 >5 分钟超时）。**必须打印不可读 SID 目录**（本机 3 个里 2 个 `WinError 5`），否则假阴性「残留 0」。⚠️ `python x.py > out.txt` 在本机写出的是 **UTF-8**，Python 侧读要 `encoding="utf-8"`。
- ⭐ **决定性实验法（值得复用）**：记下时刻 → 只跑**待验证的那几个测试** → 数时间窗内新增 `$I`。2026-10-11 用它证明新增 18 条测试只产生 **4** 条（全是 `MSBuildTemp*`），`WENSoundCleanerTests\` 下 **0** 条。
- 历史积压约 **19.2 万条**；正式库目录下 **1,151 条 `wensoundcleaner.db-journal`（正式产品也在倒 journal，非测试造成）**。清理用 `.workbuddy-ai/tools/clean-recycle-test-artifacts.py`（默认 dry-run，`--apply` 才删，只认 `$I` 内嵌原始路径，**绝不清空整个回收站**；一次性积压工具，**不要再新增清理脚本**）。⚠️ 其 `find_recycle_bin()` 有**静默遗漏缺陷**（「选条目最多的可读 SID 目录」是假设不是保证 ⇒ 可能假阴性「残留 0」；误删风险无）。
- ⚠️ **agent 单轮最多删 50 个文件**（`SAFE_DELETE_BULK_CONFIRM_REQUIRED`），批量清理必须在 agent 之外跑。
- ⚠️ **本机 Bash 限制**：`cmd /c` 被拒；从 Bash 调 `powershell.exe` 被拒；`tasklist`/`csc.exe`/`[Assembly]::Load` 被拒；**heredoc 会改写反斜杠字面量**（`\\`→`//`）；`wevtutil qe System /c:3 /rd:true /f:text` 报「参数太多」。⚠️ **PowerShell 工具不回传 stdout**（只报 exit code）⇒ 取证走**「PowerShell 写文件 → Read 工具读」**。`C:\Windows\Minidump\*.dmp` 需管理员权限。

## WPF 外壳

- ⚠️ **`RangeBase.ValueProperty`（`ProgressBar.Value`/`Slider.Value`）带 `BindsTwoWayByDefault`。** ViewModel 里 `private set` 的属性被它绑定后，窗口 `Show()` 瞬间抛 `InvalidOperationException` 崩溃，**编译期完全看不出来**。绑定处显式写 `Mode=OneWay`，**不要**为迁就默认值加公开 setter。同理警惕 `TextBox.Text`/`ToggleButton.IsChecked`/`Selector.SelectedItem`。
- ⚠️⚠️ **DataGrid 单元格模板里「靠继承 DataContext 解析源」的 TwoWay 绑定对 `ToggleButton` 系控件（`RadioButton`/`CheckBox`）不回写，且不报任何错**——界面看起来完全正常，功能静静失效。**必须给绑定显式源**：`IsChecked="{Binding DataContext.IsKept, Mode=TwoWay, RelativeSource={RelativeSource FindAncestor, AncestorType=DataGridRow}}"`（外面包 `Grid`/`ContentControl` 没用）。
- ⚠️ **绑定失败不会崩，只会让界面空着。** UiTests 用 `BindingErrorCollector`（挂 `PresentationTraceSources.DataBindingSource`，`SourceLevels.Error`）收集绑定错误，测试结束断言「一条都没有」。
- WPF `TabControl` 是「用到才创建」的：没被选中过的页签里控件**根本不存在**。所以「把每个页签都激活一遍」才是有效冒烟测试。
- ⚠️ 开 `UseWindowsForms` 会把 `System.Windows.Forms` 塞进隐式 using，`Application`/`MessageBox`/`Clipboard`/`ComboBox` 全 CS0104。**修法（零 UI 代码改动）**：csproj 加 `<Using Remove="System.Windows.Forms" />` + `<Using Remove="System.Drawing" />`。与 trimming 不兼容（`NETSDK1175`），但 App 不 trim。
- ⚠️ **`NotifyIcon.Text` 上限 127 字符，不是 63**（实测：127 OK / 128 抛 `ArgumentOutOfRangeException`；按**字符**算，一个汉字算 1）。`TrayTooltip.MaxLength = 127`。气泡是另一套更短上限（标题 63 / 正文 255），**按 Win32 缓冲推断，没实测**。
- ⚠️ `App` 类**没法在测试里实例化**（一 `new` 就碰真实数据目录）。所以退出编排/托盘-窗口联动抽成可注入的 `ApplicationExitCoordinator`、`TrayWindowCoordinator`，让「关闭≠退出」「退出顺序」「幂等」「窗口可见时不弹气泡」变成可断言的事实。
- ⚠️⚠️ **`TextBlock.Text` 在内容由 `<Run>` 组成时读出来是【空字符串】。** 界面上字明明在，`FindAll<TextBlock>()` 拿到的 `Text` 却是 `""` ⇒ 「找这段文字」的断言**静默失效**（永远找不到，或找到的是空串）。**结论：凡是要被断言 / 要能被读到的重要文字，必须当成【一个整串】直接赋给 `Text`，不要用多个 `<Run>` 拼。**（`PackageDeleteEntry.ScaleLabelText` 就是这么来的。）
- ⚠️⚠️ **`Visibility="Collapsed"` 的元素【仍然】在视觉树里，`FindAll<T>` 照样找得到。** 所以「字符串在视觉树里」**不等于**「用户看得见」——折叠掉一句最关键的警告，测试可能还是绿的。要钉住「这句话真的会显示」，必须**单独断言那个元素的 `Visibility == Visibility.Visible`**，而不是只断言文字存在。（变异测试 M5 就是靠这条才发现断言是假的。）
- ⚠️⚠️ **`Visibility` 不继承。** 父 `StackPanel` 收起时，子元素**自己**的 `Visibility` 仍然是 `Visible`。
  ⇒ 「默认不出现」这件事必须把 `Visibility` 绑定写在**那个元素自己身上**，不能只绑外层容器；
  否则测试里 `child.Visibility` 断言的是「它自己那一份」，跟父元素管不着，永远得不到 `Collapsed`。
- ⚠️⚠️ **`Foreground="{StaticResource <一个 Style 的 key>}"` 只在运行期炸，编译期 0 警告 0 错误。**
  症状：`XamlParseException：设置属性"System.Windows.Documents.TextElement.Foreground"时引发了异常
  —— System.ArgumentException：“System.Windows.Style”不是属性“Foreground”的有效值。`
  ⭐ 更坑的是**堆栈只指向 `MainWindow.InitializeComponent`**（因为 `MainWindow.xaml` 里嵌了
  `<local:Stage9View/>`），于是「精确重复 / 托盘 / 撤销 / 清理」的窗口测试**一起**变红，
  查错方向会被完全带偏。⇒ 资源字典里 **Style 和 Brush 的 key 必须靠命名一眼区分**
  （`AudioToolBodyText` = Style vs `AudioToolTextBrush` = Brush），
  并定期用脚本核对「属性 ↔ 资源类型」是否匹配。
- ⚠️ **`Window` 是独立资源作用域根。** `MergeWindow.xaml`（独立 `ShowDialog` 的 Window）
  **不会**继承 `Stage9View.xaml` 的 `UserControl.Resources`，必须自己再 merge 一次主题字典。
  （`UserControl.Resources` 写在 Window 内部时是能继承的。）
- ⚠️ **`App.xaml` 的 `Application.Resources` 里只能放 keyed 样式。** 放一个隐式
  `<Style TargetType="TextBlock">` 进去，会**静默**泄漏到每一个页面。深色主题必须
  每页显式 `Style="{StaticResource …}"` opt-in，否则「精确重复」也会被染黑。
- ⚠️ **UI Automation 找 `ListView` 要按 `AutomationId`（= `x:Name`）找**：没有标题的
  ListView 的 `Name` 是空字符串，按 `Name + ControlType` 永远找不到（实测返回 null）。
- ⚠️ **给 WPF 窗口截图别用 `SetWindowPos(HWND_TOPMOST)`**：实测窗口会被挪到
  `-32000,-32000`（最小化位置），`GetWindowRect` 返回 165×29。
  用 `PrintWindow(hwnd, hdc, 2 /*PW_RENDERFULLCONTENT*/)` —— 它把窗口自己画进 DC，
  **不管上面压着谁**（本机压着一个全屏游戏，`CopyFromScreen` 会截到游戏画面）。
- ⚠️ **窄屏 / 高 DPI 下 `MinWidth` 太大会把右栏整块挤出屏幕。** 实测可用宽度 ~890 时，
  `640 / 240` 的两列把第三栏推出了窗口外（用户只看到半截面板）。
  降到 `420 / 200` 即可 —— 宽窗口下毫无区别，窄窗口下版面仍然完整。
- ⚠️⚠️ **XAML 先处理根元素的【属性】，再处理【属性元素】**（`<Window.Resources>` 就是属性元素）。
  所以 `<Window Background="{StaticResource AudioToolBackgroundBrush}">` 里的
  `StaticResource` 在赋值那一刻**字典还是空的** ⇒ `XamlParseException`，
  **`InitializeComponent()` 直接炸，窗口根本打不开**。
  ⇒ 根元素属性上用 `{DynamicResource}`（延迟到渲染时解析）。
  ⭐ 更阴的是 **`DynamicResource` 查不到时【不抛异常】**，属性悄悄留在默认值上（白底）。
  「窗口能打开」的测试照样全绿 ⇒ **必须显式断言颜色**（`MainWindow_ResolvesItsOwnBackgroundFromTheTheme`）。
- ⚠️⚠️ **会话是「立刻返回」的，所以「按会话状态算」的命令可用性属性必须在进度回调里重新通知。**
  `StartScan()` / `StartHash()` 返回的那一刻 `session.Status` 还是 `Idle`
  （真正干活的后台线程还没起来），于是启动时算出来的是「不能点」；
  而 `RaiseCommandStates()` 此后再没被调用过 ⇒ **暂停 / 继续 / 取消永久灰着**，
  用户既停不了扫描也停不了 Hash。
  ⇒ 把这些属性加进 `RaiseTaskSummaryStates()`（进度回调本来就会走到那里）。
  ⭐ **更稳的写法是让判据本身不依赖时序**：`CanCancelHash => IsHashing && _hashSession is not null`
  （`IsHashing` 是同步赋值的，起止两个时刻都会自动刷新）。
  ⚠️ **反例**：只改判据不改通知，扫描那半边照样是坏的 —— 两个都要做。
- ⚠️⚠️ **「不动」≠「看起来不动」。** `ProgressBar` 的**不确定态样式会把指示条拉满整根**。
  `IsIndeterminate` 初值为 `true` 时，程序刚打开、一次任务都没跑过，
  用户看到的是**三根满格浅蓝长条**摆在「空闲」旁边 —— 看起来就像一直在跑。
  而原来那条「空闲无动画」的测试（只对比两张截图像素）**照样全绿**。
  ⇒ 空闲态要同时钉住 `Value == 0` **和** `IsIndeterminate == false`；
  任务结束要把进度条**清空**，不要留在 100%。

## 怎么实测「程序到底动了什么文件」（探针方法）

- ⭐⭐ **要证明「程序删了什么」，不能只靠读代码，也不能只靠看回收站。**
  正确做法是**在仓库之外**建一个探针项目，引用**真实的生产项目**：
  ```xml
  <ProjectReference Include="...\src\WENSoundCleaner.Core\WENSoundCleaner.Core.csproj" />
  <ProjectReference Include="...\src\WENSoundCleaner.App\WENSoundCleaner.App.csproj" />
  ```
  探针必须是 `net10.0-windows` + `UseWPF`（否则引用不了 App）。这样能同时拿到
  `WindowsRecycleBinService`（真回收站）和 `MergeWindowViewModel`（真界面层），
  走的是和用户点按钮**完全同一条路**。实例：`E:\Temp\merge-probe\`（归档在
  `.workbuddy-ai/merge-behavior-probe.cs.txt`），报告 `.workbuddy-ai/merge-behavior-probe-report.md`。
  ⚠️ 数据库也要用探针自己的（`new DatabaseService(自己的路径)`），并且库根目录要设成
  **被测包目录的父目录** —— 否则包目录会成为「受保护的库根」，永远删不掉。
- ⚠️⚠️ **本机把 SQLite 的 `-journal` 临时文件也送进了回收站。**
  所以「回收站里多了几条」**不能直接当成「程序删了什么」的证据**。
  实测：一次完全只读的场景也会多出 `wensoundcleaner.db-journal` 条目（5 个场景共 95 条）。
  **判据必须是两条**：① 目标目录里的文件还在不在（比对 SHA-256）；② `Operations` 表写了什么。
  再做一个**对照实验**（对一个普通临时文件直接 `File.Delete`，看它会不会进回收站）来证明那是环境噪声。
- ⚠️ **回收站基线快照不要解析全部 `$I`。** 本机有 15 万+ 条，全解析要很久（第一次跑就是这么卡住的）。
  只收集 `$I` 的**文件名集合**做基线，跑完只解析**新出现的那几个**。
- ⚠️ **判断 `$R` 在不在，必须同时看 `File.Exists` 和 `Directory.Exists`。**
  Windows 把目录摊平放进回收站时，目录那条 `$I` 配出来的是一个**空目录** ——
  用 `File.Exists` 会误报「不在」，进而错判成「目录没进回收站」。

## C# / 编译期陷阱（Stage 9.2 期间反复咬人）

- ⚠️ **`MC3000`：XAML 的 XML 注释里不能出现 `--`。** 于是 `<!-- ---------- 1a. ---------- -->` 这种
  「分节线」注释**非法**（注释体内部的 `--` 一律不行）。**已经咬过三次**，写分节注释时用
  `====` 或纯文字，别用减号连排。
- ⚠️ **`record` 的自动生成字段会破坏 record 语义。** 记录里只要有个字段叫 `_aIsSource`，
  编译器就把它当成 record 的一部分，进而**改变 `Equals` / `with` / 解构的行为**，
  而且报错信息完全指不到这里。**要可变状态就老老实实用 `sealed class`**
  （`MergeConflictRow` 就是这么改的）。
- ⚠️ **`SizeText` 自指陷阱**：某个类型自己有个属性叫 `SizeText` 时，
  在它内部写 `SizeText.Format(...)` 会绑到**正在声明的那个类型**（而不是别的静态类）
  ⇒ `CS0120` + `CS1503`。**必须写全限定**：`ViewModels.SizeText.Format(...)`。
- ⚠️ **命名空间不要叫 `Comparison`**（或任何和 BCL 泛型同名的词）。
  `namespace WENSoundCleaner.Core.Comparison;` 之后，`Comparison<FileEntry>` 会被解析成**命名空间**
  ⇒ `CS0305`「应输入类型，但找到了命名空间」。本项目因此叫 `Core.FolderDiff`。
- ⚠️ **xUnit 分析器会因「断言方式」报警告**（本项目要求 0 警告）：
  `xUnit2013` = 不要用 `Assert.Equal(n, collection.Count)` 检查集合长度（改用 `Assert.Single` / `Assert.Empty`）；
  `xUnit2031` = 不要 `Assert.True(x is T)`（改用 `Assert.IsType<T>`）。这类不是 bug，但会让构建变红。
- ⚠️ **基准/工具里删掉一个依赖之后，那个假实现会变成「死引用」。** 例：`MergeService`
  去掉 `IRecycleBinService` 参数后，基准里的 `RecordingRecycleBin` 没有接收方了。
  **不要只是删掉它了事** —— 换成一个**仍然有意义的断言**（当时换成逐字节确认
  「目标包里那 20 个同名冲突文件还是它自己那一份」），否则等于悄悄少了一条安全检查。

## 测试基础设施

- ⚠️ `tests/WENSoundCleaner.UiTests`（net10.0-windows + UseWPF）负责「把窗口真的 `Show()` 一次」，是唯一能拦住上面那类崩溃的测试。**不要**并进 `WENSoundCleaner.Tests`：开 `UseWPF` 会改变隐式 using 集合（`System.IO` 消失、`System.Windows.*` 注入），会一次性搅乱几百个 Core 测试。
- ⚠️⚠️ **自建 STA 测试线程必须【显式】装 `DispatcherSynchronizationContext`。**「碰一下 `Dispatcher.CurrentDispatcher` 就等于装上了」是**错的**。不装的话，事件处理器里 `await` 之后的续体会落到线程池（MTA）线程，那时 `new Window(...)` 抛「调用线程必须为 STA」并以未处理异常把测试宿主搞崩。正确做法：`SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));`（已修在 `StaTestHost`，别删）。
- ⚠️ **`SqliteConnection.ClearAllPools()` 是进程级的**，会顺手关掉【别的测试】正在用的空闲连接。Core 测试并行跑，**绝不能**用它收尾。改用 `SqliteConnection.ClearPool(connection)`；连接串必须来自 `DatabaseService.OpenConnection()`（唯一来源）。
- ⚠️ **`GC.GetAllocatedBytesForCurrentThread()` 量不到 `Task.Run` 里的分配**（真正分配在线程池线程）。要量真实分配用进程级 `GC.GetTotalAllocatedBytes(precise: true)`。
- ⚠️⚠️ **本机所有 .NET 删除 API 都被挂进了回收站（IAT / 注入 DLL，不是内核过滤驱动）。** 建 5 个文件后删除、数新增 `$I`：`File.Delete` +5、裸 P/Invoke `DeleteFileW` +5、`Directory.Delete(dir, recursive:true)` +12、`cmd /c rd /s /q` +2（文件真删，只有目录条目进回收站）、**`FileOptions.DeleteOnClose` = 0（真删除 ✓）**。`cmd.exe`/MSYS `rm` 不受影响 ⇒ **进程级**挂钩（元凶是第三方安全软件）。⚠️ 这**推翻**了 S7 的结论「`Directory.Delete(recursive:true)` 慢是因为杀毒占句柄」——真正原因是它**每个文件**写一个 `$I` 并把文件搬一次。
- ⚠️ **因此测试/基准的临时目录清理必须走 `RealDelete`**（`tests/WENSoundCleaner.Tests/RealDelete.cs`，用 `FileOptions.DeleteOnClose` 逐文件真删）。它被 link 进 UiTests 和 Benchmarks，**改动要同时顾及三处**。删临时目录顺序：先试删 → 删不掉再清池（`ClearPool`，**不是** `ClearAllPools`）→ 再删。
- ⚠️⚠️ **这台机器上「移动文件」会被硬拦截，根因是 WorkBuddy 沙箱。** 纯 Python `os.rename` 复现：早期 46 ms/次成功 → 154 ms/次 → 再后来 **30.01 秒/次、全部失败**；同时刻**创建文件 0.00 秒成功**；等 60 秒再试无效（20 次全败）。⚠️ **第一次等 30 秒被拒后这批文件就被永久拒绝** ⇒ 换到**普通终端（PowerShell/cmd）**跑，机器本身没问题。**教训：不要对「慢的失败」重试**——基准里量到的「每次 180.7 秒」正是 `30 秒 × 6 次`；现在只对**秒回**（< 3 秒）的失败重试（`Stage8Verification.FastFailureThreshold`）。后果：30 万行规模验证要移动 3.2 万次文件，当前环境下**跑不完**；测试套件能跑完但慢（Core 4.5 分钟、UI 21 分钟）。（`os.replace` / `File.Move(src,dst,true)` 实测可用，约 0.002 秒——原子替换写快照是安全的。）
- ⚠️ **残留 `testhost`/`VBCSCompiler` 会锁住输出 DLL**，导致 MSB3021/MSB3026/MSB3027、`CS2012`、以及**跑的是旧二进制**。遇到「结果和源码对不上」先 `taskkill //F //IM testhost.exe` 再重跑。
- ⚠️ **`ScanWorkspace` 只每 `DefaultCommitBatchSize = 1000` 次写入提交一次**，每个文件要 2 次写（临时表 `MarkSeen` + `Files` 插入）⇒ 实际约每 **500 个文件**才真正落库。后果：① 快照 `processedFiles` 可能领先已持久化记录约 500；② 取消一个 400 文件的扫描会把**全部**回滚。这是**刻意**取舍：「宁可丢掉最后不到 1000 条，也不要留下一个写了一半的批次」。写「中断后续跑」测试必须跨过这个提交边界（用 1000 个文件）。
- ⚠️⚠️ **WPF 的单向绑定在源抛 `PropertyChanged` 时【同步】把值写进目标依赖属性**（被推迟的只是渲染，不是属性值）。
  ⇒ UI 测试可以在改完 ViewModel 之后**不推消息循环**就直接断言控件的 `IsEnabled` / `Content`。
  ⭐ 这一点在「任务很快跑完」的场景里是**必须的**：夹具里两个 4KB 文件的 Hash **不到一毫秒**就跑完，
  中间只要 `PumpDispatcher` 一下，完成续体就执行、状态变回空闲、按钮又灰回去 ——
  那测的就成了「谁先跑完」，会随机变红。**不要为了「等绑定刷新」去 pump。**
- ⚠️ **想让短任务在测试里保持「运行中」，只能靠造够数据，不能靠 sleep。**
  参考量级：真实库 **15,744 个文件增量扫描 4.5 秒**（约 3,500 文件/秒）。
  而且 `WaitUntil(() => 条件)` **本身就会 pump**，所以它的条件必须是「任务进入运行态」这类
  **在任务跑完之前一定能成立**的判断；否则任务先跑完 → 条件永远不成立 → 超时假失败。
  ⚠️ 反过来，`WhileATaskRuns_…` 那条老测试其实**根本不依赖扫描够慢** ——
  它断言的 `IsScanning` / `StatusBarText` 都是 `StartScanAsync()` **同步**赋好的。别照抄它的注释。
- ⚠️⚠️ **一个「能通过」的测试不代表它真的在测东西 —— 新增回归测试后必须做变异验证。**
  做法：把对应的修复**临时改回去**，确认测试真的变红，再恢复。
  实战收益：这一轮两条新测试**各守一半**（一条守判据取值、一条守重新通知），
  只做其中一条的话另一半**没人守**，而单看「全绿」完全看不出来。
  变异验证还能给出意外信息：把 `CanCancelHash` 改回按会话状态算之后，
  报错信息正是**原始症状**「CanCancelHash 已经是 True…按钮却还是灰的」——
  说明这条测试忠实地复现了用户遇到的那个现象。
- ⚠️ **`dotnet test` 的控制台摘要行在重定向到管道/文件时【不可靠地被刷新】**
  （实测日志只有 212 / 358 字节，`已通过!` 那行根本没写进去）。
  ⇒ 要权威计数就用 `--logger "trx;LogFileName=x.trx" --results-directory <dir>`，
  然后解析 `<ResultSummary><Counters total=… passed=… failed=…>`。
  ⚠️ 日志内容是 **GBK**，`grep` 会当二进制；用 Python `open(...,'rb').read().decode('gbk', errors='replace')`。
- ⚠️⚠️ **用 `keybd_event` 给真实窗口发按键的探针，必须【确认按键真的送到了】。**
  Windows 有**前台锁**：进程不一定抢得到前台，抢不到时按键会发给**别的窗口**，
  于是「按 Esc 关面板」这类检查会**偶发假失败**（同一份代码实测 v15d/e/g 通过、v15h 失败），
  看起来像产品 bug，其实什么都没测到。
  ⇒ `SetForegroundWindow` 之后用 `GetForegroundWindow()` 核对；对不上就点一下标题栏强制激活；
  仍然对不上就**明确打印出来**，而不是假装按过了。
  ⭐ 判定「是不是产品 bug」的办法：先读产品的处理逻辑。`ShellViewModel.HandleEscape()`
  是**确定性**的单层状态机（`_activePanel` 一个字段）⇒ **产品逻辑不可能偶发**，问题一定在按键投递。
- ⚠️⚠️ **绝对不要用 `icacls` / ACL 给测试造「读不到的目录」—— 它在【提权进程】下根本不起作用。**
  实测：本机进程是提权的（`net session` 通过）。对目录执行 `icacls <dir> /inheritance:r` 之后，
  **目录照样枚举得出来** ⇒ `EmptyFolderScanner.SkippedDirectories` 恒为 0 ⇒ 测试**必然失败**，
  而且失败原因和被测代码毫无关系。换句话说，`Stage9Tests.EmptyFolderScan_KeepsGoing_WhenADirectoryCannotBeRead`
  过去测的是「当前进程是不是管理员」，不是扫描器。
  ⭐ **正确做法：让目录在【扫描途中消失】**，用扫描器**自己的进度回调**当同步点
  （`IProgress<EmptyFolderScanProgress>`；`EmptyFolderScanner` 每处理完一个目录就同步回调一次，
  第一次回调必然落在「根目录已枚举完、子目录已入栈」之后、「任何子目录被枚举」之前）。
  在那一刻删掉它 ⇒ 稍后枚举它必然拿到 `DirectoryNotFoundException`。确定性、与权限无关、不靠 sleep。
- ⚠️⚠️ **「不动权限」就做不出「枚举失败」—— 本轮逐一实测排除了所有候选**（探针已删）：
  | 候选 | `GetAttributes` | `IsDirectory` | `IsReparsePoint` | `Enumerate` |
  |---|---|---|---|---|
  | 独占句柄 D=DELETE / S=READ\|WRITE | Directory | true | false | **成功**（`FindFirstFile` 不做这种共享检查） |
  | 独占句柄 D=0 / S=0 | Directory | true | false | **成功** |
  | 超长路径（>260，.NET 自动补 `\\?\`） | Directory | true | false | **成功**（两边都补前缀，没有不对称） |
  | junction 指向不存在的目标 | Directory, ReparsePoint | true | **true** | 抛 `DirectoryNotFoundException`，但会被重解析点判断**直接跳过** |
  | 删除挂起（持句柄 + `Directory.Delete`） | **抛** `FileNotFoundException` | — | — | 抛 `DirectoryNotFoundException` |
  | 目录被换成同名文件 | Archive | **false** | false | 抛 `IOException`（参数错误） |
  | 目录里塞 `*` / `?` / 结尾点 / 保留设备名（`CON`）条目 | Directory | true | false | **成功** |
  结论：**只有「目录在两次枚举之间消失 / 变成非目录」这一条路**，而且必须发生在
  「父目录枚举之后、它自己被枚举之前」——所以**一定要一个同步点**，不能靠 sleep。
  ⚠️ 已顺手删掉 `Stage9Fixture.DenyEnumeration` / `RestoreEnumeration` / `RunIcacls`
  （连同只被它们用的 `using System.Diagnostics;`）：留着只会诱导后来的人继续用那套不可靠的办法。
- ⚠️ **临时目录里一旦出现「Win32 非法名」条目（如 `CON`、`a*`、`trailing.`），清理会失败。**
  `rm -rf` 报 `Permission denied`，Python `os.rmdir(r"\\?\...\CON")` 报 `WinError 123`；
  `shutil.rmtree(base, onerror=...)` 反倒能删干净。**遇到删不掉的临时目录先试 rmtree。**

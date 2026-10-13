WEN Sound Cleaner · Stage 9 Final Verification
================================================

编号整理：
- Stage 9        ：音效包（文件夹级）管理与空文件夹清理
- Stage 9.5/Patch：系统托盘 + 关闭保护 + 任务进度保护（非编号）
- 唯一硬性要求「不再存在两个功能同时叫 Stage 9」已达成：
  · src/tests/tools 里已无任何文件把 Stage 9 这个编号给托盘；
  · 残留的 4 处「Stage 9 + 托盘」全部是【显式更正语句】（说明它原先被误叫）。
- 改动仅限「阶段显示位置」：AppInfo.Stage / AppInfo.TrayFeature、
  MainWindow.xaml 与 MainViewModel.cs 的注释标题、TrayDialogTests 的类注释、
  stage9-report.md 更名并改标题、MEMORY.md / gotchas.md / 日志补记。
  代码逻辑一行未动。

功能检查：
[PASS] 对象关系 —— 音频文件=扫描/分析对象，音频 Hash=重复判断依据，
       音效包文件夹=用户管理对象=最终删除对象
[PASS] 不存在「单个 WAV 自动删除」逻辑（全库 grep 无命中，命中的都是注释）
[PASS] 文件夹删除走统一入口 —— Core 只认识 IDirectoryRecycleBinService，
       全程序唯一实现是 App/Services/WindowsRecycleBinService.cs
[PASS] 不存在永久删除 API（src/ 下 File.Delete/Directory.Delete/SHFileOperation/
       MoveFileEx/DeletePermanently 零命中，且 NoPermanentDeleteTests 源码扫描守住）
[PASS] A/B 双栏同时显示、独立选路径、独立扫描、独立勾选、独立打开；
       两栏状态各自持有，互不覆盖；换根只清本栏
[PASS] 删除确认界面明确「删的是整个文件夹」：标题/警示语/逐项名称·完整路径·
       音频数·大小/总计/回收站说明，按钮写「删除整个文件夹」且不设 IsDefault；
       界面无 .wav、无「删除 WAV」
[PASS] 文件夹 Undo 恢复整个目录结构：Pack / A.wav / B.wav / Notes.txt /
       SubFolder / C.wav / EmptySub 全部回来（非音频文件也回），
       且 Stage 8 的文件级撤销行为逐字节未变
[PASS] 空文件夹清理独立于 Hash/Analyze；定义=没有文件且没有子目录；
       隐藏文件/系统文件算内容；重解析点算内容但不进入；全程流式
[PASS] 空文件夹 UI 具备 选择根目录/开始扫描/取消扫描/显示进度/显示列表/
       用户勾选/打开文件夹/手动执行删除；禁止自动删除
[PASS] 根目录保护：扫描根 + 盘符根永不成为候选（E:\SFX2 不会被 E:\SFX 误伤）；
       删除前【再枚举一次】确认当前确实为空，不依赖扫描时的状态
[PASS] 删包后父目录变空只上报候选、绝不自动删、不向上递归；
       托盘关闭窗口不终止后台扫描（只 Hide，不碰 ViewModel.Dispose）

测试：
- Core Tests: 449/449
- UI Tests  : 82/82
- Total     : 531/531
- Debug   : 0 警告 / 0 错误；449/449 + 82/82 全绿
- 变异验证 : 9/9 处撤掉守卫后测试如期变红（其中 1 处先修好了「测试在测错东西」）

Release x64：
- Build       : PASS（0 警告 / 0 错误，clean 后重新构建）
- Tests       : PASS（449/449 + 82/82）
- Architecture: AMD64
  · 原生 apphost WENSoundCleaner.App.exe = Amd64 / PE32+
  · 托管程序集（App/Core/UiTests）= AnyCPU（ILONLY），不绑定位数
  · 全解决方案无 PlatformTarget/Prefer32Bit ⇒ 本机以 64 位进程运行

真实数据库：
- user_version = 1；用户表 3 张（Files / Libraries / Operations）；索引 7 个
- Libraries = 5 行；Files = 537,937 行；Operations = 0 行
- 结构不变、Operations 未被测试写入 ⇒ 测试没有连到真实库
  （Libraries/Files 是用户自己的 H:\ 音效库，非测试写入）

修改文件：
- src/WENSoundCleaner.App/Stage9View.xaml          新增「取消扫描」按钮（§7 缺口）
- src/WENSoundCleaner.App/Stage9View.xaml.cs       新增事件转发
- src/WENSoundCleaner.App/ViewModels/Stage9ViewModel.cs  取消扫描能力（linked CTS）
- src/WENSoundCleaner.App/MainWindow.xaml          注释改标 Stage 9.5 / Patch
- src/WENSoundCleaner.App/ViewModels/MainViewModel.cs    注释改标 Stage 9.5 / Patch
- tests/WENSoundCleaner.UiTests/Stage9UiTests.cs   新增 3 条测试（取消扫描）
- tests/WENSoundCleaner.UiTests/TrayDialogTests.cs 注释改标 Stage 9.5 / Patch
- .workbuddy-ai/stage9-report.md → stage9.5-report.md（托盘报告，改标题）
- .workbuddy-ai/stage9-report.md                   新建（音效包 Stage 9 报告）
- .workbuddy-ai/memory/MEMORY.md、gotchas.md、memory/2026-10-01.md  编号更正与坑补记

最终结论：
Stage 9 PASS

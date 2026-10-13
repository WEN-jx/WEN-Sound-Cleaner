# WEN Sound Cleaner｜本机蓝屏（BSOD）根因诊断报告

- **诊断日期**：2026-10-09
- **触发背景**：用户报告本机反复蓝屏、已重启 3~4 次，要求「检查测试的同时，查清究竟是哪里出的问题」
- **诊断范围**：**只读**。未修改任何代码、数据库、测试配置或系统设置。
- **最终结论**：**根因是内存子系统在超频档下不稳定（硬件层），不是本项目代码。** 置信度：**高**。
- **对本项目的影响**：本项目测试**不是根因**，但其高频文件 IO 是**强触发面**；在问题处理前**不建议再跑大规模磁盘 IO 测试**。

---

## 一、现象

`C:\Windows\Minidump` 中有 5 个内核转储，其中 **4 个发生在 2026-10-09**：

| 转储文件 | 时间 | 大小 |
|---|---|---|
| `100926-9859-01.dmp` | 2026-10-09 **18:56:56** | 1,448,960 B |
| `100926-11000-01.dmp` | 2026-10-09 **22:13:38** | 1,037,957 B |
| `100926-10859-01.dmp` | 2026-10-09 **22:54:19** | 933,016 B |
| `100926-20906-01.dmp` | 2026-10-09 **22:56:54** | 792,260 B |
| `100326-10875-01.dmp` | 2026-10-03 00:32:30 | 2,300,506 B |

事件日志（`EventLog` Id=6008「上一次系统的关闭是意外的」）显示，**这不是今天才开始**：

> **09-17、09-20、09-21、09-23、09-24（×4）、09-26、09-28、10-03、10-09（×4）**
> —— 三周内 **15 次以上**非正常关机。

---

## 二、证据

### 2.1 BugCheck 代码（系统日志 `WER-SystemErrorReporting` Id=1001，权威）

| 时间 | 代码 | 名称 | 参数 |
|---|---|---|---|
| 10-09 22:56 | `0x0000000a` | IRQL_NOT_LESS_OR_EQUAL | p1=`0x00007fffffff0000`（**非法指针**）, p2=`2`, p4=`0xfffff8074c4a1df9` |
| 10-09 22:54 | `0x0000003b` | SYSTEM_SERVICE_EXCEPTION | p1=`0xc0000005`（访问违例）, p2=`0xfffff8053023fc80` |
| 10-09 22:13 | `0x0000001a` | MEMORY_MANAGEMENT | p1=`0x61948` |
| 10-09 18:56 | `0x00000139` | KERNEL_SECURITY_CHECK_FAILURE | p1=`0x3`（**CORRUPT_LIST_ENTRY**） |
| 10-03 00:32 | `0x0000001a` | MEMORY_MANAGEMENT | p1=`0x41792` |
| 09-28 22:15 | `0x00000139` | KERNEL_SECURITY_CHECK_FAILURE | p1=`0x3` |
| 09-26 22:29 | `0x0000000a` | IRQL_NOT_LESS_OR_EQUAL | p1=`0xffffb1810dd7d6fc` |
| 09-24（×4） | `0x0000007e` | SYSTEM_THREAD_EXCEPTION_NOT_HANDLED | p1=`0xffffffff80000003`（STATUS_BREAKPOINT） |
| 09-23 / 09-21 / 09-20 / 09-17 | `0x00000139` | KERNEL_SECURITY_CHECK_FAILURE | p1=`0x3` |

**五种代码随机跳，且 `0x0a` 的参数是一个明显非法的指针。这是「内存内容被随机篡改」的典型指纹，不是某个固定 bug。**

### 2.2 WER 故障存储段（⭐ 直接指出出错模块）

应用程序日志 `Windows Error Reporting` Id=1001 里，**归档完成后的报告带有故障存储段名**：

| 时间 | BugCheck | 故障存储段 | 出错组件 |
|---|---|---|---|
| 10-09 22:56 | `0xa` | `AV_nt!RtlpxVirtualUnwind` | **nt 内核**（异常栈展开） |
| 10-09 22:54 | `0x3b` | `AV_WdFilter!MpFileHasMotwAds` | **Windows Defender 文件过滤驱动** |
| 10-09 22:13 | `0x1a` | `0x1a_61948_nt!MiDereferenceIoPages` | **内存管理器** |
| 10-09 18:56 | `0x139` | `0x139_3_CORRUPT_LIST_ENTRY_USBXHCI!Isoch_Stage_CompleteTD` | **USB xHCI 控制器** |
| 10-03 00:32 | `0x1a` | **`MEMORY_CORRUPTION_ONE_BIT`** | —— |

**这五条合起来是决定性证据：**

- 出错位置横跨 **nt 内核 / Defender / USB 控制器 / 内存管理器** —— 四个**毫不相关**的组件。
- 其中一次 WER **直接把它归类为 `MEMORY_CORRUPTION_ONE_BIT`（单比特内存损坏）**。
- 一次是 **`CORRUPT_LIST_ENTRY`（链表项损坏）** —— `0x139` 参数 3 的标准含义。

> **没有任何单一驱动的 bug 能同时是这四个组件的错。**
> 唯一能同时解释的，是它们**读到的内存内容本身已经被篡改** —— 即**硬件级内存不稳定（bit flip）**。

`AV_WdFilter!MpFileHasMotwAds` 尤其说明问题：Defender 在读文件的 Zone.Identifier 备用数据流时，拿到的指针/结构是坏的。**这不是 Defender 的 bug，而是它拿到的内存已经坏了。**

### 2.3 硬件配置（根因指向）

```
内存槽 DIMM 1 | 制造商=Unknown | 型号=JHD3600U1616JG | 16GB | 标称 3600MHz | 实际运行 3600MHz | 1200mV
内存槽 DIMM 1 | 制造商=Unknown | 型号=JHD3600U1616JG | 16GB | 标称 3600MHz | 实际运行 3600MHz | 1200mV
CPU: AMD Ryzen 7 5700X3D 8-Core Processor | MaxClock=3001MHz | 8 核 / 16 线程
```

- **DDR4 的 JEDEC 标准上限是 3200MHz**。运行在 **3600MHz ⇒ 必然开启了 XMP / DOCP 超频档**。
- **Ryzen 7 5700X3D（AM4 X3D）的官方内存规格上限就是 DDR4-3200。**
- 内存**厂商显示 Unknown**，型号 `JHD3600U1616JG`（非一线品牌）。
- 两条 16GB —— 双条配置对内存控制器的压力明显高于单条。

> 这是「内存不稳」的**教科书级高风险组合**：X3D 平台 + 杂牌 DDR4-3600（超 JEDEC 上限）+ 双条 16GB。

### 2.4 排除项（重要）

| 检查项 | 结果 | 含义 |
|---|---|---|
| `WHEA-Logger` 事件 | **0 条** | 无机器检查异常 / ECC 报错。**完全符合「非 ECC 内存随机位翻转」** —— WHEA 抓不到普通 bit flip，只报 ECC/总线级故障 |
| `Windows 内存诊断` 结果 | **从未运行过**（无任何事件） | 内存**从来没有被实际检测过** |
| 磁盘 / Ntfs 错误 | 仅 09-05 有 2 条 `disk Id=153` 重试 | 与崩溃时间无关联，**可排除存储介质** |
| `volmgr Id=46/45` | 仅 18:56 那次「故障转储初始化未成功」 | 是崩溃的**后果**（崩溃太早，转储子系统没起来），不是原因 |

---

## 三、结论

### 3.1 根因（高置信）

> **内存子系统在 DOCP/XMP 3600MHz 档位下不稳定，产生随机的单比特/多比特内存损坏。**

判据（5 条独立证据互相印证）：

1. **蓝屏代码在 5 种之间随机跳**（`0x139` / `0x1a` / `0x0a` / `0x3b` / `0x7e`），无固定指纹 —— 内存损坏的典型特征。
2. **WER 存储段横跨 4 个互不相关的内核组件**，其中一次**直接被命名为 `MEMORY_CORRUPTION_ONE_BIT`**。
3. **硬件配置正是「内存不稳」的高风险组合**：X3D 平台 + 杂牌 DDR4-3600（超 JEDEC 上限）+ 双条 16GB。
4. **无任何 WHEA 记录** —— 符合非 ECC 内存位翻转（若是 CPU/总线故障，WHEA 会有记录）。
5. **三周 15+ 次、时间随机、跨多种负载** —— 符合偶发硬件不稳，不符合软件回归。

### 3.2 次要问题（中置信，必须清理，但不是根因）

**大量第三方内核驱动共存 + 卸载残留。**

正在运行的**非微软**内核驱动（含签名主体）：

| 驱动 | 主体 |
|---|---|
| `AliPaladin` (`AliPaladinEx64.sys`) | 阿里巴巴 |
| `AMDRyzenMasterDriverV31` | AMD（**超频工具内核驱动**） |
| `Asusgio3` (`AsIO3.sys`)、`IOMap` (`IOMap64.sys`) | 华硕 |
| `XLGuard`、`XLWFP` | 迅雷 |
| `ACE-GAME` | 腾讯 ACE 反作弊 |
| `FsWriteBack64` | 360 |
| `nfwfp` | 雷神 |
| `uunetfilter` / `uupacket` / `uuwfp` | 网易 |
| `WeGameProcService` | 腾讯 WeGame |
| `teVirtualMIDI64` | Tobias Erichsen |

**已注册但 `.sys` 文件缺失**的内核驱动服务（23 个），其中：

- ⚠️ **`mswikhoe` —— `Start=1`（BOOT_START，引导时启动）且文件缺失**。名字为随机字符，**高度可疑**（常见于外挂 / 破解工具 / 恶意驱动的残留）。
- `ksapi64`、`ThrottleStop`、`HWiNFO_202`、`HWiNFO_204`、`5ESafe`、`Dokan2t`
- **10 个腾讯 ACE 反作弊残留**：`ACE-CORE102706/103/10405/10700/202706/302706/303/30405`、`ace-game-0`
- `atvi-brynhildr_steam`、`VBAudio*3`、`amduw23g`、`MpKslabeb46dc`

**每次开机都启动失败的服务**（多套安全软件冲突 + 卸载残留）：

```
HipsDaemon  启动失败: 系统找不到指定的文件          ← 火绒 HIPS
AliPaladin  启动失败: 连到系统上的设备没有发挥作用   ← 阿里
AndrowsSvr  启动失败: 系统找不到指定的文件
kphonesvc   启动失败: 系统找不到指定的文件
Razer Synapse Service 启动失败: 系统找不到指定的文件
```

> 同时在场的安全/防护类软件：**火绒(HipsDaemon/hrelam) + 360(360AvFlt/360Box64/FsWriteBack64) + 阿里(AliPaladin) + 金山(neorkbsep/uunetfilter) + 网易(NeacSafe) + 迅雷(XLGuard/XLWFP) + 腾讯 ACE**。
> 这是典型的「多套安全软件互相踩踏 + 卸载不干净」环境。

### 3.3 关于「是不是本项目测试造成的」

**不是根因。** 依据：

1. **用户态 C# 代码不可能造成内核单比特损坏** —— 5 个存储段横跨 4 个内核组件，与调用方无关。
2. **铁证：10-09 22:54:22 开机 → 22:55:22 蓝屏，仅 60 秒。** 测试不可能在开机 60 秒内跑起来并触发崩溃。
3. **09-17 / 09-20 / 09-21 的崩溃早于本轮工作。**
4. 崩溃时间分布（18:56 / 22:13 / 22:54 / 22:56）与测试运行时刻**不构成一一对应**。

**但本项目测试确实是强触发面**：高频文件创建/删除会反复穿过 `WdFilter` 等文件系统过滤驱动 —— `AV_WdFilter!MpFileHasMotwAds` 正是这类路径上的崩溃。**在本来就不稳的内存上，这是很容易踩中的雷。**

---

## 四、行动建议

### P0 —— 立即做（判定性实验，约 5 分钟，不需要管理员）

1. **进 BIOS 关闭 DOCP / XMP**，让内存回落到 JEDEC 默认（2666 或 3200），然后正常用 1~2 天。
   - **不再蓝屏** → 确认是内存超频不稳（进入第 3 步做长期方案）。
   - **仍然蓝屏** → 转第 2 步，问题可能在内存颗粒本身或主板插槽。
2. **跑 MemTest86**（U 盘启动，**至少 4 轮**，建议通宵）。
   - Windows 自带的 `mdsched` 记录里**一条都没有**，说明内存**从未被实际检测过**。

### P1 —— 清理环境（降低变量）

3. **清掉文件缺失的内核驱动残留**，尤其 `mswikhoe`（Start=1）、`ThrottleStop`、`HWiNFO_*`、`ksapi64`、`5ESafe`、10 个 ACE 残留。
4. **处理多套安全软件冲突**：火绒 / 360 / 阿里 / 金山 / 网易 / 迅雷 **只保留一套**，用各家官方卸载工具彻底卸载。
5. 华硕 `IOMap64.sys` 每次开机被重新「安装」（`SCM Id=7045`）—— 如不使用 Armoury Crate / AI Suite，可考虑卸载。

### P2 —— 对本项目工作的调整

6. **在内存问题处理前，暂停大规模磁盘 IO 测试**（UI 全量 5 次连跑、`tools/WENSoundCleaner.Benchmarks` 30 万行）。
   理由：① 会密集穿过 `WdFilter` 等过滤驱动，在坏内存上等于反复踩雷；② **跑测试期间蓝屏会污染测试结果的可信度**。
7. ⚠️ **对上一轮结论的影响说明**：
   上一轮「UI 全量 10 次仅 4 次全绿」的统计，是在**硬件持续不稳**的机器上取得的。测试侧的两条根因（夹具过小、等固定时长）已被 **RED-CHECK 独立验证**（撤掉修复 3/3 变红），**结论仍然成立**；但该期间的**通过/失败次数不应再作为稳定性验收的强证据**。
   **建议：内存问题解决后，重跑一次 UI 全量 5 次**，以取得干净的验收数据。

### P3 —— 需要管理员（可选，用于最终定性）

8. 用 WinDbg 分析转储（`.dmp` 需要管理员权限读取）：
   ```
   windbg -z C:\Windows\Minidump\100926-20906-01.dmp
   !analyze -v
   ```
   重点看 `MODULE_NAME` / `FAILURE_BUCKET_ID` / `STACK_TEXT`。
   预期会看到 `FAILURE_BUCKET_ID` 落在内存损坏类（如 `MEMORY_CORRUPTION_*`），与本文 §2.2 一致。

---

## 五、证据来源（全部只读）

| 来源 | 用途 |
|---|---|
| `C:\Windows\Minidump\*.dmp`（5 个） | 转储存在性（内容需管理员权限） |
| 系统日志 `WER-SystemErrorReporting` Id=1001 | BugCheck 代码 + 参数（权威） |
| 系统日志 `Kernel-Power` Id=41 / `EventLog` Id=6008 | 非正常关机时刻 |
| 应用程序日志 `Windows Error Reporting` Id=1001 | ⭐ **故障存储段名（出错模块）** |
| `Win32_PhysicalMemory` / `Win32_Processor` | 内存/CPU 配置（超频判定） |
| `WHEA-Logger` / `MemoryDiagnostics-Results` | 排除项 |
| `HKLM\SYSTEM\CurrentControlSet\Services` | 内核驱动服务注册与残留 |
| `Win32_SystemDriver` + Authenticode | 运行中驱动 + 签名主体 |
| `Win32_StartupCommand` | 自启动项 |

**本报告未修改任何文件、注册表、服务、数据库或测试配置。**

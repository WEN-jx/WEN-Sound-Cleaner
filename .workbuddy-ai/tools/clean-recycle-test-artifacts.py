#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把「测试/探针临时产物」从 Windows 回收站里【彻底删除】。

背景
----
本机（Windows 11 22621）装了第三方安全软件，它把 .NET 进程里的删除 API
【进程级挂钩】重定向到回收站（详见 tests/WENSoundCleaner.Tests/RealDelete.cs）。
项目用 FILE_FLAG_DELETE_ON_CLOSE 解决了我们自己代码的删除，但 SQLite 内部清理
`-journal` 文件走的是被挂钩的 API，所以每跑一次 `dotnet test` 仍会往回收站倒
一万多条。日积月累，回收站里堆着十几万个测试临时产物。

这个脚本只做一件事：把这些**明确属于本项目测试/探针**的回收站条目清掉。

安全边界（硬性）
----------------
* 【绝不】清空整个回收站，【绝不】按时间/大小批量删。
* 只删 `$I` 元数据里内嵌的【原始路径】落在下面 `ROOTS` 之一的那一条 `$I`/`$R` 对。
* 逐条校验：原始路径必须命中前缀，否则跳过（并计数）。
* 默认 **dry-run**，只统计不删。要真删必须显式 `--apply`。
* 用户自己的文件（回收站里其它 16 万条）一条都不碰。

用法
----
    python clean-recycle-test-artifacts.py              # 只统计
    python clean-recycle-test-artifacts.py --apply      # 真正删除
    python clean-recycle-test-artifacts.py --apply --since 2026-10-08
                                                       # 只删该日期之后进回收站的

注意
----
`$I` 文件格式（Vista+）：
    0..8   header（版本，2）
    8..16  文件大小
    16..24 删除时间（FILETIME）
    24..28 文件名长度（UTF-16 字符数，含结尾 NUL）
    28..   原始路径（UTF-16LE）
"""

from __future__ import annotations

import argparse
import datetime
import os
import shutil
import struct
import sys

# 本项目测试/探针用到的临时根目录（相对 %TEMP%，也就是 E:\Temp）。
# 只允许清理这些前缀下的东西。
ROOTS = (
    "WENSoundCleanerTests",
    "WENSoundCleanerUiTests",
    "WENSoundCleanerAudioTests",
    "WENSoundCleanerBenchmarks",
    "merge-probe-runs",
)
V16_PREFIX = "v16-"


def find_recycle_bin() -> str:
    """定位当前用户在 E: 上的回收站目录。"""
    drive = os.environ.get("TEMP", "E:\\Temp")[:2]  # 形如 "E:"
    bin_root = os.path.join(drive + os.sep, "$Recycle.Bin")
    if not os.path.isdir(bin_root):
        raise SystemExit(f"找不到回收站目录：{bin_root}")
    # 回收站下每个 SID 一个目录。别的用户 / 系统账号（如 ...-500）的目录
    # 没有列目录权限，os.listdir 会直接抛 PermissionError ——
    # 以前这里会把整次清理带崩，现在跳过它们（那些目录本来也不该碰）。
    candidates: list[tuple[int, str]] = []
    for name in os.listdir(bin_root):
        path = os.path.join(bin_root, name)
        try:
            candidates.append((len(os.listdir(path)), path))
        except OSError:
            continue
    if not candidates:
        raise SystemExit(f"回收站下没有任何可读的 SID 目录：{bin_root}")
    # 优先选条目最多的那个（就是当前登录用户的）
    candidates.sort(reverse=True)
    return candidates[0][1]


def read_original_path(index_path: str) -> str | None:
    """从 `$I` 文件里读出原始路径。读不出来返回 None。"""
    try:
        with open(index_path, "rb") as handle:
            data = handle.read()
    except OSError:
        return None
    if len(data) < 28:
        return None
    version = struct.unpack("<Q", data[0:8])[0]
    if version == 2:
        name_length = struct.unpack("<I", data[24:28])[0]
        raw = data[28 : 28 + name_length * 2]
    else:  # 版本 1：固定 260 个 UTF-16 字符
        raw = data[24 : 24 + 520]
    return raw.decode("utf-16-le", "replace").rstrip("\x00")


def main() -> int:
    parser = argparse.ArgumentParser(description="清理回收站里的本项目测试临时产物")
    parser.add_argument("--apply", action="store_true", help="真正删除（默认只统计）")
    parser.add_argument("--since", help="只处理这个日期之后进回收站的，如 2026-10-08")
    args = parser.parse_args()

    temp_root = os.environ.get("TEMP", "E:\\Temp")
    prefixes = [os.path.normcase(os.path.join(temp_root, name) + os.sep) for name in ROOTS]
    v16_prefix = os.path.normcase(os.path.join(temp_root, V16_PREFIX))

    since = None
    if args.since:
        since = datetime.datetime.strptime(args.since, "%Y-%m-%d").timestamp()

    bin_dir = find_recycle_bin()
    print(f"回收站目录：{bin_dir}")
    print(f"临时根目录：{temp_root}")
    print(f"模式：{'【真正删除】' if args.apply else '【只统计 dry-run】'}")
    if since:
        print(f"时间过滤：{datetime.datetime.fromtimestamp(since):%Y-%m-%d %H:%M:%S} 之后")
    print()

    matched: list[tuple[str, str, str]] = []  # (索引, 内容, 原始路径)
    skipped = 0

    for name in os.listdir(bin_dir):
        if not name.startswith("$I"):
            continue
        index_path = os.path.join(bin_dir, name)
        try:
            stat = os.stat(index_path)
        except OSError:
            continue
        if since is not None and stat.st_mtime < since:
            continue

        original = read_original_path(index_path)
        if original is None:
            skipped += 1
            continue

        normalised = os.path.normcase(original)
        if not (any(normalised.startswith(p) for p in prefixes) or normalised.startswith(v16_prefix)):
            skipped += 1
            continue

        content_path = os.path.join(bin_dir, "$R" + name[2:])
        matched.append((index_path, content_path, original))

    print(f"命中本项目测试临时产物：{len(matched)} 条")
    print(f"未命中而跳过（用户文件等）：{skipped} 条")
    print()
    for _, _, original in matched[:15]:
        print(f"  {original}")
    if len(matched) > 15:
        print(f"  …… 另有 {len(matched) - 15} 条")

    if not args.apply:
        print()
        print("以上只是统计。要真正删除请加 --apply。")
        return 0

    removed = 0
    failed = 0
    for index_path, content_path, original in matched:
        # 删之前【再校验一次】原始路径，绝不误删。
        if read_original_path(index_path) != original:
            continue
        try:
            os.remove(index_path)
            if os.path.isdir(content_path):
                shutil.rmtree(content_path, ignore_errors=False)
            elif os.path.exists(content_path):
                os.remove(content_path)
            removed += 1
        except OSError as error:
            failed += 1
            if failed <= 5:
                print(f"  失败：{index_path} :: {error}", file=sys.stderr)

    print()
    print(f"已彻底删除：{removed} 条；失败：{failed} 条")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

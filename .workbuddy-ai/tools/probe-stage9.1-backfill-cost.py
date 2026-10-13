"""Stage 9.1 只读探针：量一下「重读文件头」在你这台机器上到底要多久。

只读，不写任何文件、不改数据库。
从真实库随机抽一批 ACTIVE 文件，只读前 4KB（WAV/AIFF 的 fmt 块、FLAC 的
STREAMINFO、MP3 的 Xing 头都在前 4KB 内），据此外推到 537,937 个文件。
"""

import os
import random
import sqlite3
import time

DB_PATH = r"E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db"
SAMPLE_SIZE = 600
HEADER_BYTES = 4096

connection = sqlite3.connect("file:" + DB_PATH.replace("\\", "/") + "?mode=ro", uri=True)

total = connection.execute(
    "SELECT COUNT(*) FROM Files WHERE Status = 'ACTIVE'"
).fetchone()[0]

rows = connection.execute(
    """
    SELECT FullPath FROM Files
    WHERE Status = 'ACTIVE' AND FullPath LIKE '%.wav'
    """
).fetchall()
connection.close()

random.seed(20261002)
sample = random.sample(rows, min(SAMPLE_SIZE, len(rows)))

print(f"ACTIVE 文件总数      : {total}")
print(f"本次抽样             : {len(sample)} 个 .wav")
print()

buffer = bytearray(HEADER_BYTES)
missing = 0
started = time.perf_counter()
for (path,) in sample:
    try:
        with open(path, "rb") as handle:
            handle.readinto(buffer)
    except OSError:
        missing += 1
elapsed = time.perf_counter() - started

read_count = len(sample) - missing
per_file_ms = elapsed / read_count * 1000 if read_count else 0.0
projected_seconds = per_file_ms * total / 1000

print(f"实际读到             : {read_count} 个（{missing} 个打不开/已不存在）")
print(f"总耗时               : {elapsed:.2f} 秒")
print(f"单文件平均           : {per_file_ms:.3f} 毫秒")
print()
print(f"外推到全部 {total} 个 : {projected_seconds:.0f} 秒"
      f"  ≈ {projected_seconds / 60:.1f} 分钟")
print()
print("注意：这只是顺序读文件头的下界。真实补读还要加")
print("      「写 537k 行 UPDATE + 事务提交」的 SQLite 开销，")
print("      以及进度/取消/续跑的检查开销。")

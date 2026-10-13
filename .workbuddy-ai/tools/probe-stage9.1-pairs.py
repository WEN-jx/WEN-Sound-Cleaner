"""Stage 9.1 只读探针：确认「音效包对」能不能从现有数据算出来、要多久、长什么样。

以 mode=ro 打开真实库 —— 任何写入都会被 SQLite 拒绝，脚本写错也改不动真实库。
只回答四个问题：
  1. 库里现在的结构还是不是 Stage 9 验收时的样子（user_version / 表 / 索引）。
  2. metadata 五列到底填没填。
  3. 音效包对有多少、算一次多久。
  4. 一个音效包到底会不会对应多个音效包（§七 是不是真问题）。
"""

import sqlite3
import time

DB_PATH = r"E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db"

connection = sqlite3.connect("file:" + DB_PATH.replace("\\", "/") + "?mode=ro", uri=True)

print("=" * 72)
print("A. 结构是否仍与 Stage 9 验收一致")
print("=" * 72)
print("user_version :", connection.execute("PRAGMA user_version").fetchone()[0])

tables = sorted(
    row[0]
    for row in connection.execute(
        "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'"
    )
)
indexes = sorted(
    row[0]
    for row in connection.execute(
        "SELECT name FROM sqlite_master WHERE type='index' AND name NOT LIKE 'sqlite_%'"
    )
)
print("用户表       :", tables)
print("索引数量     :", len(indexes), indexes)

for table in ("Libraries", "Files", "Operations"):
    print(f"{table:<13}:", connection.execute(f"SELECT COUNT(*) FROM {table}").fetchone()[0], "行")

print()
print("=" * 72)
print("B. metadata 五列填了没有")
print("=" * 72)
row = connection.execute(
    """
    SELECT COUNT(*),
           SUM(FileHash    IS NOT NULL),
           SUM(Duration    IS NOT NULL),
           SUM(SampleRate  IS NOT NULL),
           SUM(BitDepth    IS NOT NULL),
           SUM(Channels    IS NOT NULL),
           SUM(Format      IS NOT NULL)
    FROM Files
    """
).fetchone()
labels = ["总行数", "FileHash", "Duration", "SampleRate", "BitDepth", "Channels", "Format"]
for label, value in zip(labels, row):
    print(f"  {label:<12}: {value}")

print()
print("扩展名分布（前 6）:")
for ext, count in connection.execute(
    "SELECT Extension, COUNT(*) c FROM Files GROUP BY Extension ORDER BY c DESC LIMIT 6"
):
    print(f"  {ext!r:<10} {count}")

print()
print("=" * 72)
print("C. 音效包对聚合（纯 SQL，不落盘）")
print("=" * 72)

PAIR_SQL = """
WITH dup AS (
    SELECT FileHash
    FROM Files
    WHERE FileHash IS NOT NULL AND Status = 'ACTIVE'
    GROUP BY FileHash
    HAVING COUNT(*) > 1
),
hit AS (
    SELECT DISTINCT
           f.FileHash AS FileHash,
           substr(f.FullPath, 1, length(f.FullPath) - length(f.Filename) - 1) AS Parent
    FROM Files f
    JOIN dup d ON d.FileHash = f.FileHash
    WHERE f.Status = 'ACTIVE'
)
SELECT a.Parent AS A, b.Parent AS B, COUNT(*) AS SharedCount
FROM hit a
JOIN hit b ON a.FileHash = b.FileHash AND a.Parent < b.Parent
GROUP BY a.Parent, b.Parent
"""

started = time.perf_counter()
pairs = connection.execute(PAIR_SQL).fetchall()
elapsed = time.perf_counter() - started

print(f"音效包对数量 : {len(pairs)}")
print(f"聚合耗时     : {elapsed:.1f} 秒")

pairs.sort(key=lambda r: -r[2])
print()
print("重复音频最多的 5 对：")
for a, b, shared in pairs[:5]:
    print(f"  {shared:>5} 个重复音频")
    print(f"        {a}")
    print(f"    <-> {b}")

print()
print("=" * 72)
print("D. 一个包到底对应几个包（§七 是不是真问题）")
print("=" * 72)
degree = {}
for a, b, _ in pairs:
    degree[a] = degree.get(a, 0) + 1
    degree[b] = degree.get(b, 0) + 1

ranked = sorted(degree.items(), key=lambda kv: -kv[1])
print(f"涉及重复关系的音效包总数 : {len(degree)}")
print(f"平均每个包的对手数       : {sum(degree.values()) / len(degree):.2f}")
print("对手数最多的 5 个包：")
for path, count in ranked[:5]:
    print(f"  {count:>3} 个对手   {path}")

distribution = {}
for count in degree.values():
    bucket = "1" if count == 1 else "2-4" if count <= 4 else "5-19" if count <= 19 else "20+"
    distribution[bucket] = distribution.get(bucket, 0) + 1
print("对手数分布：")
for bucket in ("1", "2-4", "5-19", "20+"):
    print(f"  {bucket:>5} 个对手 : {distribution.get(bucket, 0)} 个包")

connection.close()

"""Stage 9.1 只读探针：把「包对」和「包视图」两条正式 SQL 一起定稿并测量。

关键改动：把「重复」的定义从 COUNT(*) > 1 收紧成 COUNT(DISTINCT Parent) > 1。

  前者会把【包内自重复】（同一个 Hash 在同一个目录里有两份）也算成重复，
  于是包视图里「这个包有几个重复音频」会被算大，而它跟任何别的包都不重复 ——
  界面上就会出现「说有 5 个重复，点进去一个对手都没有」。
  后者直接表达「跨包重复」，两边口径天然一致。

只读，mode=ro。
"""

import sqlite3
import time

DB_PATH = r"E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db"
connection = sqlite3.connect("file:" + DB_PATH.replace("\\", "/") + "?mode=ro", uri=True)

# 两条查询共用的前半段
PREFIX = """
WITH f AS (
    SELECT FileHash,
           FileSize,
           substr(FullPath, 1, length(FullPath) - length(Filename) - 1) AS Parent
    FROM Files
    WHERE Status = $active
),
pkg AS (
    SELECT Parent,
           COUNT(*)                          AS FileCount,
           COALESCE(SUM(FileSize), 0)        AS TotalSize,
           COUNT(DISTINCT FileHash)          AS HashedFileCount
    FROM f
    GROUP BY Parent
),
hashed AS (
    SELECT FileHash, FileSize, Parent FROM f WHERE FileHash IS NOT NULL
),
crossDup AS (
    SELECT FileHash
    FROM hashed
    GROUP BY FileHash
    HAVING COUNT(DISTINCT Parent) > 1
),
hit AS (
    SELECT DISTINCT FileHash, Parent, FileSize
    FROM hashed
    WHERE FileHash IN (SELECT FileHash FROM crossDup)
)
"""

PAIR_SQL = PREFIX + """
SELECT p.PackagePathA, p.PackagePathB, p.SharedFileCount, p.SharedBytes,
       pa.FileCount, pa.TotalSize, pa.HashedFileCount,
       pb.FileCount, pb.TotalSize, pb.HashedFileCount
FROM (
    SELECT a.Parent AS PackagePathA,
           b.Parent AS PackagePathB,
           COUNT(*)                    AS SharedFileCount,
           COALESCE(SUM(a.FileSize),0) AS SharedBytes
    FROM hit a
    JOIN hit b ON b.FileHash = a.FileHash AND a.Parent < b.Parent
    GROUP BY a.Parent, b.Parent
) p
JOIN pkg pa ON pa.Parent = p.PackagePathA
JOIN pkg pb ON pb.Parent = p.PackagePathB
ORDER BY p.SharedFileCount DESC, p.PackagePathA, p.PackagePathB
LIMIT $limit
"""

PACKAGE_SQL = PREFIX + """
SELECT h.Parent,
       COUNT(*)          AS DuplicateFileCount,
       pk.FileCount,
       pk.TotalSize,
       pk.HashedFileCount
FROM hit h
JOIN pkg pk ON pk.Parent = h.Parent
GROUP BY h.Parent
ORDER BY COUNT(*) DESC, h.Parent
LIMIT $limit
"""

started = time.perf_counter()
pairs = connection.execute(PAIR_SQL, {"active": "ACTIVE", "limit": 100000}).fetchall()
t_pairs = time.perf_counter() - started

started = time.perf_counter()
packages = connection.execute(PACKAGE_SQL, {"active": "ACTIVE", "limit": 100000}).fetchall()
t_packages = time.perf_counter() - started

print(f"包对     : {len(pairs):>6} 行   耗时 {t_pairs:.1f} 秒")
print(f"包视图   : {len(packages):>6} 行   耗时 {t_packages:.1f} 秒")
print(f"合计     : {t_pairs + t_packages:.1f} 秒")
print()

# 交叉校验：包视图里的包数，必须等于包对里出现过的【不同】包数
in_pairs = set()
for row in pairs:
    in_pairs.add(row[0])
    in_pairs.add(row[1])
in_packages = {row[0] for row in packages}
print("一致性校验")
print(f"  包对里出现的不同包 : {len(in_pairs)}")
print(f"  包视图里的包       : {len(in_packages)}")
print(f"  两个集合是否完全相等 : {in_pairs == in_packages}")
if in_pairs != in_packages:
    print(f"    只在包对里 : {list(in_pairs - in_packages)[:3]}")
    print(f"    只在包视图 : {list(in_packages - in_pairs)[:3]}")

print()
print("对手最多的 3 个包（包视图）：")
# 对手数要从包对算
degree = {}
for row in pairs:
    degree[row[0]] = degree.get(row[0], 0) + 1
    degree[row[1]] = degree.get(row[1], 0) + 1
top = sorted(packages, key=lambda r: (-degree.get(r[0], 0), r[0]))[:3]
for path, dup, files, size, hashed in top:
    print(f"  {degree.get(path,0)} 个对手 · {dup} 个重复音频 · 包内 {files} 个音频")
    print(f"    {path}")

print()
print("抽样：重复数 < 包内音频数 的比例")
partial = [r for r in pairs if r[2] < r[4]]
print(f"  {len(partial)} / {len(pairs)} = {len(partial)/len(pairs)*100:.0f}%")

connection.close()

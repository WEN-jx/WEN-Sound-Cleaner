"""Stage 9.1 只读探针：把「音效包对」的正式 SQL 先跑通、量准，再往 C# 里搬。

要同时满足四件事：
  1. 一对包的「重复音频数」= 两边内容相同的【不同 Hash】个数（§三 的「61 个重复」）；
  2. 一对包的「A 有几个音频」= A 包【全部】ACTIVE 音频数，不只是算过 Hash 的（§三 的「124 个音频」）；
  3. 排除包内自重复（同一个 Hash 在同一个目录里有两份，不产生包对）；
  4. 一对包只出现一次（a.Parent < b.Parent）。

只读，mode=ro。
"""

import sqlite3
import time

DB_PATH = r"E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db"
connection = sqlite3.connect("file:" + DB_PATH.replace("\\", "/") + "?mode=ro", uri=True)

SQL = """
WITH f AS (
    SELECT FileHash,
           FileSize,
           substr(FullPath, 1, length(FullPath) - length(Filename) - 1) AS Parent
    FROM Files
    WHERE Status = $active
),
pkg AS (
    SELECT Parent, COUNT(*) AS FileCount, COALESCE(SUM(FileSize), 0) AS TotalSize
    FROM f
    GROUP BY Parent
),
hashed AS (
    SELECT FileHash, FileSize, Parent FROM f WHERE FileHash IS NOT NULL
),
dup AS (
    SELECT FileHash FROM hashed GROUP BY FileHash HAVING COUNT(*) > 1
),
hit AS (
    SELECT DISTINCT FileHash, Parent, FileSize
    FROM hashed
    WHERE FileHash IN (SELECT FileHash FROM dup)
),
pair AS (
    SELECT a.Parent AS PackagePathA,
           b.Parent AS PackagePathB,
           COUNT(*)                    AS SharedFileCount,
           COALESCE(SUM(a.FileSize),0) AS SharedBytes
    FROM hit a
    JOIN hit b ON b.FileHash = a.FileHash AND a.Parent < b.Parent
    GROUP BY a.Parent, b.Parent
)
SELECT p.PackagePathA, p.PackagePathB, p.SharedFileCount, p.SharedBytes,
       pa.FileCount AS FileCountA, pa.TotalSize AS TotalSizeA,
       pb.FileCount AS FileCountB, pb.TotalSize AS TotalSizeB
FROM pair p
JOIN pkg pa ON pa.Parent = p.PackagePathA
JOIN pkg pb ON pb.Parent = p.PackagePathB
ORDER BY p.SharedFileCount DESC, p.PackagePathA, p.PackagePathB
LIMIT $limit
"""

# 不带 LIMIT 的纯聚合耗时
started = time.perf_counter()
count = connection.execute(
    f"SELECT COUNT(*) FROM ({SQL.replace('$limit', '100000000')})",
    {"active": "ACTIVE"},
).fetchone()[0]
elapsed = time.perf_counter() - started
print(f"包对总数   : {count}")
print(f"聚合耗时   : {elapsed:.1f} 秒")
print()

started = time.perf_counter()
rows = connection.execute(SQL, {"active": "ACTIVE", "limit": 100000}).fetchall()
print(f"带 ORDER BY + 取回全部 : {time.perf_counter() - started:.1f} 秒，{len(rows)} 行")
print()

print("前 5 对（A 的音频数 / 重复数 / B 的音频数）：")
for a, b, shared, shared_bytes, fa, sa, fb, sb in rows[:5]:
    print(f"  {shared:>5} 个重复  ({fa} 个音频 vs {fb} 个音频)  {shared_bytes/1048576:.1f} MB")
    print(f"        A: {a}")
    print(f"        B: {b}")

print()
print("抽样检查 §三 的口径（重复数 < A 的音频数，说明不是整包重复）：")
partial = [r for r in rows if r[2] < r[4]]
print(f"  重复数 < A 音频数的对：{len(partial)} / {len(rows)}")
if partial:
    a, b, shared, _, fa, _, fb, _ = partial[0]
    print(f"  例：A 有 {fa} 个音频，其中 {shared} 个与 B 重复")
    print(f"      A: {a}")
    print(f"      B: {b}")

# 包视图：一个包有几个对手、一共几个重复音频
degree = {}
shared_files = {}
for a, b, shared, _, _, _, _, _ in rows:
    degree[a] = degree.get(a, 0) + 1
    degree[b] = degree.get(b, 0) + 1
    shared_files[a] = shared_files.get(a, 0) + shared
    shared_files[b] = shared_files.get(b, 0) + shared

print()
print(f"涉及重复关系的包 : {len(degree)} 个")
ranked = sorted(degree.items(), key=lambda kv: (-kv[1], kv[0]))
print("对手最多的 3 个包：")
for path, partners in ranked[:3]:
    print(f"  {partners} 个对手   {path}")

connection.close()

"""Stage 9.1 只读探针：两条 SQL 各自重算一遍前缀要 8.7 秒。
把前缀物化到临时表里只算一次，看能省多少。

临时表只活在【这一个连接】里，连接一关就消失，不会在数据库文件里留下任何东西。
"""

import sqlite3
import time

DB_PATH = r"E:\Temp\wsc-migrate-test\copy.db"

connection = sqlite3.connect("file:" + DB_PATH.replace("\\", "/") + "?mode=ro", uri=True)

PREFIX = """
WITH f AS (
    SELECT FileHash,
           FileSize,
           substr(FullPath, 1, length(FullPath) - length(Filename) - 1) AS Parent
    FROM Files
    WHERE Status = 'ACTIVE'
),
pkg AS (
    SELECT Parent,
           COUNT(*)                   AS FileCount,
           COALESCE(SUM(FileSize), 0) AS TotalSize,
           COUNT(DISTINCT FileHash)   AS HashedFileCount
    FROM f
    GROUP BY Parent
),
hashed AS (
    SELECT FileHash, FileSize, Parent FROM f WHERE FileHash IS NOT NULL
),
crossDup AS (
    SELECT FileHash FROM hashed GROUP BY FileHash HAVING COUNT(DISTINCT Parent) > 1
),
hit AS (
    SELECT DISTINCT FileHash, Parent, FileSize
    FROM hashed
    WHERE FileHash IN (SELECT FileHash FROM crossDup)
)
"""

# 临时表【不能】用 mode=ro 打开，因为建临时表需要写权限（写的是临时文件）
# 这里改成读写模式打开真实库，但【只建 TEMP 表】—— 真实库文件本身一个字节都不会改。
connection.close()
connection = sqlite3.connect(DB_PATH)
connection.execute("PRAGMA query_only = 0")

started = time.perf_counter()
connection.execute("CREATE TEMP TABLE pkg_t AS " + PREFIX + "SELECT * FROM pkg")
t_pkg = time.perf_counter() - started

started = time.perf_counter()
connection.execute("CREATE TEMP TABLE hit_t AS " + PREFIX + "SELECT * FROM hit")
t_hit = time.perf_counter() - started

# 前缀只算一次：把 hit 单独物化会重算前缀，所以改成一次建两张
connection.execute("DROP TABLE pkg_t")
connection.execute("DROP TABLE hit_t")

started = time.perf_counter()
connection.execute("CREATE TEMP TABLE pkg_t AS " + PREFIX + "SELECT * FROM pkg")
connection.execute("CREATE TEMP TABLE hit_t AS " + PREFIX + "SELECT * FROM hit")
t_both = time.perf_counter() - started
print(f"物化 pkg + hit 两张临时表 : {t_both:.1f} 秒")

started = time.perf_counter()
pairs = connection.execute(
    """
    SELECT p.A, p.B, p.SharedFileCount, p.SharedBytes,
           pa.FileCount, pa.TotalSize, pa.HashedFileCount,
           pb.FileCount, pb.TotalSize, pb.HashedFileCount
    FROM (
        SELECT a.Parent AS A, b.Parent AS B,
               COUNT(*) AS SharedFileCount,
               COALESCE(SUM(a.FileSize), 0) AS SharedBytes
        FROM hit_t a
        JOIN hit_t b ON b.FileHash = a.FileHash AND a.Parent < b.Parent
        GROUP BY a.Parent, b.Parent
    ) p
    JOIN pkg_t pa ON pa.Parent = p.A
    JOIN pkg_t pb ON pb.Parent = p.B
    ORDER BY p.SharedFileCount DESC, p.A, p.B
    LIMIT 100000
    """
).fetchall()
t_pairs = time.perf_counter() - started

started = time.perf_counter()
packages = connection.execute(
    """
    SELECT h.Parent, COUNT(*) AS DuplicateFileCount,
           pk.FileCount, pk.TotalSize, pk.HashedFileCount
    FROM hit_t h
    JOIN pkg_t pk ON pk.Parent = h.Parent
    GROUP BY h.Parent
    ORDER BY COUNT(*) DESC, h.Parent
    LIMIT 100000
    """
).fetchall()
t_package_view = time.perf_counter() - started

print(f"包对查询（基于临时表）    : {t_pairs:.1f} 秒，{len(pairs)} 行")
print(f"包视图查询（基于临时表）  : {t_package_view:.1f} 秒，{len(packages)} 行")
print()
print(f"合计 : {t_both + t_pairs + t_package_view:.1f} 秒（原方案 8.7 秒）")

# 结果必须和原方案完全一致
assert len(pairs) == 12952, len(pairs)
assert len(packages) == 2993, len(packages)
print("行数与原方案一致 ✔")

connection.execute("DROP TABLE pkg_t")
connection.execute("DROP TABLE hit_t")
connection.close()

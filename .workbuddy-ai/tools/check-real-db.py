"""只读校验真实数据库，确认它没有被测试/开发污染。

以 mode=ro 打开，任何写入都会被 SQLite 直接拒绝 ——
即使脚本本身写错了，也不可能改动真实库。
"""

import os
import sqlite3

DB_PATH = r"E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db"

uri = "file:" + DB_PATH.replace("\\", "/") + "?mode=ro"
connection = sqlite3.connect(uri, uri=True)

print("数据库文件        :", DB_PATH)
print("文件大小(字节)    :", os.path.getsize(DB_PATH))
print("user_version      :", connection.execute("PRAGMA user_version").fetchone()[0])
print()

for table in ("Libraries", "Files", "Operations"):
    count = connection.execute(f"SELECT COUNT(*) FROM {table}").fetchone()[0]
    print(f"{table:<18}: {count} 行")

print()
indexes = sorted(
    row[0]
    for row in connection.execute(
        "SELECT name FROM sqlite_master WHERE type='index' AND name NOT LIKE 'sqlite_%'"
    )
)
print("索引数量          :", len(indexes))
for name in indexes:
    print("  ·", name)

print()
has_stat1 = connection.execute(
    "SELECT COUNT(*) FROM sqlite_master WHERE name='sqlite_stat1'"
).fetchone()[0]
print("sqlite_stat1 存在 :", bool(has_stat1))

tables = sorted(
    row[0]
    for row in connection.execute(
        "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'"
    )
)
print("用户表            :", tables)

print()
print("结构版本关键列（v2 必须有这两列）：")
for table, column in (("Files", "Bitrate"), ("Operations", "FileCount")):
    present = any(
        row[1].lower() == column.lower()
        for row in connection.execute(f"PRAGMA table_info({table})")
    )
    print(f"  {table}.{column:<12}: {'有' if present else '!! 缺失 !!'}")

connection.close()

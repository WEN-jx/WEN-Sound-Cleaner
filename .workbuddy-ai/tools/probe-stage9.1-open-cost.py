"""Stage 9.1 只读探针：34ms/文件 到底是「磁盘慢」还是「有人拦文件打开」。

三个对照实验，全部只读：
  A. 同一个文件连开 300 次     —— 没有寻道，纯 open 开销。
     如果还是 ~34ms，说明瓶颈在「打开动作」本身（安全软件挂钩），不在磁盘。
  B. 一个大文件顺序读 64MB      —— 量真实吞吐。
     如果吞吐正常（几百 MB/s），那 34ms 就绝不是磁盘慢。
  C. 600 个不同文件各读 4KB     —— 复现上一轮的结果作为基准。
"""

import sqlite3
import time

DB_PATH = r"E:\WEN Sound Cleaner Data\Database\wensoundcleaner.db"
HEADER_BYTES = 4096
BUFFER = bytearray(HEADER_BYTES)

connection = sqlite3.connect("file:" + DB_PATH.replace("\\", "/") + "?mode=ro", uri=True)

small = connection.execute(
    "SELECT FullPath FROM Files WHERE Status='ACTIVE' AND Extension='.wav' "
    "AND FileSize BETWEEN 20000 AND 60000 ORDER BY Id LIMIT 600"
).fetchall()

big = connection.execute(
    "SELECT FullPath, FileSize FROM Files WHERE Status='ACTIVE' "
    "ORDER BY FileSize DESC LIMIT 1"
).fetchone()

connection.close()


def bench_open(paths):
    started = time.perf_counter()
    for path in paths:
        with open(path, "rb") as handle:
            handle.readinto(BUFFER)
    return time.perf_counter() - started


# --- A. 同一个文件反复开 -------------------------------------------------
repeats = 300
same = [small[0][0]] * repeats
elapsed_a = bench_open(same)
print("A. 同一个文件连开 300 次（无寻道）")
print(f"   总耗时 {elapsed_a:.2f} 秒   单次 {elapsed_a / repeats * 1000:.2f} 毫秒")
print()

# --- C. 600 个不同文件（基准） -------------------------------------------
elapsed_c = bench_open([p for (p,) in small])
count_c = len(small)
print(f"C. {count_c} 个不同文件各读 4KB（基准）")
print(f"   总耗时 {elapsed_c:.2f} 秒   单次 {elapsed_c / count_c * 1000:.2f} 毫秒")
print()

# --- B. 一个大文件顺序读 -------------------------------------------------
path, size = big
chunk = 1 << 20
limit = 64 << 20
read_total = 0
started = time.perf_counter()
with open(path, "rb") as handle:
    while read_total < limit:
        block = handle.read(chunk)
        if not block:
            break
        read_total += len(block)
elapsed_b = time.perf_counter() - started
print("B. 大文件顺序读")
print(f"   文件 {path}")
print(f"   大小 {size / 1048576:.1f} MB   实读 {read_total / 1048576:.1f} MB")
print(f"   耗时 {elapsed_b:.3f} 秒   吞吐 {read_total / elapsed_b / 1048576:.0f} MB/s")
print()

print("=" * 72)
print("结论判据")
print("=" * 72)
per_open_a = elapsed_a / repeats * 1000
per_open_c = elapsed_c / count_c * 1000
throughput = read_total / elapsed_b / 1048576
if per_open_a > 0.6 * per_open_c and throughput > 100:
    print(f"→ open 本身 {per_open_a:.1f}ms、吞吐却有 {throughput:.0f} MB/s：")
    print("  瓶颈在「打开文件」这个动作，不在磁盘。极可能有安全软件挂钩。")
elif per_open_c < 5:
    print("→ 这次很快，上一轮的 34ms 可能是首次访问/缓存未命中的偶发。")
else:
    print(f"→ open {per_open_a:.1f}ms、吞吐 {throughput:.0f} MB/s，需要人工判断。")

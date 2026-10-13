"""
WEN Sound Cleaner —— 应用图标生成器（一次性资产工具）。

============================================================
【为什么要有这个脚本，而不是直接丢一个 .ico 进仓库】
============================================================
图标是二进制资产，没法在评审里「看 diff」。把生成过程写成脚本，
好处是：图标的每一处（配色、圆角、波形条数量）都能被读到、被改、被复现，
而不是一个没人知道怎么来的黑盒文件。

============================================================
【为什么手写 ICO 而不是用 Pillow】
============================================================
本机没有 Pillow。而 ICO 里放【未压缩的 32 位 BMP】是最保守的选择：
Roslyn（csc /win32icon:）能可靠解析它；PNG 压缩的 ICO 条目在
某些工具链上会被读成空白图标。所以这里自己拼 BITMAPINFOHEADER。

============================================================
【为什么用解析式抗锯齿，而不是超采样】
============================================================
超采样要把 256×256 按 3 倍展开成 768×768 = 59 万次内层循环，
纯 Python 下每个尺寸要几十秒。这里改成对圆角矩形算**符号距离**，
按「距离边界多远」直接得到 0..1 的覆盖率 —— 效果一样，快两个数量级。

用法：
    python make-app-icon.py <输出 .ico 路径>
"""

import math
import os
import struct
import sys

# ============================================================
# 设计
# ============================================================
# 深色圆角方块 + 一条青→蓝的波形。
# 「波形」一眼就能读出「这是音频工具」；圆角方块保证它在
# 任务栏 / 托盘 / 文件管理器的小尺寸下仍然是一个完整的块，而不是散点。
SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]

BG_TOP = (0x1B, 0x2E, 0x45)
BG_BOTTOM = (0x0B, 0x13, 0x1E)
BAR_LEFT = (0x4F, 0xC3, 0xF7)
BAR_RIGHT = (0x6C, 0x8C, 0xFF)

# 波形条的相对高度（0..1），7 条。刻意做成不对称，看起来像一段真实波形。
BAR_HEIGHTS = [0.34, 0.62, 0.90, 0.52, 0.74, 0.44, 0.26]


def lerp(a, b, t):
    return tuple(a[i] + (b[i] - a[i]) * t for i in range(3))


def rounded_rect_sdf(px, py, x0, y0, x1, y1, r):
    """
    圆角矩形的**有符号距离**：负数 = 在内部，0 = 正好在边界上，正数 = 在外部。

    有了它，覆盖率可以直接算出来（见 coverage），不需要超采样。
    """
    r = min(r, (x1 - x0) / 2.0, (y1 - y0) / 2.0)
    cx = (x0 + x1) / 2.0
    cy = (y0 + y1) / 2.0
    hx = (x1 - x0) / 2.0 - r
    hy = (y1 - y0) / 2.0 - r

    dx = abs(px - cx) - hx
    dy = abs(py - cy) - hy

    outside = math.hypot(max(dx, 0.0), max(dy, 0.0))
    inside = min(max(dx, dy), 0.0)

    return outside + inside - r


def coverage(sdf):
    """距离边界 0.5 像素以内线性过渡 —— 这就是一像素宽的抗锯齿羽化。"""
    return max(0.0, min(1.0, 0.5 - sdf))


def render(size):
    """返回 size×size 的 RGBA 字节（行优先，从上到下）。"""
    # ---------- 背景 ----------
    pad = size * 0.055
    radius = size * 0.235

    # ---------- 波形条 ----------
    # 条带占中间 62% 宽度，两边留白，避免小尺寸下贴边糊成一团。
    band_left = size * 0.19
    band_right = size * 0.81
    band_width = band_right - band_left
    count = len(BAR_HEIGHTS)

    # 条宽 + 间隙：条宽 = 总宽 / (2n-1)，即间隙 == 条宽。
    bar_w = band_width / (2 * count - 1)
    mid_y = size / 2.0
    max_half = size * 0.285
    bar_radius = bar_w / 2.0

    bars = []
    for index, height in enumerate(BAR_HEIGHTS):
        x0 = band_left + index * 2 * bar_w
        x1 = x0 + bar_w
        # 小尺寸下条太细会整条消失，给一个不小于自身宽度的下限。
        half = max(max_half * height, bar_w * 0.55)
        bars.append((x0, mid_y - half, x1, mid_y + half))

    pixels = bytearray(size * size * 4)

    for oy in range(size):
        py = oy + 0.5

        for ox in range(size):
            px = ox + 0.5

            bg_alpha = coverage(
                rounded_rect_sdf(px, py, pad, pad, size - pad, size - pad, radius))

            index = (oy * size + ox) * 4

            if bg_alpha <= 0.0:
                # 圆角外面：全透明。四个通道都留 0。
                continue

            # 底色：自上而下的轻微渐变，让方块不那么平。
            t = max(0.0, min(1.0, py / size))
            color = lerp(BG_TOP, BG_BOTTOM, t)

            # 波形条叠在底色上。取覆盖率最高的那一条（条与条不重叠）。
            bar_alpha = 0.0
            bar_color = color

            for (x0, y0, x1, y1) in bars:
                a = coverage(rounded_rect_sdf(px, py, x0, y0, x1, y1, bar_radius))

                if a > bar_alpha:
                    bar_alpha = a
                    bar_color = lerp(
                        BAR_LEFT,
                        BAR_RIGHT,
                        max(0.0, min(1.0, (px - band_left) / band_width)))

            final = lerp(color, bar_color, bar_alpha)

            pixels[index + 0] = int(final[0] + 0.5)
            pixels[index + 1] = int(final[1] + 0.5)
            pixels[index + 2] = int(final[2] + 0.5)
            pixels[index + 3] = int(bg_alpha * 255.0 + 0.5)

    return bytes(pixels)


def to_ico_entry(size, rgba):
    """把 RGBA 像素拼成 ICO 里那段【未压缩 32 位 BMP】。"""
    # BITMAPINFOHEADER：biHeight 必须是实际高度的 2 倍（XOR 位图 + AND 掩码）。
    header = struct.pack(
        "<IiiHHIIiiII",
        40,               # biSize
        size,             # biWidth
        size * 2,         # biHeight
        1,                # biPlanes
        32,               # biBitCount
        0,                # biCompression = BI_RGB
        size * size * 4,  # biSizeImage（只算 XOR 部分）
        0, 0,             # 分辨率
        0, 0,             # 调色板
    )

    # XOR 位图：BGRA，且是【自下而上】的。
    xor = bytearray()
    for y in range(size - 1, -1, -1):
        row = rgba[y * size * 4:(y + 1) * size * 4]
        for x in range(size):
            r, g, b, a = row[x * 4], row[x * 4 + 1], row[x * 4 + 2], row[x * 4 + 3]
            xor += bytes((b, g, r, a))

    # AND 掩码：32 位图靠 alpha 通道，这里全 0（= 全部不透明），每行按 4 字节对齐。
    mask_row = ((size + 31) // 32) * 4
    mask = bytes(mask_row * size)

    return header + bytes(xor) + mask


def build_ico(entries):
    count = len(entries)
    directory = struct.pack("<HHH", 0, 1, count)

    offset = 6 + 16 * count
    body = bytearray()
    records = bytearray()

    for size, data in entries:
        # 256 在目录里写 0（一个字节放不下 256）。
        dim = 0 if size >= 256 else size
        records += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset)
        body += data
        offset += len(data)

    return directory + bytes(records) + bytes(body)


def main():
    if len(sys.argv) < 2:
        raise SystemExit("用法：python make-app-icon.py <输出 .ico 路径>")

    output = sys.argv[1]
    os.makedirs(os.path.dirname(os.path.abspath(output)), exist_ok=True)

    entries = []
    for size in SIZES:
        entries.append((size, to_ico_entry(size, render(size))))
        print(f"  已渲染 {size}x{size}")

    with open(output, "wb") as handle:
        handle.write(build_ico(entries))

    print(f"已写出 {output}（{os.path.getsize(output):,} 字节，{len(SIZES)} 个尺寸）")


if __name__ == "__main__":
    main()

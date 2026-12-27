#!/usr/bin/env python3
"""把日志里手动试玩的定时记录（"[Perf] | …"，启动参数 -perfLog=N 打的）转成 CSV，用 Excel 看曲线。

用法：python -I Tools/perf_log.py <日志文件>... [-o 输出.csv]
  日志可以是 adb logcat 存下来的、Windows 包的 Player.log、Editor.log、浏览器 Console 存下来的；
  每行里 "[Perf] |" 之后的部分按 " | " 切开（logcat 的前缀、浏览器日志末尾的 '", source: …' 都去掉）。
  列名用日志里 "[Dev] Perf log every … Columns: …" 那一行；找不到时用下面的 HEADER（和 PerfLog.Header 一样）。
  不写 -o 时打到标准输出。读不到 n/a 的格子照样写 n/a。只用标准库。
"""
import argparse
import csv
import io
import sys

PREFIX = "[Perf] |"
COLUMNS_MARK = "Columns: "
HEADER = ("time_s | scene | fps | target | frame_ms | frame_max_ms | main_ms | render_ms | draws | setpass | batches | tris | verts | "
          "sys_mb | unity_mb | gfx_mb | heap_mb | heap_reserved_mb | alloc_avg_b | alloc_max_b | alloc_frames | frames | gc")


def split_row(text):
    return [cell.strip() for cell in text.split("|")]


def parse(paths):
    header = None
    rows = []
    for path in paths:
        with io.open(path, encoding="utf-8", errors="replace") as f:
            for line in f:
                if header is None and "[Dev] Perf log every" in line and COLUMNS_MARK in line:
                    text = line.split(COLUMNS_MARK, 1)[1]
                    header = split_row(text.split('"', 1)[0].strip())
                    continue
                at = line.find(PREFIX)
                if at < 0:
                    continue
                text = line[at + len(PREFIX):]
                text = text.split('"', 1)[0].rstrip()  # 浏览器日志：'…", source: …'
                row = split_row(text)
                if rows and rows[-1] == row:
                    continue  # 同一行打了两遍（Editor.log 里有时会），时间那一列不会重复
                rows.append(row)
    return header or split_row(HEADER), rows


def main():
    parser = argparse.ArgumentParser(description="Turn [Perf] log lines into CSV.")
    parser.add_argument("logs", nargs="+", help="log files (logcat, Player.log, Editor.log, saved browser console)")
    parser.add_argument("-o", "--output", help="CSV file to write (default: stdout)")
    args = parser.parse_args()
    header, rows = parse(args.logs)
    if not rows:
        print("no [Perf] lines found (was the build started with -perfLog=N?)", file=sys.stderr)
        return 1
    bad = [r for r in rows if len(r) != len(header)]
    if bad:
        print(f"warning: {len(bad)} line(s) have {len(bad[0])} columns, the header has {len(header)}; written as they are", file=sys.stderr)
    out = io.open(args.output, "w", encoding="utf-8", newline="") if args.output else sys.stdout
    try:
        if args.output:
            writer = csv.writer(out)
        else:
            # Windows text stdout already translates "\n" to "\r\n"; keep CSV's default
            # "\r\n" out of the stdout branch so redirected bytes match the -o file.
            writer = csv.writer(out, lineterminator="\n")
        writer.writerow(header)
        writer.writerows(rows)
    finally:
        if args.output:
            out.close()
    if args.output:
        print(f"{len(rows)} rows -> {args.output}", file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main())

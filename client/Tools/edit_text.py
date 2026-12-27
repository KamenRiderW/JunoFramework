"""改文本表（Tables/Datas/Text.xlsx）：加模块 sheet、加 key、按 key 改某一列的值（docs/modules/testing-and-dev-tools.md 第 5 节、docs/modules/tables-text-and-localization.md）。

用法：python Tools/edit_text.py Tables/Datas/Text.xlsx [参数 ...]
  改：key=列名=值，例 "Login.Failed=en=Login failed." "Common.Ok=max_length=23"
  加 key：--add key 列名=值 列名=值 ...，例 --add DailyReward.Title zh=每日签到 "en=Daily Reward" usage=签到窗口的标题 max_length=24
    加到和 key 的模块（第一个点前面那段）同名的 sheet 末尾（sheet 名就是模块名）；表头里的每个语言列（key、usage、max_length 以外的列，
    还没上线的语言也算）都要给；key 的格式是"模块.名字"（每段首字母大写，只用字母和数字），任何 sheet 里已经有了就报错；
    要写的那一行（最后一个有 key 的行的下一行）不是空的也报错（比如有注释），在 Excel 里看一下。
  加 sheet：--add-sheet 模块名，照第一个模块 sheet 复制表头（前 4 行、列宽、冻结），加在最后（不用改登记表，见文本表的"说明" sheet）。
  一次可以混着写，按"加 sheet → 加 key → 改"的顺序做（刚加的 key 也能改）。
  不加 -I：openpyxl 一般装在用户目录的 site-packages（pip install --user），-I 不加载那里。
  列名是表头那一行的名字（zh、en、usage、max_length……）；值里写反斜杠加 n 表示换行；max_length 按整数写。
  每个 sheet 第一格以 ## 开头的才是数据表，数据从第 5 行开始。
  加 sheet、加 key 有任何一处不对就什么都不写；改的时候没找到的 key=列 打印出来，找到的照改。
  最后打印做了什么。改完要在 Unity 里转换表格（菜单 JunoFramework/资源/转换表格）。依赖 openpyxl。
  openpyxl 是整份读进来再整份写出去：表里有公式、图片、图表时会丢（公式的缓存值、图片），所以这时不改、直接退出；
  先写到同一个文件夹里的临时文件、写完再换掉原文件（写到一半出错原文件不动）；什么都没改到就不写。
"""
import copy
import os
import re
import sys
import tempfile

import openpyxl

for stream in (sys.stdout, sys.stderr):
    if hasattr(stream, "reconfigure"):
        stream.reconfigure(encoding="utf-8")

FIRST_DATA_ROW = 5
HEADER_ROWS = 4
KEY_PATTERN = re.compile(r"^[A-Z][A-Za-z0-9]*(\.[A-Z][A-Za-z0-9]*)+$")
SHEET_PATTERN = re.compile(r"^[A-Z][A-Za-z0-9]*$")
NOT_LANGUAGE = ("key", "usage", "max_length")


def parse(args):
    """拆成 (要加的 sheet, 要加的 key, 要改的格子)。--add 后面跟的"列名=值"一直取到下一个 -- 开头的参数，或者等号前面带点的（那是 key=列名=值）。"""
    sheets, adds, edits, errors = [], [], [], []
    i = 0
    while i < len(args):
        arg = args[i]
        if arg == "--add-sheet":
            if i + 1 >= len(args):
                errors.append("--add-sheet 后面要写模块名")
                break
            sheets.append(args[i + 1])
            i += 2
            continue
        if arg == "--add":
            if i + 1 >= len(args):
                errors.append("--add 后面要写 key")
                break
            key, columns = args[i + 1], {}
            i += 2
            while i < len(args) and not args[i].startswith("--") and "=" in args[i] and "." not in args[i].split("=", 1)[0]:
                col, value = args[i].split("=", 1)
                if col in columns:
                    errors.append(f"--add {key}：列 {col} 写了两次")
                columns[col] = value
                i += 1
            adds.append((key, columns))
            continue
        parts = arg.split("=", 2)
        if len(parts) != 3:
            errors.append(f"参数要写成 key=列名=值、--add key 列名=值 ...、--add-sheet 模块名：{arg}")
        else:
            edits.append(tuple(parts))
        i += 1
    return sheets, adds, edits, errors


def to_cell(col, value):
    """命令行的值换成格子里的值：max_length 是整数（空字符串是清空），其余把反斜杠加 n 换成换行。"""
    if col == "max_length":
        return None if value == "" else int(value)
    return value.replace("\\n", "\n")


def data_sheets(wb):
    for ws in wb.worksheets:
        if isinstance(ws["A1"].value, str) and ws["A1"].value.startswith("##") and "key" in header_of(ws):
            yield ws


def header_of(ws):
    return [c.value for c in ws[1]]


def last_data_row(ws, key_col):
    """最后一个有 key 的行（没有数据时是表头的最后一行）。"""
    for r in range(ws.max_row, FIRST_DATA_ROW - 1, -1):
        if ws.cell(r, key_col).value:
            return r
    return HEADER_ROWS


def main():
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    xlsx = sys.argv[1]
    new_sheets, adds, edits, errors = parse(sys.argv[2:])
    if errors:
        sys.exit("参数不对：\n  " + "\n  ".join(errors))

    wb = openpyxl.load_workbook(xlsx)
    unsafe = []
    for ws in wb.worksheets:
        if getattr(ws, "_images", None) or getattr(ws, "_charts", None):
            unsafe.append(f"{ws.title}：有图片或图表")
        for row in ws.iter_rows():
            for cell in row:
                if cell.data_type == "f":
                    unsafe.append(f"{ws.title}!{cell.coordinate}：公式")
                    break
    if unsafe:
        sys.exit("表里有 openpyxl 存不回去的内容，不改（在 Excel 里改）：\n  " + "\n  ".join(unsafe[:10]))

    sheets = {ws.title: ws for ws in data_sheets(wb)}
    if not sheets:
        sys.exit("没有数据 sheet（第一格以 ## 开头、表头里有 key）")
    template = next(iter(sheets.values()))

    # 加 sheet
    for name in new_sheets:
        if not SHEET_PATTERN.match(name):
            errors.append(f"--add-sheet {name}：模块名要首字母大写、只用字母和数字")
        elif name in wb.sheetnames:
            errors.append(f"--add-sheet {name}：已经有这个 sheet")
        else:
            ws = wb.copy_worksheet(template)
            ws.title = name
            if ws.max_row >= FIRST_DATA_ROW:
                ws.delete_rows(FIRST_DATA_ROW, ws.max_row - HEADER_ROWS)
            ws.freeze_panes = template.freeze_panes
            for letter, dim in template.column_dimensions.items():
                ws.column_dimensions[letter].width = dim.width
            sheets[name] = ws

    # 加 key
    existing = {}
    for ws in sheets.values():
        key_col = header_of(ws).index("key") + 1
        for r in range(FIRST_DATA_ROW, ws.max_row + 1):
            k = ws.cell(r, key_col).value
            if k:
                existing[k] = ws.title
    added = 0
    for key, columns in adds:
        if not KEY_PATTERN.match(key):
            errors.append(f"--add {key}：key 要写成 模块.名字（每段首字母大写，只用字母和数字）")
            continue
        if key in existing:
            errors.append(f"--add {key}：{existing[key]} 里已经有这个 key")
            continue
        module = key.split(".", 1)[0]
        ws = sheets.get(module)
        if ws is None:
            errors.append(f"--add {key}：没有 {module} 这个 sheet（要新建就加 --add-sheet {module}）")
            continue
        header = header_of(ws)
        unknown = [c for c in columns if c not in header or c == "key"]
        if unknown:
            errors.append(f"--add {key}：{ws.title} 没有列 {', '.join(unknown)}（表头：{', '.join(str(h) for h in header[1:] if h)}）")
            continue
        languages = [h for h in header[1:] if h and h not in NOT_LANGUAGE]
        missing = [lang for lang in languages if not columns.get(lang)]
        if missing:
            errors.append(f"--add {key}：语言列 {', '.join(missing)} 没给（表头里的每个语言列都要给，还没上线的也算）")
            continue
        try:
            values = {col: to_cell(col, value) for col, value in columns.items()}
        except ValueError:
            errors.append(f"--add {key}：max_length 要写整数")
            continue
        key_col = header.index("key") + 1
        last = last_data_row(ws, key_col)
        row = last + 1
        taken = [ws.cell(row, c).coordinate for c in range(1, ws.max_column + 1) if ws.cell(row, c).value not in (None, "")]
        if taken:
            errors.append(f"--add {key}：{ws.title} 要写的第 {row} 行不是空的（{', '.join(taken)} 有内容），在 Excel 里看一下")
            continue
        for c in range(1, len(header) + 1):
            cell = ws.cell(row, c)
            if last >= FIRST_DATA_ROW:
                cell._style = copy.copy(ws.cell(last, c)._style)
        ws.cell(row, key_col).value = key
        for col, value in values.items():
            ws.cell(row, header.index(col) + 1).value = value
        existing[key] = ws.title
        added += 1

    if errors:
        sys.exit("有问题，什么都没写：\n  " + "\n  ".join(errors))

    # 改
    done, changed = set(), 0
    for ws in sheets.values():
        header = header_of(ws)
        key_col = header.index("key") + 1
        for r in range(FIRST_DATA_ROW, ws.max_row + 1):
            key = ws.cell(r, key_col).value
            for k, col, value in edits:
                if key != k:
                    continue
                if col not in header or col == "key":
                    sys.exit(f"{ws.title} 没有列 {col}（表头：{', '.join(str(h) for h in header[1:] if h)}），什么都没写")
                try:
                    new = to_cell(col, value)
                except ValueError:
                    sys.exit(f"{k}：max_length 要写整数，什么都没写")
                cell = ws.cell(r, header.index(col) + 1)
                if cell.value != new:
                    cell.value = new
                    changed += 1
                done.add((k, col))
    missing = [(k, c) for k, c, _ in edits if (k, c) not in done]

    wrote = bool(new_sheets or added or changed)
    if wrote:
        folder = os.path.dirname(os.path.abspath(xlsx))
        fd, tmp = tempfile.mkstemp(suffix=".xlsx", dir=folder)
        os.close(fd)
        try:
            wb.save(tmp)
            os.replace(tmp, xlsx)
        finally:
            if os.path.exists(tmp):
                os.remove(tmp)
    print(f"加了 {len(new_sheets)} 个 sheet、{added} 个 key，改了 {changed} 处（找到 {len(done)} 个 key=列）"
          f"{'' if wrote else '，没改动、没写文件'}；没找到的：{missing}")


if __name__ == "__main__":
    main()

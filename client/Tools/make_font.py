"""生成界面用的字体（第 8 项改成主字体 + 中文补充字体两级）。

思源黑体的可变字重版（SourceHanSansSC-VF.ttf，36 MB，默认字重是最细的 ExtraLight）不能直接用：
整个文件会进下载包，而且默认字重太细。这个脚本从它生成固定字重（Bold，wght 700）、只含需要的字的 TrueType 字体，
放进 Assets/Fonts/。TextMeshPro 的动态字体资源从这些文件在运行时生成字形（第 8 项）。

目标（--target，默认 main、cjk、boot 都生成）：
- main：主字体 JunoFrameworkSans-Main.ttf。ASCII 可打印字符 + Tools/font_ui_chars.txt（界面固定文字用到的字，
  由 Unity 菜单 JunoFramework/资源/收集界面用到的字 生成）+ Tools/font_extra_chars.txt（手写的额外字）。
  放 Common 分组，跟着界面在进登录场景前下载，所以只收界面上一定会用到的字。
- cjk：中文补充字体 JunoFrameworkSans-CJK.ttf。GB2312 第 1 区（中文标点和符号）、第 3 区（全角字母数字）、
  一级和二级汉字（16–87 区，6763 个）。放 UI_FontCjk 分组，登录界面出来后在后台下载，挂成主字体的补充字体，
  用来显示玩家输入的、服务器下发的任意中文。
- boot：随包的启动阶段字体 JunoFrameworkSans-Boot.ttf。ASCII 可打印字符 + 启动阶段文字（文本表里 key 以 Boot. 开头的行，
  转换表格时另存的 Assets/Data/Text/BootTexts.json，所有语言）用到的字。Loading 和"请旋转设备"的旧版 Text 用它：
  它们在表格、主字体下载之前就要显示（Unity 内置字体在 WebGL 上没有中文）。随 Boot 场景进安装包，所以只收这些字。
（第 7 项的旧字体 JunoFrameworkSansSC-Bold.ttf 给旧版 Text 用，第 8 项第 3 步界面全部换成 TextMeshPro 后删掉了，legacy 目标也去掉了。）

- 只保留 cmap 能直接找到的字形；去掉排版特性（GSUB / GPOS）、竖排度量、字形名。
- 授权：思源黑体是 SIL OFL 1.1，保留字体名 "Source"。裁剪过的字体是修改版，不能再用这个名字，
  所以把字体内部的名字改掉（JunoFramework Sans ...）；版权、商标、授权说明原样保留。OFL 原文在 Assets/Fonts/OFL.txt。
- 输出的内容只取决于源文件、字符表和这里的参数，重新运行结果相同。

用法（项目根目录）：python Tools/make_font.py [--target main|cjk|boot ...] [--source 源文件]
依赖：pip install fonttools
"""
import argparse
import json
import os
import sys

from fontTools import subset
from fontTools.ttLib import TTFont
from fontTools.varLib import instancer

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

DEFAULT_SOURCE = os.path.join(ROOT, "ArtSource", "Fonts", "SourceHanSansSC-VF.ttf")
FONTS = os.path.join(ROOT, "Assets", "Fonts")
EXTRA_CHARS = os.path.join(ROOT, "Tools", "font_extra_chars.txt")
UI_CHARS = os.path.join(ROOT, "Tools", "font_ui_chars.txt")
BOOT_TEXTS = os.path.join(ROOT, "Assets", "Data", "Text", "BootTexts.json")

WEIGHT = 700
STYLE = "Bold"

# 原样保留的 name 记录：版权、商标、厂商、设计师、网址、授权说明。其余（含带 "Source" 的字体名）重写或去掉。
KEEP_NAME_IDS = {0, 7, 8, 9, 11, 12, 13, 14}


def gb2312_chars(rows):
    chars = []
    for row in rows:
        for col in range(1, 95):
            try:
                chars.append(bytes([0xA0 + row, 0xA0 + col]).decode("gb2312"))
            except UnicodeDecodeError:
                pass  # 区里的空位
    return chars


def read_char_file(path):
    chars = set()
    if os.path.exists(path):
        with open(path, encoding="utf-8") as f:
            for line in f:
                if not line.startswith("#"):
                    chars.update(ch for ch in line if not ch.isspace())
    return chars


def ascii_chars():
    return {chr(c) for c in range(0x20, 0x7F)}


def hanzi(level_rows, expected):
    chars = gb2312_chars(level_rows)
    if len(chars) != expected:
        sys.exit(f"GB2312 {level_rows} 区的汉字应为 {expected} 个，实际 {len(chars)}")
    return chars


def main_chars():
    return ascii_chars() | read_char_file(UI_CHARS) | read_char_file(EXTRA_CHARS)


def boot_chars():
    if not os.path.exists(BOOT_TEXTS):
        sys.exit(f"没有 {BOOT_TEXTS}：先在 Unity 里转换表格（JunoFramework/资源/转换表格）")
    with open(BOOT_TEXTS, encoding="utf-8") as f:
        data = json.load(f)
    chars = ascii_chars()
    for row in data.get("rows", []):
        for text in row.get("texts", []):
            chars.update(ch for ch in text if not ch.isspace())
    return chars


def cjk_chars():
    chars = set(gb2312_chars([1, 3]))
    chars.update(hanzi(range(16, 56), 3755))
    chars.update(hanzi(range(56, 88), 3008))
    return chars


TARGETS = {
    "main": dict(out="JunoFrameworkSans-Main.ttf", chars=main_chars, family="JunoFramework Sans",
                 full="JunoFramework Sans Bold", ps="JunoFrameworkSans-Bold",
                 note="Modified for JunoFramework from Adobe's font (see copyright): static Bold instance, UI character subset."),
    "cjk": dict(out="JunoFrameworkSans-CJK.ttf", chars=cjk_chars, family="JunoFramework Sans CJK",
                full="JunoFramework Sans CJK Bold", ps="JunoFrameworkSansCJK-Bold",
                note="Modified for JunoFramework from Adobe's font (see copyright): static Bold instance, GB2312 subset."),
    "boot": dict(out="JunoFrameworkSans-Boot.ttf", chars=boot_chars, family="JunoFramework Sans Boot",
                 full="JunoFramework Sans Boot Bold", ps="JunoFrameworkSansBoot-Bold",
                 note="Modified for JunoFramework from Adobe's font (see copyright): static Bold instance, boot text subset."),
}


def rename(font, family, full, ps, note):
    name = font["name"]
    name.names = [r for r in name.names if r.nameID in KEEP_NAME_IDS]
    version = font["head"].fontRevision
    for name_id, text in {
        1: family,
        2: STYLE,
        3: f"{version:.3f};JunoFramework;{ps}",
        4: full,
        5: f"Version {version:.3f}",
        6: ps,
        10: note,
    }.items():
        name.setName(text, name_id, 3, 1, 0x409)
        name.setName(text, name_id, 1, 0, 0)

    os2 = font["OS/2"]
    os2.usWeightClass = WEIGHT
    os2.fsSelection = (os2.fsSelection | (1 << 5)) & ~(1 << 6)  # bold，不是 regular
    font["head"].macStyle |= 1


def build(font, target, out_dir):
    """font：已经实例化成 Bold 的字体（会被原地裁剪）。"""
    spec = TARGETS[target]
    chars = spec["chars"]()
    cmap = font.getBestCmap()
    missing = sorted(ch for ch in chars if ord(ch) not in cmap)

    options = subset.Options()
    options.layout_features = []
    options.hinting = False
    options.glyph_names = False
    options.name_IDs = ["*"]
    options.name_languages = ["*"]
    options.drop_tables += ["GSUB", "GPOS", "GDEF", "BASE", "vhea", "vmtx", "VORG", "STAT", "DSIG"]
    subsetter = subset.Subsetter(options)
    subsetter.populate(unicodes=[ord(ch) for ch in chars])
    subsetter.subset(font)

    rename(font, spec["family"], spec["full"], spec["ps"], spec["note"])
    font.recalcTimestamp = False  # 不写入生成时间，重新运行输出相同，git 里不会无故变化
    out = os.path.join(out_dir, spec["out"])
    os.makedirs(os.path.dirname(out), exist_ok=True)
    font.save(out)

    size = os.path.getsize(out)
    print(f"{target}：写出 {out}：{size / 1024:.0f} KB，{font['maxp'].numGlyphs} 个字形，要求 {len(chars)} 个字符")
    if missing:
        print(f"  源字体里没有的字符 {len(missing)} 个：{''.join(missing)}")


def main():
    parser = argparse.ArgumentParser(description="从思源黑体可变字重版生成界面字体")
    parser.add_argument("--source", default=DEFAULT_SOURCE)
    parser.add_argument("--target", nargs="*", choices=sorted(TARGETS), default=["main", "cjk", "boot"])
    parser.add_argument("--out-dir", default=FONTS)
    args = parser.parse_args()

    for target in args.target:
        # 每个目标都从源文件重新实例化：先保存再读回的字体裁剪出来和直接裁剪的不完全相同，
        # 这样每个目标的输出只取决于源文件和它自己的字表，重新运行结果相同。
        source = TTFont(args.source)
        if "fvar" not in source:
            sys.exit(f"{args.source} 不是可变字重字体")
        build(instancer.instantiateVariableFont(source, {"wght": WEIGHT}), target, args.out_dir)


if __name__ == "__main__":
    main()

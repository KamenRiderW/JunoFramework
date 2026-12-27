# -*- coding: utf-8 -*-
"""JunoFramework Roslyn 分析器构建：编译、复制 DLL、更新 .meta 的 userData、检查源码/DLL 是否一致。

用法（client/ 目录下）：
  python -I Tools/Roslyn/build.py          编译并复制 DLL，更新 .meta 的 userData
  python -I Tools/Roslyn/build.py check    不编译，检查源码/DLL hash、.meta 配置和 asmdef/asmref 引用
  python -I Tools/Roslyn/build.py verify   跑验证工程（先做 check）

只用标准库。DLL 直接提交进 git；`.meta` 的 GUID 不要重新生成。
"""
import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

for stream in (sys.stdout, sys.stderr):
    if hasattr(stream, "reconfigure"):
        stream.reconfigure(encoding="utf-8")

ROOT = Path(__file__).resolve().parents[2]
PROJECT_DIR = ROOT / "Tools" / "Roslyn" / "JunoFramework.Analyzers"
CSPROJ = PROJECT_DIR / "JunoFramework.Analyzers.csproj"
BUILD_DLL = PROJECT_DIR / "bin" / "Release" / "netstandard2.0" / "JunoFramework.Analyzers.dll"
ASSET_DIR = ROOT / "Assets" / "Scripts" / "Analyzers"
ASSET_DLL = ASSET_DIR / "JunoFramework.Analyzers.dll"
ASSET_META = ASSET_DIR / "JunoFramework.Analyzers.dll.meta"
FALLBACK_HASHES = ROOT / "Tools" / "Roslyn" / "JunoFramework.Analyzers.hashes"
VERIFY_PROJECT = ROOT / "Tools" / "Roslyn" / "JunoFramework.Analyzers.Verify" / "JunoFramework.Analyzers.Verify.csproj"
SOURCE_GLOBS = ("*.cs", "*.csproj", "AnalyzerReleases.*.md")
USER_DATA_RE = re.compile(r"^v1\|src=[0-9a-f]+\|dll=[0-9a-f]+\|dotnet=(.*)$")


def source_files():
    files = []
    for pattern in SOURCE_GLOBS:
        files.extend(PROJECT_DIR.rglob(pattern))
    files = [p for p in files if p.is_file() and not any(part.lower() in ("bin", "obj") for part in p.parts)]
    return sorted(set(files), key=lambda p: p.relative_to(ROOT).as_posix())


def hash_files(files):
    h = hashlib.sha256()
    for p in files:
        h.update(p.relative_to(ROOT).as_posix().encode("utf-8"))
        h.update(b"\0")
        h.update(p.read_bytes())
        h.update(b"\0")
    return h.hexdigest()


def hash_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def dotnet_version():
    try:
        return subprocess.run(["dotnet", "--version"], capture_output=True, text=True, check=True).stdout.strip()
    except Exception:
        return "unknown"


def user_data_of(text):
    for line in text.splitlines():
        if line.strip().startswith("userData:"):
            value = line.split(":", 1)[1].strip()
            if len(value) >= 2 and value[0] == value[-1] and value[0] in ("'", '"'):
                value = value[1:-1]
            return value
    return None


def set_user_data(text, value):
    lines = text.splitlines()
    for i, line in enumerate(lines):
        if line.strip().startswith("userData:"):
            indent = line[: len(line) - len(line.lstrip())]
            lines[i] = indent + 'userData: "' + value + '"'
            return "\n".join(lines) + ("\n" if text.endswith("\n") else "")
    raise SystemExit("错误：.meta 里没有 userData 行；请从 git 恢复 .meta，不要生成新 GUID")


def meta_problems(text):
    """本副本不依赖 git 和仓库外的检查脚本：只检查 userData 行存在且格式正确。"""
    value = user_data_of(text)
    if not value:
        return [ASSET_META.name + "：缺少 userData 行（应为 v1|src=...|dll=...|dotnet=...）"]
    if not USER_DATA_RE.match(value):
        return [ASSET_META.name + "：userData 格式不对（应为 v1|src=...|dll=...|dotnet=...）：" + value]
    return []


def read_meta():
    if not ASSET_META.is_file():
        raise SystemExit("错误：" + str(ASSET_META) + " 不存在；先从 git 恢复 .meta，不要生成新 GUID")
    try:
        return ASSET_META.read_text(encoding="utf-8")
    except OSError as e:
        raise SystemExit("错误：读取 " + str(ASSET_META) + " 失败（Unity 可能占着 .meta，先关 Unity/退出 Play）：" + str(e))


def analyzer_guids():
    guids = set()
    if ASSET_DIR.is_dir():
        for meta in sorted(ASSET_DIR.glob("*.dll.meta")):
            try:
                m = re.search(r"^guid:\s*([0-9a-fA-F]{32})\s*$", meta.read_text(encoding="utf-8"), re.M)
            except OSError:
                continue
            if m:
                guids.add(m.group(1).lower())
    return guids


def analyzer_reference_problems():
    """文件系统扫描 Assets/**/*.asmdef|*.asmref（不依赖 git）；分析器不能被 asmdef/asmref 引用。"""
    problems = []
    guids = analyzer_guids()
    assets = ROOT / "Assets"
    candidates = []
    if assets.is_dir():
        for pattern in ("*.asmdef", "*.asmref"):
            candidates.extend(assets.rglob(pattern))
    for path in sorted(candidates):
        rel = path.relative_to(ROOT).as_posix()
        try:
            data = json.loads(path.read_text(encoding="utf-8-sig"))
        except Exception:
            continue
        if path.name.endswith(".asmdef"):
            refs = data.get("precompiledReferences") or []
        else:
            refs = [data.get("reference") or ""]
        for ref in refs:
            if not isinstance(ref, str):
                continue
            low = ref.lower()
            if "junoframework.analyzers" in low or any(g in low for g in guids):
                problems.append((rel, "引用了分析器 DLL：" + ref + "；分析器不能被 asmdef/asmref 引用"))
    return problems


def build():
    cmd = ["dotnet", "build", str(CSPROJ), "-c", "Release", "-v", "minimal"]
    print("+ " + " ".join(cmd))
    if subprocess.run(cmd, cwd=str(ROOT)).returncode != 0:
        raise SystemExit("dotnet build 失败")
    if not BUILD_DLL.is_file():
        raise SystemExit("错误：找不到编译产物 " + str(BUILD_DLL))
    ASSET_DIR.mkdir(parents=True, exist_ok=True)
    meta = read_meta()
    src = hash_files(source_files())
    dll = hash_file(BUILD_DLL)
    value = "v1|src=" + src + "|dll=" + dll + "|dotnet=" + dotnet_version()
    old_dll = None
    if ASSET_DLL.is_file():
        try:
            old_dll = ASSET_DLL.read_bytes()
        except OSError:
            pass
    tmp = ASSET_DLL.with_suffix(".dll.tmp")
    shutil.copy2(str(BUILD_DLL), str(tmp))
    try:
        os.replace(str(tmp), str(ASSET_DLL))
    except OSError as e:
        try:
            tmp.unlink()
        except OSError:
            pass
        raise SystemExit("错误：替换 " + str(ASSET_DLL) + " 失败（Unity 可能占着 DLL，先关 Unity/退出 Play）：" + str(e))
    try:
        ASSET_META.write_bytes(set_user_data(meta, value).encode("utf-8"))
    except OSError as e:
        if old_dll is not None:
            try:
                ASSET_DLL.write_bytes(old_dll)
            except OSError:
                pass
        raise SystemExit("错误：写入 " + str(ASSET_META) + " 失败（Unity 可能占着 .meta，先关 Unity/退出 Play）：" + str(e))
    try:
        FALLBACK_HASHES.write_bytes((value + "\n").encode("utf-8"))
        print("已写回退文件 " + str(FALLBACK_HASHES.relative_to(ROOT)))
    except OSError as e:
        print("警告：回退文件写不进去（" + str(e) + "）；.meta 的 userData 仍有效")
    print("已更新 " + str(ASSET_DLL.relative_to(ROOT)))
    print("userData: " + value)
    check()


def check():
    if not ASSET_DLL.is_file():
        raise SystemExit("错误：" + str(ASSET_DLL) + " 不存在")
    meta = read_meta()
    problems = meta_problems(meta)
    if problems:
        raise SystemExit("错误：.meta 配置不对：" + "；".join(problems))
    value = user_data_of(meta)
    if not value and FALLBACK_HASHES.is_file():
        try:
            value = FALLBACK_HASHES.read_text(encoding="utf-8").strip()
            print("userData 为空，使用回退文件 " + str(FALLBACK_HASHES.relative_to(ROOT)))
        except OSError as e:
            raise SystemExit("错误：读取回退文件失败：" + str(e))
    if not value:
        raise SystemExit("错误：.meta 的 userData 为空；先跑 build，或从 git 恢复 .meta")
    m = re.match(r"v1\|src=([0-9a-f]+)\|dll=([0-9a-f]+)\|dotnet=(.*)$", value)
    if not m:
        raise SystemExit("错误：userData 格式不对：" + value)
    expected_src = hash_files(source_files())
    if expected_src != m.group(1):
        raise SystemExit("错误：源码 hash 不匹配（DLL 过期）；跑 python -I Tools/Roslyn/build.py")
    try:
        expected_dll = hash_file(ASSET_DLL)
    except OSError as e:
        raise SystemExit("错误：读取 " + str(ASSET_DLL) + " 失败（Unity 可能占着 DLL，先关 Unity/退出 Play）：" + str(e))
    if expected_dll != m.group(2):
        raise SystemExit("错误：DLL hash 不匹配（DLL 被替换/截断）；跑 python -I Tools/Roslyn/build.py")
    refs = analyzer_reference_problems()
    if refs:
        raise SystemExit("错误：asmdef/asmref 引用了分析器：" + "；".join(f"{where}：{msg}" for where, msg in refs))
    print("check 通过：源码和 DLL 都是最新的")
    print("src=" + m.group(1))
    print("dll=" + m.group(2))


def verify():
    if not VERIFY_PROJECT.is_file():
        raise SystemExit("错误：找不到验证工程 " + str(VERIFY_PROJECT))
    check()
    if subprocess.run(["dotnet", "run", "--project", str(VERIFY_PROJECT), "-c", "Release"], cwd=str(ROOT)).returncode != 0:
        raise SystemExit("验证失败")


def main():
    parser = argparse.ArgumentParser(description="JunoFramework Roslyn 分析器构建")
    parser.add_argument("command", nargs="?", default="build", choices=("build", "check", "verify"))
    parser.add_argument("--check", action="store_true", dest="check_alias", help="等价于 check")
    args = parser.parse_args()
    if args.check_alias:
        args.command = "check"
    if args.command == "build":
        build()
    elif args.command == "check":
        check()
    else:
        verify()


if __name__ == "__main__":
    main()

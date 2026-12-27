#!/usr/bin/env python3
r"""内容签名 CLI（发布根签名索引 / detached 签名 / release.json 指针 / 轮换 / 发布审计）。

唯一签名执行者：Unity/Editor 只产出内容和公钥，生产私钥不进 Unity；发布端用本脚本对最终发布根
`ServerData/Release/<product>/<platform>/` 生成签名索引、detached `.sig`、`release.json` 指针和
发布台账，并在写指针前自验；`audit` 对发布根做完整发布审计（篡改/漏签/多余文件/私钥/PDB/缺生产公钥）。

用法：
  python -I Tools/content_sign.py sign --product online-windows --platform StandaloneWindows64 \
      --key TestOutput/content-signing/keys/test-key-1.pem --mode local-test \
      --report TestOutput/content-signing/reports/sign-baseline.json
  python -I Tools/content_sign.py rotate --product online-windows --platform StandaloneWindows64 \
      --key TestOutput/content-signing/keys/test-key-1.pem --new-key-id test-key-2 --epoch 1 \
      --mode local-test --report TestOutput/content-signing/reports/rotate-1.json
  python -I Tools/content_sign.py sign --product online-windows --platform StandaloneWindows64 \
      --key TestOutput/content-signing/keys/test-key-2.pem --rotation key_rotation_1.json \
      --mode local-test --report TestOutput/content-signing/reports/sign-seq2.json
  python -I Tools/content_sign.py audit --product online-windows --platform StandaloneWindows64 \
      --report TestOutput/content-signing/reports/audit.json
  python -I Tools/content_sign.py selftest --fixtures-dir TestOutput/content-signing/selftest

`--release-dir` 默认 `ServerData/Release/<product>/<platform>/`；`--config` 默认
`ProjectSettings/JunoFrameworkContentSigning.json`（只有公钥）；`--resource-paths` 默认
`ProjectSettings/JunoFrameworkResourcePaths.json`（缺清单时 release 失败；夹具可用 `--skip-resource-paths`）。
私钥只从 `--key` 路径或环境变量 `JUNOFRAMEWORK_CONTENT_SIGNING_KEY` 读；日志/报告绝不打印私钥/口令，
台账只记非私密发布字段（product/platform/baseline/generation/sequence/keyId/indexSha/
catalogSha/buildCommit/packageSha/signerVersion/publicKeySha/mode + rotationEpoch/rotationSha/
rotationSignedByKeyId），不记私钥路径。序号取“台账 + 现有索引文件”的最大值 + 1；同序号只允许同 payload
幂等重签，低序号不会回退指针。轮换：`rotate` 用旧根/当前 key 签 `key_rotation_<epoch>.json` + `.sig`；
`sign --rotation` 用链末端新钥签索引并写 pointer.rotation；发布根已有轮换对象时 sign 必须带 --rotation，
pointer 的 epoch 不回退。`audit` 从构建清单 key 起逐代验轮换链、只接受链末端 key 签的索引，并要求台账有
同一 sequence/indexSha/keyId/rotationEpoch 的记录。
退出码：0 通过，1 签名/审计失败，2 用法错误。

边界：本脚本只写发布根里的 index/.sig/release.json/台账，不改 Unity 构建产物（Builds/、ServerData/Production/）；
不接运行时验签；不实现 provider/缓存/回滚；不伪造 CodeManifest.entries（代码签名条目由后续实现负责）。
"""

from __future__ import annotations

import argparse
import base64
import datetime as _datetime
import fnmatch
import hashlib
import json
import os
import posixpath
import re
import shutil
import subprocess
import sys
import tempfile
import urllib.parse
from pathlib import Path

for stream in (sys.stdout, sys.stderr):
    if hasattr(stream, "reconfigure"):
        stream.reconfigure(encoding="utf-8")

REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_CONFIG = REPO_ROOT / "ProjectSettings/JunoFrameworkContentSigning.json"
DEFAULT_RESOURCE_PATHS = REPO_ROOT / "ProjectSettings/JunoFrameworkResourcePaths.json"

SCHEMA_VERSION = 1
ALGORITHM = "RSA-2048-SHA-256-PKCS1v15"
MAX_POINTER_BYTES = 64 * 1024
MAX_INDEX_BYTES = 16 * 1024 * 1024
MAX_SIGNATURE_BYTES = 16 * 1024
MAX_ROTATION_BYTES = 16 * 1024
ROTATION_FIELDS = {"schemaVersion", "epoch", "newKeyId", "newModulus", "newExponent", "signedByKeyId"}
MAX_FILES = 20000
MAX_PATH_LENGTH = 512
RSA_MODULUS_BYTES = 256
RSA_SIGNATURE_BYTES = 256
SIGNER_VERSION = "content_sign.py/1"
BUILD_MANIFEST = "release-build-manifest.json"
POINTER = "release.json"
LEDGER = "signing-ledger.jsonl"  # 发布根内的本地台账；不进包/CDN（上传白名单不含台账和构建清单）

KINDS = ("catalog", "bundle", "code", "metadata", "manifest", "version", "other")
PLATFORMS = {
    "Android", "iOS", "StandaloneWindows64", "StandaloneWindows", "StandaloneLinux64",
    "StandaloneOSX", "WebGL",
}
PRODUCT_RE = re.compile(r"^[a-z][a-z0-9-]*$")
INDEX_NAME_RE = re.compile(r"^content_index_([0-9]+)\.json$")
VERSION_RE = re.compile(r"^[0-9]+(?:\.[0-9]+){1,3}$")
ROTATION_RE = re.compile(r"^key_rotation_([1-9][0-9]*)\.json$")
SHA256_RE = re.compile(r"^[0-9a-f]{64}$")
CATALOG_HASH_RE = re.compile(r"^[0-9a-f]{32}$")
PRIVATE_KEY_MARKERS = (
    b"-----BEGIN RSA PRIVATE KEY-----",
    b"-----BEGIN PRIVATE KEY-----",
    b"-----BEGIN ENCRYPTED PRIVATE KEY-----",
    b"-----BEGIN OPENSSH PRIVATE KEY-----",
    b"-----BEGIN EC PRIVATE KEY-----",
)
FORBIDDEN_EXTENSIONS = {
    ".pdb": "PDB 调试符号", ".dsym": "dSYM 调试符号", ".debug": "调试符号",
    ".mdb": "Mono 调试符号", ".sym": "符号文件", ".dwarf": "DWARF 调试符号",
}
KEY_FILE_EXTENSIONS = {".pem", ".key", ".pfx", ".p12", ".jks", ".keystore"}
SHA256_DIGEST_INFO_PREFIX = bytes.fromhex("3031300d060960864801650304020105000420")


class InputError(Exception):
    """签名/审计输入不满足契约；rule 是报告里的检查 ID。"""

    def __init__(self, rule: str, message: str):
        super().__init__(message)
        self.rule = rule
        self.message = message


class Ctx:
    """一次命令的报告、检查和错误收集。"""

    def __init__(self, action: str, report_path: str | None):
        self.action = action
        self.report_path = Path(report_path) if report_path else None
        self.report = {
            "schemaVersion": 1,
            "tool": "content_sign.py",
            "signerVersion": SIGNER_VERSION,
            "action": action,
            "ok": False,
            "product": None,
            "platform": None,
            "mode": None,
            "releaseDir": None,
            "keyId": None,
            "testOnly": None,
            "publicKeySha256": None,
            "sequence": None,
            "index": None,
            "signature": None,
            "pointer": None,
            "indexSha256": None,
            "catalog": None,
            "catalogSha256": None,
            "catalogHash": None,
            "fileCount": None,
            "totalBytes": None,
            "buildCommit": None,
            "packageSha256": None,
            "checks": [],
            "errors": [],
            "warnings": [],
        }
        self._seen = set()

    def check(self, rule: str, ok: bool, message: str) -> bool:
        key = (rule, bool(ok), message)
        if key in self._seen:
            return bool(ok)
        self._seen.add(key)
        self.report["checks"].append({"id": rule, "ok": bool(ok), "message": message})
        if not ok:
            self.report["errors"].append({"rule": rule, "message": message})
        return bool(ok)

    def warn(self, rule: str, message: str) -> None:
        key = (rule, True, message)
        if key in self._seen:
            return
        self._seen.add(key)
        self.report["warnings"].append({"rule": rule, "message": message})
        self.report["checks"].append({"id": rule, "ok": True, "message": message, "warning": True})

    def fail(self, rule: str, message: str) -> None:
        self.check(rule, False, message)

    def set(self, **values) -> None:
        self.report.update(values)

    def finish(self) -> int:
        ok = not self.report["errors"]
        self.report["ok"] = ok
        text = json.dumps(self.report, ensure_ascii=False, indent=2, sort_keys=False) + "\n"
        if self.report_path:
            self.report_path.parent.mkdir(parents=True, exist_ok=True)
            self.report_path.write_text(text, encoding="utf-8", newline="\n")
        try:
            sys.stdout.write(text)
            if hasattr(sys.stdout, "flush"):
                sys.stdout.flush()
        except Exception as exc:
            try:
                print(f"content_sign: stdout 写入失败：{exc}", file=sys.stderr)
            except Exception:
                pass
        if not ok:
            first = self.report["errors"][0]
            try:
                print(f"content_sign: FAILED [{first['rule']}] {first['message']}", file=sys.stderr)
            except Exception:
                pass
            return 1
        return 0


def _fail(rule: str, message: str) -> None:
    raise InputError(rule, message)


def _is_int(value) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _require_int(obj, key: str, what: str, *, minimum: int = 0, maximum: int | None = None) -> int:
    value = obj.get(key)
    if not _is_int(value):
        _fail("SIGN-INDEX", f"{what}.{key} 必须是整数")
    if value < minimum:
        _fail("SIGN-INDEX", f"{what}.{key} 不能小于 {minimum}（实际 {value}）")
    if maximum is not None and value > maximum:
        _fail("SIGN-INDEX", f"{what}.{key} 超出上限 {maximum}（实际 {value}）")
    return value


def _require_str(obj, key: str, what: str, *, non_empty: bool = True) -> str:
    value = obj.get(key)
    if not isinstance(value, str) or (non_empty and not value.strip()):
        _fail("SIGN-INDEX", f"{what}.{key} 必须是{'非空' if non_empty else ''}字符串")
    return value


def _validate_relative_path(value: str, what: str) -> None:
    if not isinstance(value, str) or not value:
        _fail("SIGN-INDEX", f"{what} 路径为空")
    if len(value) > MAX_PATH_LENGTH:
        _fail("SIGN-INDEX", f"{what} 路径超过 {MAX_PATH_LENGTH} 字符")
    if "\\" in value:
        _fail("SIGN-INDEX", f"{what} 路径不能包含反斜杠")
    if value.startswith("/"):
        _fail("SIGN-INDEX", f"{what} 路径必须是相对路径")
    if len(value) >= 2 and value[1] == ":":
        _fail("SIGN-INDEX", f"{what} 路径不能是绝对路径")
    for ch in value:
        if ord(ch) < 0x20 or ord(ch) == 0x7F:
            _fail("SIGN-INDEX", f"{what} 路径不能包含控制字符")
    for segment in value.split("/"):
        if segment == "":
            _fail("SIGN-INDEX", f"{what} 路径不能有空段")
        if segment in (".", ".."):
            _fail("SIGN-INDEX", f"{what} 路径不能包含 . 或 .. 段")


def _ordinal_key(value: str) -> bytes:
    """C# StringComparer.Ordinal 的等价排序：按 UTF-16 代码单元比较。"""
    return value.encode("utf-16-be", "surrogatepass")


def _sha256_hex(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def _read_json_strict(path: Path, what: str):
    try:
        data = path.read_bytes()
    except OSError as exc:
        _fail("SIGN-CONFIG", f"读不了 {what} {path}：{exc}")
    return _parse_json_strict(data, what)


def _parse_json_strict(data: bytes, what: str):
    if not data:
        _fail("SIGN-CONFIG", f"{what} 是 0 字节")
    if data.startswith(b"\xef\xbb\xbf"):
        _fail("SIGN-CONFIG", f"{what} 不允许 UTF-8 BOM")
    try:
        text = data.decode("utf-8")
    except UnicodeDecodeError as exc:
        _fail("SIGN-CONFIG", f"{what} 不是合法 UTF-8：{exc}")

    def no_duplicates(pairs):
        result = {}
        for key, value in pairs:
            if key in result:
                _fail("SIGN-CONFIG", f"{what} 有重复的键 '{key}'")
            result[key] = value
        return result

    def reject_constant(value):
        _fail("SIGN-CONFIG", f"{what} 不允许 {value}")

    try:
        return json.loads(text, object_pairs_hook=no_duplicates, parse_constant=reject_constant)
    except InputError:
        raise
    except json.JSONDecodeError as exc:
        _fail("SIGN-CONFIG", f"{what} 不是合法 JSON：{exc}")


def _reject_unknown(obj, what: str, allowed: set[str]) -> None:
    extra = set(obj) - allowed
    if extra:
        _fail("SIGN-CONFIG", f"{what} 有不认识的字段：{', '.join(sorted(extra))}")


def _decode_base64(value: str, what: str, rule: str = "SIGN-CONFIG") -> bytes:
    if not isinstance(value, str) or not value:
        _fail(rule, f"{what} 为空")
    try:
        return base64.b64decode(value, validate=True)
    except Exception as exc:  # binascii.Error 等
        _fail(rule, f"{what} 不是合法 base64：{exc}")


# ---------------------------------------------------------------------------
# 公钥配置
# ---------------------------------------------------------------------------

def load_signing_config(path: Path, ctx: Ctx) -> dict:
    if not path.is_file():
        _fail("SIGN-CONFIG", f"找不到公钥配置 {path}（仓库只放公钥；正式发布先配 productionKeyId）。")
    raw = _read_json_strict(path, "公钥配置")
    if not isinstance(raw, dict):
        _fail("SIGN-CONFIG", "公钥配置根节点必须是对象")
    _reject_unknown(raw, "公钥配置", {"schemaVersion", "developmentKeyId", "productionKeyId", "keys", "allowedKinds"})
    if raw.get("schemaVersion") != SCHEMA_VERSION:
        _fail("SIGN-CONFIG", f"公钥配置 schemaVersion 必须是 {SCHEMA_VERSION}，实际 {raw.get('schemaVersion')!r}")
    development = raw.get("developmentKeyId", "")
    production = raw.get("productionKeyId", "")
    if not isinstance(development, str) or not isinstance(production, str):
        _fail("SIGN-CONFIG", "developmentKeyId/productionKeyId 必须是字符串")
    keys = raw.get("keys")
    if not isinstance(keys, list) or not keys:
        _fail("SIGN-CONFIG", "公钥配置 keys 必须是非空数组")
    parsed_keys = []
    seen = set()
    for index, item in enumerate(keys):
        what = f"keys[{index}]"
        if not isinstance(item, dict):
            _fail("SIGN-CONFIG", f"{what} 必须是对象")
        _reject_unknown(item, what, {"keyId", "modulus", "exponent", "testOnly"})
        key_id = item.get("keyId")
        if not isinstance(key_id, str) or not key_id.strip():
            _fail("SIGN-CONFIG", f"{what}.keyId 必须是非空字符串")
        if key_id in seen:
            _fail("SIGN-CONFIG", f"keyId '{key_id}' 重复")
        seen.add(key_id)
        modulus_text = item.get("modulus")
        exponent_text = item.get("exponent")
        if not isinstance(modulus_text, str) or not isinstance(exponent_text, str):
            _fail("SIGN-CONFIG", f"{what} 的 modulus/exponent 必须是字符串")
        modulus = _decode_base64(modulus_text, f"{what}.modulus")
        exponent = _decode_base64(exponent_text, f"{what}.exponent")
        if len(modulus) != RSA_MODULUS_BYTES:
            _fail("SIGN-CONFIG", f"{what}.modulus 必须是 {RSA_MODULUS_BYTES} 字节（RSA-2048），实际 {len(modulus)}")
        if (modulus[0] & 0x80) == 0:
            _fail("SIGN-CONFIG", f"{what}.modulus 最高位不是 1（不是 2048 位 RSA 公钥）")
        if (modulus[-1] & 1) == 0:
            _fail("SIGN-CONFIG", f"{what}.modulus 是偶数（不是合法 RSA 公钥）")
        if not 1 <= len(exponent) <= 8:
            _fail("SIGN-CONFIG", f"{what}.exponent 必须是 1–8 字节，实际 {len(exponent)}")
        exponent_value = int.from_bytes(exponent, "big")
        if exponent_value < 3 or exponent_value % 2 == 0:
            _fail("SIGN-CONFIG", f"{what}.exponent 必须是 >=3 的奇数")
        if "testOnly" not in item or not isinstance(item.get("testOnly"), bool):
            _fail("SIGN-CONFIG", f"{what}.testOnly 必须是布尔值（测试/生产分离要能机械检查）")
        parsed_keys.append({
            "keyId": key_id,
            "modulus": modulus_text,
            "exponent": exponent_text,
            "testOnly": item["testOnly"],
            "modulusBytes": modulus,
            "exponentBytes": exponent,
        })
    by_id = {key["keyId"]: key for key in parsed_keys}
    if development:
        key = by_id.get(development)
        if key is None:
            _fail("SIGN-CONFIG", f"developmentKeyId '{development}' 不在 keys[] 里")
        if not key["testOnly"]:
            _fail("SIGN-CONFIG", f"developmentKeyId '{development}' 的 testOnly 必须是 true（开发/本地测试只用测试键）")
    if production:
        key = by_id.get(production)
        if key is None:
            _fail("SIGN-CONFIG", f"productionKeyId '{production}' 不在 keys[] 里")
        if key["testOnly"]:
            _fail("SIGN-CONFIG", f"productionKeyId '{production}' 的 testOnly 不能是 true（正式发布不能用测试键）")
    allowed = raw.get("allowedKinds", [])
    if not isinstance(allowed, list) or any(not isinstance(item, str) or not item.strip() for item in allowed):
        _fail("SIGN-CONFIG", "allowedKinds 必须是非空字符串数组")
    config = {
        "schemaVersion": SCHEMA_VERSION,
        "developmentKeyId": development,
        "productionKeyId": production,
        "keys": parsed_keys,
        "byId": by_id,
        "allowedKinds": list(allowed),
    }
    ctx.check("SIGN-CONFIG", True,
              f"公钥配置 schema 1，{len(parsed_keys)} 把公钥（testOnly {sum(1 for k in parsed_keys if k['testOnly'])}），"
              f"developmentKeyId={development or '（空）'}，productionKeyId={production or '（空）'}，"
              f"allowedKinds {len(allowed)} 条")
    return config


def select_key(config: dict, mode: str, ctx: Ctx) -> dict:
    use_development = mode == "local-test"
    key_id = config["developmentKeyId"] if use_development else config["productionKeyId"]
    field = "developmentKeyId" if use_development else "productionKeyId"
    if not key_id:
        _fail("SIGN-KEY", ("开发包/本地测试正式包要 developmentKeyId，" if use_development else
                           "正式发布要 productionKeyId，") +
              "但 ProjectSettings/JunoFrameworkContentSigning.json 里是空的" +
              ("。" if use_development else "；先在发布环境配置生产公钥（仓库只放公钥）。"))
    key = config["byId"].get(key_id)
    if key is None:
        _fail("SIGN-KEY", f"{field} '{key_id}' 不在 keys[] 里")
    if use_development and not key["testOnly"]:
        _fail("SIGN-KEY", f"开发包/本地测试正式包选的 {key_id} 不是测试键（testOnly=false）")
    if not use_development and key["testOnly"]:
        _fail("SIGN-KEY", f"正式发布选了测试键 {key_id}（testOnly=true）；正式发布必须用 testOnly=false 的生产公钥")
    ctx.check("SIGN-KEY", True,
              f"{'开发包/本地测试正式包' if use_development else '正式发布'}选 {key_id}（testOnly={key['testOnly']}）")
    return key


def public_key_digest(key: dict) -> str:
    data = key["keyId"].encode("utf-8") + b"\x00" + key["modulusBytes"] + b"\x00" + key["exponentBytes"]
    return _sha256_hex(data)


# ---------------------------------------------------------------------------
# 构建清单
# ---------------------------------------------------------------------------

MANIFEST_FIELDS = {
    "schemaVersion", "product", "channel", "platform", "distribution", "update", "catalogHash", "keyId",
    "contentGeneration", "minimumLoaderVersion", "installBaseline", "localTest", "buildCommit",
    "releasePath", "package", "files",
}


def load_build_manifest(release_dir: Path, product: str, platform: str, ctx: Ctx) -> dict:
    path = release_dir / BUILD_MANIFEST
    if not path.is_file():
        _fail("SIGN-BUILD-MANIFEST",
              f"发布根缺构建清单 {BUILD_MANIFEST}：{release_dir}；先跑产品构建（ProductBuildRunner）再签名。")
    try:
        raw = _read_json_strict(path, "构建清单")
    except InputError as exc:
        _fail("SIGN-BUILD-MANIFEST", exc.message)
    if not isinstance(raw, dict):
        _fail("SIGN-BUILD-MANIFEST", "构建清单根节点必须是对象")
    extra = set(raw) - MANIFEST_FIELDS
    missing = MANIFEST_FIELDS - set(raw)
    if extra or missing:
        _fail("SIGN-BUILD-MANIFEST",
              f"构建清单字段不符（缺 {sorted(missing)}，多 {sorted(extra)}）")
    if raw.get("schemaVersion") != SCHEMA_VERSION:
        _fail("SIGN-BUILD-MANIFEST", f"构建清单 schemaVersion 必须是 {SCHEMA_VERSION}")
    if raw.get("product") != product:
        _fail("SIGN-BUILD-MANIFEST", f"构建清单 product={raw.get('product')!r}，命令是 {product!r}")
    if raw.get("channel") != product:
        _fail("SIGN-BUILD-MANIFEST", "构建清单 channel 必须等于 product（G0-4）")
    if raw.get("platform") != platform:
        _fail("SIGN-BUILD-MANIFEST", f"构建清单 platform={raw.get('platform')!r}，命令是 {platform!r}")
    if not isinstance(raw.get("distribution"), str) or not raw["distribution"].strip():
        _fail("SIGN-BUILD-MANIFEST", "构建清单 distribution 必须是非空字符串")
    if raw.get("update") not in ("Resources", "CodeAndResources"):
        _fail("SIGN-BUILD-MANIFEST",
              f"构建清单 update={raw.get('update')!r}；update=None（或未知）的产品不注入/不签名")
    if not isinstance(raw.get("catalogHash"), str) or not CATALOG_HASH_RE.match(raw["catalogHash"]):
        _fail("SIGN-BUILD-MANIFEST", "构建清单 catalogHash 必须是 32 位小写十六进制")
    if not isinstance(raw.get("keyId"), str) or not raw["keyId"].strip():
        _fail("SIGN-BUILD-MANIFEST", "构建清单 keyId 必须是非空字符串")
    if not _is_int(raw.get("contentGeneration")) or raw["contentGeneration"] < 0:
        _fail("SIGN-BUILD-MANIFEST", "构建清单 contentGeneration 必须是非负整数")
    if not isinstance(raw.get("minimumLoaderVersion"), str) or not VERSION_RE.match(raw["minimumLoaderVersion"]):
        _fail("SIGN-BUILD-MANIFEST", "构建清单 minimumLoaderVersion 必须是 System.Version 文本")
    if not isinstance(raw.get("installBaseline"), str) or not raw["installBaseline"].strip():
        _fail("SIGN-BUILD-MANIFEST", "构建清单 installBaseline 必须是非空字符串")
    if not isinstance(raw.get("localTest"), bool):
        _fail("SIGN-BUILD-MANIFEST", "构建清单 localTest 必须是布尔值")
    if not isinstance(raw.get("buildCommit"), str) or not raw["buildCommit"].strip():
        _fail("SIGN-BUILD-MANIFEST", "构建清单 buildCommit 必须是非空字符串（取不到时为 unknown）")
    if not isinstance(raw.get("releasePath"), str) or not raw["releasePath"].strip():
        _fail("SIGN-BUILD-MANIFEST", "构建清单 releasePath 必须是非空字符串")
    package = raw.get("package")
    if not isinstance(package, dict) or set(package) != {"file", "bytes", "sha256"}:
        _fail("SIGN-BUILD-MANIFEST", "构建清单 package 必须是 {file,bytes,sha256}")
    _validate_manifest_file_entry(package, "构建清单 package", relative=False)
    files = raw.get("files")
    if not isinstance(files, list) or not files:
        _fail("SIGN-BUILD-MANIFEST", "构建清单 files 必须是非空数组")
    if len(files) > MAX_FILES:
        _fail("SIGN-BUILD-MANIFEST", f"构建清单 files 超过 {MAX_FILES} 条")
    seen = set()
    previous = None
    for index, entry in enumerate(files):
        _validate_manifest_file_entry(entry, f"构建清单 files[{index}]")
        name = entry["file"]
        if name in seen:
            _fail("SIGN-BUILD-MANIFEST", f"构建清单 files 有重复文件 '{name}'")
        if previous is not None and _ordinal_key(previous) > _ordinal_key(name):
            _fail("SIGN-BUILD-MANIFEST", "构建清单 files 没有按文件名 ordinal 排序")
        seen.add(name)
        previous = name
    # 路径与发布根一致：相对路径按仓库根解析，绝对路径原样比较。
    declared = Path(raw["releasePath"])
    declared = declared if declared.is_absolute() else REPO_ROOT / declared
    if os.path.normcase(os.path.realpath(declared)) != os.path.normcase(os.path.realpath(release_dir)):
        _fail("SIGN-BUILD-MANIFEST",
              f"构建清单 releasePath={raw['releasePath']!r} 与命令的发布根 {release_dir} 不符")
    ctx.check("SIGN-BUILD-MANIFEST", True,
              f"构建清单：product={product} platform={platform} update={raw['update']} "
              f"keyId={raw['keyId']} localTest={raw['localTest']} files={len(files)}")
    return raw


def _validate_manifest_file_entry(entry, what: str, *, relative: bool = True) -> None:
    if not isinstance(entry, dict) or set(entry) != {"file", "bytes", "sha256"}:
        _fail("SIGN-BUILD-MANIFEST", f"{what} 必须是 {{file,bytes,sha256}}")
    file_value = entry.get("file")
    if relative:
        _validate_relative_path(file_value, f"{what}.file")
    elif not isinstance(file_value, str) or not file_value.strip():
        _fail("SIGN-BUILD-MANIFEST", f"{what}.file 必须是非空字符串")
    if not _is_int(entry.get("bytes")) or entry["bytes"] < 0:
        _fail("SIGN-BUILD-MANIFEST", f"{what}.bytes 必须是非负整数")
    if not isinstance(entry.get("sha256"), str) or not SHA256_RE.match(entry["sha256"]):
        _fail("SIGN-BUILD-MANIFEST", f"{what}.sha256 必须是 64 位小写十六进制")


# ---------------------------------------------------------------------------
# 发布根扫描 / 文件分类 / 目录内容
# ---------------------------------------------------------------------------

def _is_signing_metadata(rel: str) -> bool:
    if rel in (BUILD_MANIFEST, POINTER, LEDGER):
        return True
    if INDEX_NAME_RE.match(rel) is not None or re.fullmatch(r"content_index_[0-9]+\.json\.sig", rel) is not None:
        return True
    # 轮换对象是签名元数据，不是发布内容；不进 files[]
    if ROTATION_RE.match(rel) is not None or re.fullmatch(r"key_rotation_[1-9][0-9]*\.json\.sig", rel) is not None:
        return True
    return False


def _allowed_other(rel: str, config: dict) -> bool:
    name = posixpath.basename(rel)
    return any(fnmatch.fnmatchcase(rel, pattern) or fnmatch.fnmatchcase(name, pattern)
               for pattern in config["allowedKinds"])


def scan_release_dir(release_dir: Path, config: dict, ctx: Ctx) -> dict[str, Path]:
    """扫描发布根里的内容文件（排除签名元数据），并做私钥/PDB/dSYM/路径检查。"""
    inventory: dict[str, Path] = {}
    if not release_dir.is_dir():
        _fail("SIGN-PATH", f"发布根不存在：{release_dir}")
    for root, dirnames, filenames in os.walk(release_dir):
        for dirname in list(dirnames):
            if dirname.lower().endswith(".dsym"):
                ctx.fail("SIGN-PRIVATE", f"发布根里有 dSYM 调试符号目录：{Path(root, dirname)}")
        for filename in sorted(filenames):
            full = Path(root) / filename
            rel = full.relative_to(release_dir).as_posix()
            try:
                _validate_relative_path(rel, "发布文件")
            except InputError as exc:
                ctx.fail("SIGN-PATH", exc.message)
                continue
            if _is_signing_metadata(rel):
                continue
            extension = posixpath.splitext(rel)[1].lower()
            if extension in FORBIDDEN_EXTENSIONS:
                ctx.fail("SIGN-PRIVATE", f"发布根里有{FORBIDDEN_EXTENSIONS[extension]}：{rel}")
            if extension in KEY_FILE_EXTENSIONS:
                ctx.fail("SIGN-PRIVATE", f"发布根里有密钥候选文件：{rel}")
            try:
                marker = _find_private_marker(full)
            except OSError as exc:
                ctx.fail("SIGN-PRIVATE", f"读不了发布文件 {rel}：{exc}")
                marker = None
            if marker:
                ctx.fail("SIGN-PRIVATE", f"发布文件 {rel} 含私钥标记 {marker}")
            inventory[rel] = full
    return inventory


def _find_private_marker(path: Path) -> str | None:
    overlap = max(len(marker) for marker in PRIVATE_KEY_MARKERS) - 1
    tail = b""
    with path.open("rb") as handle:
        while True:
            chunk = handle.read(1024 * 1024)
            if not chunk:
                return None
            haystack = tail + chunk
            for marker in PRIVATE_KEY_MARKERS:
                if marker in haystack:
                    return marker.decode("ascii", "replace")
            tail = haystack[-overlap:] if overlap else b""


CATALOG_RE = re.compile(r"catalog_[^/]+\.json")
REMOTE_BUNDLE_PREFIX_RE = re.compile(r"^(.*?)_(?:assets|scenes)_all_")


def discover_catalog(inventory: dict[str, Path], release_dir: Path, config: dict, ctx: Ctx,
                     expected_catalog_hash: str) -> dict:
    catalogs = [rel for rel in inventory if "/" not in rel and CATALOG_RE.fullmatch(rel) and not rel.endswith(".hash")]
    if len(catalogs) != 1:
        _fail("SIGN-OUTPUT", f"发布根里应该有且只有一个 catalog_*.json，实际 {len(catalogs)} 个：{catalogs}")
    catalog_rel = catalogs[0]
    hash_rel = catalog_rel[:-len(".json")] + ".hash"
    for required in ("app_version.json", "patch_manifest.json"):
        if required not in inventory:
            _fail("SIGN-OUTPUT", f"发布根缺 {required}")
    if hash_rel in inventory:
        _fail("SIGN-OUTPUT",
              f"发布根里有 {hash_rel}；catalogHash 已写在构建清单/索引里，.hash 不发布" +
              "（放进 files[] 只能用 kind=other，运行时解析默认不接受）。")
    if not isinstance(expected_catalog_hash, str) or not CATALOG_HASH_RE.match(expected_catalog_hash):
        _fail("SIGN-BUILD-MANIFEST", "构建清单 catalogHash 缺失或不是 32 位小写十六进制")
    catalog_bytes = inventory[catalog_rel].read_bytes()
    try:
        catalog = _parse_json_strict(catalog_bytes, "catalog")
    except InputError as exc:
        _fail("SIGN-OUTPUT", exc.message)
    if not isinstance(catalog, dict) or not isinstance(catalog.get("m_InternalIds"), list):
        _fail("SIGN-OUTPUT", f"catalog 里没有 m_InternalIds 数组：{catalog_rel}")
    remote_names = set()
    for value in catalog["m_InternalIds"]:
        if not isinstance(value, str):
            continue
        if not value.startswith(("http://", "https://")):
            continue
        parsed = urllib.parse.urlsplit(value)
        name = urllib.parse.unquote(posixpath.basename(parsed.path))
        try:
            _validate_relative_path(name, "catalog 远程文件")
        except InputError as exc:
            _fail("SIGN-OUTPUT", f"catalog 远程文件不是扁平安全文件名（{value}）：{exc.message}")
        if "/" in name or "\\" in name or not name:
            _fail("SIGN-OUTPUT", f"catalog 远程文件不是扁平文件名：{value}")
        remote_names.add(name)
    if not remote_names:
        ctx.warn("SIGN-OUTPUT",
                 "catalog 里没有 http(s) 远程文件（内容全进安装包的分发）；索引只覆盖 "
                 "catalog/app_version/patch_manifest。远程 bundle 的覆盖证据留给后续 Windows 远程产品 test-windows-web。")
    hash_text = expected_catalog_hash
    try:
        patch = _parse_json_strict(inventory["patch_manifest.json"].read_bytes(), "patch_manifest")
    except InputError as exc:
        _fail("SIGN-OUTPUT", exc.message)
    if not isinstance(patch, dict):
        _fail("SIGN-OUTPUT", "patch_manifest.json 根节点必须是对象")
    patch_bundles = set()
    bundles = patch.get("bundles", [])
    if not isinstance(bundles, list):
        _fail("SIGN-OUTPUT", "patch_manifest.json 的 bundles 必须是数组")
    for index, bundle in enumerate(bundles):
        name = bundle.get("file") if isinstance(bundle, dict) else None
        if not isinstance(name, str) or not name:
            _fail("SIGN-OUTPUT", f"patch_manifest.json bundles[{index}].file 必须是非空字符串")
        try:
            _validate_relative_path(name, f"patch_manifest bundles[{index}]")
        except InputError as exc:
            _fail("SIGN-OUTPUT", exc.message)
        if "/" in name or "\\" in name:
            _fail("SIGN-OUTPUT", f"patch_manifest 里的包名必须是扁平文件名：{name}")
        patch_bundles.add(name)
    patch_catalog_hash = patch.get("catalogHash")
    if not isinstance(patch_catalog_hash, str) or patch_catalog_hash != hash_text:
        _fail("SIGN-OUTPUT",
              f"patch_manifest.catalogHash（{patch_catalog_hash!r}）和 catalog .hash（{hash_text!r}）不一致")
    expected = set(remote_names) | patch_bundles | {
        catalog_rel, "app_version.json", "patch_manifest.json",
    }
    actual = set(inventory)
    missing = sorted(expected - actual, key=_ordinal_key)
    extra = sorted(actual - expected, key=_ordinal_key)
    if missing:
        _fail("SIGN-OUTPUT", "发布根缺 catalog/patch_manifest 引用的文件：" + "、".join(missing))
    if extra:
        _fail("SIGN-OUTPUT", "发布根有多余文件（不在 catalog/patch_manifest 里）：" + "、".join(extra))
    return {
        "catalog": catalog_rel,
        "hashValue": hash_text,
        "remote": remote_names,
        "patchBundles": patch_bundles,
    }


def classify_file(rel: str, top: dict, config: dict, ctx: Ctx) -> str | None:
    name = posixpath.basename(rel)
    if rel == top["catalog"]:
        return "catalog"
    if rel == "app_version.json":
        return "version"
    if rel == "patch_manifest.json":
        return "manifest"
    if name.endswith(".bundle"):
        stem = name[:-len(".bundle")]
        core = stem[len("patch_"):] if stem.startswith("patch_") else stem
        if core == "code" or core.startswith("code_") or core.startswith("code-"):
            return "code"
        return "bundle"
    if name.endswith((".dat", ".bytes")) and "metadata" in name.lower():
        return "metadata"
    if _allowed_other(rel, config):
        return "other"
    ctx.fail("SIGN-OUTPUT", f"未识别/未授权文件（unsigned bypass）：{rel}")
    return None


def cross_check_resource_paths(path: Path, top: dict, ctx: Ctx, skip: bool) -> None:
    if skip:
        ctx.warn("SIGN-RESOURCE-PATHS", "已按参数跳过 JunoFrameworkResourcePaths.json 交叉检查（只允许夹具；正式发布不要跳）")
        return
    if not path.is_file():
        _fail("SIGN-RESOURCE-PATHS",
              f"缺资源路径清单 {path}；正式发布先跑 JunoFramework/资源/生成稳定资源路径清单。夹具可显式 --skip-resource-paths。")
    try:
        manifest = _read_json_strict(path, "资源路径清单")
    except InputError as exc:
        _fail("SIGN-RESOURCE-PATHS", exc.message)
    if not isinstance(manifest, dict) or not isinstance(manifest.get("groups"), list):
        _fail("SIGN-RESOURCE-PATHS", "资源路径清单里没有 groups 数组")
    groups = set()
    for group in manifest["groups"]:
        name = group.get("name") if isinstance(group, dict) else None
        if isinstance(name, str) and name:
            groups.add(re.sub(r"[^a-z0-9]", "", name.lower()))
    if not groups:
        _fail("SIGN-RESOURCE-PATHS", "资源路径清单的 groups 为空")
    unmatched = []
    for bundle in sorted(top["remote"], key=_ordinal_key):
        lowered = bundle.lower()
        if "unitybuiltinshaders" in lowered:
            continue
        match = REMOTE_BUNDLE_PREFIX_RE.match(lowered)
        if not match:
            continue
        prefix = match.group(1)
        if prefix.startswith("patch_"):
            prefix = prefix[len("patch_"):]
        normalized = re.sub(r"[^a-z0-9]", "", prefix)
        if normalized and normalized not in groups:
            unmatched.append((bundle, prefix))
    if unmatched:
        details = "、".join(f"{bundle}（组 {prefix}）" for bundle, prefix in unmatched[:10])
        _fail("SIGN-RESOURCE-PATHS",
              f"catalog 远程组不在资源路径清单 groups 里：{details}；清单可能过期，重新生成并核对。")
    ctx.check("SIGN-RESOURCE-PATHS", True,
              f"资源路径清单交叉检查通过（catalog 远程文件 {len(top['remote'])} 个，groups {len(groups)} 个）")


# ---------------------------------------------------------------------------
# 索引 / 指针契约（和 C# 解析语义一致）
# ---------------------------------------------------------------------------

INDEX_FIELDS = {
    "schemaVersion", "algorithm", "product", "channel", "platform", "distribution",
    "installBaseline", "contentGeneration", "sequence", "keyId", "minimumLoaderVersion",
    "catalog", "catalogHash", "appVersion", "patchManifest", "files",
}


def build_index_payload(manifest: dict, inventory: dict[str, Path], top: dict, config: dict,
                        sequence: int, ctx: Ctx, key_id: str | None = None) -> dict:
    files = []
    total_bytes = 0
    for rel in sorted(inventory, key=_ordinal_key):
        kind = classify_file(rel, top, config, ctx)
        if kind is None:
            continue
        path = inventory[rel]
        size = path.stat().st_size
        total_bytes += size
        files.append({
            "file": rel,
            "kind": kind,
            "bytes": size,
            "sha256": _sha256_file(path),
        })
    if len(files) > MAX_FILES:
        _fail("SIGN-OUTPUT", f"files[] 有 {len(files)} 条，超过上限 {MAX_FILES}")
    by_name = {entry["file"]: entry for entry in files}
    payload = {
        "schemaVersion": SCHEMA_VERSION,
        "algorithm": ALGORITHM,
        "product": manifest["product"],
        "channel": manifest["product"],
        "platform": manifest["platform"],
        "distribution": manifest["distribution"],
        "installBaseline": manifest["installBaseline"],
        "contentGeneration": manifest["contentGeneration"],
        "sequence": sequence,
        "keyId": key_id or manifest["keyId"],
        "minimumLoaderVersion": manifest["minimumLoaderVersion"],
        "catalog": _top_ref(by_name, top["catalog"], "catalog"),
        "catalogHash": top["hashValue"],
        "appVersion": _top_ref(by_name, "app_version.json", "version"),
        "patchManifest": _top_ref(by_name, "patch_manifest.json", "manifest"),
        "files": files,
    }
    ctx.set(fileCount=len(files), totalBytes=total_bytes)
    return payload


def _top_ref(by_name: dict, name: str, kind: str) -> dict:
    entry = by_name.get(name)
    if entry is None or entry["kind"] != kind:
        _fail("SIGN-OUTPUT", f"files[] 里缺少 {name}（kind={kind}）")
    return {"file": entry["file"], "bytes": entry["bytes"], "sha256": entry["sha256"]}


def serialize_index(payload: dict) -> bytes:
    raw = (json.dumps(payload, ensure_ascii=False, separators=(",", ":"), allow_nan=False) + "\n").encode("utf-8")
    if len(raw) > MAX_INDEX_BYTES:
        _fail("SIGN-INDEX", f"签名索引 {len(raw)} 字节，超过上限 {MAX_INDEX_BYTES}")
    return raw


def validate_index(raw: bytes, config: dict, *, rule: str = "SIGN-INDEX") -> dict:
    if not raw:
        _fail(rule, "签名索引是 0 字节")
    if len(raw) > MAX_INDEX_BYTES:
        _fail(rule, f"签名索引 {len(raw)} 字节，超过上限 {MAX_INDEX_BYTES}")
    try:
        payload = _parse_json_strict(raw, "签名索引")
    except InputError as exc:
        _fail(rule, exc.message)
    if not isinstance(payload, dict):
        _fail(rule, "签名索引根节点必须是对象")
    extra = set(payload) - INDEX_FIELDS
    missing = INDEX_FIELDS - set(payload)
    if extra or missing:
        _fail(rule, f"签名索引字段不符（缺 {sorted(missing)}，多 {sorted(extra)}）")
    if payload.get("schemaVersion") != SCHEMA_VERSION:
        _fail(rule, f"schemaVersion 必须是 {SCHEMA_VERSION}")
    if payload.get("algorithm") != ALGORITHM:
        _fail(rule, f"algorithm 必须是 '{ALGORITHM}'")
    product = _require_str(payload, "product", "签名索引")
    channel = _require_str(payload, "channel", "签名索引")
    if channel != product:
        _fail(rule, "channel 必须等于 product（G0-4）")
    _require_str(payload, "platform", "签名索引")
    _require_str(payload, "distribution", "签名索引")
    _require_str(payload, "installBaseline", "签名索引")
    _require_int(payload, "contentGeneration", "签名索引", minimum=0, maximum=2**63 - 1)
    _require_int(payload, "sequence", "签名索引", minimum=0, maximum=2**63 - 1)
    _require_str(payload, "keyId", "签名索引")
    minimum = _require_str(payload, "minimumLoaderVersion", "签名索引")
    if not VERSION_RE.match(minimum):
        _fail(rule, f"minimumLoaderVersion 不是 System.Version：{minimum!r}")
    catalog = _validate_top_ref(payload.get("catalog"), "签名索引.catalog", "catalog", rule)
    app_version = _validate_top_ref(payload.get("appVersion"), "签名索引.appVersion", "version", rule)
    patch_manifest = _validate_top_ref(payload.get("patchManifest"), "签名索引.patchManifest", "manifest", rule)
    catalog_hash = payload.get("catalogHash")
    if not isinstance(catalog_hash, str) or not CATALOG_HASH_RE.match(catalog_hash):
        _fail(rule, "catalogHash 必须是 32 位小写十六进制")
    if catalog["file"] == app_version["file"] or catalog["file"] == patch_manifest["file"] or \
            app_version["file"] == patch_manifest["file"]:
        _fail(rule, "catalog/appVersion/patchManifest 必须是不同的文件")
    files = payload.get("files")
    if not isinstance(files, list):
        _fail(rule, "files 必须是数组")
    if len(files) > MAX_FILES:
        _fail(rule, f"files[] 有 {len(files)} 条，超过上限 {MAX_FILES}")
    parsed_files = []
    seen = set()
    previous = None
    for index, entry in enumerate(files):
        what = f"签名索引.files[{index}]"
        if not isinstance(entry, dict) or set(entry) != {"file", "kind", "bytes", "sha256"}:
            _fail(rule, f"{what} 必须是 {{file,kind,bytes,sha256}}")
        name = entry.get("file")
        try:
            _validate_relative_path(name, f"{what}.file")
        except InputError as exc:
            _fail(rule, exc.message)
        if name in seen:
            _fail(rule, f"files 有重复文件 '{name}'")
        if previous is not None and _ordinal_key(previous) > _ordinal_key(name):
            _fail(rule, f"files 没有按文件名 ordinal 排序：'{previous}' 在 '{name}' 之前")
        kind = entry.get("kind")
        if kind not in KINDS:
            _fail(rule, f"{what}.kind 不是契约值：{kind!r}")
        if kind == "other" and not _allowed_other(name, config):
            _fail(rule, f"{what}.kind 是 'other'，但 allowedKinds 没有允许 '{name}'")
        if not _is_int(entry.get("bytes")) or entry["bytes"] < 0:
            _fail(rule, f"{what}.bytes 必须是非负整数")
        if not isinstance(entry.get("sha256"), str) or not SHA256_RE.match(entry["sha256"]):
            _fail(rule, f"{what}.sha256 必须是 64 位小写十六进制")
        if kind == "catalog" and name != catalog["file"]:
            _fail(rule, f"files 有多个 catalog 文件：'{name}'")
        if kind == "version" and name != app_version["file"]:
            _fail(rule, f"files 有多个 version 文件：'{name}'")
        if kind == "manifest" and name != patch_manifest["file"]:
            _fail(rule, f"files 有多个 manifest 文件：'{name}'")
        parsed_files.append(entry)
        seen.add(name)
        previous = name
    by_name = {entry["file"]: entry for entry in parsed_files}
    for top, what in ((catalog, "catalog"), (app_version, "appVersion"), (patch_manifest, "patchManifest")):
        listed = by_name.get(top["file"])
        if listed is None:
            _fail(rule, f"{what} 文件 '{top['file']}' 没有出现在 files[] 里")
        if listed["kind"] != top["kind"]:
            _fail(rule, f"{what} 的 kind 和 files[] 不一致")
        if listed["bytes"] != top["bytes"] or listed["sha256"] != top["sha256"]:
            _fail(rule, f"{what} 与 files[] 的 bytes/sha256 不一致")
    return payload


def _validate_top_ref(ref, what: str, kind: str, rule: str) -> dict:
    if not isinstance(ref, dict) or set(ref) != {"file", "bytes", "sha256"}:
        _fail(rule, f"{what} 必须是 {{file,bytes,sha256}}")
    try:
        _validate_relative_path(ref.get("file"), f"{what}.file")
    except InputError as exc:
        _fail(rule, exc.message)
    if not _is_int(ref.get("bytes")) or ref["bytes"] < 0:
        _fail(rule, f"{what}.bytes 必须是非负整数")
    if not isinstance(ref.get("sha256"), str) or not SHA256_RE.match(ref["sha256"]):
        _fail(rule, f"{what}.sha256 必须是 64 位小写十六进制")
    return {"file": ref["file"], "kind": kind, "bytes": ref["bytes"], "sha256": ref["sha256"]}


def validate_pointer(raw: bytes) -> dict:
    if not raw:
        _fail("SIGN-POINTER", "release.json 指针是 0 字节")
    if len(raw) > MAX_POINTER_BYTES:
        _fail("SIGN-POINTER", f"release.json 指针 {len(raw)} 字节，超过上限 {MAX_POINTER_BYTES}")
    try:
        pointer = _parse_json_strict(raw, "release.json")
    except InputError as exc:
        _fail("SIGN-POINTER", exc.message)
    if not isinstance(pointer, dict):
        _fail("SIGN-POINTER", "release.json 根节点必须是对象")
    allowed = {"schemaVersion", "product", "platform", "index", "signature", "rotation"}
    extra = set(pointer) - allowed
    missing = {"schemaVersion", "product", "platform", "index", "signature"} - set(pointer)
    if extra or missing:
        _fail("SIGN-POINTER", f"release.json 字段不符（缺 {sorted(missing)}，多 {sorted(extra)}）")
    if pointer.get("schemaVersion") != SCHEMA_VERSION:
        _fail("SIGN-POINTER", f"release.json.schemaVersion 必须是 {SCHEMA_VERSION}")
    for field in ("product", "platform"):
        if not isinstance(pointer.get(field), str) or not pointer[field].strip():
            _fail("SIGN-POINTER", f"release.json.{field} 必须是非空字符串")
    for field in ("index", "signature", "rotation"):
        value = pointer.get(field)
        if field == "rotation" and value is None:
            continue
        if not isinstance(value, str) or not value:
            _fail("SIGN-POINTER", f"release.json.{field} 必须是非空字符串")
        try:
            _validate_relative_path(value, f"release.json.{field}")
        except InputError as exc:
            _fail("SIGN-POINTER", exc.message)
        if "/" in value:
            _fail("SIGN-POINTER", f"release.json.{field} 必须是文件名（不能包含 '/'）")
    rotation = pointer.get("rotation")
    if rotation is not None and not ROTATION_RE.match(rotation):
        _fail("SIGN-POINTER", f"release.json.rotation 必须是 key_rotation_<epoch>.json：{rotation!r}")
    return pointer


def validate_public_key_material(key_id, modulus_b64, exponent_b64, what: str, rule: str = "SIGN-ROTATION") -> dict:
    """轮换对象里的新公钥（和公钥配置同一编码/形状）；返回带原始字节的 key dict。"""
    if not isinstance(key_id, str) or not key_id.strip():
        _fail(rule, f"{what}.keyId 必须是非空字符串")
    if not isinstance(modulus_b64, str) or not isinstance(exponent_b64, str):
        _fail(rule, f"{what} 的 modulus/exponent 必须是字符串")
    modulus = _decode_base64(modulus_b64, f"{what}.modulus", rule)
    exponent = _decode_base64(exponent_b64, f"{what}.exponent", rule)
    if len(modulus) != RSA_MODULUS_BYTES:
        _fail(rule, f"{what}.modulus 必须是 {RSA_MODULUS_BYTES} 字节（RSA-2048），实际 {len(modulus)}")
    if (modulus[0] & 0x80) == 0:
        _fail(rule, f"{what}.modulus 最高位不是 1（不是 2048 位 RSA 公钥）")
    if (modulus[-1] & 1) == 0:
        _fail(rule, f"{what}.modulus 是偶数（不是合法 RSA 公钥）")
    if not 1 <= len(exponent) <= 8:
        _fail(rule, f"{what}.exponent 必须是 1–8 字节，实际 {len(exponent)}")
    exponent_value = int.from_bytes(exponent, "big")
    if exponent_value < 3 or exponent_value % 2 == 0:
        _fail(rule, f"{what}.exponent 必须是 >=3 的奇数")
    return {
        "keyId": key_id,
        "modulus": modulus_b64,
        "exponent": exponent_b64,
        "modulusBytes": modulus,
        "exponentBytes": exponent,
    }


def parse_rotation(raw: bytes, what: str, rule: str = "SIGN-ROTATION") -> dict:
    """解析轮换对象：字段固定、schemaVersion=1、epoch 正整数、新公钥形状合法。"""
    if not raw:
        _fail(rule, f"{what} 是 0 字节")
    if len(raw) > MAX_ROTATION_BYTES:
        _fail(rule, f"{what} {len(raw)} 字节，超过上限 {MAX_ROTATION_BYTES}")
    try:
        value = _parse_json_strict(raw, what)
    except InputError as exc:
        _fail(rule, exc.message)
    if not isinstance(value, dict):
        _fail(rule, f"{what} 根节点必须是对象")
    if set(value) != ROTATION_FIELDS:
        _fail(rule, f"{what} 字段不符（缺 {sorted(ROTATION_FIELDS - set(value))}，多 {sorted(set(value) - ROTATION_FIELDS)}）")
    if value.get("schemaVersion") != SCHEMA_VERSION:
        _fail(rule, f"{what}.schemaVersion 必须是 {SCHEMA_VERSION}")
    epoch = value.get("epoch")
    if not _is_int(epoch) or epoch <= 0:
        _fail(rule, f"{what}.epoch 必须是正整数")
    new_key_id = value.get("newKeyId")
    signed_by = value.get("signedByKeyId")
    if not isinstance(signed_by, str) or not signed_by.strip():
        _fail(rule, f"{what}.signedByKeyId 必须是非空字符串")
    if new_key_id == signed_by:
        _fail(rule, f"{what}.newKeyId 必须不同于 signedByKeyId（轮换要换一把 key）")
    key = validate_public_key_material(new_key_id, value.get("newModulus"), value.get("newExponent"), what, rule)
    return {
        "schemaVersion": SCHEMA_VERSION,
        "epoch": epoch,
        "newKeyId": new_key_id,
        "newModulus": value["newModulus"],
        "newExponent": value["newExponent"],
        "signedByKeyId": signed_by,
        "publicKey": key,
    }


def rotation_files(release_dir: Path) -> list[tuple[int, Path]]:
    result = []
    for path in sorted(release_dir.iterdir(), key=lambda p: p.name):
        match = ROTATION_RE.match(path.name)
        if match and path.is_file():
            result.append((int(match.group(1)), path))
    return result


def read_rotation(release_dir: Path, name: str, rule: str = "SIGN-ROTATION") -> dict:
    """读一个轮换对象 + 同目录 detached `.sig`；文件名/对象 epoch/签名长度都必须一致。"""
    match = ROTATION_RE.match(name or "")
    if not match:
        _fail(rule, f"轮换对象文件名必须是 key_rotation_<epoch>.json：{name!r}")
    epoch = int(match.group(1))
    path = release_dir / name
    sig_path = release_dir / (name + ".sig")
    if not path.is_file():
        _fail(rule, f"轮换对象不存在：{name}")
    if not sig_path.is_file():
        _fail(rule, f"轮换对象缺 detached 签名：{name}.sig")
    raw = path.read_bytes()
    if len(raw) > MAX_ROTATION_BYTES:
        _fail(rule, f"轮换对象 {name} 是 {len(raw)} 字节，超过上限 {MAX_ROTATION_BYTES}")
    rotation = parse_rotation(raw, f"轮换对象 {name}", rule)
    if rotation["epoch"] != epoch:
        _fail(rule, f"轮换对象 {name} 里的 epoch 是 {rotation['epoch']}，文件名是 {epoch}")
    signature = sig_path.read_bytes()
    if len(signature) != RSA_SIGNATURE_BYTES:
        _fail(rule, f"{name}.sig 是 {len(signature)} 字节，不是 {RSA_SIGNATURE_BYTES}")
    return {"name": name, "epoch": epoch, "raw": raw, "signature": signature, "rotation": rotation}


def resolve_rotation_chain(state: "ReleaseState", rotation_name: str | None, ctx: Ctx,
                           rule: str = "SIGN-ROTATION") -> dict:
    """
    从安装包内置 key（构建清单 keyId / mode 选中的配置 key）沿 signedByKeyId 链验证到 pointer.rotation。
    返回 {key, epoch, names, records}；第一个轮换必须由内置 key 签，后续只接受当前 key 签；epoch 必须递增。
    每个新 key 必须也在公钥配置 keys[] 里（发布端配置是公钥集合），testOnly 与 mode 一致。
    """
    root = state.key
    result = {"key": root, "epoch": 0, "names": [], "records": []}
    if rotation_name is None:
        return result
    target_match = ROTATION_RE.match(rotation_name)
    if not target_match:
        _fail(rule, f"release.json.rotation 必须是 key_rotation_<epoch>.json：{rotation_name!r}")
    target_epoch = int(target_match.group(1))
    cache = {}
    current_epoch = 0
    current_key = root
    while current_epoch < target_epoch:
        candidates = []
        for epoch, path in rotation_files(state.release_dir):
            if epoch <= current_epoch or epoch > target_epoch:
                continue
            if epoch not in cache:
                cache[epoch] = read_rotation(state.release_dir, path.name, rule)
            record = cache[epoch]
            if record["rotation"]["signedByKeyId"] != current_key["keyId"]:
                continue
            candidates.append(record)
        if not candidates:
            _fail(rule, f"轮换链在 epoch {current_epoch}（key {current_key['keyId']}）断了：找不到能验到 epoch {target_epoch} 的对象")
        record = min(candidates, key=lambda item: item["epoch"])
        rotation = record["rotation"]
        ok, reason = _rsa_verify_raw(record["raw"], record["signature"], current_key)
        if not ok:
            _fail(rule, f"轮换对象 {record['name']} 验签失败：{reason}")
        new_key = rotation["publicKey"]
        configured = state.config["byId"].get(new_key["keyId"])
        if configured is None:
            _fail(rule, f"轮换对象 {record['name']} 的新 key '{new_key['keyId']}' 不在公钥配置 keys[] 里")
        if configured["modulus"] != new_key["modulus"] or configured["exponent"] != new_key["exponent"]:
            _fail(rule, f"轮换对象 {record['name']} 的新公钥与配置里的 '{new_key['keyId']}' 不一致")
        if configured["testOnly"] != (state.mode == "local-test"):
            _fail(rule, f"轮换对象 {record['name']} 的 key '{new_key['keyId']}' testOnly={configured['testOnly']}，"
                        f"与 {state.mode} 模式不符")
        current_key = configured
        current_epoch = record["epoch"]
        result["names"].append(record["name"])
        result["records"].append(record)
    result["key"] = current_key
    result["epoch"] = current_epoch
    return result


def _pointer_rotation(state: "ReleaseState") -> tuple[int, str | None]:
    path = state.release_dir / POINTER
    if not path.is_file():
        return 0, None
    try:
        pointer = validate_pointer(path.read_bytes())
    except InputError:
        return 0, None
    rotation = pointer.get("rotation")
    if not rotation:
        return 0, None
    match = ROTATION_RE.match(rotation)
    return (int(match.group(1)), rotation) if match else (0, rotation)

# ---------------------------------------------------------------------------
# RSA 验签（和 IndexVerifier 的 PKCS#1 v1.5/SHA-256 语义一致）
# ---------------------------------------------------------------------------

def _rsa_verify_raw(data: bytes, signature: bytes, key: dict) -> tuple[bool, str]:
    """纯验签（不写报告）：chain/audit 先拿到布尔结果再决定规则 ID。"""
    modulus = int.from_bytes(key["modulusBytes"], "big")
    exponent = int.from_bytes(key["exponentBytes"], "big")
    size = (modulus.bit_length() + 7) // 8
    if len(signature) != RSA_SIGNATURE_BYTES or size != RSA_MODULUS_BYTES:
        return False, f"签名长度 {len(signature)} 字节 / modulus {size} 字节，不符合 RSA-2048 的 {RSA_SIGNATURE_BYTES} 字节"
    value = int.from_bytes(signature, "big")
    if value >= modulus:
        return False, "签名的 RSA 整数 >= modulus"
    encoded = pow(value, exponent, modulus).to_bytes(size, "big")
    digest = hashlib.sha256(data).digest()
    tail = SHA256_DIGEST_INFO_PREFIX + digest
    expected = b"\x00\x01" + b"\xff" * (size - len(tail) - 3) + b"\x00" + tail
    if len(expected) != size or encoded != expected:
        return False, "detached 签名验证失败（字节、密钥或签名不匹配）"
    return True, ""


def rsa_verify(index_bytes: bytes, signature: bytes, key: dict, ctx: Ctx) -> bool:
    ok, reason = _rsa_verify_raw(index_bytes, signature, key)
    if not ok:
        ctx.fail("SIGN-SIGNATURE", reason)
        return False
    ctx.check("SIGN-SIGNATURE", True, f"detached 签名验证通过（keyId={key['keyId']}，SHA-256/PKCS#1 v1.5）")
    return True



# ---------------------------------------------------------------------------
# 发布状态 / 公共加载
# ---------------------------------------------------------------------------

class ReleaseState:
    def __init__(self, release_dir: Path, product: str, platform: str, manifest: dict, config: dict,
                 key: dict, mode: str, ctx: Ctx):
        self.release_dir = release_dir
        self.product = product
        self.platform = platform
        self.manifest = manifest
        self.config = config
        self.key = key
        self.mode = mode
        self.ctx = ctx


def load_release_state(args, ctx: Ctx, *, need_mode: bool = True) -> ReleaseState:
    product = args.product
    platform = args.platform
    if not isinstance(product, str) or not PRODUCT_RE.match(product):
        _fail("SIGN-PATH", f"--product 不合法：{product!r}（只能用小写字母、数字和连字符，且以字母开头）")
    if platform not in PLATFORMS:
        _fail("SIGN-PATH", f"--platform 不认识：{platform!r}（{', '.join(sorted(PLATFORMS))}）")
    release_dir = (Path(args.release_dir) if args.release_dir else
                   REPO_ROOT / "ServerData/Release" / product / platform)
    release_dir = release_dir if release_dir.is_absolute() else (REPO_ROOT / release_dir)
    release_dir = Path(os.path.normpath(release_dir))
    if release_dir.name != platform or release_dir.parent.name != product:
        _fail("SIGN-PATH",
              f"发布根必须是 ServerData/Release/<product>/<platform>/，实际 {release_dir}")
    ctx.set(product=product, platform=platform, releaseDir=release_dir.as_posix())
    manifest = load_build_manifest(release_dir, product, platform, ctx)
    config = load_signing_config(Path(args.config) if args.config else DEFAULT_CONFIG, ctx)
    if need_mode:
        mode = args.mode or ("local-test" if manifest["localTest"] else "release")
        if mode not in ("local-test", "release"):
            _fail("SIGN-MODE", f"--mode 只能是 local-test 或 release，实际 {mode!r}")
        if mode == "local-test" and not manifest["localTest"]:
            _fail("SIGN-MODE", "构建清单 localTest=false，不能按 local-test 模式签名（Release 不能用测试键）")
        if mode == "release" and manifest["localTest"]:
            _fail("SIGN-MODE", "构建清单 localTest=true，不能按 release 模式签名（测试包不是正式发布）")
    else:
        mode = "local-test" if manifest["localTest"] else "release"
        # audit 只读：显式 --mode 必须与构建清单推导一致，不能用它改审计模式。
        if args.mode is not None and args.mode != mode:
            _fail("SIGN-MODE",
                  f"audit 的 --mode {args.mode!r} 与构建清单推导的 {mode!r} 不一致；审计不接受显式模式改写")
    ctx.set(mode=mode)
    key = select_key(config, mode, ctx)
    if manifest["keyId"] != key["keyId"]:
        _fail("SIGN-KEY",
              f"构建身份 keyId={manifest['keyId']} 与配置选择的 {key['keyId']} 不一致；构建和发布用了不同的键。")
    fingerprint = public_key_digest(key)
    ctx.set(keyId=key["keyId"], testOnly=key["testOnly"], publicKeySha256=fingerprint)
    return ReleaseState(release_dir, product, platform, manifest, config, key, mode, ctx)


def _index_files(release_dir: Path) -> list[tuple[int, Path]]:
    result = []
    for path in sorted(release_dir.iterdir(), key=lambda p: p.name):
        match = INDEX_NAME_RE.match(path.name)
        if match and path.is_file():
            result.append((int(match.group(1)), path))
    return result


def read_ledger(state: ReleaseState) -> list[dict]:
    """读发布台账（每行一个 JSON 对象）。台账是发布端序号/不可变校验的一部分，坏行 fail closed。"""
    ledger_path = state.release_dir / LEDGER
    if not ledger_path.is_file():
        return []
    try:
        text = ledger_path.read_text(encoding="utf-8")
    except OSError as exc:
        _fail("SIGN-LEDGER", f"读不了发布台账 {LEDGER}：{exc}")
    except UnicodeDecodeError as exc:
        _fail("SIGN-LEDGER", f"发布台账 {LEDGER} 不是合法 UTF-8：{exc}")
    entries = []
    for number, line in enumerate(text.splitlines(), 1):
        line = line.strip()
        if not line:
            continue
        try:
            entry = json.loads(line)
        except json.JSONDecodeError:
            _fail("SIGN-LEDGER", f"发布台账 {LEDGER}:{number} 有坏行；先人工检查（台账不进包/CDN）。")
        if not isinstance(entry, dict):
            _fail("SIGN-LEDGER", f"发布台账 {LEDGER}:{number} 不是 JSON 对象；先人工检查。")
        entries.append(entry)
    return entries


def _ledger_entries_for(state: ReleaseState, entries: list[dict]) -> list[dict]:
    return [entry for entry in entries
            if entry.get("product") == state.product and entry.get("platform") == state.platform]


def _ledger_sequence(entry: dict) -> tuple[int, str]:
    """取台账里的 (sequence, indexSha)；类型/格式不对说明台账坏了，fail closed。"""
    sequence = entry.get("sequence")
    if not _is_int(sequence) or sequence < 0:
        _fail("SIGN-LEDGER", f"发布台账 sequence 不是非负整数：{sequence!r}")
    index_sha = entry.get("indexSha")
    if not isinstance(index_sha, str) or not SHA256_RE.match(index_sha):
        _fail("SIGN-LEDGER", f"发布台账 sequence {sequence} 的 indexSha 不合法：{index_sha!r}")
    return sequence, index_sha


def check_ledger_consistency(state: ReleaseState, entries: list[dict]) -> None:
    """同一序号出现多个不同 indexSha 说明发生过同序号不同 payload；审计/sign 都拒绝。"""
    seen: dict[int, set[str]] = {}
    for entry in entries:
        sequence, index_sha = _ledger_sequence(entry)
        seen.setdefault(sequence, set()).add(index_sha)
    conflicts = sorted(sequence for sequence, shas in seen.items() if len(shas) > 1)
    if conflicts:
        _fail("SIGN-LEDGER",
              f"发布台账同一序号出现多个不同 indexSha（sequence {conflicts}）；同序号不同 payload 不允许")
    if seen:
        state.ctx.check("SIGN-LEDGER", True,
                        f"发布台账一致：{len(seen)} 个序号，最高 {max(seen)}")


def _pointer_sequence(state: ReleaseState) -> int:
    """release.json 指向的序号；缺指针/坏指针返回 -1（sign 可以重建指针）。"""
    pointer_path = state.release_dir / POINTER
    if not pointer_path.is_file():
        return -1
    try:
        pointer = validate_pointer(pointer_path.read_bytes())
    except InputError:
        return -1
    match = INDEX_NAME_RE.match(pointer["index"])
    return int(match.group(1)) if match else -1


def _atomic_write(path: Path, data: bytes) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    handle, temp_name = tempfile.mkstemp(prefix=path.name + ".", suffix=".tmp", dir=str(path.parent))
    try:
        with os.fdopen(handle, "wb") as stream:
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temp_name, path)
    except Exception:
        try:
            os.unlink(temp_name)
        except OSError:
            pass
        raise


def _openssl() -> str:
    found = shutil.which("openssl")
    if not found:
        _fail("SIGN-SIGNATURE", "找不到 openssl；签名需要 OpenSSL（RSA-2048/SHA-256/PKCS#1 v1.5）。")
    return found


def _sign_bytes(key_path: Path, data: bytes, passphrase_env: str | None) -> bytes:
    if not key_path.is_file():
        _fail("SIGN-SIGNATURE", f"私钥文件不存在：{key_path}")
    openssl = _openssl()
    with tempfile.TemporaryDirectory(prefix="content-sign-") as temp:
        data_path = Path(temp) / "payload.bin"
        sig_path = Path(temp) / "payload.sig"
        data_path.write_bytes(data)
        command = [openssl, "dgst", "-sha256", "-sign", str(key_path), "-out", str(sig_path), str(data_path)]
        if passphrase_env:
            if passphrase_env not in os.environ:
                _fail("SIGN-SIGNATURE", f"口令环境变量 {passphrase_env} 没有设置（口令不会打印/入库）。")
            command[5:5] = ["-passin", f"env:{passphrase_env}"]
        result = subprocess.run(command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        if result.returncode != 0:
            message = (result.stderr or b"").decode("utf-8", "replace").strip().splitlines()
            _fail("SIGN-SIGNATURE", "openssl 签名失败：" + (message[-1] if message else f"exit {result.returncode}"))
        signature = sig_path.read_bytes()
    if len(signature) != RSA_SIGNATURE_BYTES:
        _fail("SIGN-SIGNATURE", f"openssl 产出的签名是 {len(signature)} 字节，不是 {RSA_SIGNATURE_BYTES}（需要 RSA-2048）")
    if len(signature) > MAX_SIGNATURE_BYTES:
        _fail("SIGN-SIGNATURE", f"签名 {len(signature)} 字节，超过上限 {MAX_SIGNATURE_BYTES}")
    return signature


# ---------------------------------------------------------------------------
# 核心审计
# ---------------------------------------------------------------------------

def audit_release(state: ReleaseState, *, index_name: str, signature_name: str, rotation_name: str | None,
                  require_pointer: bool, require_ledger: bool,
                  resource_paths: Path, skip_resource_paths: bool) -> bool:
    ctx = state.ctx
    release_dir = state.release_dir
    # 台账和指针/索引一起审：同序号不同 payload 即使索引文件已删也必须被台账拦下。
    check_ledger_consistency(state, _ledger_entries_for(state, read_ledger(state)))
    index_path = release_dir / index_name
    signature_path = release_dir / signature_name
    if not index_path.is_file():
        ctx.fail("SIGN-OUTPUT", f"发布根缺签名索引：{index_name}")
        return False
    if not signature_path.is_file():
        ctx.fail("SIGN-OUTPUT", f"发布根缺 detached 签名：{signature_name}")
        return False
    index_raw = index_path.read_bytes()
    try:
        payload = validate_index(index_raw, state.config)
    except InputError as exc:
        ctx.fail("SIGN-INDEX", exc.message)
        return False
    filename_match = INDEX_NAME_RE.match(index_name)
    if not filename_match:
        ctx.fail("SIGN-INDEX", f"索引文件名必须是 content_index_<sequence>.json：{index_name}")
    elif int(filename_match.group(1)) != payload["sequence"]:
        ctx.fail("SIGN-INDEX", f"索引文件名里的 sequence 与内容不一致：{index_name} vs {payload['sequence']}")
    # pointer.rotation（或 sign 显式给的 --rotation）从内置 key 起逐代验签；索引只接受当前 key 签。
    try:
        chain = resolve_rotation_chain(state, rotation_name, ctx)
    except InputError as exc:
        ctx.fail(exc.rule, exc.message)
        chain = {"key": state.key, "epoch": 0, "names": [], "records": []}
    expected_key = chain["key"]
    if rotation_name is not None and chain["epoch"] == 0:
        ctx.fail("SIGN-ROTATION", f"release.json.rotation={rotation_name} 没有解析出任何轮换对象")
    if rotation_name is None and chain["epoch"] != 0:
        ctx.fail("SIGN-ROTATION", "没有 rotation 字段却解析出了轮换链")
    if rotation_name is not None and rotation_name not in chain["names"]:
        ctx.fail("SIGN-ROTATION", f"release.json.rotation={rotation_name} 不是验签链的最后一环")
    ctx.set(sequence=payload["sequence"], index=index_name, signature=signature_name,
            indexSha256=_sha256_hex(index_raw), catalog=payload["catalog"]["file"],
            catalogSha256=payload["catalog"]["sha256"], catalogHash=payload["catalogHash"],
            keyId=expected_key["keyId"], testOnly=expected_key["testOnly"],
            publicKeySha256=public_key_digest(expected_key),
            rotationEpoch=chain["epoch"], rotation=rotation_name,
            rotationSha256=(_sha256_hex(chain["records"][-1]["raw"]) if chain["records"] else None),
            rotationSignedByKeyId=(chain["records"][-1]["rotation"]["signedByKeyId"] if chain["records"] else None))
    signature_bytes = signature_path.read_bytes()
    rsa_verify(index_raw, signature_bytes, expected_key, ctx)
    if rotation_name is not None:
        ctx.check("SIGN-ROTATION", True,
                  f"轮换链验证通过：epoch {chain['epoch']}，{len(chain['names'])} 个对象，当前 key={expected_key['keyId']}")

    manifest = state.manifest
    checks = [
        ("product", manifest["product"], payload["product"]),
        ("channel", manifest["product"], payload["channel"]),
        ("platform", manifest["platform"], payload["platform"]),
        ("distribution", manifest["distribution"], payload["distribution"]),
        ("installBaseline", manifest["installBaseline"], payload["installBaseline"]),
        ("contentGeneration", manifest["contentGeneration"], payload["contentGeneration"]),
        ("minimumLoaderVersion", manifest["minimumLoaderVersion"], payload["minimumLoaderVersion"]),
    ]
    mismatches = [f"{name}: manifest={left!r} index={right!r}" for name, left, right in checks if left != right]
    if payload["keyId"] != expected_key["keyId"]:
        mismatches.append(f"keyId: rotation/final key={expected_key['keyId']!r} index={payload['keyId']!r}")
    if mismatches:
        ctx.fail("SIGN-BINDING", "构建身份与签名索引不一致：" + "；".join(mismatches))
    else:
        ctx.check("SIGN-BINDING", True,
                  "构建身份与签名索引一致（product/channel/platform/distribution/baseline/generation/keyId/minLoad）")

    inventory = scan_release_dir(release_dir, state.config, ctx)
    if any(not check["ok"] and check["id"] == "SIGN-PRIVATE" for check in ctx.report["checks"]):
        # 私钥/符号已经记录为失败；继续做内容检查，报告里保留全部问题。
        pass
    try:
        top = discover_catalog(inventory, release_dir, state.config, ctx, manifest["catalogHash"])
    except InputError as exc:
        ctx.fail("SIGN-OUTPUT", exc.message)
        return False
    if payload["catalog"]["file"] != top["catalog"]:
        ctx.fail("SIGN-OUTPUT", f"索引 catalog={payload['catalog']['file']}，发布根实际是 {top['catalog']}")
    if payload["catalogHash"] != top["hashValue"]:
        ctx.fail("SIGN-OUTPUT", "索引 catalogHash 与发布根 catalog .hash 不一致")
    try:
        cross_check_resource_paths(resource_paths, top, ctx, skip_resource_paths)
    except InputError as exc:
        ctx.fail(exc.rule, exc.message)

    index_entries = {entry["file"]: entry for entry in payload["files"]}
    actual_names = set(inventory)
    missing = sorted(set(index_entries) - actual_names, key=_ordinal_key)
    extra = sorted(actual_names - set(index_entries), key=_ordinal_key)
    if missing:
        ctx.fail("SIGN-OUTPUT", "索引漏签（发布根缺文件）：" + "、".join(missing))
    if extra:
        ctx.fail("SIGN-OUTPUT", "发布根有多余文件（索引里没有）：" + "、".join(extra))
    size_sha_bad = []
    for name, entry in sorted(index_entries.items(), key=lambda pair: _ordinal_key(pair[0])):
        if name not in inventory:
            continue
        path = inventory[name]
        if path.stat().st_size != entry["bytes"] or _sha256_file(path) != entry["sha256"]:
            size_sha_bad.append(name)
    if size_sha_bad:
        ctx.fail("SIGN-OUTPUT", "索引里的 bytes/SHA-256 与发布文件不一致：" + "、".join(size_sha_bad))
    if not missing and not extra and not size_sha_bad:
        total = sum(entry["bytes"] for entry in index_entries.values())
        ctx.check("SIGN-OUTPUT", True, f"索引覆盖发布根全部远程内容：{len(index_entries)} 个文件，{total} 字节，无漏项/多项")

    manifest_files = {entry["file"]: entry for entry in manifest["files"]}
    manifest_missing = sorted(set(manifest_files) - actual_names, key=_ordinal_key)
    manifest_extra = sorted(actual_names - set(manifest_files), key=_ordinal_key)
    manifest_bad = []
    for name, entry in manifest_files.items():
        if name not in inventory:
            continue
        path = inventory[name]
        if path.stat().st_size != entry["bytes"] or _sha256_file(path) != entry["sha256"]:
            manifest_bad.append(name)
    if manifest_missing or manifest_extra or manifest_bad:
        ctx.fail("SIGN-BUILD-MANIFEST",
                 "构建清单与发布根内容不一致（缺 " + "、".join(manifest_missing) +
                 "；多 " + "、".join(manifest_extra) + "；SHA/大小不符 " + "、".join(manifest_bad) + "）")
    else:
        ctx.check("SIGN-BUILD-MANIFEST", True,
                  f"构建清单 files[] 与发布根一致（{len(manifest_files)} 个文件）")

    if require_pointer:
        pointer_path = release_dir / POINTER
        if not pointer_path.is_file():
            ctx.fail("SIGN-POINTER", "发布根缺 release.json 指针（签名还没完成/被删）")
        else:
            try:
                pointer = validate_pointer(pointer_path.read_bytes())
            except InputError as exc:
                ctx.fail("SIGN-POINTER", exc.message)
            else:
                if pointer["product"] != state.product or pointer["platform"] != state.platform:
                    ctx.fail("SIGN-POINTER", "release.json 的 product/platform 与发布根不符")
                if pointer["index"] != index_name or pointer["signature"] != signature_name:
                    ctx.fail("SIGN-POINTER", "release.json 指向的 index/signature 与审计对象不符")
                if (pointer.get("rotation") or None) != rotation_name:
                    ctx.fail("SIGN-POINTER",
                             f"release.json.rotation={pointer.get('rotation')!r} 与审计的轮换对象 {rotation_name!r} 不一致")
                if not any(not check["ok"] and check["id"] == "SIGN-POINTER" for check in ctx.report["checks"]):
                    ctx.check("SIGN-POINTER", True, "release.json 指针指向已签名的 index/signature/rotation")

        # 台账可追溯：当前指针指向的索引必须在台账里有同一 sequence/indexSha/keyId/rotationEpoch 的记录。
        if require_ledger:
            entries = [entry for entry in _ledger_entries_for(state, read_ledger(state))
                       if entry.get("sequence") == payload["sequence"]]
            if not entries:
                ctx.fail("SIGN-LEDGER", f"发布台账没有 sequence {payload['sequence']} 的记录（不可追溯）")
            else:
                matches = [entry for entry in entries
                           if entry.get("indexSha") == _sha256_hex(index_raw)
                           and entry.get("keyId") == payload["keyId"]
                           and entry.get("rotationEpoch", 0) == chain["epoch"]]
                if not matches:
                    ctx.fail("SIGN-LEDGER",
                             f"发布台账没有当前索引的记录（sequence {payload['sequence']} / keyId {payload['keyId']} / "
                             f"rotationEpoch {chain['epoch']} / indexSha 匹配）")
                else:
                    record = matches[-1]
                    recorded_sha = record.get("rotationSha")
                    expected_sha = _sha256_hex(chain["records"][-1]["raw"]) if chain["records"] else None
                    if recorded_sha != expected_sha:
                        ctx.fail("SIGN-LEDGER",
                                 f"台账 rotationSha={recorded_sha!r} 与轮换对象 {expected_sha!r} 不一致")
                    else:
                        ctx.check("SIGN-LEDGER", True,
                                  f"台账可追溯：sequence {payload['sequence']} keyId {payload['keyId']} "
                                  f"rotationEpoch {chain['epoch']} indexSha {_sha256_hex(index_raw)[:16]}…")
    return not any(not check["ok"] for check in ctx.report["checks"])


# ---------------------------------------------------------------------------
# sign / audit 命令
# ---------------------------------------------------------------------------

def run_sign(args, ctx: Ctx) -> int:
    state = load_release_state(args, ctx)
    if state.mode == "release" and not state.config["productionKeyId"]:
        # select_key 已经会拦；这里保留兜底，避免以后改坏选择逻辑。
        _fail("SIGN-KEY", "正式发布缺 productionKeyId")
    key_text = args.key or os.environ.get("JUNOFRAMEWORK_CONTENT_SIGNING_KEY", "")
    if not key_text:
        _fail("SIGN-SIGNATURE", "签名要 --key <私钥路径>（或环境变量 JUNOFRAMEWORK_CONTENT_SIGNING_KEY），私钥不会打印/入库。")
    key_path = Path(key_text)
    inventory = scan_release_dir(state.release_dir, state.config, ctx)
    try:
        top = discover_catalog(inventory, state.release_dir, state.config, ctx, state.manifest["catalogHash"])
        cross_check_resource_paths(Path(args.resource_paths) if args.resource_paths else DEFAULT_RESOURCE_PATHS,
                                   top, ctx, args.skip_resource_paths)
    except InputError as exc:
        ctx.fail(exc.rule, exc.message)
        return 1

    # 序号以“台账 + 现有索引文件”的共同最大值为准（重建保留台账，CLI 不能只读索引文件）。
    ledger_entries = _ledger_entries_for(state, read_ledger(state))
    check_ledger_consistency(state, ledger_entries)
    existing = _index_files(state.release_dir)
    index_max = max((sequence for sequence, _ in existing), default=-1)
    ledger_max = max((_ledger_sequence(entry)[0] for entry in ledger_entries), default=-1)
    max_sequence = max(index_max, ledger_max)
    pointer_sequence = _pointer_sequence(state)
    if pointer_sequence > max_sequence:
        _fail("SIGN-SEQUENCE",
              f"release.json 指针指向序号 {pointer_sequence}，高于台账/索引最大序号 {max_sequence}；"
              "发布根状态不一致，先人工检查（sign 拒绝在坏状态上写新指针）。")
    if args.sequence is not None:
        if args.sequence < 0:
            _fail("SIGN-SEQUENCE", "--sequence 不能为负")
        sequence = args.sequence
    else:
        sequence = max_sequence + 1 if max_sequence >= 0 else 1

    # 签新索引前先确定签名身份。发布根已有轮换对象时必须显式 --rotation，避免无意中用旧钥覆盖新钥内容；
    # 指针已经指向轮换 epoch E 时不允许再用更早的 epoch 签（降级）。
    rotation_name = args.rotation
    existing_rotations = rotation_files(state.release_dir)
    if rotation_name is None and existing_rotations:
        _fail("SIGN-ROTATION",
              "发布根已有轮换对象；签新索引必须显式 --rotation key_rotation_<epoch>.json（不能用内置旧钥回退）")
    try:
        chain = resolve_rotation_chain(state, rotation_name, ctx)
    except InputError as exc:
        ctx.fail(exc.rule, exc.message)
        return 1
    pointer_rotation_epoch, pointer_rotation = _pointer_rotation(state)
    if pointer_rotation_epoch > 0:
        if rotation_name is None:
            _fail("SIGN-ROTATION",
                  f"release.json 已指向 {pointer_rotation}；新索引必须带轮换对象，不能用旧钥回退")
        if chain["epoch"] < pointer_rotation_epoch:
            _fail("SIGN-ROTATION",
                  f"--rotation {rotation_name}（epoch {chain['epoch']}）低于 release.json 当前轮换 {pointer_rotation}；"
                  "轮换 epoch 不能回退")
    signing_key = chain["key"]

    payload = build_index_payload(state.manifest, inventory, top, state.config, sequence, ctx, signing_key["keyId"])
    index_raw = serialize_index(payload)
    index_sha = _sha256_hex(index_raw)
    # 先生成 index 字节并签名；同序号同字节才算幂等，否则拒绝（索引不可变）。
    index_name = f"content_index_{sequence}.json"
    signature_name = index_name + ".sig"
    index_path = state.release_dir / index_name
    signature_path = state.release_dir / signature_name
    signature = _sign_bytes(key_path, index_raw, args.key_passphrase_env)
    if not rsa_verify(index_raw, signature, signing_key, ctx):
        return 1
    try:
        validate_index(index_raw, state.config)
    except InputError as exc:
        ctx.fail(exc.rule, exc.message)
        return 1

    # 序号/不可变检查必须在任何写出（index/.sig/台账/指针）之前。
    index_matches = False
    if index_path.exists():
        old_index = index_path.read_bytes()
        if old_index != index_raw:
            _fail("SIGN-IMMUTABLE",
                  f"{index_name} 已存在且字节不同（同序号不同 payload）；换一个 --sequence 重新签。")
        index_matches = True
    if signature_path.exists() and signature_path.read_bytes() != signature:
        _fail("SIGN-IMMUTABLE", f"{signature_name} 已存在但签名不同；拒绝覆盖不可变索引签名。")
    same_sequence = [entry for entry in ledger_entries if _ledger_sequence(entry)[0] == sequence]
    ledger_matches = any(_ledger_sequence(entry)[1] == index_sha for entry in same_sequence)
    ledger_conflict_sha = next((_ledger_sequence(entry)[1] for entry in same_sequence
                                if _ledger_sequence(entry)[1] != index_sha), None)
    if ledger_conflict_sha is not None:
        _fail("SIGN-IMMUTABLE",
              f"发布台账 sequence {sequence} 已记录不同 indexSha（{ledger_conflict_sha[:16]}…）；"
              "同序号不同 payload 拒绝（台账也参与不可变检查）。")
    if sequence <= max_sequence and not (index_matches or ledger_matches):
        # 低序号只允许“同序号同 payload”幂等重签；缺口/回退序号一律拒绝。
        if sequence < max_sequence:
            _fail("SIGN-SEQUENCE",
                  f"--sequence {sequence} 低于台账/索引最大序号 {max_sequence}，且该序号没有相同 payload 的索引/台账记录；"
                  "回退序号不允许。")
        _fail("SIGN-IMMUTABLE",
              f"sequence {sequence} 已是最大序号，但没有相同 payload 的索引/台账记录；同序号不同 payload 不允许。")
    _atomic_write(index_path, index_raw)
    _atomic_write(signature_path, signature)
    ctx.set(sequence=sequence, index=index_name, signature=signature_name,
            indexSha256=index_sha, catalog=payload["catalog"]["file"],
            catalogSha256=payload["catalog"]["sha256"], catalogHash=payload["catalogHash"],
            buildCommit=state.manifest["buildCommit"],
            packageSha256=state.manifest["package"]["sha256"],
            keyId=signing_key["keyId"], testOnly=signing_key["testOnly"],
            publicKeySha256=public_key_digest(signing_key),
            rotationEpoch=chain["epoch"], rotation=rotation_name,
            rotationSha256=(_sha256_hex(chain["records"][-1]["raw"]) if chain["records"] else None),
            rotationSignedByKeyId=(chain["records"][-1]["rotation"]["signedByKeyId"] if chain["records"] else None))
    ctx.check("SIGN-IMMUTABLE", True,
              f"索引 {index_name}（sequence {sequence}）写入；最大序号 {max_sequence}"
              + ("（幂等重签，不重复追加台账）" if (index_matches or ledger_matches) else "")
              + (f"；轮换 epoch {chain['epoch']}，keyId {signing_key['keyId']}" if chain["epoch"] else ""))

    if not audit_release(state, index_name=index_name, signature_name=signature_name, rotation_name=rotation_name,
                         require_pointer=False, require_ledger=False,
                         resource_paths=Path(args.resource_paths) if args.resource_paths else DEFAULT_RESOURCE_PATHS,
                         skip_resource_paths=args.skip_resource_paths):
        return 1

    # 台账不进包/CDN；先写台账再切指针，台账失败时不会留下已切换的指针。
    append_ledger(state, payload, index_raw, ctx=ctx, chain=chain, signing_key=signing_key)
    if sequence < max_sequence:
        # 幂等重签低序号可以成功，但绝不能让 release.json 从高序号回退。
        ctx.check("SIGN-POINTER", True,
                  f"release.json 未改动：sequence {sequence} 低于最大序号 {max_sequence}；"
                  f"指针仍指 {pointer_sequence if pointer_sequence >= 0 else '（无）'}，幂等重签不回退指针")
        return 0
    pointer = {
        "schemaVersion": SCHEMA_VERSION,
        "product": state.product,
        "platform": state.platform,
        "index": index_name,
        "signature": signature_name,
    }
    if rotation_name is not None:
        pointer["rotation"] = rotation_name
    pointer_raw = (json.dumps(pointer, ensure_ascii=False, separators=(",", ":")) + "\n").encode("utf-8")
    try:
        validate_pointer(pointer_raw)
    except InputError as exc:
        ctx.fail("SIGN-POINTER", exc.message)
        return 1
    _atomic_write(state.release_dir / POINTER, pointer_raw)
    ctx.set(pointer=POINTER)
    ctx.check("SIGN-POINTER", True, "release.json 最后写入（指针只引用已签名对象）")
    return 0


def run_rotate(args, ctx: Ctx) -> int:
    """生成 `key_rotation_<epoch>.json` + detached `.sig`（旧根/当前 key 签新公钥，不切指针）。"""
    state = load_release_state(args, ctx)
    key_text = args.key or os.environ.get("JUNOFRAMEWORK_CONTENT_SIGNING_KEY", "")
    if not key_text:
        _fail("SIGN-SIGNATURE", "轮换签名要 --key <旧私钥路径>（或环境变量 JUNOFRAMEWORK_CONTENT_SIGNING_KEY），私钥不会打印/入库。")
    key_path = Path(key_text)
    new_key = state.config["byId"].get(args.new_key_id)
    if new_key is None:
        _fail("SIGN-ROTATION", f"--new-key-id '{args.new_key_id}' 不在公钥配置 keys[] 里；先把新公钥加进配置（仓库只放公钥）")
    if new_key["testOnly"] != (state.mode == "local-test"):
        _fail("SIGN-ROTATION",
              f"新 key '{new_key['keyId']}' testOnly={new_key['testOnly']} 与 {state.mode} 模式不符")
    if new_key["keyId"] == state.key["keyId"]:
        _fail("SIGN-ROTATION", "新 key 必须不同于构建清单/模式选中的 key")

    existing = rotation_files(state.release_dir)
    max_epoch = max((epoch for epoch, _ in existing), default=0)
    epoch = args.epoch if args.epoch is not None else max_epoch + 1
    if epoch <= 0:
        _fail("SIGN-ROTATION", "--epoch 必须是正整数")
    if epoch > max_epoch + 1:
        _fail("SIGN-ROTATION",
              f"--epoch {epoch} 跳过了中间的代际（当前最大 {max_epoch}）；轮换必须逐代创建（{max_epoch + 1}）")
    if epoch <= max_epoch and not (state.release_dir / f"key_rotation_{epoch}.json").is_file():
        _fail("SIGN-ROTATION",
              f"--epoch {epoch} 已被更大的代际（最大 {max_epoch}）越过，且该代对象不存在；不能补写旧的中间代")

    # 签名者：epoch 1 由安装包内置 key 签；后续只接受上一代 currentKeyId 签。
    if epoch == 1:
        signer = state.key
        chain = {"key": signer, "epoch": 0, "names": [], "records": []}
    else:
        previous_name = f"key_rotation_{epoch - 1}.json"
        try:
            chain = resolve_rotation_chain(state, previous_name, ctx)
        except InputError as exc:
            ctx.fail(exc.rule, exc.message)
            return 1
        signer = chain["key"]
        if chain["epoch"] != epoch - 1:
            _fail("SIGN-ROTATION", f"上一代轮换链只解到 epoch {chain['epoch']}，期望 {epoch - 1}")

    rotation = {
        "schemaVersion": SCHEMA_VERSION,
        "epoch": epoch,
        "newKeyId": new_key["keyId"],
        "newModulus": new_key["modulus"],
        "newExponent": new_key["exponent"],
        "signedByKeyId": signer["keyId"],
    }
    raw = (json.dumps(rotation, ensure_ascii=False, separators=(",", ":")) + "\n").encode("utf-8")
    parse_rotation(raw, f"轮换对象 key_rotation_{epoch}.json", "SIGN-ROTATION")
    signature = _sign_bytes(key_path, raw, args.key_passphrase_env)
    ok, reason = _rsa_verify_raw(raw, signature, signer)
    if not ok:
        _fail("SIGN-SIGNATURE",
              f"轮换对象验签失败（--key 必须是对应 {signer['keyId']} 的私钥）：{reason}")

    name = f"key_rotation_{epoch}.json"
    path = state.release_dir / name
    sig_path = state.release_dir / (name + ".sig")
    if path.exists():
        if path.read_bytes() != raw:
            _fail("SIGN-IMMUTABLE", f"{name} 已存在且字节不同；轮换对象不可变")
        if sig_path.exists() and sig_path.read_bytes() != signature:
            _fail("SIGN-IMMUTABLE", f"{name}.sig 已存在但签名不同")
    _atomic_write(path, raw)
    _atomic_write(sig_path, signature)
    ctx.set(sequence=None, index=None, signature=None, rotation=name, rotationEpoch=epoch,
            rotationSha256=_sha256_hex(raw), rotationSignedByKeyId=signer["keyId"],
            keyId=new_key["keyId"], testOnly=new_key["testOnly"],
            publicKeySha256=public_key_digest(new_key))
    ctx.check("SIGN-ROTATION", True,
              f"轮换对象 {name} 已写入并自验：epoch {epoch}，{signer['keyId']} -> {new_key['keyId']}；"
              "下一步用新私钥 sign --rotation 并最后切 release.json")
    return 0


def append_ledger(state: ReleaseState, payload: dict, index_raw: bytes, *, ctx: Ctx,
                  chain: dict | None = None, signing_key: dict | None = None) -> None:
    # 台账不记录私钥路径/内容；只记非私密发布字段（+轮换 epoch/对象 SHA）。
    chain = chain or {"epoch": 0, "records": [], "key": state.key}
    signing_key = signing_key or state.key
    rotation_record = chain["records"][-1] if chain["records"] else None
    entry = {
        "schemaVersion": 1,
        "product": state.product,
        "platform": state.platform,
        "baseline": state.manifest["installBaseline"],
        "generation": state.manifest["contentGeneration"],
        "sequence": payload["sequence"],
        "keyId": payload["keyId"],
        "indexSha": _sha256_hex(index_raw),
        "catalogSha": payload["catalog"]["sha256"],
        "buildCommit": state.manifest["buildCommit"],
        "packageSha": state.manifest["package"]["sha256"],
        "signerVersion": SIGNER_VERSION,
        "publicKeySha": public_key_digest(signing_key),
        "mode": state.mode,
        "rotationEpoch": chain["epoch"],
        "rotationSha": (_sha256_hex(rotation_record["raw"]) if rotation_record else None),
        "rotationSignedByKeyId": (rotation_record["rotation"]["signedByKeyId"] if rotation_record else None),
        "index": f"content_index_{payload['sequence']}.json",
        "signature": f"content_index_{payload['sequence']}.json.sig",
        "signedAtUtc": _datetime.datetime.now(_datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }
    ledger_path = state.release_dir / LEDGER
    existing = read_ledger(state)
    # 防御性复检：即使调用方漏了序号预检，台账也不允许出现同序号不同 payload。
    for item in existing:
        if item.get("product") != state.product or item.get("platform") != state.platform:
            continue
        if item.get("sequence") == entry["sequence"] and item.get("indexSha") != entry["indexSha"]:
            _fail("SIGN-IMMUTABLE",
                  f"发布台账 sequence {entry['sequence']} 已有不同 indexSha；拒绝追加第二条同序号不同 payload。")
    if any(item.get("sequence") == entry["sequence"] and item.get("indexSha") == entry["indexSha"] and
           item.get("keyId") == entry["keyId"] for item in existing):
        ctx.check("SIGN-LEDGER", True, "发布台账已有同序号/同索引/同 keyId 的记录（幂等重签不重复追加）")
        return
    with ledger_path.open("a", encoding="utf-8", newline="\n") as handle:
        handle.write(json.dumps(entry, ensure_ascii=False, separators=(",", ":")) + "\n")
    ctx.check("SIGN-LEDGER", True,
              "发布台账已追加（product/platform/baseline/generation/sequence/keyId/indexSha/catalogSha/"
              "buildCommit/packageSha/signerVersion/publicKeySha/mode；不含私钥，不进包/CDN）")


def run_audit(args, ctx: Ctx) -> int:
    state = load_release_state(args, ctx)
    pointer_path = state.release_dir / POINTER
    if not pointer_path.is_file():
        ctx.fail("SIGN-POINTER", "发布根缺 release.json 指针")
        return 1
    try:
        pointer = validate_pointer(pointer_path.read_bytes())
    except InputError as exc:
        ctx.fail("SIGN-POINTER", exc.message)
        return 1
    if pointer["product"] != state.product or pointer["platform"] != state.platform:
        ctx.fail("SIGN-POINTER", "release.json 的 product/platform 与命令不符")
    ctx.set(pointer=POINTER,
            buildCommit=state.manifest["buildCommit"],
            packageSha256=state.manifest["package"]["sha256"])
    ok = audit_release(state, index_name=pointer["index"], signature_name=pointer["signature"],
                       rotation_name=pointer.get("rotation"), require_pointer=True, require_ledger=True,
                       resource_paths=Path(args.resource_paths) if args.resource_paths else DEFAULT_RESOURCE_PATHS,
                       skip_resource_paths=args.skip_resource_paths)
    return 0 if ok else 1


# ---------------------------------------------------------------------------
# 自测夹具（正反例；不碰真实发布根）
# ---------------------------------------------------------------------------

def _der_read(data: bytes, offset: int, expected_tag: int | None = None):
    if offset >= len(data):
        raise ValueError("DER 越界")
    tag = data[offset]
    offset += 1
    if expected_tag is not None and tag != expected_tag:
        raise ValueError(f"DER tag {tag:#x} != {expected_tag:#x}")
    length = data[offset]
    offset += 1
    if length & 0x80:
        count = length & 0x7F
        length = int.from_bytes(data[offset:offset + count], "big")
        offset += count
    return tag, data[offset:offset + length], offset + length


def _rsa_public_from_private(key_path: Path) -> tuple[bytes, bytes]:
    openssl = _openssl()
    der = subprocess.check_output(
        [openssl, "pkey", "-in", str(key_path), "-pubout", "-outform", "DER"],
        stdin=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    _, spki, _ = _der_read(der, 0, 0x30)
    _, algorithm, offset = _der_read(spki, 0, 0x30)
    _, bit_string, _ = _der_read(spki, offset, 0x03)
    _, rsa_public, _ = _der_read(bit_string[1:], 0, 0x30)  # 去掉 BIT STRING 的 unused-bits 字节
    _, modulus, offset = _der_read(rsa_public, 0, 0x02)
    _, exponent, _ = _der_read(rsa_public, offset, 0x02)
    modulus = modulus.lstrip(b"\x00")
    exponent = exponent.lstrip(b"\x00") or b"\x00"
    return modulus, exponent


class SelfTest:
    def __init__(self, fixtures: Path):
        self.fixtures = fixtures
        self.pass_count = 0
        self.fail_count = 0
        self.lines: list[str] = []
        self.results: list[dict] = []

    def check(self, name: str, ok: bool, detail: str = "") -> bool:
        self.results.append({"name": name, "ok": bool(ok), "detail": detail})
        line = f"{'PASS' if ok else 'FAIL'}: {name}" + (f"（{detail}）" if detail and not ok else "")
        self.lines.append(line)
        if ok:
            self.pass_count += 1
        else:
            self.fail_count += 1
        return bool(ok)

    def write(self) -> None:
        (self.fixtures / "selftest.log").write_text("\n".join(self.lines) + "\n", encoding="utf-8", newline="\n")
        report = {
            "schemaVersion": 1,
            "tool": "content_sign.py",
            "signerVersion": SIGNER_VERSION,
            "action": "selftest",
            "ok": self.fail_count == 0,
            "pass": self.pass_count,
            "fail": self.fail_count,
            "results": self.results,
        }
        (self.fixtures / "selftest-report.json").write_text(
            json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8", newline="\n")


def _quiet_ctx(action: str = "test") -> Ctx:
    ctx = Ctx(action, None)
    return ctx


def _run_internal(argv: list[str]) -> tuple[int, Ctx]:
    """直接调用 sign/audit 的 main 路径，但不打印报告（自测用）。"""
    ctx = Ctx(argv[0], None)
    original_stdout = sys.stdout
    sys.stdout = open(os.devnull, "w", encoding="utf-8")
    try:
        if argv[0] == "sign":
            args = _parser().parse_args(argv)
            code = run_sign(args, ctx)
        elif argv[0] == "rotate":
            args = _parser().parse_args(argv)
            code = run_rotate(args, ctx)
        else:
            args = _parser().parse_args(argv)
            code = run_audit(args, ctx)
    except InputError as exc:
        ctx.fail(exc.rule, exc.message)
        code = 1
    finally:
        sys.stdout.close()
        sys.stdout = original_stdout
    return code, ctx


def _write_fixture_product(root: Path, product: str, platform: str, *, modulus_b64: str,
                           exponent_b64: str, key_id: str, local_test: bool = True,
                           resource_group: str = "Scene_Login") -> Path:
    release = root / "release" / product / platform
    release.mkdir(parents=True, exist_ok=True)
    catalog_name = "catalog_0.1.0.json"
    bundle = f"{resource_group.lower()}_scenes_all_{'0' * 31}{product[-1]}.bundle"
    code_bundle = f"code_assets_all_{'1' * 31}{product[-1]}.bundle"
    (release / bundle).write_bytes(f"{product} scene bytes\n".encode())
    (release / code_bundle).write_bytes(f"{product} code bytes\n".encode())
    catalog = {
        "m_LocatorId": "AddressablesMainContentCatalog",
        "m_InternalIds": [
            f"https://example.invalid/{bundle}",
            f"https://example.invalid/{code_bundle}",
            "Assets/Data/Local.asset",
        ],
    }
    (release / catalog_name).write_text(json.dumps(catalog, separators=(",", ":")) + "\n", encoding="utf-8")
    catalog_hash = hashlib.md5(f"{product}-catalog".encode()).hexdigest()
    # 不发布 .hash（catalogHash 写进构建清单/索引；避免 kind=other）。
    (release / "app_version.json").write_text(json.dumps({"minVersion": "", "latestVersion": "", "updateUrl": ""},
                                                         separators=(",", ":")) + "\n", encoding="utf-8")
    (release / "patch_manifest.json").write_text(json.dumps({
        "schema": 1, "version": "0.1.0", "platform": platform, "catalogHash": catalog_hash,
        "contentHash": "0" * 64, "bundles": [],
    }, separators=(",", ":")) + "\n", encoding="utf-8")
    package = root / "packages" / f"{product}.bin"
    package.parent.mkdir(parents=True, exist_ok=True)
    package.write_bytes(f"{product} package\n".encode())
    files = []
    for path in sorted(release.iterdir(), key=lambda p: p.name.encode("utf-16-be")):
        if path.name == BUILD_MANIFEST:
            continue
        data = path.read_bytes()
        files.append({"file": path.name, "bytes": len(data), "sha256": _sha256_hex(data)})
    manifest = {
        "schemaVersion": SCHEMA_VERSION,
        "product": product,
        "channel": product,
        "platform": platform,
        "distribution": "Standalone",
        "update": "Resources",
        "catalogHash": catalog_hash,
        "keyId": key_id,
        "contentGeneration": 1,
        "minimumLoaderVersion": "0.1.0",
        "installBaseline": "0.1.0",
        "localTest": local_test,
        "buildCommit": "selftest",
        "releasePath": str(release),
        "package": {"file": str(package), "bytes": package.stat().st_size,
                    "sha256": _sha256_file(package)},
        "files": files,
    }
    (release / BUILD_MANIFEST).write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return release


def _clone_release(source: Path, target_root: Path, product: str, platform: str) -> Path:
    target = target_root / product / platform
    if target.exists():
        shutil.rmtree(target)
    shutil.copytree(source, target)
    manifest_path = target / BUILD_MANIFEST
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["releasePath"] = str(target)
    manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return target


def _write_resource_paths(path: Path, groups: list[str]) -> None:
    path.write_text(json.dumps({
        "schemaVersion": 1,
        "groups": [{"name": name, "entryCount": 1, "keyCount": 0,
                    "canonicalGroupSha256": "0" * 64} for name in groups],
    }, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def _sign_argv(release: Path, product: str, platform: str, config: Path, key: Path,
               sequence: int | None, mode: str, resource_paths: Path,
               rotation: str | None = None) -> list[str]:
    argv = [
        "sign", "--product", product, "--platform", platform,
        "--release-dir", str(release), "--config", str(config), "--key", str(key),
        "--mode", mode, "--resource-paths", str(resource_paths),
    ]
    if sequence is not None:
        argv[argv.index("--mode"):argv.index("--mode")] = ["--sequence", str(sequence)]
    if rotation is not None:
        argv += ["--rotation", rotation]
    return argv


def _rotate_argv(release: Path, product: str, platform: str, config: Path, key: Path,
                 new_key_id: str, mode: str, epoch: int | None = None) -> list[str]:
    argv = [
        "rotate", "--product", product, "--platform", platform,
        "--release-dir", str(release), "--config", str(config), "--key", str(key),
        "--mode", mode, "--new-key-id", new_key_id,
    ]
    if epoch is not None:
        argv += ["--epoch", str(epoch)]
    return argv


def _rewrite_manifest_file(release: Path, name: str) -> None:
    """改了夹具文件后同步构建清单的 bytes/sha256（sign/audit 会交叉核对）。"""
    manifest_path = release / BUILD_MANIFEST
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    data = (release / name).read_bytes()
    for entry in manifest["files"]:
        if entry["file"] == name:
            entry["bytes"] = len(data)
            entry["sha256"] = _sha256_hex(data)
            break
    else:
        raise RuntimeError(f"构建清单里没有 {name}")
    manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def _fixture_ledger(release: Path) -> list[tuple[int, str]]:
    path = release / LEDGER
    if not path.is_file():
        return []
    result = []
    for line in path.read_text(encoding="utf-8").splitlines():
        if line.strip():
            item = json.loads(line)
            result.append((item["sequence"], item["indexSha"]))
    return result


def _audit_argv(release: Path, product: str, platform: str, config: Path, mode: str,
                resource_paths: Path, *, skip_resource_paths: bool = False,
                sequence: int | None = None) -> list[str]:
    argv = [
        "audit", "--product", product, "--platform", platform,
        "--release-dir", str(release), "--config", str(config), "--mode", mode,
        "--resource-paths", str(resource_paths),
    ]
    if skip_resource_paths:
        argv.append("--skip-resource-paths")
    return argv


def run_selftest(args) -> int:
    fixtures = Path(args.fixtures_dir) if args.fixtures_dir else Path(tempfile.mkdtemp(prefix="content-sign-selftest-"))
    fixtures = fixtures if fixtures.is_absolute() else (REPO_ROOT / fixtures)
    if fixtures.exists() and any(fixtures.iterdir()):
        print(f"content_sign selftest: 夹具目录必须不存在或为空：{fixtures}", file=sys.stderr)
        return 2
    fixtures.mkdir(parents=True, exist_ok=True)
    test = SelfTest(fixtures)
    try:
        _run_selftest_cases(fixtures, test)
    except Exception as exc:  # 自测基础设施错误
        test.check("自测基础设施", False, repr(exc))
    test.write()
    print(f"content_sign selftest: {'ALL OK' if test.fail_count == 0 else 'HAS FAILURES'}: "
          f"{test.pass_count} PASS, {test.fail_count} FAIL")
    print(f"fixtures: {fixtures}")
    return 0 if test.fail_count == 0 else 1


def _run_selftest_cases(root: Path, test: SelfTest) -> None:
    keys = root / "keys"
    keys.mkdir(parents=True, exist_ok=True)
    key_path = keys / "rsa_test_key_1.pem"
    subprocess.run([_openssl(), "genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:2048",
                    "-out", str(key_path)], check=True, stdin=subprocess.DEVNULL,
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    modulus, exponent = _rsa_public_from_private(key_path)
    modulus_b64 = base64.b64encode(modulus).decode()
    exponent_b64 = base64.b64encode(exponent).decode()
    dev_key = "selftest-dev"
    prod_key = "selftest-prod"
    # 轮换用：两把额外测试 key（都由 key1 起链引入）。
    rotation_keys = []
    for suffix, key_id in (("2", "selftest-dev-2"), ("3", "selftest-dev-3")):
        path = keys / f"rsa_test_key_{suffix}.pem"
        subprocess.run([_openssl(), "genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:2048",
                        "-out", str(path)], check=True, stdin=subprocess.DEVNULL,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        mod, exp = _rsa_public_from_private(path)
        rotation_keys.append({"keyId": key_id, "path": path,
                              "modulus": base64.b64encode(mod).decode(),
                              "exponent": base64.b64encode(exp).decode()})
    config_keys = [
        {"keyId": dev_key, "modulus": modulus_b64, "exponent": exponent_b64, "testOnly": True},
        {"keyId": prod_key, "modulus": modulus_b64, "exponent": exponent_b64, "testOnly": False},
    ]
    for item in rotation_keys:
        config_keys.append({"keyId": item["keyId"], "modulus": item["modulus"],
                            "exponent": item["exponent"], "testOnly": True})
    config = root / "config.json"
    config.write_text(json.dumps({
        "schemaVersion": 1,
        "developmentKeyId": dev_key,
        "productionKeyId": prod_key,
        "keys": config_keys,
        "allowedKinds": ["catalog_*.hash"],
    }, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    config_no_prod = root / "config-no-prod.json"
    config_no_prod.write_text(json.dumps({
        "schemaVersion": 1,
        "developmentKeyId": dev_key,
        "productionKeyId": "",
        "keys": [
            {"keyId": dev_key, "modulus": modulus_b64, "exponent": exponent_b64, "testOnly": True},
        ],
        "allowedKinds": ["catalog_*.hash"],
    }, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    config_prod_test = root / "config-prod-test.json"
    config_prod_test.write_text(json.dumps({
        "schemaVersion": 1,
        "developmentKeyId": dev_key,
        "productionKeyId": dev_key,
        "keys": [
            {"keyId": dev_key, "modulus": modulus_b64, "exponent": exponent_b64, "testOnly": True},
        ],
        "allowedKinds": ["catalog_*.hash"],
    }, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    resource_paths = root / "resource-paths.json"
    _write_resource_paths(resource_paths, ["Scene_Login", "Scene_Main", "Code", "UI_Common"])

    platform = "StandaloneWindows64"
    product_a = "selftest-product-a"
    product_b = "selftest-product-b"
    release_a = _write_fixture_product(root, product_a, platform, modulus_b64=modulus_b64,
                                       exponent_b64=exponent_b64, key_id=dev_key)
    release_b = _write_fixture_product(root, product_b, platform, modulus_b64=modulus_b64,
                                       exponent_b64=exponent_b64, key_id=dev_key,
                                       resource_group="Scene_Main")

    code, ctx = _run_internal(_sign_argv(release_a, product_a, platform, config, key_path, 1,
                                         "local-test", resource_paths))
    test.check("有效签名 product A（seq 1）", code == 0, _first_error(ctx))
    index_a = release_a / "content_index_1.json"
    sig_a = release_a / "content_index_1.json.sig"
    test.check("有效签名写出 index/.sig/release.json/台账",
               index_a.is_file() and sig_a.is_file() and (release_a / POINTER).is_file() and
               (release_a / LEDGER).is_file() and sig_a.stat().st_size == RSA_SIGNATURE_BYTES,
               f"index={index_a.is_file()} sig={sig_a.is_file()} pointer={(release_a / POINTER).is_file()} ledger={(release_a / LEDGER).is_file()}")
    index_a_bytes = index_a.read_bytes() if index_a.is_file() else b""
    index_a_sha = _sha256_hex(index_a_bytes)
    pointer_a = json.loads((release_a / POINTER).read_text(encoding="utf-8")) if (release_a / POINTER).is_file() else {}
    test.check("指针只引用不可变索引/签名文件名",
               pointer_a.get("index") == "content_index_1.json" and
               pointer_a.get("signature") == "content_index_1.json.sig",
               str(pointer_a))
    ledger_lines = (release_a / LEDGER).read_text(encoding="utf-8").splitlines() if (release_a / LEDGER).is_file() else []
    ledger_a = json.loads(ledger_lines[-1]) if ledger_lines else {}
    test.check("台账字段齐全且不含私钥",
               ledger_a.get("product") == product_a and ledger_a.get("platform") == platform and
               ledger_a.get("baseline") == "0.1.0" and ledger_a.get("generation") == 1 and
               ledger_a.get("sequence") == 1 and ledger_a.get("keyId") == dev_key and
               ledger_a.get("indexSha") == index_a_sha and ledger_a.get("catalogSha") and
               ledger_a.get("buildCommit") == "selftest" and ledger_a.get("packageSha") and
               ledger_a.get("signerVersion") == SIGNER_VERSION and ledger_a.get("publicKeySha"),
               str(ledger_a))

    code, ctx = _run_internal(_audit_argv(release_a, product_a, platform, config, "local-test", resource_paths))
    test.check("audit 有效发布根通过", code == 0, _first_error(ctx))
    test.check("audit 报告填充 buildCommit/packageSha/pointer",
               ctx.report.get("buildCommit") == "selftest" and bool(ctx.report.get("packageSha256")) and
               ctx.report.get("pointer") == POINTER,
               str({key: ctx.report.get(key) for key in ("buildCommit", "packageSha256", "pointer")}))
    code, ctx = _run_internal(_audit_argv(release_a, product_a, platform, config, "release", resource_paths))
    test.check("audit 显式 --mode 与构建清单不符被拒绝",
               code != 0 and _has_rule(ctx, "SIGN-MODE"), _first_error(ctx))
    code, ctx = _run_internal(_sign_argv(release_a, product_a, platform, config, key_path, 1,
                                         "local-test", resource_paths))
    test.check("同序号同 payload 幂等重签", code == 0 and _sha256_hex(index_a.read_bytes()) == index_a_sha,
               _first_error(ctx))

    # 篡改索引 / 签名 / 文件
    def tampered_index(case: str) -> None:
        target = _clone_release(release_a, root / "tamper" / case, product_a, platform)
        before = json.loads((target / BUILD_MANIFEST).read_text(encoding="utf-8"))
        before["releasePath"] = str(target)
        (target / BUILD_MANIFEST).write_text(json.dumps(before, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        path = target / "content_index_1.json"
        # 改 sequence 的数字（仍是合法 JSON），只有验签能拦 payload 改动。
        before_bytes = path.read_bytes()
        after_bytes = before_bytes.replace(b'"sequence":1', b'"sequence":2', 1)
        if after_bytes == before_bytes:
            raise RuntimeError("篡改夹具没找到 sequence 字段")
        path.write_bytes(after_bytes)
        code, ctx = _run_internal(_audit_argv(target, product_a, platform, config, "local-test", resource_paths))
        test.check(f"篡改索引 1 字节被拒绝（{case}）", code != 0 and _has_rule(ctx, "SIGN-SIGNATURE"),
                   _first_error(ctx))

    def tampered_signature(case: str) -> None:
        target = _clone_release(release_a, root / "tamper" / case, product_a, platform)
        before = json.loads((target / BUILD_MANIFEST).read_text(encoding="utf-8"))
        before["releasePath"] = str(target)
        (target / BUILD_MANIFEST).write_text(json.dumps(before, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        path = target / "content_index_1.json.sig"
        data = bytearray(path.read_bytes())
        data[0] ^= 0x01
        path.write_bytes(bytes(data))
        code, ctx = _run_internal(_audit_argv(target, product_a, platform, config, "local-test", resource_paths))
        test.check(f"篡改签名 1 字节被拒绝（{case}）", code != 0 and _has_rule(ctx, "SIGN-SIGNATURE"),
                   _first_error(ctx))

    def tampered_content(case: str) -> None:
        target = _clone_release(release_a, root / "tamper" / case, product_a, platform)
        before = json.loads((target / BUILD_MANIFEST).read_text(encoding="utf-8"))
        before["releasePath"] = str(target)
        (target / BUILD_MANIFEST).write_text(json.dumps(before, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        bundle = next(target.glob("scene_login_scenes_all_*.bundle"))
        data = bytearray(bundle.read_bytes())
        data[0] ^= 0x01
        bundle.write_bytes(bytes(data))
        code, ctx = _run_internal(_audit_argv(target, product_a, platform, config, "local-test", resource_paths))
        test.check(f"篡改发布文件 1 字节被拒绝（{case}）", code != 0 and _has_rule(ctx, "SIGN-OUTPUT"),
                   _first_error(ctx))

    def extra_file(case: str, name: str, rule: str) -> None:
        target = _clone_release(release_a, root / "tamper" / case, product_a, platform)
        before = json.loads((target / BUILD_MANIFEST).read_text(encoding="utf-8"))
        before["releasePath"] = str(target)
        (target / BUILD_MANIFEST).write_text(json.dumps(before, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        (target / name).write_bytes(b"extra\n")
        code, ctx = _run_internal(_audit_argv(target, product_a, platform, config, "local-test", resource_paths))
        test.check(f"多余文件/未签名旁路被拒绝（{case}）", code != 0 and _has_rule(ctx, rule),
                   _first_error(ctx))

    tampered_index("index")
    tampered_signature("signature")
    tampered_content("content")
    extra_file("extra", "extra.bundle", "SIGN-OUTPUT")
    extra_file("private-pem", "private.pem", "SIGN-PRIVATE")
    extra_file("pdb", "JunoFramework.pdb", "SIGN-PRIVATE")
    extra_file("unknown", "bypass.txt", "SIGN-OUTPUT")

    # 缺文件 / 缺指针 / 缺签名 / 截断 / 超长指针
    def missing_case(case: str, name: str, rule: str) -> None:
        target = _clone_release(release_a, root / "tamper" / case, product_a, platform)
        before = json.loads((target / BUILD_MANIFEST).read_text(encoding="utf-8"))
        before["releasePath"] = str(target)
        (target / BUILD_MANIFEST).write_text(json.dumps(before, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        (target / name).unlink()
        code, ctx = _run_internal(_audit_argv(target, product_a, platform, config, "local-test", resource_paths))
        test.check(f"缺 {name} 被拒绝（{case}）", code != 0 and _has_rule(ctx, rule), _first_error(ctx))

    missing_case("missing-content", next(release_a.glob("scene_login_scenes_all_*.bundle")).name, "SIGN-OUTPUT")
    missing_case("missing-index", "content_index_1.json", "SIGN-OUTPUT")
    missing_case("missing-signature", "content_index_1.json.sig", "SIGN-OUTPUT")
    missing_case("missing-pointer", POINTER, "SIGN-POINTER")

    def truncated_index() -> None:
        target = _clone_release(release_a, root / "tamper" / "truncated-index", product_a, platform)
        before = json.loads((target / BUILD_MANIFEST).read_text(encoding="utf-8"))
        before["releasePath"] = str(target)
        (target / BUILD_MANIFEST).write_text(json.dumps(before, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        (target / "content_index_1.json").write_bytes(b"{")
        code, ctx = _run_internal(_audit_argv(target, product_a, platform, config, "local-test", resource_paths))
        test.check("截断索引被拒绝", code != 0 and _has_rule(ctx, "SIGN-INDEX"), _first_error(ctx))

    truncated_index()

    def oversized_pointer() -> None:
        target = _clone_release(release_a, root / "tamper" / "oversized-pointer", product_a, platform)
        before = json.loads((target / BUILD_MANIFEST).read_text(encoding="utf-8"))
        before["releasePath"] = str(target)
        (target / BUILD_MANIFEST).write_text(json.dumps(before, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        (target / POINTER).write_bytes(b"{" + b" " * MAX_POINTER_BYTES + b"}")
        code, ctx = _run_internal(_audit_argv(target, product_a, platform, config, "local-test", resource_paths))
        test.check("超长指针被拒绝", code != 0 and _has_rule(ctx, "SIGN-POINTER"), _first_error(ctx))

    oversized_pointer()

    # 资源路径清单：缺清单 / 组不匹配 / 跳过
    def resource_paths_case(case: str, path: Path, *, skip: bool, expect_ok: bool) -> None:
        target = _clone_release(release_a, root / "tamper" / case, product_a, platform)
        before = json.loads((target / BUILD_MANIFEST).read_text(encoding="utf-8"))
        before["releasePath"] = str(target)
        (target / BUILD_MANIFEST).write_text(json.dumps(before, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        code, ctx = _run_internal(_audit_argv(target, product_a, platform, config, "local-test", path,
                                              skip_resource_paths=skip))
        test.check(f"资源路径清单 {case}", (code == 0) == expect_ok and (expect_ok or _has_rule(ctx, "SIGN-RESOURCE-PATHS")),
                   _first_error(ctx))

    resource_paths_case("缺资源路径清单失败", root / "missing-resource-paths.json", skip=False, expect_ok=False)
    resource_paths_case("夹具跳过资源路径清单", root / "missing-resource-paths.json", skip=True, expect_ok=True)
    stale_paths = root / "stale-resource-paths.json"
    _write_resource_paths(stale_paths, ["Scene_Main"])
    resource_paths_case("资源路径清单组不匹配失败", stale_paths, skip=False, expect_ok=False)

    # 缺生产公钥 / Release 选测试键 / 模式不符
    release_build = _clone_release(release_a, root / "tamper" / "release-mode", product_a, platform)
    manifest = json.loads((release_build / BUILD_MANIFEST).read_text(encoding="utf-8"))
    manifest["releasePath"] = str(release_build)
    manifest["localTest"] = False
    (release_build / BUILD_MANIFEST).write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n",
                                                encoding="utf-8")
    code, ctx = _run_internal(_sign_argv(release_build, product_a, platform, config_no_prod, key_path, 1,
                                         "release", resource_paths))
    test.check("正式发布缺 productionKeyId 被 SIGN-KEY 拦",
               code != 0 and _has_rule(ctx, "SIGN-KEY"), _first_error(ctx))
    code, ctx = _run_internal(_sign_argv(release_build, product_a, platform, config_prod_test, key_path, 1,
                                         "release", resource_paths))
    test.check("正式发布配置指向测试键被 SIGN-CONFIG 拦",
               code != 0 and _has_rule(ctx, "SIGN-CONFIG"), _first_error(ctx))
    code, ctx = _run_internal(_sign_argv(release_a, product_a, platform, config, key_path, 2,
                                         "release", resource_paths))
    test.check("测试包按 release 模式签名被拦",
               code != 0 and _has_rule(ctx, "SIGN-MODE"), _first_error(ctx))

    # 错 key：配置里的公钥不是这把私钥
    wrong_key = keys / "rsa_wrong_key.pem"
    subprocess.run([_openssl(), "genpkey", "-algorithm", "RSA", "-pkeyopt", "rsa_keygen_bits:2048",
                    "-out", str(wrong_key)], check=True, stdin=subprocess.DEVNULL,
                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    target = _clone_release(release_a, root / "tamper" / "wrong-key", product_a, platform)
    before = json.loads((target / BUILD_MANIFEST).read_text(encoding="utf-8"))
    before["releasePath"] = str(target)
    (target / BUILD_MANIFEST).write_text(json.dumps(before, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    code, ctx = _run_internal(_sign_argv(target, product_a, platform, config, wrong_key, 2,
                                         "local-test", resource_paths))
    test.check("错 key 签名自验失败", code != 0 and _has_rule(ctx, "SIGN-SIGNATURE"), _first_error(ctx))

    # 同序号不同 payload
    target = _clone_release(release_a, root / "tamper" / "same-sequence", product_a, platform)
    before = json.loads((target / BUILD_MANIFEST).read_text(encoding="utf-8"))
    before["releasePath"] = str(target)
    (target / BUILD_MANIFEST).write_text(json.dumps(before, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    bundle = next(target.glob("scene_login_scenes_all_*.bundle"))
    bundle.write_bytes(bundle.read_bytes() + b"changed\n")
    code, ctx = _run_internal(_sign_argv(target, product_a, platform, config, key_path, 1,
                                         "local-test", resource_paths))
    test.check("同序号不同 payload 被拒绝", code != 0 and _has_rule(ctx, "SIGN-IMMUTABLE"), _first_error(ctx))

    # 序号取台账+索引最大值；台账参与不可变检查；低序号不回退指针
    seq_root = _clone_release(release_a, root / "sequence-basic", product_a, platform)
    code, ctx = _run_internal(_sign_argv(seq_root, product_a, platform, config, key_path, None,
                                         "local-test", resource_paths))
    seq_entries = _fixture_ledger(seq_root)
    seq_pointer = json.loads((seq_root / POINTER).read_text(encoding="utf-8"))
    test.check("默认序号取台账+索引最大值 +1",
               code == 0 and ctx.report.get("sequence") == 2 and
               (seq_root / "content_index_2.json").is_file() and
               seq_pointer.get("index") == "content_index_2.json" and
               [sequence for sequence, _ in seq_entries] == [1, 2],
               _first_error(ctx) or str(seq_entries))

    rebuild = _clone_release(release_a, root / "sequence-rebuild", product_a, platform)
    for name in ("content_index_1.json", "content_index_1.json.sig", POINTER):
        (rebuild / name).unlink()
    bundle = next(rebuild.glob("scene_login_scenes_all_*.bundle"))
    bundle.write_bytes(bundle.read_bytes() + b"rebuild\n")
    _rewrite_manifest_file(rebuild, bundle.name)
    code, ctx = _run_internal(_sign_argv(rebuild, product_a, platform, config, key_path, None,
                                         "local-test", resource_paths))
    rebuild_entries = _fixture_ledger(rebuild)
    test.check("重建只保留台账：默认序号从台账 max+1 继续（不重置为 1）",
               code == 0 and ctx.report.get("sequence") == 2 and
               (rebuild / POINTER).is_file() and
               sorted(sequence for sequence, _ in rebuild_entries) == [1, 2] and
               len({sha for sequence, sha in rebuild_entries if sequence == 1}) == 1,
               _first_error(ctx) or str(rebuild_entries))

    ledger_only = _clone_release(release_a, root / "sequence-ledger-only", product_a, platform)
    (ledger_only / "content_index_1.json").unlink()
    (ledger_only / "content_index_1.json.sig").unlink()
    bundle = next(ledger_only.glob("scene_login_scenes_all_*.bundle"))
    bundle.write_bytes(bundle.read_bytes() + b"ledger-only\n")
    _rewrite_manifest_file(ledger_only, bundle.name)
    ledger_before = (ledger_only / LEDGER).read_bytes()
    pointer_before = (ledger_only / POINTER).read_bytes()
    code, ctx = _run_internal(_sign_argv(ledger_only, product_a, platform, config, key_path, 1,
                                         "local-test", resource_paths))
    test.check("台账拦住同序号不同 payload（索引已删，失败不写 index/sig/ledger/pointer）",
               code != 0 and _has_rule(ctx, "SIGN-IMMUTABLE") and
               not (ledger_only / "content_index_1.json").exists() and
               not (ledger_only / "content_index_1.json.sig").exists() and
               (ledger_only / LEDGER).read_bytes() == ledger_before and
               (ledger_only / POINTER).read_bytes() == pointer_before,
               _first_error(ctx))

    pointer_before = (seq_root / POINTER).read_bytes()
    ledger_before = (seq_root / LEDGER).read_bytes()
    code, ctx = _run_internal(_sign_argv(seq_root, product_a, platform, config, key_path, 1,
                                         "local-test", resource_paths))
    test.check("低序号同 payload 幂等成功但指针不回退",
               code == 0 and (seq_root / POINTER).read_bytes() == pointer_before and
               json.loads(pointer_before.decode("utf-8")).get("index") == "content_index_2.json" and
               (seq_root / LEDGER).read_bytes() == ledger_before,
               _first_error(ctx))
    code, ctx = _run_internal(_sign_argv(seq_root, product_a, platform, config, key_path, 0,
                                         "local-test", resource_paths))
    test.check("缺口/回退序号没有相同 payload 被 SIGN-SEQUENCE 拒绝",
               code != 0 and _has_rule(ctx, "SIGN-SEQUENCE") and
               (seq_root / POINTER).read_bytes() == pointer_before and
               not (seq_root / "content_index_0.json").exists(),
               _first_error(ctx))

    bundle = next(seq_root.glob("scene_login_scenes_all_*.bundle"))
    bundle.write_bytes(bundle.read_bytes() + b"m02\n")
    _rewrite_manifest_file(seq_root, bundle.name)
    index1_before = (seq_root / "content_index_1.json").read_bytes()
    sig1_before = (seq_root / "content_index_1.json.sig").read_bytes()
    pointer_before = (seq_root / POINTER).read_bytes()
    ledger_before = (seq_root / LEDGER).read_bytes()
    code, ctx = _run_internal(_sign_argv(seq_root, product_a, platform, config, key_path, 1,
                                         "local-test", resource_paths))
    test.check("seq1→seq2 后显式 --sequence 1 不同 payload 非零且 pointer/台账/index 不变",
               code != 0 and _has_rule(ctx, "SIGN-IMMUTABLE") and
               (seq_root / "content_index_1.json").read_bytes() == index1_before and
               (seq_root / "content_index_1.json.sig").read_bytes() == sig1_before and
               (seq_root / POINTER).read_bytes() == pointer_before and
               (seq_root / LEDGER).read_bytes() == ledger_before,
               _first_error(ctx))

    ledger_audit = _clone_release(release_a, root / "sequence-ledger-audit", product_a, platform)
    with (ledger_audit / LEDGER).open("a", encoding="utf-8", newline="\n") as handle:
        handle.write(json.dumps({"schemaVersion": 1, "product": product_a, "platform": platform,
                                 "sequence": 1, "indexSha": "0" * 64},
                                separators=(",", ":")) + "\n")
    code, ctx = _run_internal(_audit_argv(ledger_audit, product_a, platform, config, "local-test", resource_paths))
    test.check("audit 拒绝台账同序号不同 indexSha", code != 0 and _has_rule(ctx, "SIGN-LEDGER"), _first_error(ctx))

    # 两个产品同平台隔离
    code_b, ctx_b = _run_internal(_sign_argv(release_b, product_b, platform, config, key_path, 1,
                                             "local-test", resource_paths))
    test.check("有效签名 product B（同平台、独立发布根）", code_b == 0, _first_error(ctx_b))
    index_b = release_b / "content_index_1.json"
    test.check("两个产品不共享 index/release.json",
               index_b.is_file() and _sha256_hex(index_b.read_bytes()) != index_a_sha and
               json.loads((release_b / POINTER).read_text(encoding="utf-8")).get("product") == product_b,
               "index 相同或指针 product 不符")
    code, ctx = _run_internal(_audit_argv(release_b, product_b, platform, config, "local-test", resource_paths))
    test.check("product B 审计通过且不引用 product A 的文件", code == 0, _first_error(ctx))

    # 轮换：旧根签新钥 → 新钥签索引 → 旧钥内容/旧轮换/降级拒绝；E+1 由 currentKeyId 签。
    rot = _clone_release(release_a, root / "rotation", product_a, platform)
    key2 = rotation_keys[0]["path"]
    key3 = rotation_keys[1]["path"]
    dev2 = rotation_keys[0]["keyId"]
    dev3 = rotation_keys[1]["keyId"]
    code, ctx = _run_internal(_rotate_argv(rot, product_a, platform, config, key2, dev2, "local-test", 1))
    test.check("首次轮换必须由内置 key 签（用新钥签被拒绝）",
               code != 0 and _has_rule(ctx, "SIGN-SIGNATURE"), _first_error(ctx))
    code, ctx = _run_internal(_rotate_argv(rot, product_a, platform, config, key_path, dev2, "local-test", 1))
    rotation1 = rot / "key_rotation_1.json"
    test.check("旧根签 key_rotation_1.json + .sig（新公钥）",
               code == 0 and rotation1.is_file() and (rot / "key_rotation_1.json.sig").is_file()
               and (rot / "key_rotation_1.json.sig").stat().st_size == RSA_SIGNATURE_BYTES,
               _first_error(ctx))
    rotation1_obj = json.loads(rotation1.read_text(encoding="utf-8")) if rotation1.is_file() else {}
    test.check("轮换对象字段/signedByKeyId 符合轮换契约",
               rotation1_obj.get("schemaVersion") == 1 and rotation1_obj.get("epoch") == 1
               and rotation1_obj.get("newKeyId") == dev2 and rotation1_obj.get("signedByKeyId") == dev_key
               and rotation1_obj.get("newModulus") and rotation1_obj.get("newExponent"),
               str(rotation1_obj))

    code, ctx = _run_internal(_sign_argv(rot, product_a, platform, config, key2, 2, "local-test", resource_paths,
                                         "key_rotation_1.json"))
    index2 = rot / "content_index_2.json"
    payload2 = json.loads(index2.read_text(encoding="utf-8")) if index2.is_file() else {}
    pointer2 = json.loads((rot / POINTER).read_text(encoding="utf-8")) if (rot / POINTER).is_file() else {}
    test.check("新钥签 seq2 索引 + 指针带 rotation",
               code == 0 and payload2.get("keyId") == dev2 and pointer2.get("rotation") == "key_rotation_1.json"
               and (index2.with_name("content_index_2.json.sig")).is_file(),
               _first_error(ctx))
    ledger2_lines = [json.loads(line) for line in (rot / LEDGER).read_text(encoding="utf-8").splitlines() if line.strip()]
    test.check("台账记录 keyId/epoch/rotationSha",
               ledger2_lines and ledger2_lines[-1].get("keyId") == dev2
               and ledger2_lines[-1].get("rotationEpoch") == 1
               and ledger2_lines[-1].get("rotationSha") == _sha256_hex(rotation1.read_bytes())
               and ledger2_lines[-1].get("rotationSignedByKeyId") == dev_key,
               str(ledger2_lines[-1] if ledger2_lines else {}))
    code, ctx = _run_internal(_audit_argv(rot, product_a, platform, config, "local-test", resource_paths))
    test.check("轮换后 audit 通过（链 + 台账）",
               code == 0 and ctx.report.get("rotationEpoch") == 1 and ctx.report.get("keyId") == dev2,
               _first_error(ctx))

    # 旧钥签的高序号内容被拒绝（索引必须由 currentKeyId 签）。
    bad_old = _clone_release(rot, root / "rotation" / "old-key-content", product_a, platform)
    old_index_path = bad_old / "content_index_3.json"
    old_payload = json.loads((bad_old / "content_index_2.json").read_text(encoding="utf-8"))
    old_payload["sequence"] = 3
    old_raw = serialize_index(old_payload)
    old_index_path.write_bytes(old_raw)
    (bad_old / "content_index_3.json.sig").write_bytes(_sign_bytes(key_path, old_raw, None))
    (bad_old / POINTER).write_text(json.dumps({
        "schemaVersion": 1, "product": product_a, "platform": platform,
        "index": "content_index_3.json", "signature": "content_index_3.json.sig",
        "rotation": "key_rotation_1.json",
    }, separators=(",", ":")) + "\n", encoding="utf-8")
    code, ctx = _run_internal(_audit_argv(bad_old, product_a, platform, config, "local-test", resource_paths))
    test.check("旧钥签内容在轮换后被拒绝", code != 0 and _has_rule(ctx, "SIGN-SIGNATURE"), _first_error(ctx))
    code, ctx = _run_internal(_sign_argv(rot, product_a, platform, config, key_path, 3, "local-test", resource_paths,
                                         "key_rotation_1.json"))
    test.check("旧私钥不能签轮换后的新索引", code != 0 and _has_rule(ctx, "SIGN-SIGNATURE"), _first_error(ctx))

    # 旧钥签 E+1 轮换被拒绝；currentKeyId 签 E+1 接受。
    code, ctx = _run_internal(_rotate_argv(rot, product_a, platform, config, key_path, dev3, "local-test", 2))
    test.check("旧钥签 E+1 轮换被拒绝", code != 0 and _has_rule(ctx, "SIGN-SIGNATURE"), _first_error(ctx))
    code, ctx = _run_internal(_rotate_argv(rot, product_a, platform, config, key2, dev3, "local-test", 2))
    rotation2 = rot / "key_rotation_2.json"
    test.check("currentKeyId 签 E+1 轮换接受",
               code == 0 and rotation2.is_file()
               and json.loads(rotation2.read_text(encoding="utf-8")).get("signedByKeyId") == dev2,
               _first_error(ctx))
    code, ctx = _run_internal(_sign_argv(rot, product_a, platform, config, key3, 3, "local-test", resource_paths,
                                         "key_rotation_2.json"))
    test.check("新钥（epoch 2）签 seq3 索引", code == 0, _first_error(ctx))
    code, ctx = _run_internal(_audit_argv(rot, product_a, platform, config, "local-test", resource_paths))
    test.check("E+1 后 audit 通过（链 2 代，keyId 是 dev3）",
               code == 0 and ctx.report.get("rotationEpoch") == 2 and ctx.report.get("keyId") == dev3,
               _first_error(ctx))

    # epoch 降级 / 重放 / 坏轮换 / 台账不可追溯
    code, ctx = _run_internal(_sign_argv(rot, product_a, platform, config, key2, 4, "local-test", resource_paths,
                                         "key_rotation_1.json"))
    test.check("指针已到 epoch 2 时用 epoch 1 签新索引被拒绝",
               code != 0 and _has_rule(ctx, "SIGN-ROTATION"), _first_error(ctx))
    code, ctx = _run_internal(_sign_argv(rot, product_a, platform, config, key3, 4, "local-test", resource_paths,
                                         None))
    test.check("发布根有轮换对象时 sign 不带 --rotation 被拒绝",
               code != 0 and _has_rule(ctx, "SIGN-ROTATION"), _first_error(ctx))

    def rotation_tamper(case: str, mutate, rule: str = "SIGN-ROTATION") -> None:
        target = _clone_release(rot, root / "rotation" / case, product_a, platform)
        mutate(target)
        code, ctx = _run_internal(_audit_argv(target, product_a, platform, config, "local-test", resource_paths))
        test.check(f"坏轮换/降级被拒绝（{case}）", code != 0 and _has_rule(ctx, rule), _first_error(ctx))

    def flip(path: Path) -> None:
        data = bytearray(path.read_bytes())
        data[len(data) // 2] ^= 0xFF
        path.write_bytes(bytes(data))

    rotation_tamper("rotation-tamper", lambda target: flip(target / "key_rotation_1.json"))
    rotation_tamper("rotation-missing-sig", lambda target: (target / "key_rotation_1.json.sig").unlink())

    def epoch_mismatch(target: Path) -> None:
        value = json.loads((target / "key_rotation_2.json").read_text(encoding="utf-8"))
        value["epoch"] = 1
        raw = (json.dumps(value, ensure_ascii=False, separators=(",", ":")) + "\n").encode("utf-8")
        (target / "key_rotation_2.json").write_bytes(raw)
        (target / "key_rotation_2.json.sig").write_bytes(_sign_bytes(key2, raw, None))

    rotation_tamper("rotation-epoch-mismatch", epoch_mismatch)

    def remove_ledger(target: Path) -> None:
        (target / LEDGER).unlink()

    rotation_tamper("ledger-missing", remove_ledger, "SIGN-LEDGER")

    def alter_ledger(target: Path) -> None:
        lines = (target / LEDGER).read_text(encoding="utf-8").splitlines()
        last = json.loads(lines[-1])
        last["keyId"] = dev_key
        lines[-1] = json.dumps(last, separators=(",", ":"))
        (target / LEDGER).write_text("\n".join(lines) + "\n", encoding="utf-8")

    rotation_tamper("ledger-key-mismatch", alter_ledger, "SIGN-LEDGER")

    # 已签名索引的负例：排序/重复/路径/other/top 不一致（用同一私钥签，证明是解析规则拦）
    def signed_invalid_index(case: str, mutate) -> None:
        target = _clone_release(release_a, root / "tamper" / case, product_a, platform)
        before = json.loads((target / BUILD_MANIFEST).read_text(encoding="utf-8"))
        before["releasePath"] = str(target)
        (target / BUILD_MANIFEST).write_text(json.dumps(before, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        payload = json.loads((target / "content_index_1.json").read_text(encoding="utf-8"))
        mutate(payload)
        raw = serialize_index(payload)
        (target / "content_index_1.json").write_bytes(raw)
        (target / "content_index_1.json.sig").write_bytes(_sign_bytes(key_path, raw, None))
        pointer = json.loads((target / POINTER).read_text(encoding="utf-8"))
        (target / POINTER).write_text(json.dumps(pointer, separators=(",", ":")) + "\n", encoding="utf-8")
        code, ctx = _run_internal(_audit_argv(target, product_a, platform, config, "local-test", resource_paths))
        test.check(f"已签名非法索引被拒绝（{case}）", code != 0 and _has_rule(ctx, "SIGN-INDEX"), _first_error(ctx))

    signed_invalid_index("unsorted", lambda p: p["files"].reverse())
    signed_invalid_index("duplicate", lambda p: p["files"].append(dict(p["files"][0])))
    signed_invalid_index("path-traversal", lambda p: p["files"][0].__setitem__("file", "../escape.bundle"))
    signed_invalid_index("other-kind", lambda p: p["files"][0].__setitem__("kind", "other"))
    signed_invalid_index("catalog-mismatch", lambda p: p["catalog"].__setitem__("sha256", "0" * 64))


def _first_error(ctx: Ctx) -> str:
    if not ctx.report["errors"]:
        return ""
    error = ctx.report["errors"][0]
    return f"{error['rule']}: {error['message']}"


def _has_rule(ctx: Ctx, rule: str) -> bool:
    return any(error["rule"] == rule for error in ctx.report["errors"])


# ---------------------------------------------------------------------------
# 入口
# ---------------------------------------------------------------------------

def _parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="JunoFramework 内容签名 CLI（只写发布根；私钥不进日志）")
    sub = parser.add_subparsers(dest="command", required=True)

    def common(p, *, signing: bool, sequence: bool = True) -> None:
        p.add_argument("--product", required=True, help="产品 id（JunoFrameworkModules.json 的 products[].id）")
        p.add_argument("--platform", required=True, help="BuildTarget 名，如 StandaloneWindows64/Android/WebGL")
        p.add_argument("--release-dir", help="发布根（默认 ServerData/Release/<product>/<platform>/）")
        p.add_argument("--config", help="公钥配置（默认 ProjectSettings/JunoFrameworkContentSigning.json）")
        p.add_argument("--resource-paths", help="JunoFrameworkResourcePaths.json（默认 ProjectSettings/...）")
        p.add_argument("--skip-resource-paths", action="store_true",
                       help="跳过资源路径清单交叉检查（只允许夹具；正式发布不要用）")
        p.add_argument("--mode", choices=("local-test", "release"), help="发布类型（默认按构建清单 localTest）")
        p.add_argument("--report", help="JSON 报告输出路径（stdout 也会打印）")
        if signing:
            p.add_argument("--key", help="私钥 PEM 路径（或环境变量 JUNOFRAMEWORK_CONTENT_SIGNING_KEY）")
            p.add_argument("--key-passphrase-env", help="私钥口令所在环境变量名（口令不打印/入库）")
        if sequence:
            p.add_argument("--sequence", type=int, help="发布序号（默认已有最大序号 + 1）")

    sign = sub.add_parser("sign", help="生成索引/签名/指针/台账并自验（可用 --rotation 用轮换后的新钥签）")
    common(sign, signing=True)
    sign.add_argument("--rotation", help="轮换对象文件名 key_rotation_<epoch>.json；有新内容必须用它，索引由该链末端新钥签")
    audit = sub.add_parser("audit", help="只读发布审计（验签/轮换链/漏签/多余/私钥/PDB/资源路径清单/台账）")
    common(audit, signing=False)
    rotate = sub.add_parser("rotate", help="生成旧根/当前 key 签名的 key_rotation_<epoch>.json + .sig（不切指针）")
    common(rotate, signing=True, sequence=False)
    rotate.add_argument("--new-key-id", required=True, help="新公钥的 keyId（必须已在公钥配置 keys[] 里）")
    rotate.add_argument("--epoch", type=int, help="轮换代际（默认现有最大 epoch + 1；必须逐代创建）")
    selftest = sub.add_parser("selftest", help="自包含夹具正反例（不碰真实发布根）")
    selftest.add_argument("--fixtures-dir", help="夹具目录（必须不存在或为空；默认临时目录）")
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = _parser()
    args = parser.parse_args(argv)
    if args.command == "selftest":
        return run_selftest(args)
    ctx = Ctx(args.command, args.report)
    code = 1
    try:
        if args.command == "sign":
            code = run_sign(args, ctx)
        elif args.command == "rotate":
            code = run_rotate(args, ctx)
        else:
            code = run_audit(args, ctx)
    except InputError as exc:
        ctx.fail(exc.rule, exc.message)
    except Exception as exc:  # 未预期错误也要 JSON 报告 + 非零退出
        ctx.fail("SIGN-INTERNAL", f"未预期错误：{exc}")
    finish_code = ctx.finish()
    return 0 if code == 0 and finish_code == 0 else 1


if __name__ == "__main__":
    sys.exit(main())

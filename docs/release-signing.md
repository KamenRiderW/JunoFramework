# 发布签名

这份文档说明正式发布内容时怎样生成密钥、登记公钥、签名与审计。内容签名是发布步骤，不是 Unity 构建步骤：Unity 构建出发布根里的内容和构建清单之后，由 `client/Tools/content_sign.py` 读取最终字节生成签名索引、分离签名、指针与台账；客户端在装载远程内容前先用内置公钥验签，再解析目录、清单与装载资源。整体位置见 [architecture.md](architecture.md) 第 3 节，相关取舍见 [asset-groups-distribution-hot-update.md](decisions/asset-groups-distribution-hot-update.md)，菜单操作见 [manual.md](manual.md) 第 6.4 节。

为什么要单独做内容签名？远程资源包、目录、版本要求文件与补丁清单在 CDN 上可能被缓存、替换或在传输中损坏；客户端需要能确认这些文件来自被信任的发布者、并且没有被改动过，才能安全地把它们装载进游戏。签名链路把“内容是什么”与“发布者是谁”绑定在一起：索引列出发布根里每个文件的摘要与长度，索引本身由私钥签名，客户端内置对应公钥，验签通过后才解析目录与装载资源。它不负责加密内容、不隐藏资源结构、也不阻止别人修改客户端代码；如果要防止客户端被修改，需要依赖平台或商店的签名与更完整的方案。理解这条边界很重要：签名保护的是远程内容的来源与完整性，而不是把客户端变成不可破解的黑盒。

从操作顺序上看，发布通常分成三段：第一段由 Unity 构建出发布根（包括远程内容、目录、版本要求文件或补丁清单）与构建清单；第二段在发布端用 `content_sign.py sign` 对最终字节签名并写索引、签名、台账与指针，再用 `audit` 做只读复核；第三段把发布根里的公开内容按正确顺序上传到 CDN，并保留本机台账与构建清单用于核对。这三段里任何一段失败都不应该继续下一步：构建后改了任何一个字节都要重新签名，签名或审计失败时先修原因再上传，上传顺序错误可能导致客户端读到半套新旧混合的内容。把发布拆成这三段，也方便在多次发布时追踪序号、轮换与回滚。

## 1. 环境与工具

- `client/Tools/content_sign.py` 只用 Python 3 标准库；签名计算调用系统的 `openssl` 命令行。运行签名命令前确认 `openssl version` 可用，且 `openssl` 在 PATH 中。签名算法固定为 RSA-2048 + SHA-256 + PKCS#1 v1.5。
- 私钥文件由签名者自己保管，不进入仓库，也不进入发布根、报告或日志。仓库里只放公钥配置 `client/ProjectSettings/JunoFrameworkContentSigning.json`。
- 私钥通过 `--key <私钥 PEM 路径>` 或环境变量 `JUNOFRAMEWORK_CONTENT_SIGNING_KEY` 传入；带口令的私钥用 `--key-passphrase-env <环境变量名>` 传入口令所在的环境变量名，避免口令出现在命令行和报告里。
- 运行目录建议在 `client/` 下，下面示例里的 `Tools/content_sign.py` 与相对路径都按这个基准书写。

签名前还要明确发布根里到底包含哪些内容。一次完整发布通常由构建生成内容目录、资源包、版本要求文件与构建清单；如果是热更补丁发布，还要先生成并合并补丁清单与对应的补丁包，再重新签名与审计。发布根里的文件变化了，索引与签名就必须重新生成；不要只替换某个资源包而沿用旧索引，否则客户端验签时会发现文件摘要或大小与索引不一致并拒绝装载。签名工具只写发布根里的索引、签名、指针与台账，不会修改 Unity 构建产物，也不负责把内容上传到 CDN；这些边界清楚了，发布失败时才知道该回头查构建、查签名还是查上传环节。

## 2. 公钥配置与 `productionKeyId`

公钥配置把“客户端信任哪些公钥”冻结在构建产物里，所以修改公钥配置后必须重新构建内容与发布根，客户端只会信任它构建时内置的公钥集合。开发、测试与正式发布使用不同的密钥身份，既能避免测试键被误用到正式内容，也方便在测试环境自由轮换与演练；一旦正式发布，更换密钥需要走轮换流程而不是直接替换配置里的公钥，因为已经安装在用户设备上的客户端只认旧公钥与由旧公钥签发的轮换对象。理解这一点后，就能明白为什么 `productionKeyId` 为空时正式构建会被拦下：工具宁可让发布停下来，也不愿意让正式包内置一个测试公钥或没有生产身份的配置。

`client/ProjectSettings/JunoFrameworkContentSigning.json` 是公钥配置，字段如下：

| 字段 | 说明 |
|---|---|
| `schemaVersion` | 配置格式版本，当前为 `1` |
| `developmentKeyId` | 开发包与本地测试正式包使用的公钥 id；对应的 `keys[]` 项必须 `testOnly: true` |
| `productionKeyId` | 正式发布使用的公钥 id；对应的 `keys[]` 项必须 `testOnly: false`。仓库模板里为空，正式发布前必须填上自己的生产公钥 id |
| `keys[]` | 公钥列表，每项含 `keyId`（唯一名）、`modulus`（RSA 模数的原始大端字节的 base64，必须是 256 字节 / RSA-2048）、`exponent`（指数的原始大端字节的 base64，常见 65537 对应 `AQAB`）、`testOnly`（布尔值） |
| `allowedKinds` | 允许出现在发布根里的内容类别通配，例如 `catalog_*.hash` |

模板仓库只带测试公钥（`test-key-1`、`test-key-2`、`test-key-3`，都标 `testOnly: true`），`developmentKeyId` 为 `test-key-1`，`productionKeyId` 为空。规则：

- `--mode local-test`（本地测试正式包）使用 `developmentKeyId`，只接受 `testOnly: true` 的测试键；
- `--mode release`（正式发布）使用 `productionKeyId`，只接受 `testOnly: false` 的生产键；`productionKeyId` 为空时构建前的签名检查（`SIGN-KEY`）和签名命令都会拒绝；
- `developmentKeyId` 不能指向生产键，`productionKeyId` 不能指向测试键；打包前检查会拦下测试键/生产键混用；
- 构建产物的构建清单里记录了本次的 `localTest` 标记；签名时的 `--mode` 必须与构建清单一致，`local-test` 不能对正式清单签名。

管理公钥配置时，把“测试键”和“生产键”当成两套互不混用的身份：测试键用于本地测试正式包、自动化测试夹具和体验版本，丢失或泄露的影响局限在测试环境；生产键只用于真正的正式发布，私钥应离线或在受控的发布环境中保存，最好加密保存并限制访问人员。仓库自带的三个测试键只是让示例与自测能跑起来，不代表任何正式发布身份；当你准备正式发布时，先生成自己的生产密钥对，把公钥以 `testOnly: false` 写入配置并把 `productionKeyId` 指向它，然后在构建前检查与签名命令里确认使用的正是生产键。不要在测试环境里填生产 `productionKeyId`，也不要把生产私钥复制进仓库或提交到版本控制；密钥一旦泄露，应尽快按轮换流程换钥并停止使用旧钥签发的新内容。

### 2.1 生成一对新密钥

在 `client/` 下执行（示例把测试私钥放在 `TestOutput/content-signing/keys/`；正式私钥应放在仓库外安全位置）：

```bash
mkdir -p TestOutput/content-signing/keys

# 生成 RSA-2048 私钥（可用 -aes256 加密，口令通过 --key-passphrase-env 传入）
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 \
  -out TestOutput/content-signing/keys/test-key-1.pem
```

从私钥导出公钥配置需要的 `modulus` 与 `exponent`（只读，不打印私钥；下面的片段按 bash 写法，Windows 下可把 `python -I - <<'PY'` 到 `PY` 之间的内容保存为临时 `.py` 文件再执行 `python -I 临时文件.py`，或直接在 Git Bash 里运行）：

```bash
python -I - <<'PY'
import base64, subprocess
key = "TestOutput/content-signing/keys/test-key-1.pem"
out = subprocess.check_output(["openssl", "rsa", "-in", key, "-noout", "-modulus"], text=True, stderr=subprocess.DEVNULL)
mod = bytes.fromhex(out.strip().split("=", 1)[1])
assert len(mod) == 256, len(mod)
print("modulus:", base64.b64encode(mod).decode())
print("exponent:", base64.b64encode((65537).to_bytes(3, "big")).decode())
PY
```

把输出的两行填进公钥配置的 `keys[]` 项（示例为新测试键或生产键；生产键把 `testOnly` 设为 `false` 并把 `productionKeyId` 设为该 `keyId`）：

```json
{
  "keyId": "prod-key-1",
  "modulus": "<上一步输出的 modulus>",
  "exponent": "AQAB",
  "testOnly": false
}
```

修改公钥配置后重新构建，确认构建身份与公钥一致；签名前用 `selftest` 或 `audit` 检查配置格式。注意不要把私钥 `.pem`、`.key`、`.keystore`、`.jks`、`.p12` 提交到仓库；`.gitignore` 已忽略部分常见密钥扩展名，但仍请在提交前检查。

上面示例中的 `TestOutput/content-signing/keys/` 只是本机测试产物目录，适合放测试私钥与演练报告；真实生产私钥应放在仓库外并由发布流程单独管理，使用文件权限、磁盘加密或密钥管理服务保护。使用带口令的私钥时，把口令放在环境变量里，运行时用 `--key-passphrase-env` 指定该环境变量的名字，不要把口令直接写在命令行或脚本里。报告文件可以保留在发布记录中便于复核，但报告中不应出现私钥内容或口令；每次生成密钥后建议先用一份临时发布根做一次 `sign` 与 `audit` 演练，确认配置、工具与密钥都可用，再用于正式发布。

## 3. 签名、审计与轮换命令

`sign`、`audit`、`rotate` 都支持 `--product <产品 id>`、`--platform <平台名>`（如 `StandaloneWindows64`、`Android`、`WebGL`）、`--release-dir <发布根>`（默认 `ServerData/Release/<product>/<platform>/`）、`--config <公钥配置>`（默认 `ProjectSettings/JunoFrameworkContentSigning.json`）、`--resource-paths <资源路径清单>`（默认 `ProjectSettings/JunoFrameworkResourcePaths.json`）与 `--report <JSON 报告路径>`；`selftest` 只接受 `--fixtures-dir`。`sign` 与 `rotate` 另接受 `--key`（或环境变量 `JUNOFRAMEWORK_CONTENT_SIGNING_KEY`）、`--key-passphrase-env`、`--mode`、`--sequence` 等参数，`sign` 还接受 `--rotation`。发布根与资源路径清单在 `--product`/`--platform` 对应的位置生成；正式发布没有资源路径清单会失败，`--skip-resource-paths` 只用于夹具，正式发布不要使用。

### 3.1 生成本地测试签名与审计

以下命令与 `content_sign.py` 头部示例一致，`TestOutput/content-signing/...` 是本机测试产物目录（不进仓库、不进安装包）：

```bash
mkdir -p TestOutput/content-signing/reports

python -I Tools/content_sign.py sign --product online-windows --platform StandaloneWindows64 \
    --key TestOutput/content-signing/keys/test-key-1.pem --mode local-test \
    --report TestOutput/content-signing/reports/sign-baseline.json

python -I Tools/content_sign.py audit --product online-windows --platform StandaloneWindows64 \
    --report TestOutput/content-signing/reports/audit.json

python -I Tools/content_sign.py selftest --fixtures-dir TestOutput/content-signing/selftest
```

- `sign` 读取发布根里的构建清单与全部内容字节，生成 `content_index_<sequence>.json` 与对应的 `content_index_<sequence>.json.sig`，写入 `signing-ledger.jsonl`，最后在自验通过后写 `release.json` 指针；序号默认取“台账与现有索引文件的最大值 + 1”，同序号只允许相同 payload 的幂等重签，低序号不会回退指针。
- `audit` 只读检查发布根：验签、产品/平台/分发方式/安装基线/内容代际/最低加载器版本绑定、漏签与多余文件、私钥与 PDB 等禁止文件、资源路径清单交叉检查、台账一致性；通过返回 0，发现问题返回 1。
- `selftest` 在指定目录（必须不存在或为空；不传时用系统临时目录）跑自包含的正反例夹具，不碰真实发布根。
- 退出码：0 通过，1 签名或审计失败，2 用法错误；报告是 JSON（同时打印到标准输出并写入 `--report` 指定路径，字段包含 `keyId`、`publicKeySha256`、`indexSha256`、`sequence`、`mode` 等；不含私钥或其路径）。

实际发布时，建议每次签名与审计都保留对应的 JSON 报告，并把报告里的 `product`、`platform`、`mode`、`keyId`、`sequence`、`indexSha256` 与上传记录放在一起核对。`sign` 会把索引、签名、台账与指针一起更新；如果同一次签名中途失败，先看报告里的规则与错误信息，不要手工修改索引或台账来“修好”，因为台账、索引文件名与序号之间有互相核对的关系，手工改动会让后续审计或下一次签名拒绝继续。需要重试时，修复原因后重新运行 `sign`，让工具自己计算序号并写文件；同一个序号在内容完全相同的情况下可以幂等重签，但内容不同时必须使用新序号。

### 3.2 轮换密钥

密钥轮换用旧钥签发新公钥对象，之后的索引必须由轮换链末端的新钥签名：

```bash
# 1. 先把新公钥（testOnly 与 mode 匹配）加入公钥配置 keys[]
# 2. 用旧私钥生成 key_rotation_1.json 与 .sig（不切指针）
python -I Tools/content_sign.py rotate --product online-windows --platform StandaloneWindows64 \
    --key TestOutput/content-signing/keys/test-key-1.pem --new-key-id test-key-2 --epoch 1 \
    --mode local-test --report TestOutput/content-signing/reports/rotate-1.json

# 3. 用新私钥带着轮换对象签新索引（发布根已有轮换对象时必须显式 --rotation）
python -I Tools/content_sign.py sign --product online-windows --platform StandaloneWindows64 \
    --key TestOutput/content-signing/keys/test-key-2.pem --rotation key_rotation_1.json \
    --mode local-test --report TestOutput/content-signing/reports/sign-seq2.json
```

`rotate` 只生成轮换对象、不切指针；`sign --rotation` 需要指向验签链最后一环。`release.json` 里的轮换代际不会回退；已有轮换对象时不能用内置旧钥直接签新索引。WebGL 没有持久化的已验证缓存存储，页面重载后只能恢复安装包内置公钥能直接验证的第一代，第二代及之后的轮换在页面重载后会安全地拒绝。

### 3.3 正式发布示例

正式发布时把 `productionKeyId` 配好，使用 `--mode release` 与生产私钥（私钥放在仓库外，或通过环境变量传入）：

```bash
python -I Tools/content_sign.py sign --product online-windows --platform StandaloneWindows64 \
    --key <生产私钥路径> --mode release \
    --report TestOutput/content-signing/reports/release-sign.json

python -I Tools/content_sign.py audit --product online-windows --platform StandaloneWindows64 \
    --mode release --report TestOutput/content-signing/reports/release-audit.json
```

仓库没有内置生产私钥与真实 CDN 上传工具；正式部署所需的域名、证书、CDN 与生产发布流程由部署方按 [server-production.md](server-production.md) 的边界自行准备。

## 4. 发布根内容与上传顺序

一个已签名的发布根（默认在 `ServerData/Release/<product>/<platform>/`）通常包含：

- 内容目录（catalog）、远程资源包、版本要求文件与补丁清单；
- 签名索引 `content_index_<sequence>.json` 与分离签名 `content_index_<sequence>.json.sig`；
- 指针 `release.json`（指向当前索引、签名、可选轮换对象与元数据）；
- 本地核对文件 `release-build-manifest.json`（构建清单）与 `signing-ledger.jsonl`（签名台账）。

上传发布根到 CDN 时：先把新的资源包、目录、版本要求/补丁清单、签名索引与 `.sig` 传好，最后再替换 `release.json` 指针；`signing-ledger.jsonl` 与 `release-build-manifest.json` 是本机发布核对文件，不进安装包，也不要上传到 CDN。不要对目录与清单做长期缓存，资源包使用内容哈希命名可以长期缓存。

客户端内置公钥，启动时先验证签名索引，再按索引校验内容；索引绑定产品、平台、分发方式、安装基线、内容代际、最低加载器版本与序号，任何一项不符都会在装载前拒绝并回退到已验证的旧版本或安装包基线，不会静默接受无签名或被改动的内容。内容签名解决的是来源与完整性，不加密内容、不混淆代码，也不防反作弊；安装包本身的完整性与商店分发仍依赖操作系统或商店的签名机制。

实际发布时，上传顺序与签名顺序同样重要：先上传新的资源包、目录、版本要求文件或补丁清单，再上传新的签名索引与 `.sig`，最后才替换 `release.json` 指针。这样在切换指针之前，旧指针仍然指向旧的、完整的索引与内容；如果先替换指针，客户端可能在一段时间内读到指向尚未上传完成的新索引，验签失败后回退或报错。CDN 缓存策略也要配合：指针与目录不要长期缓存，方便尽快切换与更新；内容包名带内容哈希，可以长期缓存。如果一次发布包含多代密钥轮换，先上传轮换对象与签名，再用新钥签的索引与指针切换；不要把旧版本的索引、签名或指针与新内容混在一起上传。

## 5. 常见签名错误

下面表格按报告里的规则名归类常见问题，处理时优先看报告中第一条错误，因为后面的错误往往是配置或前置步骤失败连带产生的。规则名与含义来自 `content_sign.py` 的检查项：配置、选键、签名执行、发布根内容、不可变性与序号、轮换各有自己的规则。如果一次签名失败后又修改了发布根文件，请重新从构建或发布根准备开始，不要在原索引、签名或台账上手工打补丁；工具会按当前台账与索引自动计算序号，重新执行 `sign` 与 `audit` 就能得到一致的发布状态。若问题出现在正式发布环境，先检查环境变量、密钥路径与文件权限，再对照本地测试环境与正式环境的差异，避免把测试通过当成正式可用。

| 报告里的规则或现象 | 原因 | 处理 |
|---|---|---|
| `SIGN-CONFIG` | 公钥配置缺失、JSON 非法、字段未知、`modulus`/`exponent` 不是 256 字节 RSA-2048 合法值，或 `testOnly` 不是布尔值 | 对照第 2 节修正公钥配置；重新导出公钥并确认 base64 与字节长度正确 |
| `SIGN-KEY` | 正式发布缺 `productionKeyId`；开发/本地测试选了非测试键；正式发布选了测试键；构建清单的 `localTest` 与签名模式不符 | 按模式选对键：`local-test` 用 `developmentKeyId`（`testOnly: true`），`release` 用 `productionKeyId`（`testOnly: false`）；确认构建产物与签名模式一致 |
| `SIGN-SIGNATURE` | 找不到 `openssl`、签名命令失败，或输出不是 256 字节（不是 RSA-2048）；未提供私钥路径 | 确认 `openssl version` 可用；确认私钥是 RSA-2048 PEM；用 `--key` 或环境变量提供私钥 |
| `SIGN-OUTPUT` | 发布根缺少签名索引或 `.sig`，或签名索引没有覆盖某个文件 | 重新执行 `sign`；检查发布根是否完整；漏签文件按发布流程重新签名 |
| `SIGN-IMMUTABLE` | 同序号已存在不同字节的索引/签名/台账记录，或已有索引被改动 | 不要手工改索引；有内容变化时用新序号重新签名（默认自动取最大序号 + 1） |
| `SIGN-SEQUENCE` | 显式 `--sequence` 低于已有最大序号且不是幂等重签，或指针序号高于台账/索引 | 去掉 `--sequence` 让工具自动取下一个序号；检查指针与台账是否被手工改坏 |
| `SIGN-MODE` | `--mode` 与构建清单的 `localTest` 推导结果不一致 | 去掉 `--mode` 让工具按构建清单推导，或确认构建清单属于对的模式 |
| `SIGN-ROTATION` | 发布根已有轮换对象却没有传 `--rotation`；轮换代际不连续或低于指针当前代际；轮换对象与配置的公钥/模式不符 | 按第 3.2 节先 `rotate` 再 `sign --rotation`；保证 `newKeyId` 已在配置且 `testOnly` 与模式一致；轮换代际不能回退 |
| 缺资源路径清单导致发布失败 | `ProjectSettings/JunoFrameworkResourcePaths.json` 不存在或与发布根分组不一致 | 在编辑器执行 `JunoFramework/资源/生成稳定资源路径清单` 后重试；只有夹具才用 `--skip-resource-paths` |
| 签名工具自测失败 | 自测目录不干净（要求不存在或为空），或本机 `openssl` 不可用 | 换一个空目录作为 `--fixtures-dir`；确认 `openssl` 可用后重跑 |

## 6. 排查与复核建议

排查签名问题时，先把“配置、密钥、发布根、环境”四件事分开确认：公钥配置是否能被 `selftest` 或 `audit` 正常读取，当前模式选到的公钥是否 `testOnly` 匹配，发布根是否包含完整构建产物与构建清单，`openssl` 是否在命令行可用。报告里的规则名就是第一定位线索，例如 `SIGN-CONFIG` 指向配置问题，`SIGN-KEY` 指向选错键或缺少 `productionKeyId`，`SIGN-SIGNATURE` 指向签名执行或密钥格式问题，`SIGN-OUTPUT` 指向发布根缺文件或漏签。不要靠手工删除报告或改索引来让检查通过；每次重新签名后都应重新跑 `audit`，并确认报告的 `ok` 为 `true`、退出码为 0，再进入上传步骤。

如果本地测试签名通过但正式发布失败，优先检查三个差异：构建清单里的 `localTest` 是否为 `false`、`productionKeyId` 是否已配置为 `testOnly: false` 的公钥、签名私钥是否与这个公钥成对。反过来，如果本地测试失败，也检查是否误用了生产密钥或把测试键标成了非测试键。密钥轮换时，检查轮换对象是否由当前旧钥签发、代际是否连续、新钥是否已经在公钥配置中登记，以及签名时是否显式传了 `--rotation`。把这些检查按顺序做完，绝大多数发布签名问题都能在本地定位。

## 7. 发布前后核对清单

- [ ] 已在发布环境准备好生产密钥对，私钥在仓库外安全保存，公钥以 `testOnly: false` 写入 `JunoFrameworkContentSigning.json`，`productionKeyId` 指向它；仓库里没有新增私钥文件。
- [ ] 用于正式发布的发布根由正式配置构建，构建清单的 `localTest` 为 `false`；资源路径清单已按当前配置生成。
- [ ] 已运行 `sign --mode release`（或按构建清单推导）且退出码为 0，报告 `ok` 为 `true`；发布根里存在 `content_index_<sequence>.json`、对应 `.sig`、`release.json`、`release-build-manifest.json` 与 `signing-ledger.jsonl`。
- [ ] 已运行只读 `audit` 且退出码为 0；没有漏签、多余文件、禁止的私钥/调试符号文件或资源路径不一致。
- [ ] 上传顺序为：资源包与目录/清单/版本要求文件在前，索引与 `.sig` 其后，`release.json` 最后；`signing-ledger.jsonl` 与构建清单没有上传到 CDN。
- [ ] 发布后从干净客户端验证：验签通过、内容装载正常、版本要求与补丁清单生效；保留本次的报告、索引摘要、序号与上传记录。
- [ ] 如需轮换，已先生成并上传轮换对象与签名，再用新钥签索引并切指针；没有回退轮换代际或序号。

保持这份清单与发布报告一起归档，下一次发布时可以对照上一次的序号、密钥 id 与索引摘要，确认没有漏步或误用旧密钥；如果多人参与发布，明确谁持有生产私钥、谁负责签名与审计、谁负责上传，避免职责不清导致用测试键签名或先切指针后传文件。

## 8. 相关文档

- [manual.md](manual.md) 第 6.4 节：本地测试正式包、正式发布与内容签名菜单操作。
- [assets-and-hot-update.md](modules/assets-and-hot-update.md)：发布根、分发方式、补丁与签名验证的位置。
- [asset-groups-distribution-hot-update.md](decisions/asset-groups-distribution-hot-update.md)：签名、分组与补丁的取舍及可复现步骤。
- [server-production.md](server-production.md)：生产部署边界、CDN 与密钥管理清单。
- [platforms.md](platforms.md)：各平台支持与未验证范围。

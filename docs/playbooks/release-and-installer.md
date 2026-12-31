# 发版、打包与安装器

本文件是 `AGENTS.md` 的延伸,只在准备发布、改安装器时读。

## 前置事实

- 主仓库 `LYW206817/FTranslation` 与更新仓库 `LYW206817/FTranslation-Updates` 都有人工下载 Release。客户端固定人工入口为更新仓的 `releases/latest`。从 1.5.14 的 CDN 切换起，官网按钮和 v2 清单共用 `https://pkg.ftranslation.cn/dl/FastTranslation-<ver>-Setup.exe`。下载 URL 属于签名载荷，同版本只改 URL 也必须重签并验证两源。
- 1.5.9 及以前的历史签名保留原 OSS URL。1.5.10 起曾使用 R2，1.5.13 因部分线路连接失败改用官网同源下载。旧 `https://ftranslation.cn/dl/` 下的 1.5.13 和 1.5.14 包名在 [Caddyfile](../../deploy/Caddyfile) 中以 302 跳转到同名 CDN 对象，需保留对应对象。只用 `UpdateRelease precheck` 验证 CDN 清单。历史 `publish-r2.ps1` 用于 R2，禁止把 `r2.dev` 写入正式清单。
- `publish/` 整个目录被 gitignore:里面被引用的脚本(`poll-manifest.sh`、`poll-manifest.ps1`、`chmread.py`)与 `publish/chm6` 都只存在于本机,换机器要重新准备。

## 日常入口（Windows）

从仓库根目录运行 [release.py](../../tools/qa/release.py)。无参数只做离线预览。各端共用主开发工作区，Windows 版直接从当前 master 发布，不另建开发目录、切分支或自动创建合并提交。每次发布都要有当次的版本、变更范围、公开说明、签名和对外操作授权。

给协作者的交接示例

> 先读 AGENTS.md 和本手册，运行 `python -B tools/qa/release.py`。报出当前分支、源码版本、变更范围和阻塞项。获得本轮本地准备授权后使用默认的 Windows 自动签名。常规发布不运行安装包，不关闭、升级或卸载用户的客户端。把自动更新留给用户本人。签名身份核验失败或缺少外部授权时停在对应阶段。续跑沿用原候选、签名方式和审阅摘要。交付时列出实测结果、未验项、已写入渠道和报告路径。

| 命令 | 实际作用 |
| --- | --- |
| `plan` | 显示版本建议、本地变更分布和阻塞项。根据上一版本机验收提交与当前代码汇总范围，提供待审更新说明。不解锁私钥、不联网、不写文件。 |
| `workspace` | 从日常仓离线比较上次验收的隔离仓。默认不写入，复制时须传入明确清单和相符的摘要。 |
| `flow` | 使用本轮授权做本地准备、只读预检和审阅，停在审阅摘要处。需要本次发版指令时间。 |
| `status --version X.Y.Z` | 只读查看本机记录、阶段预算和下一步。查不到记录时不会创建候选。 |
| `rehearse` | 冷构建完整演练，真实本地测试和诊断包，临时密钥和模拟外部通道。 |
| `signer-check` | 只在需要核验正式签名身份时执行。本机解锁密钥并比对公钥指纹，不签名、不打包、不联网。 |
| `prepare` | 在 `master` 核对 Windows 发布输入，只提交指定的版本文件，执行正式测试、一次打包、摘要回填、自动签署 v2 清单和双源预检。可加 `--host` 顺接只读审阅。 |
| `review` | 只读访问 GitHub、私有 OSS、官网、Pages 和 ECS，在本地保存切换前基线和审阅摘要。首次审阅与后续续跑共用这份基线。 |
| `publish` | 唯一的生产写入入口。审核摘要和六项授权均满足后才逐步发布。终验后自动核对主开发工作区。原命令可续跑。 |
| `sync --version X.Y.Z` | 仅在本机核对或补做最近一次已终验版本的同步，不重复发布。 |
| `verify` | 只读复核已发布候选的公开结果。不会修复或补写失败的渠道。 |

### 1. 先预览

使用 Python 3.12 或更高版本、Git、Windows PowerShell、.NET 10 SDK、Inno Setup 6、GitHub CLI、OpenSSH、Chrome、Python Playwright 和 Pillow。确认当前用户已备好下文的发版凭据。大构建前核对磁盘空间。日常发版无需测试安装目录或虚拟机。

```powershell
python -B tools/qa/release.py
python -B -m unittest discover -s tools/qa -p 'test_release*.py' -v
```

第二条用于改动发布脚本后的隔离回归。Git、构建、签名和云端调用均使用合成数据。发布工具及环境未变时可以复用已有的脚本回归结果。正式候选的全仓构建、两轮测试、签名和渠道验收仍须完成。只要求预览时执行第一条即可。

版本建议和文案供审阅。优先参考有变更的客户端公告和功能、修复、性能提交，只有文件范围时只列涉及的功能。不要把未经审阅的内容直接用于发布。已有未完成的同版候选时，核对原记录后续跑。日常可用 `prepare --host` 在 Release 构建时并行检查渠道访问，签名后重新审阅实际生产基线。直接使用发布入口提供的 PowerShell 子进程环境，无需单独启动 OSS 脚本。

#### 日常多端开发共用一个工作区

直接在主项目执行 `plan`、`prepare`、`review` 和 `publish`。先审阅相对上一版的提交历史，按授权提交本端业务改动。版本命令只提交程序集版本、安装器、README 和官网首页。Git 推送会包含目标提交的全部祖先，预览中的 Windows 更新说明不能替代提交范围审核。

[Windows 发布检查](../../tools/qa/ft_release_local.py)保留浏览器扩展、移动端、Linux、管理台、独立文档和 contracts 目录内的暂存、未暂存和新文件。桌面源码、服务端、测试、共享构建配置、安装器、发版工具及随版发布的官网仍需核对。冲突或未知目录先检查，不自动清理。

#### 已有隔离发布仓的例外用法

只有单独指定时才使用这条路径。隔离仓须包含主开发分支当前提交。已落后的旧发布快照仅供核对，不能直接从旧基线准备下一版。

1. `plan` 对照本机 [终验记录](../../tools/qa/ft_release_workspace.py)和当前源码。若开发区版本较低，按终验版本建议下一版，停止使用旧公告和跨分支提交起草文案。首次准备下一版前须完成上次回同步，发布前仍需验证实际主仓和两份清单。
2. `python -B tools/qa/release.py workspace` 只读列出已有隔离仓与开发区的候选差异、摘要和公告草稿。仅考虑桌面、配套服务、安装器、测试、官网及发布工具的白名单文件。检查被排除的文件、删除、改名或混合修改，按需单独处理。不要直接把发现的所有文件都交付。
3. 已获准复用该仓并复制指定文件时，把逐文件范围保存为本机 UTF-8 文本，每行填写一个以 / 分隔的相对路径，大小写须与 Git 文件清单一致。被忽略的文件、构建输出及路径别名不能纳入，图片按原始字节核对。执行 `workspace --tree <目录名> --selection <清单>` 审核差异，确认后只给同一条命令追加 `--apply <文件审阅摘要>`。目标必须是 `.agents/qa` 下已有的独立干净 master，且 HEAD 与最近一次终验一致。只复制选中项，不提交、不切分支、不删除。发现并发改动先核对现场。复制后重新检查隔离仓的所有差异、公告和官网依赖，按授权完成源码提交和验收。
4. 从已对齐的隔离仓执行其自身的发布工具，所有阶段在子命令前添加 `--shared-project`，如 `python -B tools/qa/release.py --shared-project plan`。Git、编译和官网来自该仓，签名器、`publish`、锁和正式产物使用登记的主项目。公钥指纹须一致。正式写入前检查实际存放记录的主项目已忽略发布目录且未跟踪其中的文件。文案等命令行路径按当前目录解析，建议传绝对路径。没有授权不创建仓、不复制或提交文件。

#### 只做本地计时演练

`python -B tools/qa/release.py rehearse` 默认使用全新的独立输出。可追加 `--history 1.5.17` 读取本机该版本终验报告和原始计时。报告分别列本地实测、历史渠道估算。[耗时估算](../../tools/qa/ft_release_coordinator.py)扣除模拟通道和临时签名，加入历史版本准备、摘要回填、正式签名、一次审阅和各线上主阶段首次成功耗时。按构建和预检的起止时间只计入实际会推迟完成的等待，扣除旧流程在审阅内重复执行的访问预检。另留 35 秒用于核定文件、公告和授权。包增大时计入额外传输估算。

目标 600 秒，报告同时标明是否还留有 60 秒余量。新增依赖回读、实际网络、异常重试和人工核准耗时须以真实发布为准。正式成绩从收到请求到公网终验，包含排查和等待。后续复核不会改写首次终验成绩，历史计时须匹配原记录前缀。

`python -B tools/qa/benchmark_compression.py` 仅在需要对比压缩设置时执行。使用同一个临时公钥和同一份诊断载荷，依次比较 ultra64、max、normal 的耗时和字节数，检查原安装脚本和载荷未发生改变。不会修改安装器配置。选择压缩档位时同时核对测试与打包的结束时间差、上传变化和用户实际下载体积。

`python -B tools/qa/benchmark_release.py` 使用当前工作区和版本，不要求提交，不接触正式签名器。除常规构建依赖外，演练需 Python 的 `cryptography`。仅在明确需要演练时运行，日常发版无需重复演练。

- 默认复用 Release 构建目录，Debug 与自包含程序分别用独立目录。追加 `--isolated-build` 时，解决方案的两个配置均在全新的临时目录构建，仍使用本机 NuGet 缓存。演练期间若有代码改动，报告会列出变更路径并判定本次计时无效。
- 追加 `--serial` 可作串行对照。默认在两轮测试和打包结束后，按页面模板并行执行[官网离线回归](../../tools/qa/check-site-lessons.py)，覆盖五组页面交互与两组动效。新版页面用三个独立的无界面浏览器分担布局和片头等待，旧版仍分两组。正式准备与演练共用这一入口。

[演练脚本](../../tools/qa/benchmark_release.py)实跑 Release 构建、两轮全仓测试、自包含程序生成、Inno 诊断打包、离线 Chrome 回归和临时密钥签名验签。安装包带 `LOCAL-TEST-DO-NOT-DISTRIBUTE` 标识，清单指向 `rehearsal.invalid`。包和测试签名放在临时目录。Git 写操作、正式签名器、两仓、OSS、CDN、官网及清单切换均用隔离替身。输入文件变化会使结果失效。计时、TRX 和报告保存在 `.agents/qa/ft-bench-*/`，演练结果不能替代正式验收。

### 2. 已获本地准备授权后

先把审核过的开发改动按仓库规则合入 `master`，确认没有无关提交待推送。把本次已批准的公开版本说明放到被忽略的 `publish/release-notes.txt`，UTF-8 纯文本，最多 2000 个 UTF-16 代码单元，内容将同时出现在两仓 Release 和客户端更新说明中。以下版本号和主机是示例。续跑保留最初的 `$source`，不要在提交发生后重新取 HEAD。

```powershell
$v = '1.5.15'                        # 换成这次批准的目标版本
$source = (git rev-parse HEAD).Trim()  # 确认当前就是审过的完整基线
$work = "publish/release-$v"
$ecs = 'YOUR_ECS_ALIAS'              # 换成已验明主机密钥、支持批处理的 SSH 别名
python -B tools/qa/release.py plan --version $v
$prepare = @('prepare', '--version', $v, '--source', $source, '--notes', 'publish/release-notes.txt',
             '--assisted-by', '实际协作工具名', '--approve-local')
# 已确认本次只读审阅时在这里加 --host $ecs，让访问检查与构建并行。
python -B tools/qa/release.py @prepare
```

- `--approve-local` 包含本次版本改动、两次限定提交、正式构建打包和授权的签名步骤。人工操作可省略 `--assisted-by` 二项。提交只覆盖版本属性、安装器版本、README 和首页，再用最终包回填 README 的字节数与摘要、首页的近似大小。不会替你提交业务改动。
- `flow` 复用 `prepare` 的参数，获本轮授权后再使用。首次额外传 `--requested-at` 和带时区的真实发版指令时间，自动接续渠道预检和只读审阅。可显式指定 `--host`。默认 `last-approved` 先读只存在本机的 `publish/release-host.txt` 单行 SSH 别名，未配置才从与上次终验摘要一致的备份读取目标。只接受本机已核验的别名或用户加主机，保持 SSH 严格主机密钥检查。没有可靠的历史记录时，明确传入已核验的主机。不会自动连接其他机器。
- [本地流程](../../tools/qa/ft_release_local.py)通过四处版本检查后开始 Release 零警告构建。预检成功后 [独立调度](../../tools/qa/ft_release_build.py) Debug 全量测试和 win-x64 自包含生成。Release 测试只使用本轮通过的输出，Inno 等待构建通过。三个输出目录相互隔离。预检失败而构建成功时，只在源码、工具链、构建环境和输出摘要均相符时续用构建。环境值只在本机参与摘要计算，不写入记录。资源紧张时加 `--serial`。
- [官网发布数据](../../tools/qa/ft_release_site.py)统一渲染新旧版下载入口、包名、标题、版本和大小，支持禁用脚本。新版页面只允许更新原有下载信息。写首页和两次切换清单前分别核对源站与公网引用的脚本、样式。首页有其他变化或依赖与本地不符时停止，官网改版另行授权交付。桌面发版不上传额外网页媒体。
- Inno 成品暂存于 `$work/pending/`。缺项目、零用例、跳过或失败均阻止转入正式目录与签名。两轮全绿后核对每份 TRX 的 SHA-256 和通过数、载荷和暂存包的摘要，再将同一文件转入 `publish/dist/`。续跑沿用登记过的包，不重复打包。未确认的 Inno 执行仍需先核实。最终版本和官网离线回归通过后才允许签署清单。
- `plan` 与首次 `prepare` 都核对本机附件、临时文件和发布产物。发现已跟踪的本机文件时阻止准备。业务文件须在获准范围内另行提交，脚本不会自动暂存或删除。每轮报告登记前再次核对提交、分支和工作区。
- 同传按会话、语句和切换分成三个 xUnit 类。[测试宿主](../../tests/FastTranslation.Server.Tests/LiveTranslationTests.Host.cs)按类隔离。同组默认协议用例等待上条请求完全退出，重置模拟上游并使用新账号、设备和连接。全库账单、预算和特殊配置保留独立宿主。单测这三组时用 `--filter "FullyQualifiedName~FastTranslation.Server.Tests.LiveTranslation"`。正式发布不加筛选条件。

#### 正式更新签名

**日常发版直接使用上面的 `@prepare`。** 本机已登记签名器时，无需另传签名参数、密码或文件。首次准备在版本提交前核验签名身份。包、公开说明、测试报告和载荷通过检查后，脚本导出规范化字节，调用[独立 Windows 签名器](../../tools/qa/FTReleaseSigner.cs)，用[客户端相同的代码](../../src/FastTranslation.Core/UpdateManifest.cs)验签，再合成两份相同的 v2 清单并预检。此步骤签署客户端更新清单。Windows 安装包的 Authenticode 代码签名须另行配置。

| 情况 | 操作 |
| --- | --- |
| 需要提前检查正式身份 | 在本机项目根目录运行 `python -B tools/qa/release.py signer-check`。只做离线预览时无需执行。 |
| 受控环境需离线签名 | 从第一次准备就给 `$prepare` 加 `--manual-sign`。脚本在生成 `$work/signing.bin` 后以非零码暂停。让已批准的签名环境签署该文件，将结果写入 `$work/signature.b64` 后执行原命令。 |
| 换用已批准的外部签名器 | 从第一次准备就同时指定 `--signer` 和 `--signer-sha256`。接口为 `signer.exe sign <signing.bin> <signature.b64>`，输出 ECDSA P-256、SHA-256、RFC 3279 DER 的 Base64。 |
| 终端中断 | 沿用 `$work/state.json` 的 `source`、公开说明、协作工具名与签名方式。已有签名会重新验签。若工具已启动却没有签名文件，必须先核对中断原因，不会自动重签。 |

签名方式与程序摘要随候选锁定。程序、仓库路径或公钥不匹配就停止，不会静默更换签名器。公开前核对签名、生产基线和本次外部授权。不要把私钥、令牌、口令或解锁参数传给脚本。

### 3. 审阅候选与渠道

已使用 `prepare --host` 并生成 `review.json` 时直接核对报告。单独准备本地候选后才需要执行下列命令。

```powershell
python -B tools/qa/release.py review --version $v --host $ecs
```

ECS 须有 Python 3 和按需读写站点及 v2 文件的权限。SSH 主机密钥必须预先核准。核对 `review.json` 中的主仓原提交、更新仓原提交、目标主机和候选信息。用 `git log --oneline <原主仓提交>..HEAD` 逐项核对推送范围，检查 `before-site/` 与 `site/` 的差异。审阅摘要绑定了包、清单、站点、图片、本机 OSS 工具及切换前的基线，不能从另一版照抄。

常规流程按提交范围准备唯一的正式安装包和更新签名，审阅通过后直接执行下方发布命令。自动核对构建结果、安装包、签名和渠道即可。不要启动安装包、关闭客户端、修改卸载登记、覆盖日常安装或代点更新。发布完成后由用户自行体验自动更新。

### 4. 取得本次六项外部授权后才执行

核对终端展示的审阅摘要和安装包 SHA-256。只有主仓推送、OSS 新建对象、双仓 GitHub Release、官网静态文件、Pages v2、ECS v2 都已获准时才运行以下命令。只批准其中一部分时不要运行 `publish`。

```powershell
$review = '填入本次已审阅的完整64位摘要'
python -B tools/qa/release.py publish --version $v --review $review --approve push oss github site pages ecs
if ($LASTEXITCODE -ne 0) { throw '发布未完成，先检查最后一步与实际远端状态' }
```

主仓推送成功后，先查 OSS 同名对象和两仓标签、草稿冲突，再并行准备 OSS、主仓草稿和更新仓草稿。任何一路失败都不公开新草稿。安装包、CDN、图片及两仓附件核对通过后，重新检查本地候选、冻结入口和远端标签，再逐仓公开。官网文件和图片按每组最多四路并行回读，图片明确缺失时依次补齐。Pages 的公开地址生效并再次核对仓库、官网及旧清单后才切换 ECS。

脚本会在发布末尾自动复核。以后需要独立复核时，在该候选对应的干净提交上运行 `python -B tools/qa/release.py verify --version $v`。`$work/events.jsonl` 记录进度，[阶段计时](../../tools/qa/ft_release_timing.py)写入 `$work/timings.jsonl`。终验通过后，`$work/result.md` 和 `$work/result.json` 汇总各阶段。执行时间将重叠区间只算一次。总耗时默认从首次本地准备算到终验，包含中断、人工审阅和命令之间的等待。首次 `prepare` 可追加 `--requested-at` 并传入收到发版指令的实际时间，使用带时区的 ISO 8601 格式。这样总耗时包含准备之前的时间，续跑不重置起点。计时不参与签名、审阅摘要或续跑判断。只有本次命令成功且各渠道读回一致才报告完成。按实际结果更新 IMPL 和月志，另按授权提交。不要提交 `publish/` 或本机凭据。

**失败恢复。** 先看最后成功步骤和当前渠道状态。相同候选、相同审核摘要和证据可重复执行原命令。脚本核对远端实际内容，已成功的渠道跳过写入。Pages 等待窗口为 600 秒，超时不会继续切 ECS。两次切换前均要重验本机候选、主仓提交、官网文件和两仓 Release。两端使用同一份已审阅的清单字节。

HTTP GET 和 HEAD 遇到连接中断、超时或临时服务异常时只重试当前请求，最多两次。限流等待过长、证书、来源、长度、摘要或签名异常立即停止。发起最后一次 ECS 切换前，先保存 `cutover-intent.json`，绑定原审阅摘要、清单、主仓提交、双仓 Release ID 和验收记录。写不成就不发请求。双源确认后保存 `cutover.json`。任一记录存在时，续跑原 `publish` 只对外执行完整只读核验，成功后补齐本地报告并检查主工作区同步。回执丢失时若任一来源已回退或状态不明，停止核对，不重推、重传或自动切换。单独运行 `verify` 不会补写报告。

网络超时不代表写入失败。若签名或 Inno 已启动却没留下完整结果、旧清单改变、远端出现非预期版本、附件摘要不同、有人热修官网或 Windows 发布输入出现未核准变更，先停下核对。不要删状态文件强行重来，不覆盖同名安装包，不自动回滚已公开的渠道。已有终验记录 `result.json` 时，重复 `publish` 只复核线上状态，不会重新发布已下架或回退的版本。回退须按下文单独授权并逐个验证。

### 5. 核对主开发工作区

公网终验后，[同步步骤](../../tools/qa/ft_release_sync.py)检查主项目 `master` 已包含 `result.json` 的 `source`，即 `state.json` 的 `final`，并核对四处版本、下载链接、安装包大小和摘要。主目录直接发版时只核对，无需合并。交付时报告公网终验和主工作区核对结果。

例外使用隔离仓时，首次准备与首次推送前试算能否安全快进，终验后只允许从本机匹配的隔离仓快进。遇到分叉或文件冲突，保留全部改动并明确报告。已有终验记录时用 `python -B tools/qa/release.py status --version $v` 查看状态，处理后只需 `python -B tools/qa/release.py sync --version $v`。无需重新签名、打包或对外发布。

## 手工诊断和打包参考

正常发布由上述入口负责打包。以下命令用于理解步骤或在独立授权下排查，不能对已存在的候选重复打包。

以下为本地编译检查。应用可在没有发行信任锚的情况下正常构建。Inno 诊断包文件名和向导标有 `LOCAL-TEST-DO-NOT-DISTRIBUTE`，应输出到独立目录。

```powershell
$iscc = Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'
$local = Join-Path $PWD 'publish\local-test'
$app = Join-Path $local 'app'
dotnet publish src/FastTranslation.App/FastTranslation.App.csproj -c Release -r win-x64 --self-contained true -o $app
& $iscc /DFastTranslationLocalDiagnostic "/DAppPayloadDirectory=$app" "/O$local" installer/FastTranslation.iss
```

正式打包前，用户须从独立受信渠道确认项目命名曲线 NIST P-256 SPKI 的 DER SHA-256。经授权将该指纹记录到 `tools/qa/approved-update-key.sha256`，此文件只含一行 64 位十六进制。此时才从同一确认流程取得 Base64 SPKI 公钥并用下列命令。测试钥与正式记录必须隔离。不得用本次传入的公钥自行生成「批准」指纹。正式构建核对公钥，Inno 默认正式模式再次读取实际载荷 DLL 的正式标记、唯一公钥和字节指纹。

```powershell
dotnet publish src/FastTranslation.App/FastTranslation.App.csproj -c Release -r win-x64 --self-contained true `
  -p:FastTranslationOfficialRelease=true "-p:FastTranslationUpdateManifestPublicKey=$approvedPublicSpki" -o publish/ft-folder
& $iscc installer/FastTranslation.iss
```

`$ISCC` 用本机 Inno 6 的 per-user 版(默认 `%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe`,当前 6.7.3)。换机器先 `where ISCC` 确认,不要把用户名硬编码进脚本。本机两个 Inno 编译器都可用,默认用 per-user 版。Inno 帮助是 `ISetup.chm`,已解包到 `publish/chm6`(读脚本 `publish/chmread.py`);类定义在 `topic_scriptclasses.htm`。

## 发布一个版本(完整顺序)

一次完整发版覆盖主仓 `main`、双仓 Release、私有 OSS 的新安装包、官网及双源 v2 签名清单。默认不上传 R2、不改历史包。发布前先审阅源提交与实际官网差异。脚本从版本提交构建正式包，随后仅回填 README 摘要和官网显示大小。记录中 `build` 是载荷来源，`final` 是主仓发布目标。**只打一次包**。两仓均先建草稿，待 CDN 可下载且附件一致后再公开，最后切换官网和两份清单。各渠道分别核验，中断后只能沿用同一版本、提交与摘要。

各外部写操作须分别获授权。对最终安装包计算字节数和小写 SHA-256。如果选择使用 Authenticode，应先完成该签名再计算。v2 客户端强制验证项目 ECDSA P-256 清单签名，再校验安装包长度与 SHA-256。Windows 安全策略继续生效。浏览器手动下载可能带来源标记（MOTW）并出现未知发布者或 SmartScreen 提示。应用内下载由 HttpClient 写入本地，单独安排下载策略测试时分别记录两条路径的来源标记、提示和拦截结果。

1. 在本地准备纯 v2 草稿，根字段为 `schema`（`fasttranslation.update.v2`）、`payload`（`version/url/sha256/size/notes`）及空 `signature`。用 Core 同一规范化方法导出待签字节。仅在受控签名环境对字节作 ECDSA SHA-256 签名，返回 RFC 3279 DER 的 Base64，私钥留在签名环境。
2. 合并签名，准备逐字节相同的两份 v2 清单。预检只读取文件，覆盖真实载荷 DLL 公钥、清单签名、最终包大小和哈希、该版本获准的下载 URL 和精确清单目的地。预检通过后按已授权的渠道发布。
3. 核对唯一正式包、构建产物中的正式 SPKI 指纹与载荷清单，完成只读渠道审阅。常规发版直接进入下一步。
4. 将已核对的提交快进推送至主仓 `main`。以禁止覆盖的方式将安装包上传到私有 OSS 的 `dl/FastTranslation-<ver>-Setup.exe`，已存在时只有整包大小和 SHA-256 相同才可复用。通过 `pkg.ftranslation.cn` 验证公网 HEAD、Range、整包摘要、无来源和外站分享。核对图片引用与实际内容。两仓各用本仓已核对的提交创建 Release 草稿，上传同一包。核对 `state=uploaded`、`digest`、正式标签和两仓的 `releases/latest`。准备官网和独立受信渠道的首装包及 SPKI 指纹核验材料。
5. 备份两源和官网，官网和固定 Release 入口就绪后分别切换 Pages 和 ECS，各自实测后继续。唯一允许写入的清单目标是更新仓 `main:v2/version.json`（对应 `https://lyw206817.github.io/FTranslation-Updates/v2/version.json`）和 ECS `/var/www/fasttranslation-updates/v2/version.json`（对应 `https://ftranslation.cn/updates/v2/version.json`）。发布前回读旧主源 `https://ftranslation.cn/updates/version.json` 和旧 Pages `https://lyw206817.github.io/FTranslation-Updates/version.json`，逐源记录原始响应字节数与 SHA-256，并核对更新仓 `main:version.json` 的内容。每次生产清单写入前后（包括回退或停发）重复逐源回读，与各自的发布前基线比较。旧路径内容发生变化时，停止后续写入并记录差异。GitHub Contents 写入使用该 v2 文件的当前 blob SHA，Pages 的 600 秒仅作排查窗口。
6. 发布后逐源回读比对 v2 字节与签名，分别回读两个旧源并对照各自基线，核对更新仓根清单未变。核对官网、两仓上架资产和下载对象摘要一致，记录结果。出现问题时分别回退两源到上一可用 v2 或停止两源，紧急时按授权停止坏包的下载对象和人工资产访问并保留原字节。已缓存或安装的副本需单独处置，已升级用户通过更高版本前滚。项目密钥丢失或疑似泄露先停发，再独立核验新锚并人工桥接。旧源和既有下载对象不可用于回写回退。

```powershell
$tool = 'tools/qa/UpdateRelease/UpdateRelease.csproj'
$pin = 'tools/qa/approved-update-key.sha256'
$appDll = 'publish/ft-folder/FastTranslation.dll'
$selfHosted = 'https://ftranslation.cn/updates/v2/version.json'
$pages = 'https://lyw206817.github.io/FTranslation-Updates/v2/version.json'
dotnet run --project $tool -c Release -- payload $draft $signingBytes
dotnet run --project $tool -c Release -- attach $draft $derBase64File $signedManifest
dotnet run --project $tool -c Release -- precheck $appDll $pin $setup $signedManifest $otherCopy $selfHosted $pages
# 发布获批并切换双源后执行，只读。
dotnet run --project $tool -c Release -- check-published $signedManifest $appDll $pin
```

### 官网图片与下载回源

- 官网插图和轮播截图使用 `https://static.ftranslation.cn/assets/img/<文件名>?v=<SHA-256 前 12 位>`。图片变化时先上传并核验 OSS 对象，更新 HTML 和 CSS 中的引用，CSS 变化时同步更新首页引用的摘要。新图优先用新文件名，避免旧缓存和原页面相互影响。站点图标 `/favicon.ico`、HTML、JS、CSS 和更新清单保留在官网。
- 两个 CDN 域名通过 HTTPS 443 和 STS 访问同一个私有桶。回源角色仅需 `oss:GetObject` 读取 `assets/img/*` 和 `dl/FastTranslation-*-Setup.exe`。保持分域路径限制，校验直接匿名读桶被拒绝、官网图片可用、外站图片引用被拦截、安装包允许分享。用新版本参数验证未缓存图片的回源和完整摘要，再检查正式 URL。
- 仓库保留图片源文件。ECS 部署包排除 `site/assets/img/` 和安装包，备份保存在本地受保护目录。先核对线上差异、旧链接跳转和下载组件验证结果，再移除已备份的重复文件。变更入口配置时按[部署手册](../../deploy/README.md)核验并重载 Caddy。
- `python tools/qa/check-site-lessons.py` 使用本地图片进行离线交互回归。线上另测实际图片、轮播、词典预览及 CSP。已缓存的下载清单可能仍在使用旧地址，回退前先核对对应下载链路。

### R2 历史下载通道（仅在明确切回时使用）

使用默认区域的 [R2 S3 凭据](https://developers.cloudflare.com/r2/api/tokens/)，权限只选 **Object Read & Write**，仅限绑定 `download.ftranslation.cn` 的桶。不要使用全局 API Key、GitHub 令牌或 DNS 管理权限。首次在 Windows 本机终端运行下列配置命令，按提示输入账号 ID、桶名及两项 S3 凭据。两项凭据由当前 Windows 用户的 DPAPI 加密后存到 `%LOCALAPPDATA%\FastTranslationRelease\r2.clixml`，不写进仓库、命令行或聊天。配置只核对当前包可读，不证明有写权限，也不覆盖已有配置。更换电脑、用户或令牌失效时需重新配置。

```powershell
# 仅首次，在仓库根目录交互执行。之后不带参数运行只检查访问。
powershell.exe -NoProfile -File tools/qa/publish-r2.ps1 -Action Configure
```

如明确恢复 R2，使用上文同一批安装包、载荷 DLL 和已签名的两份清单，先构建核验工具。脚本要求系统 curl 支持 AWS SigV4 及响应头输出。只有显式选择 `Upload` 会新建对象，使用 [If-None-Match: *](https://developers.cloudflare.com/r2/api/s3/conditional-operations/) 防止覆盖；遇到 412 或上传中断，先用 `Verify` 只读回查，摘要不同则停止，不覆盖旧文件。若公网验证不通过，也不要宣布新版可用或切换清单。

```powershell
dotnet build tools/qa/UpdateRelease/UpdateRelease.csproj -c Release
$package = @{ Setup=$setup; AppDll=$appDll; Manifest=$signedManifest; OtherManifest=$otherCopy }
& ./tools/qa/publish-r2.ps1 -Action Precheck @package   # 只读本地
# 已获本次 R2 发布授权且通过验收后单独执行；新建后自动做公网 HEAD、Range 和完整下载核验。
# & ./tools/qa/publish-r2.ps1 -Action Upload @package
# 独立复核已有对象时不需要 R2 凭据。
# & ./tools/qa/publish-r2.ps1 -Action Verify @package
```

### 可选的 Windows 安装专项测试

仅在单独要求安装专项测试时执行，常规发版无需提供 `guest.json`。测试使用专用环境。同一 Windows 账号的不同安装目录仍可能共用卸载登记和快捷方式，安装器也可能关闭同名进程。保护日常安装和用户数据。

若单独完成整套测试，将报告保存在 `$work/guest/`，复制 `guest.template.json` 为 `guest.json`，填写相对报告路径和有证据的检查结果。若提供了记录，工具会核对版本、包、载荷、公钥、检查项与报告，续跑必须使用原记录。

- 分别记录浏览器手动下载与应用内下载的文件来源标记、SmartScreen 或系统策略结果及用户看到的界面。遇到策略拒绝或用户取消时，记录是否启动 Setup，若未启动则注明无退出码。
- 对已启动的 Setup，特别是静默更新失败、旧进程退出超时中止，记录退出码、实际界面或无界面、安装日志，以及旧进程和原目录是否保持。默认启动未生成 Setup 日志时，在获准的本机测试环境单独用相同场景与启动参数另加 `/LOG=<测试日志路径>` 复现，标注为补充诊断。
- 成功路径记录原目录、旧 PID 退出和新版从原目录启动、注册版本更新及配置保留。正式包还须核对安装后的公钥指纹和全量载荷。

## 发布凭据和本机依赖

- Git 推送只使用已核验的 `origin` SSH 地址，从已核对 Windows 发布输入与提交范围的 `master` 推送明确的最终提交到主仓 `main`，不强推、不推其他分支或标签。脚本不从远端自动拉取代码。若本机缺少远端基线，按开发手册另行获得同步授权后再继续。
- GitHub CLI 使用当前用户系统凭据管理器中的 `github.com` 登录。流程在自己的子进程中隔离冲突的令牌变量，避免 [gh 的环境变量优先级](https://cli.github.com/manual/gh_help_environment)导致旧令牌抢占登录。不要导出令牌、打印授权头或把请求头写到临时文件。两仓需具备发布权限，更新仓还要允许写入 `main:v2/version.json`。只读检查不能证明实际写入权限。
- 默认从 `%LOCALAPPDATA%\FastTranslationRelease\approved-spki.public.txt` 读取已批准的公开 SPKI，也支持 `--spki` 指定独立确认的公钥文件。公钥与签名器分开管理，脚本不从会话记录里获取签名材料。
- 本机签名目录为 `%LOCALAPPDATA%\FastTranslationReleaseSigning`，文件访问权限限当前用户与 SYSTEM。登记文件 `signer-v1.json` 绑定工作区根路径、批准的公钥指纹和签名器 SHA-256。私钥和解锁参数分别由 [Windows 当前用户 DPAPI](https://learn.microsoft.com/en-us/windows/win32/api/dpapi/nf-dpapi-cryptunprotectdata) 保护。该机制依赖当前用户账户安全。不要把整个目录复制进仓库、CI 或服务器。换机、换用户或更换签名器时，应在受控环境重新核验原有签名身份并登记，不能直接改客户端信任指纹。
- 维护签名器时，用 .NET 10 SDK 10.0.300 或更新的 10.0 SDK 和 Windows Desktop 运行时。[基于文件的应用](https://learn.microsoft.com/en-us/dotnet/core/sdk/file-based-apps)仅编入两个 Core 协议源文件。可在未占用的本地暂存目录用 `dotnet publish tools/qa/FTReleaseSigner.cs -c Release -r win-x64 --self-contained false -o <暂存目录>` 构建独立工具。对已审阅的程序执行 `FTReleaseSigner.exe self-test`，使用临时密钥、模拟文件和真实验签代码。核对摘要后再单独登记。日常发版不编译或覆盖已登记的签名器。
- 本机 OSS 入口为 `%LOCALAPPDATA%\FastTranslationRelease\Invoke-FTReleaseAccess.ps1`。由当前 Windows 用户管理本机加密凭据和官方 ossutil，仓库不分发这些文件。迁移电脑时先为新用户配置同等受限的本机入口，确认项目目录和已核验的 CLI 文件。它须支持无参数只读检查、`-Action Verify -File` 全量回读及 `-Action Upload -File` 禁止同名覆盖。上传安装包还要传入本次 `-AppDll`、`-Manifest` 和 `-OtherManifest`。仅明确对象不存在才尝试新建，鉴权失败、摘要不同或写入结果不明均停止。
- [渠道实现](../../tools/qa/ft_release_channels.py)使用 [GitHub Release API](https://docs.github.com/en/rest/releases/releases) 和 [Contents API](https://docs.github.com/en/rest/repos/contents)。[ECS 端文件操作](../../tools/qa/ft_release_ssh.py)由 SSH 标准输入执行，只允许指定静态文件和 v2 清单，先核对旧字节再同目录原子替换。没有后台、服务、Caddy、数据库或旧清单写入入口。

## 安装向导本地预览

[独立预览入口](../../installer/WizardPreview.iss)复用[安装外观和任务](../../installer/WizardAppearance.iss)、[C4 交互](../../installer/WizardC4.iss)和[绘制逻辑](../../installer/WizardDrawing.iss)。在仓库根目录用 PowerShell 运行下列命令。预览默认输出到本机设计目录，不能作为发布输入。若有当前版本的本地载荷，可用 `/DPreviewBytes=字节数` 传入文件总量以估算空间。预览不带应用文件，正式向导的空间读数由 Inno 计算。

```powershell
$iscc = Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'
$version = ([xml](Get-Content -Raw 'Directory.Build.props')).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1
& $iscc "/DAppVersion=$version" installer/WizardPreview.iss
if ($LASTEXITCODE) { throw '安装界面预览编译失败' }
Start-Process -FilePath '.agents\design\FastTranslation-C4-Preview.exe' -WindowStyle Normal
```

- 预览默认跟随系统应用主题。按 F6 对比另一套配色，再按一次恢复。仅预览入口支持 `/UPGRADE` 模拟已有安装、`/NIGHT` 或 `/DAY` 指定配色、`/DPI=120` 等参数模拟布局。实际显示器缩放和系统主题须另行验证。
- 用 `Start-Process -FilePath '.agents\design\FastTranslation-C4-Preview.exe' -ArgumentList '/UPDATEUI' -WindowStyle Normal` 单独预览[安装更新页](../../installer/WizardUpdate.iss)。进度循环演示，不会安装或重启应用。
- 选择目录后用原生控件验证路径和选项。预览停在实际安装前，进度、完成和启动选项只做界面演示。关闭时 Inno 可能返回取消码 2。拒绝静默预览，如需验证安装、覆盖升级、启动或卸载，请另行安排专项测试。

## 安装器(Inno Setup)已知边界

- `DisableDirPage=no` 是刻意的:默认值 `auto` 会在同 AppId 已安装时**自动隐藏**「选择目标位置」页。
- C4 将目录、桌面快捷方式和开机自启放在同一页。安装使用 Inno 目录校验、任务、实际进度和运行列表。应用内更新使用 `/SILENT` 和有效的 `/UPDATEPID=`，从准备阶段起显示刻度环，安装时沿用同一窗口，隐藏正在解压的文件名。其他静默安装、`/VERYSILENT`、高对比度和带 `/TASKS=`、`/MERGETASKS=`、`/LOADINF=` 的调用保留原生流程。
- 用 `python -B tools/qa/test_installer_update_ui.py` 检查[准备页到安装页的切换](../../tools/qa/test_installer_update_ui.py)。测试编译独立空载荷向导，按 Inno 的静默流程翻页，同时核对准备失败时的原生错误页。不会启动或更新已安装的应用。
- 发现和下载更新由当前运行的[桌面版本](../../src/FastTranslation.App/UpdateWindow.xaml)绘制，安装进度由下载的新安装包绘制。旧版本第一次升级时仍会显示旧版下载窗口。
- `WizardStyle=modern dynamic polar hidebevels` 决定原生外观。C4 主界面还会读取当前用户的 `AppsUseLightTheme`，窗口打开时也能切换。Inno 的 `TColor` 按 `$BBGGRR` 排列。
- `TNewButton` **没有 Color 成员**,`StyleElements := []` 也改不动按钮底色/文字色(主题自绘);只能改 `Font.Size` / `Font.Style`。
- `TPanel` / `TNewStaticText` 改色**必须先 `StyleElements := []`**,并且同时补 `Color := 背景色`(否则铺白块);装饰控件一律 `Parent := WizardForm`(挂 `MainPanel` 完全不渲染)。
- C4 按 712 × 470 逻辑像素和实际 DPI 排版，并限制在可用工作区内。原生页面用 `ScaleX()/ScaleY()` 和 `AdjustHeight`。
- 动效只有 `CreateCallback` + `SetTimer@user32.dll`(没有 TTimer);高对比度下要跳过动画。
- C4 的 `assets/installer/c4-light.png` 和 `c4-dark.png` 为 1424 × 940 的无文字背景，编译时放在应用文件之前。`tools/qa/make-installer-art.py` 只生成旧式向导的横幅和小图。

## 安装过程中的坑

- 脚本里 `Start-Process -Wait` 遇到静默安装会一直等:`[Run]` 会把应用拉起来;判完成要轮询 `ProductVersion`。
- UIA 在 Inno 向导里:`TNewButton` 不支持 InvokePattern,翻页只能 `SendKeys::SendWait('{ENTER}')`,且窗口要先 `SetForegroundWindow`;Inno 的文字元素 ControlType 都是 Pane。
- 托盘程序点 X 只隐藏窗口。应用内更新先等 `/UPDATEPID` 指定的进程退出，手动安装前请保存工作并从托盘退出。安装器检查目标目录下的程序和主程序集，遇到占用时停止，不强制结束同名进程。
- [安装准备](../../installer/Preparation.iss)只迁移名称、发布者、Windows Installer 标记、1.0.x 版本和卸载命令中的产品编号均匹配的旧 WiX 包。若系统卸载程序启动失败、返回非零或旧登记仍在，安装中止。可用[隔离回归](../../tools/qa/test_installer_preparation.py)检查，回归使用模拟卸载命令。

## 发布验收清单

- [ ] 已核准来源提交、公开说明和所有写入范围，`check-version.ps1` 核对过四处版本及包名。
- [ ] 同一构建提交的 Release 构建零警告零错误，Debug 与 Release 全解决方案测试逐程序集通过，官网离线回归通过。
- [ ] 唯一正式包在 `publish/dist/`，已签双清单、包名、长度、SHA-256、DLL 内嵌公钥和发布目标通过预检。
- [ ] 官网差异、旧清单、原 v2 清单与站点文件已在本机留档。
- [ ] CDN 的公开下载、分段、来源及整包摘要通过，两仓 Release 标签与目标提交匹配，附件已上传且摘要一致。
- [ ] 官网图片及按钮正确，公网两份 v2 清单与本地已验签文件字节相同，旧入口无变化。
- [ ] 主工作区已包含正式提交，四处版本与包信息一致，其他端开发改动保留。
- [ ] 已保存结果与回退依据，按实际结论更新 IMPL 和月志。凭据、备份、日志和真实数据未进入 Git。

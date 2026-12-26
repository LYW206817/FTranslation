# 发版、打包与安装器

本文件是 `AGENTS.md` 的延伸,只在准备发布、改安装器时读。

## 前置事实

- 主仓库 `LYW206817/FTranslation` 与更新仓库 `LYW206817/FTranslation-Updates` 都有人工下载 Release。客户端的固定人工入口是更新仓的 `releases/latest`，自 1.5.10 起 v2 安装包原约定使用绑定 Cloudflare R2 的 `https://download.ftranslation.cn/`；1.5.9 及以前的历史签名清单保留原 OSS URL。**1.5.13 补充**：因 `download.ftranslation.cn`（含新 R2 域名 `dl.ftransaction.cn`）在国内部分网络被 SNI 拦截/重置，1.5.13 清单 `url` 与官网下载按钮已切到官网国内同源静态入口 `https://ftranslation.cn/dl/FastTranslation-1.5.13-Setup.exe`（ECS `/var/www/fasttranslation-download/`，Caddy `handle_path /dl/*` 直接发文件；`admin off` 下改 Caddyfile 须先 `caddy validate` 再 `systemctl restart caddy`）。`tools/qa/UpdateRelease` 白名单已纳入 `https://ftranslation.cn/dl/`，仍只接受该入口或 R2 域名加精确包名；`publish-r2.ps1` 仍按 R2 原始地址核验，清单 URL 为 `/dl/` 时用 `UpdateRelease precheck` 直接核验清单与包。旧签名 R2 清单已备份在本地 `publish/release-1513/domain-switch/manifest-r2-url-backup.json` 与服务器 `/root/ft-dl-stage/`。禁止把 `r2.dev` 开发地址写入正式清单。
- `publish/` 整个目录被 gitignore:里面被引用的脚本(`poll-manifest.sh`、`poll-manifest.ps1`、`chmread.py`)与 `publish/chm6` 都只存在于本机,换机器要重新准备。

## 打包流水线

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

一次完整发版覆盖主仓 `main`、主仓和更新仓两个 Release、ECS 新安装包、官网及两份签名清单。自 1.5.13 切换后，正式下载和 v2 清单统一使用 `https://ftranslation.cn/dl/FastTranslation-<ver>-Setup.exe`。默认不上传 R2，不动历史包。按当次授权范围执行；只问能否发布、只打包或只预检不触发线上写入。先检查待发改动与线上官网差异，防止用较旧的静态页覆盖新内容。版本、测试和提交范围确认后提交并推送，从核对过的提交构建正式包。**只打一次包**，两个 Release 可先建草稿，待 ECS 下载验证通过、两仓附件齐全后再正式发布，最后切换官网和双源清单。各平台并非原子发布；如有失败，记录已完成的步骤，按相同版本和摘要续做，不能把失败的渠道记为完成。

各外部写操作须分别获授权。对最终安装包计算字节数和小写 SHA-256。如果选择使用 Authenticode，应先完成该签名再计算。v2 客户端强制验证项目 ECDSA P-256 清单签名，再校验安装包长度与 SHA-256。Windows 安全策略继续生效。浏览器手动下载可能带来源标记（MOTW）并出现未知发布者或 SmartScreen 提示。应用内下载由 HttpClient 写入本地，两条路径的来源标记、提示和拦截结果须分别在来宾实测。

1. 在本地准备纯 v2 草稿，根字段为 `schema`（`fasttranslation.update.v2`）、`payload`（`version/url/sha256/size/notes`）及空 `signature`。用 Core 同一规范化方法导出待签字节。仅在受控签名环境对字节作 ECDSA SHA-256 签名，返回 RFC 3279 DER 的 Base64，私钥留在签名环境。
2. 合并签名，准备逐字节相同的两份 v2 清单。预检只读取文件，覆盖真实载荷 DLL 公钥、清单签名、最终包大小和哈希、该版本获准的下载 URL 和精确清单目的地。预检通过仍需来宾验收。
3. 将唯一的正式包上传到 ECS 网站目录外的暂存区。校验大小和 SHA-256 后，以不覆盖已有文件的方式放入 `/var/www/fasttranslation-download/`，权限 0644。沿用 Caddy `/dl/` 静态路由，无需重启。验证公网 HEAD、Range 和完整回读 SHA-256。若同名文件已存在，仅允许核验后复用同一摘要的文件。两仓各用本仓已核对的提交创建 Release，上传同一包。核对 `state=uploaded`、`digest` 和两仓的 `releases/latest`。准备官网和独立受信渠道发布的首装包及 SPKI 指纹核验材料。
4. 在隔离 Windows 来宾验证最终过渡包。按实际安装目录检查嵌入的正式 SPKI 指纹及部署清单全量载荷，排除有记录的 Inno 生成卸载文件。按下文记录系统策略、用户取消、旧进程超时停止和原目录更新重启的来宾证据。首个更高版本要等隔离升级闭环；过渡版首发可暂留 v2 清单为空或发布等于过渡版本的签名清单。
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

### 来宾验收记录

- 分别记录浏览器手动下载与应用内下载的文件来源标记、SmartScreen 或系统策略结果及用户看到的界面。遇到策略拒绝或用户取消时，记录是否启动 Setup，若未启动则注明无退出码。
- 对已启动的 Setup，特别是静默更新失败、旧进程退出超时中止，记录退出码、实际界面或无界面、安装日志，以及旧进程和原目录是否保持。默认启动未生成 Setup 日志时，在隔离来宾单独用相同场景与启动参数另加 `/LOG=<来宾日志路径>` 复现，标注为补充诊断。
- 成功路径记录原目录、旧 PID 退出和新版从原目录启动、注册版本更新及配置保留。正式包还须核对安装后的公钥指纹和全量载荷。

## 令牌操作

```powershell
$tok = [Environment]::GetEnvironmentVariable('GITHUB RELEASE','User')
$hdr = Join-Path $env:TEMP ('ft-hdr-' + [guid]::NewGuid().ToString('N'))
[IO.File]::WriteAllText($hdr, "Authorization: Bearer $tok`nAccept: application/vnd.github+json`n")
```

```bash
curl -H @"$HDR" https://api.github.com/user
```

- 用 `-H @file` 让令牌不进命令行(进程参数列表对同机其他进程可见);curl 8.x 支持。
- 临时文件只放 `$env:TEMP`,不要放仓库目录;用完立即删除。
- 自检:`git grep -n 'ghp_\|github_pat_'` 应无输出,`git status --short` 应干净。

## 安装器(Inno Setup)已知边界

- `DisableDirPage=no` 是刻意的:默认值 `auto` 会在同 AppId 已安装时**自动隐藏**「选择目标位置」页。
- 外观:`WizardStyle=modern polar hidebevels`(只有 polar 给蓝色系按钮),配色常量在 `[Code]` 里,Inno 的 `TColor` 是 `$BBGGRR` 不是 RGB。
- `TNewButton` **没有 Color 成员**,`StyleElements := []` 也改不动按钮底色/文字色(主题自绘);只能改 `Font.Size` / `Font.Style`。
- `TPanel` / `TNewStaticText` 改色**必须先 `StyleElements := []`**,并且同时补 `Color := 背景色`(否则铺白块);装饰控件一律 `Parent := WizardForm`(挂 `MainPanel` 完全不渲染)。
- 布局要用 `ScaleX()/ScaleY()`;放大字号后必须 `AdjustHeight` 重排,否则标题压住下一行。
- 动效只有 `CreateCallback` + `SetTimer@user32.dll`(没有 TTimer);高对比度下要跳过动画。
- 美术资源由 `tools/qa/make-installer-art.py` 生成到 `assets/installer/`(需要 PIL)。

## 安装过程中的坑

- 脚本里 `Start-Process -Wait` 遇到静默安装会一直等:`[Run]` 会把应用拉起来;判完成要轮询 `ProductVersion`。
- UIA 在 Inno 向导里:`TNewButton` 不支持 InvokePattern,翻页只能 `SendKeys::SendWait('{ENTER}')`,且窗口要先 `SetForegroundWindow`;Inno 的文字元素 ControlType 都是 Pane。
- 托盘程序点 X 只隐藏窗口,`Restart Manager` 关不掉 → 安装器里用 `taskkill /f /im FastTranslation.exe`(走 `/UPDATEPID` 时跳过)。
- 旧 MSI(WiX,1.0.x)有「同版本改名重装 = 1603 且先删后拷」的陷阱;安装器里 `UninstallLegacyMsi()` 会在装新包前静默卸掉它。

## 发版前自检清单

- [ ] `powershell -ExecutionPolicy Bypass -File tools/qa/check-version.ps1` 通过（四处版本号、安装包名）
- [ ] `dotnet build` 0 警告 0 错误;`dotnet test` 全绿(当前基线 704 个用例:Core 302 / Platform.Windows 97 / Providers.QwenMt 95 / Server 210;用例数会变,以本机输出为准,别拿旧数字当门)
- [ ] 安装包在 `publish/dist/`,文件名含新版本
- [ ] 两个 Release 的资产 `state: uploaded`,digest 与本地 hash 一致
- [ ] `version.json` 已更新,两个清单源都能取到新版本
- [ ] `docs/IMPL.md` 有对应 `vN` 与「发布记录」
- [ ] 临时令牌文件与生成的 json 已删,`git status --short` 干净

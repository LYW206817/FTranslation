# Fast Translation

划词即翻译的 Windows 桌面工具。在任意应用里选中文字，浮出一个小工具条（复制 / 翻译 / 截图翻译 / 语音翻译），点「翻译」就在原文旁边读结果；译文可以复制、替换原文、插入到选区末尾，或存进单词本。除此之外还有整份文档翻译、系统声音的实时双语字幕，以及跟着账号走的单词本与四档间隔复习。

翻译走阿里云百炼 DashScope 的千问模型：文本 `qwen-mt-flash`（可选 `qwen-mt-lite` / `qwen-mt-plus`），截图翻译 `qwen-mt-image-2.0`，OCR `qwen-vl-ocr`，实时同传 `qwen3.8-livetranslate-flash-realtime`。登录账号后走免费 / 付费额度，请求由本项目的服务端转发并按字符记账；额度用完自动回落到你自己配置的 Key，翻译不会中断。未登录不能翻译。

<p align="center">
  <img src="assets/screenshots/main-light.png" width="46%" alt="主窗口 · 浅色">
  <img src="assets/screenshots/main-dark.png" width="46%" alt="主窗口 · 深色">
</p>

> 当前版本 **1.5.15**（源码版本，已发布安装包见下方 Releases） · Windows 10 1903 及以上 / Windows 11（x64）· 安装包自带 .NET 运行时

## 功能

### 划词翻译

- **取词**：在任意应用里选中文字，工具条自动浮在选区旁边；取词走 UI Automation，通常沿父链探 6 层、失败重试 3 次，遇到可编辑的内层文字时继续查找编辑区，Chromium 系应用（VS Code、Electron、浏览器）也能取到。
- **两段式交互**：选中只弹工具条，点「翻译」才真正请求，不浪费额度。工具条上的第三颗按钮直接把当前选区交给截图翻译。
- **剪贴板兜底**：UIA 拿不到文字时，临时向目标窗口发 `Ctrl+C` 取词，取完立刻把剪贴板的全部格式原样恢复。
- **直接翻译**：按 `Ctrl+Alt+T` 跳过工具条，直接翻译当前选区；主窗口首页也能粘贴文本后按 `Ctrl+Enter` 翻译。
- **不打扰**：密码框不取词；终端类应用（Windows Terminal / cmd / PowerShell / conhost）只取词、不写回；设置里可以按进程名排除应用。

<p align="center">
  <img src="assets/screenshots/toolbar-light.png" width="72%" alt="选中文字后浮出的工具条">
</p>

#### 结果卡

结果卡浮在原文附近，显示原文片段、译文与状态行（模型、耗时、token 用量；额度回落到自己的 Key 时也会写明）。卡片上的操作：

| 按钮 | 行为 |
|---|---|
| 复制 | 把译文写入剪贴板 |
| 替换原文 | 用译文替换当前选区 |
| 插入译文 | 保留原文，在选区末尾插入译文 |
| 保存 | 存进单词本（需要登录账号并开通单词本权限） |
| ✕ | 关闭结果卡 |

在可编辑的输入框和文档中划词，翻译成功后会显示「插入译文」和「替换原文」。如果识别到编辑区但暂时无法定位原选区，两个按钮会置灰，悬停可查看提示。重新划选后再试，或直接复制译文。只读正文、内置 PDF、字幕和终端不提供写回。可在「设置 → 取词与写回」关闭这两个按钮。

写回前会核对原窗口、当前焦点控件、单一选区的文字和可用的位置。选区中有只读片段时不能写回。写回成功后，卡片会提示可在原应用按 `Ctrl+Z` 撤销。原选区变化或写回失败时，卡片保留译文和「复制」按钮，不会自动覆盖剪贴板或再次写入。

选中**单个英文单词**时，卡片显示的是词典样式：音标、按词性分组的义项、词形变化与考试标签，数据来自随安装包分发的本地词库（ECDICT），离线查询、不消耗额度；句子和短语仍然走在线翻译。

<p align="center">
  <img src="assets/screenshots/result-card-word.png" width="60%" alt="单英文词的词典卡：音标、词性与多义项">
</p>

<p align="center">
  <img src="assets/screenshots/result-card-light.png" width="46%" alt="翻译结果卡 · 浅色">
  <img src="assets/screenshots/result-card-dark.png" width="46%" alt="翻译结果卡 · 深色">
</p>

### 截图翻译

- **入口**：`Ctrl+Alt+S`、划词工具条上的「截图翻译」、托盘菜单都可以发起。
- **框选**：屏幕变暗后按住左键拖一个框，松开即开始；`Esc` 或右键取消。
- **两条链路并行**：图片翻译（`qwen-mt-image-2.0`）生成译图，OCR（`qwen-vl-ocr`）识别原文；识别出的文字还会再翻一遍，所以译图以外还能拿到可编辑的原文与纯文本译文。
- **结果窗**：可以「复制图片」「另存为…」「保存到单词本」，识别到的原文可以直接修改后再保存。
- **不走图床**：截图以 base64 直接发给翻译接口，不需要公网地址，也不上传到任何第三方存储。
- **效果边界**：网页、宽界面、PPT 这类稀疏排版效果好；密集小字、多栏挤在一起的界面会错位，建议框小一点分开翻。

### 文档翻译

- **格式**：`.docx` / `.txt` / `.md`，拖进「文档」页或点「选择文件」，选好目标语言后开始。
- **不改原文件**：解析、拆段、回写全在本机完成，只有段落文字发往翻译接口；产物是 `原文件名.语言后缀.docx`（如 `季度报告.en.docx`），放在源文件旁边或你指定的目录，原文件一个字节都不动。
- **断点续译**：进度按段记录在本机；中途取消、断网或额度用完，再对同一份文件点一次开始会接着译，已经译好的段落不重译、不重复计费。
- **失败可补**：个别段落翻不成会保留原文并标上「【未翻译】」，完成后可以「重试未翻译的段」，不会重译其余部分。
- **格式保留**：段落级回写会保住字体、字号、颜色、段落样式、表格与页眉页脚；段落内部的局部加粗、超链接这类 run 级格式会被合并成一种。
- **上限**：单文件 ≤10 MB、可译字符 ≤20 万、段落 ≤5,000；`.xlsx` / `.pptx` / `.pdf` 尚未支持。

<p align="center">
  <img src="assets/screenshots/document-light.png" width="72%" alt="文档翻译页">
</p>

### 本地朗读

首页、划词结果卡和截图翻译可分别朗读原文或译文。使用 Windows 已安装的语音，再点一次停止；语音采集时不外放朗读，避免把声音录进字幕。

### 语音翻译

- **入口**：在「语音」页选择「标准翻译」或「实时同传」和目标语言，点击对应的开始按钮。也可用 `Ctrl+Alt+V`、划词工具条或托盘菜单的「语音翻译」启动，沿用上次选择。采集中再按一次语音热键即可结束本轮；点工具条或托盘的「语音翻译」只会唤起浮窗，不会打断同传。
- **标准翻译**：先显示识别到的原文，等句子说完后再翻译。补译不额外扣字符，补译失败时保留原文。
- **实时同传**：自动识别正在播放的语种，选择要翻译成的语言（默认中文，记住上次选择）。原文和译文边听边更新，只显示字幕，不生成或播放译音，也不把原文再交给文本翻译。需要服务端启用；不可用时会明确提示。
- **采什么**：采集系统回环声音——电脑里正在播放的会议、网课、视频、通话，不占麦克风，也不需要选窗口。
- **字幕浮窗**：默认用浅灰底显示当前片段，原文在上、译文在下。实时同传识别到正在说的就是目标语言时，字幕和全文都只显示一次原话；不确定时保留双语。长句会随窗宽换行。鼠标移到字幕上，点「全文」回看历史，点「字幕」切回来。拖动状态区移动窗口，拖四边或四角调整大小。两个视图都可划选复制和保存。
- **字幕外观**：鼠标移到浮窗上，点「Aa」即可调整背景透明度（0%–100%）和字号（80%–180%）。拖动时即时预览；点面板外或按 Esc 收起并记住选择。点「恢复默认」回到 14% 透明度、100% 字号。文字使用常规字重，不随底板一起变淡。
- **会话**：暂停后继续会保留记录，清空只清除显示。结束后可以在原窗口重新开始，连接成功才清掉上轮内容。实际出字速度取决于停顿、识别和翻译耗时。
- **设置**：可调整保留的字幕条数（100 / 200 / 500）和语音热键。两种模式分别记住目标语言。要切换模式或目标语言，请先点「结束」，在「语音」页更改后点「重新开始」。
- **计费**：需登录。会员的标准翻译和实时同传按秒折算字符，共用套餐月额度，不受免费日预算限制。所有有效会员新开的会话统一按标准翻译 50 字符/秒、实时同传 150 字符/秒折算。已开始的会话按开场报价结算，历史用量不重算。免费和到期账号沿用免费规则。旧版请先更新再使用会员实时同传。
- **隐私**：音频由本项目的服务端转发给语音模型，服务端不保存音频。

自建网关：标准翻译使用 `/v1/asr/standard`，实时同传使用 `/v1/asr/live`；服务端保留 `/v1/asr` 供旧客户端使用。按[配置示例](deploy/appsettings.Production.json.example)填写北京地域的业务空间和匹配的服务端密钥，确认模型权限，在 `Server:Gateway:Speech:LiveTranslation` 配置当前费率后再启用。实时同传需单独启用。旧版同传网关只支持译为中文，选择其他语言前需更新网关。详见[百炼实时翻译接入说明与支持语种](https://help.aliyun.com/zh/model-studio/qwen3-8-livetranslate-flash-realtime)。

<p align="center">
  <img src="assets/screenshots/speech-window-light.png" width="72%" alt="语音翻译字幕浮窗">
</p>

### 单词本与复习

- **收词**：翻译结果卡和截图翻译结果窗都能一键「保存」，按内容自动归类成单词 / 短语 / 语句；也可以手动改类型、写备注。
- **词典一起存**：从词典卡保存的单词，音标、词性、多义项、词形与考试标签会跟着存下来，单词本详情和复习页都能看到；词典功能之前保存的老词条，重新保存一次就会补齐。
- **跨设备**：词条存在服务端，重装或换电脑登录同一账号就能拿回来；免费版只读，保存与同步需要 Lite 及以上的付费档。
- **浏览**：左侧「单词 / 短语 / 语句」三栏按类型分页，支持按原文或译文搜索，右侧详情可改类型、写备注、直接评分或删除。
- **复习队列**：每天把到期卡排进来，另加最多 20 条当天新存的；新卡没学完会留在队列里，不会因为跨天消失。日界线按本机时区的零点算。
- **四档评分**：忘记 → 10 分钟后；模糊 → 1 天后；熟悉 → 3 天后；记住 → 7 天后，之后每次「记住」逐档升到 14 / 28 / 56 天。复习时按 `空格` 看译文，按 `1`–`4` 评分，`跳过` 不算评过。
- **键盘优先**：复习页不用鼠标也能走完一轮；评分按钮在答案揭晓前置灰，避免手快误点。

<p align="center">
  <img src="assets/screenshots/wordbook-dictionary.png" width="72%" alt="单词本详情里的词典信息：音标、词性、义项、词形与考试标签">
</p>

### 账号、设备与额度

- **邮箱账号**：注册后即得每月 10,000 字符免费额度（每日 2,000）；登录后账号页显示本月 / 今日剩余。
- **两种额度可以混用**：登录后优先走服务端网关的免费 / 付费额度；额度用完自动静默回落到你自己的 API Key，翻译不中断，结果卡的状态行会注明这次用了哪个。
- **套餐**：在「套餐」页选好档位与周期下单，弹窗显示微信 / 支付宝收款码；付完后把账单详情里的完整交易单号提交上来，运营核对到账后直接开通，不用再换激活码。激活码路径保留，用于赠送与手动销售。
- **设备管理**：单账号最多 3 台设备。账号页的「登录设备」卡片会列出设备、上次登录时间与当前设备；不用的设备可以移除，名额立刻空出来。当前设备不能在这里移除。
- **自己的 Key**：登录后作为额度用完后的回落；Key 用 Windows DPAPI 加密后存在 `%LOCALAPPDATA%\FastTranslation\qwenmt-api-key.bin`，回落时直连 `dashscope.aliyuncs.com`。未登录时不会使用它。

<p align="center">
  <img src="assets/screenshots/account-light.png" width="72%" alt="账号页">
</p>

### 托盘、热键与自动更新

- **托盘常驻**：关掉主窗口只是收进托盘，划词服务继续工作；真正退出走托盘菜单「退出」。单实例运行，重复启动不会开出第二个进程。
- **托盘菜单**：设置、账号、单词本、暂停 / 恢复取词、检查更新、截图翻译、语音翻译、退出。
- **默认热键**：

  | 热键 | 作用 |
  |---|---|
  | `Ctrl+Alt+T` | 直接翻译当前选区 |
  | `Ctrl+Alt+S` | 截图翻译 |
  | `Ctrl+Alt+V` | 开始 / 结束语音翻译 |

  三个热键都能在设置里改；被别的程序占用时，托盘会提示换一个。
- **自动更新**：启动约 30 秒后静默检查一次，之后每 6 小时一次。安装版先验证 v2 清单的项目签名。点击「立即更新」后，客户端从清单指定的地址下载安装包，核对字节数和 SHA-256，再在原目录安装并重启。Windows 安全策略继续生效。便携版只提示前往官方下载页。

### 外观与设置

- **十个侧栏页面**：首页、单词、短语、语句、复习、文档、语音、套餐、账号、设置。
- **主题**：跟随系统 / 浅色 / 深色；强调色有电光蓝、湖蓝、雾光紫三支，选完立即生效，不用重启。
- **翻译选项**：目标语言（默认「自动」，中英互译时按原文语种决定方向）、模型 Lite / Flash / Plus（Lite 按 0.85 倍、Plus 按 2.7 倍消耗额度）、划词热键。
- **取词与写回**支持开关剪贴板兜底、同时启停插入和替换、按进程名排除应用，以及设置开机自启。
- **服务地址**：自定义 DashScope 地址与账号服务地址，留空就用默认值；自建或测试服务器可以填在这里。
- **只存本机**：主题、热键、Key、服务地址等设置都存在本机 `settings.json`，不随账号同步。

<p align="center">
  <img src="assets/screenshots/settings-light.png" width="46%" alt="设置页 · 浅色">
  <img src="assets/screenshots/settings-dark.png" width="46%" alt="设置页 · 深色">
</p>

## 环境要求

| 项 | 要求 |
|---|---|
| 系统 | Windows 10 1903 及以上 / Windows 11（x64） |
| 运行时 | 不需要，安装包自带 .NET 运行时（self-contained） |
| 账号 | 必需：注册并登录后使用免费额度；可自备一个[阿里云百炼](https://bailian.console.aliyun.com/) API Key 作为额度回落 |

## 安装

发布后，从 [官方 Releases](https://github.com/LYW206817/FTranslation-Updates/releases/latest) 或官网获取 `FastTranslation-1.5.15-Setup.exe`。不支持签名更新的旧版需要手动迁移一次。先从发布方独立提供的受信渠道确认安装包 SHA-256 和项目 P-256 公钥指纹，再运行 `Get-FileHash -Algorithm SHA256 -LiteralPath .\FastTranslation-1.5.15-Setup.exe` 核对下载字节。哈希不符、找不到独立核验材料或 Windows 策略拒绝时停止安装。

- [1.5.15 安装包](https://pkg.ftranslation.cn/dl/FastTranslation-1.5.15-Setup.exe)共 51,241,232 字节，SHA-256 为 `28a2f69a996a2fc99a0abac7f015358c7451279707d6798077f5660a17b7c2c7`。

- 更新清单公钥指纹（P-256 SPKI DER 的 SHA-256）：`a131416d55fc03a311cd04143f1c5ea8fb5ed511520fc6c48bd32d0e79279276`。这是清单验签用的公钥，不是 Windows 发布者证书。

通过浏览器手动下载后，Windows 可能显示未知发布者或 SmartScreen 提示，也可能按系统策略拦截。遇到拦截请停止。浏览器可能为下载文件附加来源标记，应用内下载的系统检查需另行验证。

安装向导可选择原安装位置，默认目录为 `%LOCALAPPDATA%\Programs\FastTranslation`，无需管理员权限。安装器会处理既有 1.0.x MSI。

卸载：设置 → 应用 → 「Fast Translation」→ 卸载。配置和 API Key 不会被删除，需要手动清理 `%LOCALAPPDATA%\FastTranslation`。

## 首次使用

1. 启动后先弹出独立的登录/注册窗口（未登录时不会打开应用主页面）
2. 注册并登录：进入应用「首页」，免费额度到手就能翻译。也可以在设置里填入自己的 API Key（DPAPI 加密后存在本机），在额度用完后回落使用
3. 选目标语言（默认「自动」，中英互译时按原文语种自动决定方向）
4. 保存，然后随便在哪个应用里选一段文字试试

默认热键：`Ctrl+Alt+T` 直接翻译选区、`Ctrl+Alt+S` 截图翻译、`Ctrl+Alt+V` 语音翻译，都可以在设置里改。

## 隐私

- 没有遥测、崩溃上报、使用统计，不写任何文本日志
- **用自己的 Key 时**：待翻译文本只发往 `dashscope.aliyuncs.com`，直连官方接口
- **用账号额度时**：待翻译文本发往本项目的服务端，由它转发给 DashScope；服务器只按字符记账，不保存划词与译文
- 语音翻译：音频会经本项目的服务端转发给识别接口，服务端不保存音频；出网的还有识别出的文字
- 单词本里你主动保存的词条存在服务端（用于跨设备同步与复习）；除此之外本地不落盘任何选中过的文本、剪贴板内容或按键记录
- 账号页可以重置密码或注销账号；注销会永久删除账号与全部学习记录，不可恢复
- 遇到账号或数据问题，发邮件到 `3349325206@qq.com`
- 剪贴板兜底取词期间会短暂占用剪贴板，取完立刻按原格式恢复
- 密码框不取词；终端类应用只取词、不写回

## 已知限制

- 只支持 Windows x64，没有 ARM64 构建
- Chromium 系应用首次划词偶尔需要重试，程序内部已做 3 次探测
- 终端（Windows Terminal / cmd / PowerShell / conhost）只取词不写回，这是硬拒绝
- 安装包未做代码签名，企业环境可能被策略拦截
- 单词本免费版只读，保存词条需要 Lite 及以上付费档的订阅
- 语音翻译从系统声音中识别原文。两种模式按相应的可用额度检查能否开始，实时同传不可用时不会自动切到标准翻译。
- 文档翻译只支持 `.docx` / `.txt` / `.md`，单文件 ≤10 MB、可译字符 ≤20 万、段落 ≤5,000；`.xlsx` / `.pptx` / `.pdf` 尚未支持。段落级回写会保留字体、字号、颜色与段落样式，但段落内部的局部加粗 / 超链接等 run 级格式会被合并成一种
- 截图翻译在密集小字、多栏排版上会错位，建议缩小选区分开翻

## 从源码构建

需要 [.NET SDK 10.0](https://dotnet.microsoft.com/download)（预览版即可）和 Git。

```powershell
git clone <this-repo>
cd FTranslation
dotnet build FastTranslation.slnx -c Release
dotnet test FastTranslation.slnx -c Release
```

跑起来：

```powershell
dotnet run --project src/FastTranslation.App
```

本地起服务端（可选，账号、单词本与额度网关的联调用）：

```powershell
dotnet run --project server/FastTranslation.Server
```

打安装包（需要 [Inno Setup 6](https://jrsoftware.org/isdl.php)，脚本在 `installer/FastTranslation.iss`）：

```powershell
dotnet publish src/FastTranslation.App -c Release -r win-x64 --self-contained true -o publish/ft-folder
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" installer/FastTranslation.iss
```

## 项目结构

```
src/
  FastTranslation.Core/              领域模型、设置、语言目录、协调器（零 Win32 / WPF 引用）
  FastTranslation.Platform.Windows/  UIA 取词、写回、剪贴板、鼠标钩子、托盘、浮层窗口、更新安装器、主题调色板
  FastTranslation.Providers.QwenMt/  千问翻译 HTTP 客户端（文本 / 图片 / OCR，直连与自建网关两套）
  FastTranslation.App/               WPF 外壳：主窗口十个页面、截图翻译、语音会话、自动更新
server/
  FastTranslation.Server/            ASP.NET Core minimal API：账号、设备、单词本、额度与订阅闸门、开发者网关、语音中继（SQLite）
site/                                产品介绍静态单页（纯 HTML/CSS，无构建步骤）
admin/                               运营后台静态单页（纯 HTML/CSS/JS，无构建步骤）
deploy/                              一台 ECS 的部署文件（systemd + Caddy）
tests/
  FastTranslation.Core.Tests/              452 个测试（设置、复习调度、文档拆段、额度、语音口径、本地词库）
  FastTranslation.Platform.Windows.Tests/  109 个测试（热键解析、写回校验、UIA 行切片、ICO 解析、调色板）
  FastTranslation.Providers.QwenMt.Tests/  101 个测试（本地假 HTTP 服务）
  FastTranslation.Server.Tests/            322 个测试（WebApplicationFactory 起真服务 + 临时 SQLite）
tools/
  qa/        截图、内存浸泡、安装校验、E2E 联调等 PowerShell 脚本
  Probe*/    启动耗时与内存探针（历史决策依据）
docs/
  PLAN.md              技术决策 D1–D9 与实测数据
  IMPL.md              实现记录索引（分册在 docs/impl/，每 20 个版本一册）
  superpowers/specs/   设计规格
```

全部 984 个测试，`dotnet test` 全绿是交付门（本仓库没有 CI，结果以本机输出为准）。

架构上有一条硬约束：**Core 不引用 Win32 也不引用 WPF**，所有平台能力走 `Interfaces.cs` 里的接口，因此 Core 的测试可以在任何机器上跑。

设计说明见 `docs/superpowers/specs/2026-10-22-fast-translation-design.md`，迭代踩坑记录见 [`docs/IMPL.md`](docs/IMPL.md)。

## 许可

[GNU AGPL v3.0](LICENSE)（GNU Affero General Public License v3.0）。Copyright (C) 2026 FastTranslation Project。

AGPL 是强 copyleft：如果你修改本项目并把它作为网络服务提供给别的用户，需要按第 13 条把对应的完整源码也提供给那些用户；只是自己用、或原样分发二进制，不受额外影响。第三方依赖与参考项目见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

本项目和阿里云、阿里巴巴集团没有隶属关系，是个人项目。

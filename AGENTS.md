# AGENTS.md — Fast Translation 的协作约定

本文件写给任何在本仓库里工作的 AI agent(包括未来的我)。先读它,再动手。

发版、打包、安装器相关的操作细节在 `docs/playbooks/release-and-installer.md`;动这些部分之前必须先读那一份。

## Git、分支与工作树约束

**分支和工作树上限（小L确认）：** Fast Translation 日常只保留两条本地分支：一条主分支（对应远端默认主线 `origin/main`），只接收已完整测试、可交付的提交，由主分支对外推送；一条长期功能分支负责日常开发，不按功能、版本、会话另开分支。最多两个 Git 工作树或并列源码目录，能用一个就用一个。任何新建分支、工作树、克隆或并列源码目录，即使没有达到上限，也必须先说明理由、现有目录为什么不能复用以及收尾方案，等小L本人明确批准后才能做。历史分支或目录超限时，先盘点独有提交、未提交和未跟踪文件、会话占用，保留工作并报备，不得自行删除或覆盖。

1. **默认复用现有目录、工作树和当前分支。** 开工先用 `git status --short --branch`、`git worktree list` 和提交号确认实际位置，保留在做的工作。正常从现有 Fast Translation 工作区进入；新开会话不等于新开工作树。未经小L明确授权，不新建或切换分支，不增加工作树、克隆或并列源码目录，不删除分支、不推送。遇到在用的 worktree 或并行任务先说明，不能为了绕开它另开一份。若已在某个历史工作树中，先对照主工作区最新的本节规则，不以旧副本的约定为准。
2. **区分查看与同步。** 只查看时读本地状态，确需确认远端用只读查询；不 fetch、不改引用、不合并。明确要求同步时，先确认实际远端默认主线（当前为 `origin/main`，不要把本地 `master` 或旧 `main` 当作天然对齐），再抓取并逐一检查本地主线及明确仍在用的开发分支。能快进就安全快进；有独有提交但不包含远端主线时，不擅自改历史，报告分叉与合并选项。仅更新 `origin/*` 或只报差距不算同步。汇报目标提交、本地同步前后提交及领先／落后数。
3. **保护本地改动。** 不覆盖未提交文件、未跟踪文件、已有暂存或本地配置。遇到重叠、冲突、分叉、并行写入或进行中的 Git 操作，停止受影响分支，并报告分支、涉及文件和备选方案。不要擅自 stash、reset、rebase 或强切；预检查到文件重叠，不应说成已经发生合并冲突。
4. **临时工作树和分支要能收尾。** 确需额外隔离时，先交代为什么不能用现有工作区、基线、路径及清理条件，获准后再创建。交付时列明自己新建的分支和工作树、是否仍被会话占用、是否有独有提交或未提交改动、是否满足退役条件。未经确认不删；不使用强制清理，也不把「提交已合入」误当作「工作树已干净」。

## 这是什么

Windows 桌面划词翻译工具 + 一个自建后端。选中文本 → 浮动工具条(复制 / 翻译 / 截图翻译)→ 结果卡;账号、单词本、免费额度与订阅走自己的服务端。

- 客户端:WPF,.NET 10 self-contained win-x64。翻译走阿里云百炼 DashScope(`qwen-mt-flash` / `qwen-mt-lite` / `qwen-mt-plus`,图片走 `qwen-mt-image-2.0`,OCR 走 `qwen-vl-ocr`);免费额度由自建网关转发并记账,超额后客户端静默回落到用户自己的 Key。
- `src/FastTranslation.App` — WPF 外壳:单实例、托盘、主窗口、取词浮层与结果卡、截图翻译(`ImageTranslationCoordinator`)、账号(`AccountCoordinator`)、自动更新(`UpdateCoordinator` / `UpdateWindow`);`Pages/` 下是十个页面(Home / Word / Phrase / Sentence / Review / Document / Speech / Plan / Account / Settings),侧栏顺序由 `MainWindow.xaml` 的 `SidebarItems` 决定(`MainPageId` 只做路由)
- `src/FastTranslation.Core` — 与 UI 无关的逻辑:设置 `Settings.cs`、翻译抽象 `TranslationService.cs` / `TranslationTypes.cs`、语言目录 `LanguageCatalog.cs`、选区协调、图片翻译策略、网关健康 `GatewayHealth.cs`、`Account/`、`Notes/`、`ReleaseVersion` / `UpdateManifest` / `UpdateChecker`
- `src/FastTranslation.Platform.Windows` — Win32:取词(UIA + 剪贴板)、浮层(`OverlayWindows.cs`)、托盘原生菜单、写回、`UpdateInstaller`、`InstallLayout`、`ThemePalette`
- `src/FastTranslation.Providers.QwenMt` — DashScope 实现:文本 / 图片 / OCR 三类各有一套「直连」与「自建网关」provider(外加 `QuotaRefusal.cs`)
- `server/FastTranslation.Server` — ASP.NET Core minimal API(net10.0):登录与账号、单词本、开发者网关(`/v1/chat/completions`、`/v1/image`、`/v1/ocr`)、额度与订阅闸门;SQLite(WAL);认证是手写 HS256,不引第三方 DI / 日志 / JWT 库
- `site/` — 产品介绍静态单页(纯 HTML/CSS,没有构建步骤)
- `admin/` — 运营后台静态单页(纯 HTML/CSS/JS,没有构建步骤;挂在 `/admin/`,由 Caddy 独立 root 提供,见 `deploy/README.md`)
- `deploy/` — 一台 ECS 的部署文件(systemd + Caddy + SQLite),用法见 `deploy/README.md`
- `tests/` — 四个 xunit 项目(Core / Platform.Windows / Providers.QwenMt / Server)
- `docs/IMPL.md` — 实现记录的**索引**(分册在 `docs/impl/IMPL-vN-M.md`,每 20 个版本一册;新条目写进编号区间匹配的那一册);`docs/superpowers/specs/` — 可公开的设计规格;`docs/playbooks/` — 低频操作的 runbook
- `.agents/` — 交付级设计 / 问题 / 需求文档(**只留本机、不提交**,含定价与成本等内部信息,见 `.gitignore`)
- `installer/` — Inno Setup 脚本与简中语言包;`tools/qa/` — 本机验证脚本;`publish/` — 构建产物与临时探针(**整个目录在 .gitignore 里;里面被引用的脚本只存在于本机**)

## 密钥与令牌

### GitHub 发布令牌

发布 Release、上传资产、改 `version.json` 全部用用户环境变量 `GITHUB RELEASE`(变量名里有个空格,不是下划线):

```powershell
$tok = [Environment]::GetEnvironmentVariable('GITHUB RELEASE','User')   # ghp_ 开头,40 位
```

规则:

- 令牌只落到 `$env:TEMP` 下的临时文件,不要落在仓库目录里。调 GitHub 时用 `curl -H @headerfile`(把 `Authorization: Bearer <tok>` 写进该文件),不要让令牌出现在命令行参数里;用完立即删掉临时文件。
- **永远不要**把令牌写进任何会被提交的文件、不要 `echo` 出来、不要贴在对话里、不要 `git remote` 里用(推送走 SSH `git@github.com:LYW206817/FTranslation.git`,不需要令牌)。
- 用完自检:`git grep -In 'ghp_[A-Za-z0-9]\{30,\}' -- ':!*.md'` 应无输出(md 文档里出现模式串本身是正常的,别拿 `ghp_\|github_pat_` 这种裸模式去 grep——它永远命中本文件,会让人误判泄漏);`git status --short` 应无意外文件(仓库根与 `publish/` 都要查)。
- 令牌缺失或过期时,不要反问用户「给我 PAT」,先自己重读一遍变量确认拼写(含空格),再检查是否 401/403;确实失效才说明「`GITHUB RELEASE` 返回 401,请在用户环境变量里更新它」。

### 服务端密钥

- `Server:SigningKey`(非 Development 环境必须存在且 ≥32 字节,否则进程启动即失败)、`Server:AdminToken`、`Server:Gateway:ApiKey`、`Server:Smtp:Password` 只存在于服务器上的 `/opt/fasttranslation/appsettings.Production.json` 或环境变量。
- 仓库里只保留占位符 `deploy/appsettings.Production.json.example`。**不要在仓库里创建真的 `appsettings.Production.json`**;生产配置不进构建产物是刻意的。
- 客户端密钥:API Key 走 DPAPI 存在 `%LOCALAPPDATA%\FastTranslation\qwenmt-api-key.bin`,设置在同目录 `settings.json`,都不进仓库、不随安装包走。

## 常用命令

```bash
# 全部在仓库根执行
dotnet build FastTranslation.slnx -c Release   # 必须 0 警告 0 错误(TreatWarningsAsErrors=true)
dotnet test                                    # 4 个项目必须全绿,用例数与本机输出为准
dotnet test -c Release --no-build              # 也要跑:默认地址按 #if DEBUG 分档(v107),只跑 Debug 会漏掉 Release 才红的断言(v112 踩过)
dotnet test tests/FastTranslation.Server.Tests # 只跑服务端
dotnet run --project server/FastTranslation.Server   # 本地起服务;Development 下缺 SigningKey 会用随机 key

# 命名规范(_camelCase 私有字段、static 与常量 Pascal)只有这个通道求值:
# dotnet build 不跑 IDE1006 —— 实测 EnforceCodeStyleInBuild 打开后一条都不出。
# 它也不会自动修这些命名,只报位置;要收就手工改。
dotnet format style FastTranslation.slnx --diagnostics IDE1006 --severity info --verify-no-changes

# 发版前核对「版本号四处」与包名；改版本号后先跑它
powershell -ExecutionPolicy Bypass -File tools/qa/check-version.ps1
```

## 公开仓的内容披露

本仓库是公开的(AGPL-3.0),推上去的一切都对外可见:源码、测试与夹具、注释与 `///` 文档注释、分支名、提交说明、以及贴进对话和文档的截图。动手前先按这条筛一遍。

- **派生不等于合成**:把账号、邮箱、域名、订单号换掉,正文、错别字、错误码、事件顺序仍然是当事人的,仍然算泄露。从真实素材改出来的就是派生物,改得再多也是。
- **要「读起来像真的」的样例数据,凭空写,不要抄**:先列出这个用例必须覆盖哪些行为(哪个字段为空、返回哪个错误码、走哪条降级路径),然后**合上真实素材**照清单编。域名用 `example.com`,标识编造,token 用一眼假的。真实联调记录留在 `.agents/`,不搬进 `tests/`。
- **不要声称没核实的来源**:提交说明或 PR 里写「新写的」「手工复现的」是事实性断言,reviewer 会当真。拿不准就拿原文比对,**连续 40 个字符以上重合即算派生**。
- 截图是硬门槛(见「完成标准」第 2 条),但截图里不得出现真实账号、邮箱、手机号、套餐余额、已验证的 API Key 片段、服务器上的真实用户数据。用测试账号,或打码并在验证说明里写清打了什么。
- 不写具体运营规模与用量(设备数、某用户字符量、真实并发),除非该数字已在公开渠道可引用。
- 定价、成本、防刷细则只在 `.agents/` 与服务器配置里;`site/`、`docs/`、提交说明只写用户能理解的事实。

本仓库没有 CI；按「完成的标准」在本机做必要验证，并记录实际结果。

## 版本号:必须同时改的四处

1. `Directory.Build.props` 的 `<Version>` → 程序集版本与「关于」显示
2. `installer/FastTranslation.iss` 的 `#define AppVersion`
3. `README.md` 安装段的包名
4. `site/index.html` 的三处硬编码:版本徽标、hero 说明(含包体积)、安装版下载卡的文件名

产品版本号与 `docs/IMPL.md` 里的 `vN` 是两套编号:`vN` 是变更序号,一直累加,不等于版本号。

## 自动更新的实现要点

- 检查时机:启动 30 秒后一次 + 每 6 小时;失败静默。托盘菜单与设置页可手动检查。
- 只有「安装记录里的目录」(`InstallLayout.ReadRegisteredDirectory()` 读 `HKCU/HKLM\...\Uninstall\{8B1F2C34-…}_is1` 的 `InstallLocation`)才算可自更新;便携包降级到下载页。
- 安装参数由 `UpdateInstaller.BuildInstallerArguments()` 生成,含 `/DIR=<当前目录>`,保证升级不改安装位置。
- v2 只查自托管 `https://ftranslation.cn/updates/v2/version.json` 与 GitHub Pages `https://lyw206817.github.io/FTranslation-Updates/v2/version.json`。旧自托管清单和更新仓根清单保持冻结。新清单严格验项目签名，只有用户确认后才从该版本批准的地址下载安装包并核对 SHA-256 和字节数。
- GitHub Pages 的 600 秒缓存是排查窗口。切换或停止分发后分别实测两源。

## 改行为前先对规格

规格是**实现的规则源**,不是参考资料。动下面这些之前必须先读对应那一份:行为与交互、对外 API、`/v1/*` 网关契约、存储与迁移、额度与定价、复习档位与间隔这类领域语义。

- 可公开的规格在 `docs/superpowers/specs/`;交付级设计(含效果图与实现计划)在 `.agents/design/`,只在本机。两边按「文档输出规范」分工,别重复写同一份。
- **代码与规格不一致时先停下来报告**,不要自己挑一边实现。规格没覆盖到你要改的地方,同样先说,再动手。
- 改动影响规格覆盖的行为时,**规格更新与代码放进同一次提交**;改动大或有争议的,先只提规格/设计,确认后再提实现。
- 改任何网关契约或公开 HTTP API 前,先分析 `tests/FastTranslation.Server.Tests` 的覆盖影响,并在同一改动里补齐场景;客户端 provider 与服务端两侧必须同批改,不能只改一边。
- 规格漂移比没有规格更糟:已经实现且代码本身自明的段落删掉,留下 why、失败模式、未决问题。代码实现某条已记录的原则时,加一行注释指回那份文档(例:`// 见 .agents/design/2026-11-03-语音额度折算率实测校验-设计文档.md`)。

## 写代码的习惯

### 注释:只写「为什么」

必须留注释的地方(核心逻辑与踩坑点):

1. **算法与不变量**:复习档位与下次间隔、额度记账公式、版本比较、命中测试与坐标换算——写出「为什么是这个顺序/公式」和边界条件。
2. **踩坑修复**:开头标版本号,一句现象、一句根因、一句现在的防法。例:
   `// v58: 冷启动首次翻译慢 5 秒——网关探测失败被当成永久失败,连接被拒不会重试。`
   已有先例:`Directory.Build.props` 的 `InvariantGlobalization` 注释、`ServerDatabase.cs` 的迁移注释、`UpdateInstaller.ProxyPrefixes` 的镜像取舍。
3. **平台与 API 边界**:Win32 结构体大小、UIA 节点探测层数、DPI 换算、剪贴板时序、`SendInput` 的 40 字节约束。
4. **并发与生命周期**:为什么跑在这条线程、锁保护什么、为什么要 `Dispatcher` 调度、`Freeze()` / `Dispose()` 归谁。
5. **刻意的怪写法**:故意的兜底、允许吞掉的异常(写清为什么可以吞、日志在哪)、降级路径。

不要写:

- 复述代码的注释(`// 把 x 设为 1`);
- 注释掉的旧代码(直接删;要留就进 `docs/IMPL.md`);
- 会过期的 TODO;必须临时留时写成 `// TODO(vN): 原因`,并在 IMPL 对应小节记一条;
- 与 `///` XML 文档重复的说明。

格式:

- **一律用中文**:注释(含 `///` XML 文档注释、XAML/XML 注释、脚本与配置里的注释、行尾注释)统一写中文;标识符、类型名、路径、URL、命令、版本号、错误码与代码片段保持原样,不要硬译。第三方文件(如 `installer/Languages/ChineseSimplified.isl`)不动。
- 公开 API 一句 `/// <summary>`;有单位、范围、失败语义时补 `<param>` / `<returns>` / `<exception>`。
- 注释紧贴被解释的语句上方;多行注释说整块逻辑时放在块的开头。

### C# 代码规范

首先就是代码实现一定要简洁,比如一个逻辑写了200行，但是能写50行就有同样的效果，那就重写，务必保证代码精简。

- 语言与工程:`LangVersion preview` / `Nullable` / `TreatWarningsAsErrors` 已开。依赖约束见下节「代码约定」,新能力先写最小实现 + 单测。
- 类型:类默认 `sealed`(仓库 148 处),只有明确要继承的才不封;不可变数据、API 契约、事件载荷用 `record` / `record struct`;小工具类型用 `internal static`。
- 命名:类型 / 方法 / 属性 PascalCase;私有实例字段 `_camelCase`;`static readonly` 与常量 PascalCase;局部变量与参数 camelCase;异步方法以 `Async` 结尾;布尔属性用 `Is` / `Has` / `Can` 开头;界面事件处理器 `Xxx_Click`;XAML `x:Name` 用 PascalCase。
- 空值:`null` 用模式匹配推进控制流(`is null` / `??` / `??=`),少用 `!`;公共入口用 `ArgumentNullException.ThrowIfNull` / `ArgumentException(…, nameof(x))`;不要 `catch` 后返默认值蒙混过关。
- 异步:库与服务端一律 `await` 到底,非 UI 代码加 `ConfigureAwait(false)`(仓库已有 108 处);UI 线程回调不加;禁止 `.Result` / `.Wait()`;`async void` 只允许事件处理器,且函数体内必须 `try/catch` 兜住,否则异常直接崩进程。
- 异常:只捕获能处理的;异常消息用英文、面向开发者;面向用户的错误文案在 UI 层转成中文;吞异常必须注释原因。
- 资源:`IDisposable` 用 `using` 声明;`CancellationToken` 放参数末尾并向下传;WPF 资源在 `Unloaded` / `Closing` 释放,事件订阅成对退订。
- 字符串与数字:比较用 `StringComparison.Ordinal` / `OrdinalIgnoreCase`(路径、协议、键名);数字与日期的格式化/解析传 `CultureInfo.InvariantCulture`;中文只出现在用户可见文案。
- 集合:返回 `IReadOnlyList<T>` / `IReadOnlyCollection<T>`,参数收 `IEnumerable<T>` 且循环外先 `Count()`;不要返回 `null` 集合,返回空集合。
- 文件与结构:文件名概括内容,相关小类型可以同文件(`OverlayWindows.cs` 就是);成员顺序 字段 → 构造 → 公共成员 → 私有方法;优先 guard clause 提前返回,嵌套不超过 3 层;单方法超过约 50 行就拆私有方法,文件超过约 700 行按职责拆页或拆文件。现状例外:`src/FastTranslation.App/App.xaml.cs`(v143 时约 2200 行)、`src/FastTranslation.Platform.Windows/OverlayWindows.cs`(约 890 行)——拆它们要连带搬大量实例字段,排在专门的重构里做,不要顺手拆。
- 魔法值:协议常量、超时、重试次数、限流窗口提成命名常量或 options,不要散落裸数字。
- 界面:颜色与字体只从 `ThemePalette` / `FtTheme` 取,不在 XAML 或代码里写裸色值;新控件沿用现有的圆角、内边距、虚线 token。
- 测试:命名用可读英文短语(仓库现状,如 `Login_sends_the_error_code_the_server_returned`);xunit `[Fact]` / `[Theory]`,一个测试一个主题;新增行为必须带测试。
- 禁止:`#pragma warning disable`(要抑制就用 `[SuppressMessage]` 加理由并说明)、注释掉的代码、无主的 `TODO`、跨层直接 `new` 依赖。

### 修 bug 与删行为的测试纪律

- **修 bug 先写一个会失败的回归测试**,而且只用公开 API 复现、断言用户或开发者可见的行为。不要靠反射改私有字段、不要直接构造内部状态来「造出」一个 bug——那种测试绿了也不代表用户路径修好了。
- 加运行时兜底之前,先确认真实使用路径能不能到达那个失败态;**证明不可达的状态要简化处理**,不要层层加防御检查。已经被上游 schema / 校验保证过的输入,不要再建议补一层判空。
- **删掉某个 API、设置项或行为时,把它对应的测试一起删掉**。不要新增「断言旧东西已经不存在」的测试(断言某属性没了、旧调用编译不过、旧路径抛异常都算)——`settings.json` 的 `schemaVersion` 迁移和「未知字段保留」最容易长出这类废测试。
- WPF / UIA / 剪贴板 / 焦点这些 xunit 覆盖不到的 UI 行为,回归证据用 `tools/qa/` 的探针脚本加截图,并在实现记录里写清取样位置(见「完成的标准」第 2 条);脚本不提交,所以要写明它验证了什么、下次怎么重跑。

### 提交前整洁清单

- [ ] 没有注释掉的代码、没有失效的 `#if`
- [ ] 没有为过编译加的空实现、`!`、宽泛 `catch`
- [ ] 没有 `tmp` / `data2` / `foo` 这类临时命名
- [ ] 核心逻辑与本次修 bug 的位置都有「为什么」注释
- [ ] 修 bug 有只用公开 API 的失败回归测试;删行为时旧测试已一并删除
- [ ] 触及规格覆盖的行为时,规格已同批更新(见「改行为前先对规格」)
- [ ] 按「完成的标准」核对受影响项目及测试；发版或高风险改动才扩大验证。

### 每次功能改动后重启本地实测版

用户已明确要求每次功能改动完成并通过必要验证后，自动重建并重启受影响的本地程序，未运行则启动；核对实际入口后保持运行，供用户直接实测，不需再等用户说「重启」。这是交付步骤，不是每保存一次就重启。纯文档、注释、未影响运行的文案、只改发版脚本，不默认重启。

- 桌面交付使用本次 Release 构建；仅在安装/升级验收时使用安装目录里的 exe。单实例已有旧进程时，先核对进程确属本项目，能正常退出就不强制结束；可能打断使用时先说明。
- 服务端只在本次需要本地联调时启动，不涉及生产。查验实际进程与相关入口后才报告已启动；打包或安装期间保留文件占用边界。
- 同传联调优先复用本机交互副本（如存在，`pwsh -File publish/local-live/start.ps1 -Restart -Rebuild`），不要启动测完即退的回放探针。若用户正在采集、翻译或有未保存内容，先提示，不强行打断；重启后由用户自己点开始采集。

### 给我的注释回报

本次确有新增核心逻辑、非显然的修复或规范缺口时，在回复末尾列出关键注释或缺口；纯小改没有这些内容就省略。

```
注释:
- src/FastTranslation.Platform.Windows/UpdateInstaller.cs:31 — 为什么只保留这两个镜像前缀
- server/FastTranslation.Server/GatewayOptions.cs:48 — 图片计费按 `ImageQuotaChars = 1_000` 字符折算(不是按像素/token,额度体系统一用「字符」)
规范缺口:App.xaml.cs 的某个方法本次没拆,原因是 …(做不到就明说,别糊过去)
```

核心逻辑与踩坑点没有「为什么」注释,不算完成。

## 代码约定

- `Nullable` / `ImplicitUsings` 开启,`TreatWarningsAsErrors=true`,**警告也要修掉**,不要 `#pragma` 绕过。
- 桌面端不引 MVVM 框架、DI 容器、日志框架、自动更新框架(spec 明确禁止);需要新能力时写最小实现 + 单测。
- 服务端用 ASP.NET Core 内建的 DI / 日志 / 认证,不额外引框架;存储直接用 `Microsoft.Data.Sqlite`,不引 ORM;认证是手写 HS256,不引 JWT 库。
- `InvariantGlobalization` **必须保持 false**:invariant 模式会破坏 WPF 绑定里的区域解析,`ComboBox` 模板抛 `XamlParseException` 静默失效。
- 界面配色只用 `ThemePalette`(浅色 `#F7F9FC` / `#FFFFFF` / `#2562FF`,深色 `#16191F` / `#1F242C` / `#4A82FF`),字体 `Segoe UI, Microsoft YaHei UI`。
- 界面改动要能拿截图当证据(见 `tools/qa/` 里的 `shot-*.ps1`),不要只说「已改好」。

## 踩过的坑(省时间用)

- 需要排查历史回归或核对既有行为时，先从 docs/IMPL.md 的索引按关键词定位相关实现记录，不要求每次改动都翻分册。
- 往分册追加中文:若 bash heredoc 里带中文报错,改用写文件工具落到 `publish/*.md` 再 `cat >> docs/impl/IMPL-v141-160.md`(本机 MSYS2 bash 三种 heredoc 写法实测都能跑通,`Unexpected character` 其实是 Node 解析器的报错文案,不是 bash 的)。
- PowerShell 5.1 读**无 BOM** 的 UTF-8 脚本 + 中文注释 → 按 GBK 解码报错;新脚本存成带 BOM 的 UTF-8,或干脆 ASCII-only(`tools/qa` 现状 69 个 `.ps1` 里 34 带 BOM、35 不带,唯一「无 BOM 且含中文」的是 `shot-image-window.ps1`——坑是真的,只是历史脚本没全守)。输出中文前设 `[Console]::OutputEncoding = [Text.Encoding]::UTF8`。
- `cmd /c powershell -Command` 里的 `$_` 会被 cmd 的引号处理吃掉(MSYS2 bash 里单引号内联是正常的) → 先写 `.ps1` 再 `-File`。
- `Add-Type` 的 P/Invoke 结构体大小必须精确(x64 `INPUT` = 40 字节,多两个 `int pad` 会让 `SendInput` 返回 0);`Add-Type` 用 `-Namespace '' -Name 'X'`。
- 安装器、便携包、发布过程中的坑(UIA 在 Inno 向导里、`taskkill`、旧 MSI 1603 等)见 `docs/playbooks/release-and-installer.md`。

## 完成的标准

按改动范围选择验证，不把发版清单用于每次交付：

1. **纯文档、注释、文案小改：**核对差异；除非确实影响构建或运行，否则不跑全量测试、不重启、不追加实现记录。
2. **普通代码改动：**验证受影响项目和用户实际路径；新增行为补相应测试，修 bug 做针对性回归。构建须无新增错误或警告，C# 命名按影响范围检查 IDE1006。服务端改动优先跑 FastTranslation.Server.Tests；部署脚本和 Caddy 配置仅在涉及改动时检查对应语法。
3. 桌面 UI、安装器及站点的可见改动应有截图或像素证据；站点给改前、改后截图。按「公开仓的内容披露」保护真实数据。只有本次需要交付可运行版本时才按上一节重建并启动。
4. **发版、安装/升级链路、影响 Debug/Release 差异或高风险跨模块改动：**执行相关完整验证；发版跑 Debug 和 Release 全套测试，按 docs/playbooks/release-and-installer.md 核对上传状态和摘要。
5. 有值得追踪的行为、契约或发布变更时，在 docs/IMPL.md 指向的分册追加对应 vN，记录原因、证据和残余风险。交付时说明已验证与未验证项，仅清理本次创建且不需保留的临时产物。
6. 默认只完成本地修改和验证。不擅自提交、推送、发布或部署；用户明确要求哪项才做哪项。

按受影响模块选择最低验收项，见[模块验收清单](docs/playbooks/2026-12-19-工程规范-模块验收清单.md)；发版仍以发布手册为准。

## 文档输出规范

1. 设计文档放 `.agents/design`,实现计划放同目录的 `{日期}-{描述}-实现计划.md`,不要塞进设计文档正文。**`.agents/` 只留本机、不进公开仓库**(见 `.gitignore`)。
2. 问题分析放 `.agents/issue`;需求文档放 `.agents/requirement`。
3. 可公开的大功能方案讨论放 `docs/superpowers/specs/`;`.agents/design` 写交付设计(含效果图与实现计划),两边不要重复写同一份内容。**含定价、成本、防刷细则的商业敏感文档不进公开仓库。**
4. 同一个需求的文档尽量写在一起(超过 500 行再分批),不要平铺一堆同主题不同版本的文档。
5. 文件名 `{需求日期}-{需求描述}-{输出类型}.{扩展名}`,例如 `2023-05-01-新增固定域开关-设计文档.md`。
6. 文本文件用 UTF-8;PowerShell 脚本按上面「踩坑」存成带 BOM 的 UTF-8。
7. 除非用户指明，不写独立总结报告；实现记录是否追加，按「完成的标准」判断。

## AI 协作边界

上面「密钥与令牌」管的是凭证不外泄,这一节管**对外动作**——凡是别的用户会看见的,都不算本地操作。

- **不要把 AI 生成的正文直接发进 issue 或 PR 的讨论区**。要发,先把内容交给用户过一遍,由他决定发不发、怎么发;讨论区是人和人的对话。
- **不要自主开 issue、开 PR、加评论标记、关闭或标签他人的 issue**。即使用户说「处理一下」,对外动作仍要单独确认。
- AI 占比高的提交,在提交说明末尾加一行 trailer 标明工具,例如 `Assisted-by: Qoder`,与 `docs/impl/` 里那节的记录对得上。
- **已经推送过的提交不要 amend / squash / rebase**:用户按提交历史 review,并对比「上次 review 之后改了什么」,改历史等于毁掉这个对照。要修就补一笔新提交。
- 改动跨公开与内部两边时(典型:`Pricing.cs` 与 `.agents/` 里的成本记录),公开那一侧只按「公开仓的内容披露」筛过的写法落地,不要因为内部文档里已经写着具体数字就照搬过去。
- 上游缺陷不静默绕过:怀疑是第三方(百炼端点、镜像源、UIA 行为、Inno)的问题时,先定位并把结论报告给用户,**未经用户同意不在本仓埋绕过**。镜像源取舍按实测,见「自动更新的实现要点」。
- 没能跑成的验证要列出来。本仓库没有 CI,所有验证都在本机手工执行,漏跑不报错只留隐患 —— 交付时明说哪些检查没做、为什么没做。

## 提交与合并请求

- 提交说明用中文,遵循仓库历史的约定式提交;scope 用真实模块名,**中文 scope 也是既有事实**(近 80 条里 `feat(界面)` / `feat(复习)` / `feat(单词本)` / `fix(截图)` / `docs(design)` 大量出现)。常用:客户端 `app` / `core` / `overlay` / `界面` / `截图` / `单词本` / `复习` / `账号`;服务端与设施 `server` / `site` / `deploy` / `installer` / `docs` / `design` / `specs` / `qa` / `billing`;平台层 `platform` / `providers`。例:`feat(server): 新增额度重置接口`、`fix(overlay): 结果卡在缩放屏上偏移`。新增 scope 时别硬套一个不在历史里出现过的英文词。
- 每次提交只聚焦一个逻辑变更。
- 合并请求写清:修改目的、受影响模块 / 路径、风险说明;界面改动附截图或动图;说明配置或数据迁移的影响。
- 仅在用户明确要求推送，并确认目标分支后才推送；本地改动完成不代表获准推送。

## 测试虚拟机与磁盘管理

- Windows 安装包、自动更新及桌面功能验收优先复用同一台通用 Fast Translation QA 虚拟机，使用干净基线快照隔离测试，不默认复制完整虚拟机。确需独立克隆时先说明理由和预计占用，经用户确认后执行。
- 下载 ISO、克隆、快照或大型构建前检查目标盘剩余空间及可复用资源；D 盘空间紧张时评估 C 盘，具体迁移或新建位置经用户确认。
- 验收后保留报告、截图、必要日志及复现说明，列出临时 ISO、下载残片、废弃克隆和构建产物的大小，经确认后清理。不得删除在用磁盘、快照依赖、源码或数据库，不将大型测试镜像提交至 Git。
- 不因磁盘限制降低验收标准，明确环境、快照、验证结果及未完成项。

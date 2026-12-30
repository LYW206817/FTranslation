# Fast Translation 浏览器扩展

Chrome Manifest V3 原型，支持网页双语阅读和 YouTube、哔哩哔哩、TikTok 视频详情页的已有字幕。当前支持英语与简体中文互译。扩展直接加载源码，无需打包。

## 在 Chrome 中试用

1. 打开 `chrome://extensions/`，开启开发者模式，点击“加载已解压的扩展程序”。
2. 选择本目录下的 [extension](extension/) 文件夹，其中包含 [manifest.json](extension/manifest.json)。测试脚本和临时联调副本不属于正常扩展。
3. 在普通网页点击 FT 图标，选择翻译服务和语言方向，点击“翻译这个网页”。停止后移除译文。
4. 在视频详情页打开播放器原字幕，选择与原字幕对应的方向，再开启双语字幕。若只读到当前行，可使用“刷新当前视频并重新取轨”。字幕可用性受平台及登录状态影响。

勾选自动开启后，授权仅对当前标签页、同一来源的后续视频有效。点击停止可清空当前字幕并撤销授权。扩展不采集音频，也不把字幕写入翻译历史。

## 服务与数据

- 谷歌和微软在线直连会将正文或字幕交给所选服务，不经过 FT 服务器。该能力仅供验证，可能限流或失效。请勿用于敏感内容。供应商拒绝、网络失败或译文格式异常时停发。
- FT 字幕预览需要独立运行本机预览网关 `http://127.0.0.1:5214` 并登录测试账号，会使用文本额度。
- TikTok 已有中英双轨时，可直接显示平台双轨，无需另调翻译服务。

## 目录

| 文件 | 作用 |
|---|---|
| [extension/worker.js](extension/worker.js) 和 [direct.js](extension/direct.js) | 授权、消息分发、翻译请求和响应校验 |
| [extension/core.js](extension/core.js) 和 [reader.js](extension/reader.js) | 文本分组、时间项匹配、网页正文识别与还原 |
| [extension/player.js](extension/player.js)、[observe.js](extension/observe.js) 和 [tiktok.js](extension/tiktok.js) | 字幕获取、预取、缓存及播放同步 |
| [extension/popup.html](extension/popup.html)、[popup.js](extension/popup.js) 和 [popup.css](extension/popup.css) | 扩展弹窗及交互 |
| [tests](tests/) | Node 单元测试、Python 浏览器测试及可选的本机网关联调工具 |

## 运行测试

以下 PowerShell 命令在本目录执行。Node 测试使用内置测试框架。浏览器测试用 Playwright、NumPy 和 OpenCV 生成的静音测试视频，创建独立临时浏览器配置。可复用已配置环境。下列准备步骤适用于新环境，安装依赖和 Chromium 时需要联网。

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r .\tests\requirements.txt
.\.venv\Scripts\python.exe -m playwright install chromium
```

### 离线回归

```powershell
node --test .\tests\test-core.cjs .\tests\test-direct.cjs
.\.venv\Scripts\python.exe -B .\tests\test-browser.py
.\.venv\Scripts\python.exe -B .\tests\test-direct.py
```

`test-browser.py` 模拟 FT 网关回复。`test-direct.py` 默认模拟翻译响应和失败情形，覆盖弹窗、动态网页、三站播放器、切换视频、跳播、倍速与停止清理。可加 `--channel chrome` 使用本机 Chrome，或加 `--only page`、`--only video`、`--only faults` 做定向检查。

### 可选联网验证

- `test-direct.py --online` 使用自拟文本和受控播放器，向真实翻译服务发送请求。
- `test-public.py --online --page` 在公开网页上验证翻译和还原。`--tiktok` 需要进程环境变量 `FT_PUBLIC_CLIP_A` 和 `FT_PUBLIC_CLIP_B` 提供两个不同的公开短视频详情页，测试同站自动接续和跳播。请选择带英文原轨且适合公开测试的视频。
- `qa-local.py`、`qa-runner.js` 和 `qa-sampler.js` 用于本地测试网关的专项联调。它们依赖独立的测试计划、Windows 本机测试账本及临时扩展副本，运行时可能注册测试账号和产生调用费用。常规测试不需要它们。

运行结果、截图、带临时校验信息的联调副本和本机环境均由本目录的 [.gitignore](.gitignore) 排除。

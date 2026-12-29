# 服务器部署

一台阿里云 ECS(经济型 e,2 核 2G / 40G ESSD Entry / 3 Mbps 固定带宽 / Ubuntu 26.04)上同时跑三件东西:

| 组件 | 监听 | 说明 |
|---|---|---|
| FastTranslation.Server | `127.0.0.1:5080` | 账号、笔记、开发者网关。只监听回环,不对外 |
| Caddy | `0.0.0.0:80,443` | 自动申请并续期证书;静态站点 + 反代 `/api/*`、`/v1/*`、`/health`;运营后台 `/admin/` 用独立 root |
| SQLite | `/var/lib/fasttranslation/fasttranslation.db` | WAL 模式,由上面的 server 进程独占 |

对外只有 80/443。应用进程以 `ftserver` 用户运行,systemd 的 `ProtectSystem=strict` 让它除 `/var/lib/fasttranslation` 之外整机只读。

## 文件

| 文件 | 去向 |
|---|---|
| `build-server.sh` | 本机执行,产出 `publish/server-linux` |
| `bootstrap.sh` | 服务器上执行一次(幂等):swap 与 `vm.swappiness=10`、系统账号、目录、Caddy(装完即停用)、libicu、SSH 加固、ufw |
| `install.sh` | 服务器上执行:先校验生产配置,再停服务拷二进制(所以可以原地重复执行做升级),然后 systemd 单元、静态站点、运营后台、备份任务、Caddyfile,最后启动并打印健康检查。**已填好的 `/etc/caddy/Caddyfile` 不会被覆盖** |
| `fasttranslation.service` | → `/etc/systemd/system/fasttranslation.service` |
| `Caddyfile` | → `/etc/caddy/Caddyfile`(两处占位符) |
| `appsettings.Production.json.example` | → `/opt/fasttranslation/appsettings.Production.json` 后填空 |
| `backup.sh` | → `/usr/local/bin/ft-backup.sh` |
| `fasttranslation-backup.cron` | → `/etc/cron.d/fasttranslation-backup` |
| `fasttranslation-logrotate` | → `/etc/logrotate.d/fasttranslation`(每周轮转备份与监控日志,保留 8 份) |
| `backup.env.example` | 首次安装复制为 `/etc/fasttranslation/backup.env`（600）；异地备份默认关闭 |
| `ft-alert.sh` | → `/usr/local/lib/ft-alert.sh`（飞书发送与告警去重，被下面两个脚本 source） |
| `ft-probe.sh` | → `/usr/local/bin/ft-probe.sh`（合成翻译探测） |
| `ft-monitor.sh` | → `/usr/local/bin/ft-monitor.sh`（资源检查与每日摘要） |
| `ft-web-watch.py` | → `/usr/local/bin/ft-web-watch.py`，caddy 用户汇总近五分钟入口事件，写安全摘要和本机告警 |
| `ft-host-health.py` | → `/usr/local/bin/ft-host-health.py`，caddy 用户采集服务器资源，生成当前值和趋势 |
| `ft-downloads.py` | → `/usr/local/bin/ft-downloads.py`，可选读取安装包 CDN 传输区间，默认不连接日志库 |
| `provision-probe.sh` | → `/usr/local/bin/ft-provision-probe.sh`（一次性创建探针账号） |
| `fasttranslation-monitor.cron` | → `/etc/cron.d/fasttranslation-monitor` |
| `monitor.env.example` | 首次安装复制为 `/etc/fasttranslation/monitor.env`（600）；填探针密码与飞书 webhook |
| `ft-tailscale-workbench-allow.sh` | → `/usr/local/bin/`；阿里云 Workbench 的 `100.104.0.0/16` 与 Tailscale 网段重叠，tailscaled 的 DROP 规则会掐断它，装在系统里保留放行 |
| `tailscaled-workbench.conf` | → `/etc/systemd/system/tailscaled.service.d/workbench.conf`（`install.sh` 缺它会中途退出，v194 实测停服 30 秒） |
| `go-live.sh` | 备案号下来后在服务器上执行一次:替换占位符、填备案号、启用 Caddy 并断言五项 |

## 首次部署

```bash
# 1) 本机:发布 linux-x64 自包含二进制
bash deploy/build-server.sh

# 2) 本机:把 deploy/ 与两个产物一起打成一份上传目录
rm -rf publish/ftdeploy
mkdir -p publish/ftdeploy
cp deploy/bootstrap.sh deploy/install.sh deploy/go-live.sh deploy/fasttranslation.service \
   deploy/Caddyfile deploy/backup.sh deploy/fasttranslation-backup.cron deploy/fasttranslation-logrotate \
   deploy/backup.env.example \
   deploy/ft-alert.sh deploy/ft-probe.sh deploy/ft-monitor.sh deploy/ft-web-watch.py deploy/ft-host-health.py deploy/ft-downloads.py \
   deploy/provision-probe.sh deploy/fasttranslation-monitor.cron \
   deploy/monitor.env.example \
   deploy/ft-tailscale-workbench-allow.sh deploy/tailscaled-workbench.conf \
   publish/ftdeploy/
cp deploy/appsettings.Production.json.example publish/ftdeploy/
cp -r publish/server-linux publish/ftdeploy/server
cp -r site publish/ftdeploy/site
cp -r admin publish/ftdeploy/admin

# 3) 上传(地址换成 `tailscale status` 里的 100.x 地址,见「远程接入」)
scp -r publish/ftdeploy root@YOUR_TAILNET_IP:/root/ftdeploy

# 4) 服务器:装系统依赖
ssh root@YOUR_TAILNET_IP 'bash /root/ftdeploy/bootstrap.sh'

# 5) 服务器:填生产配置(见下节),再跑安装脚本
ssh root@YOUR_TAILNET_IP 'cp /root/ftdeploy/appsettings.Production.json.example /opt/fasttranslation/appsettings.Production.json'
# ...编辑该文件填 SigningKey / AdminToken / Gateway:ApiKey...
ssh root@YOUR_TAILNET_IP 'bash /root/ftdeploy/install.sh'
```

第 5 步的 `install.sh` 会做幂等安装,最后打印健康检查结果。Caddy 只有在 `Caddyfile` 的占位符被替换后才会被启用 —— 这是刻意的,见下文。`bootstrap.sh` 里的 SSH 加固只在 `/root/.ssh/authorized_keys` 非空时才动手(否则它会把自己锁在门外);不想动 sshd 和防火墙就加 `FT_SKIP_HARDEN=1`。

## 真机验证记录(2026-10-29,华东1 杭州 / Ubuntu 26.04.1)

整套流程在 2 核 2G 的 ECS 上从零跑通,不是纸面推演:

| 检查项 | 实测 |
|---|---|
| `bootstrap.sh` | 退出 0;`ftserver` uid 999;`vm.swappiness=10` 生效 |
| `install.sh` 首装 | systemd `enabled + active`,`curl /health` = `{"status":"ok"}` |
| `install.sh` 重复执行(升级) | 停服务→拷二进制→起服务,数据不丢(2 用户 / 1 笔记) |
| 内存占用 | `MemoryCurrent` ≈ 84 MB(自包含 .NET 10,机器可用 1288 MB) |
| 端口暴露 | 只有 `0.0.0.0:22` 与 `127.0.0.1:5080`;Caddy disabled,80/443 无监听 |
| 网关真翻译 | `POST /v1/chat/completions` → 200 / 535ms,上游 usage `43/17` |
| 按字符记账 | 请求 71 字符 → `usedMonthly/usedDaily` 各 +71;`usage_events` 落 `cost_micros` |
| 免费日额度闸门 | 1975 字符后的下一次 → `429` + `X-FT-Quota-Reason: daily_quota_exhausted` |
| 跨设备隔离 | 同账号换指纹仍 200(日额度按设备,月额度按账号) |
| 订阅闸门 | 免费账号 `POST /api/v1/notes/` → `403 {"error":"subscription_required"}`;升级 light 后 → 200 |
| 只读不受闸门影响 | 免费账号 `GET /api/v1/notes/` → 200 |
| 备份 | `ft-backup.sh` 产出 4909 字节 `.db.gz`,cron 04:17 UTC |

撞出来并当场修掉的两个真缺陷:阿里云镜像自带 `/swapfile`,旧脚本只在「新建 swapfile」分支里写 swappiness,导致调优静默失效;旧 `install.sh` 边跑边拷二进制,升级时在 apphost 上撞 `cp: ... Text file busy`(Linux 不允许覆写运行中的可执行文件)。

## 生产配置

`Server:SigningKey` 与 `Server:AdminToken` 是硬门槛:非 Development 环境下 SigningKey 缺失或不足 32 字节会直接启动失败(`server/FastTranslation.Server/Program.cs:96-100`)。

```bash
# 32 字节签名密钥(base64 形式,44 字符)
openssl rand -base64 32

# 管理令牌
openssl rand -hex 32
```

`Gateway:ApiKey` 填你自己的百炼 Key。填入后 `Gateway:Enabled` 为 true 即开始为免费用户提供带额度的翻译。

### 注册验证码（生产必须打开）

生产示例里的 `RequireEmailVerification` 已是 `true`。必须同时填齐 `Smtp` 的 `Host`、`Port`、`User`、`Password` 与 `From`；没填好时 `POST /api/v1/auth/code` 会返回 `503 mail_unavailable`（生产环境不会把验证码写进日志）。

```bash
# 服务器本机验证发码接口；把邮箱换成测试地址
curl -sS -X POST http://127.0.0.1:5080/api/v1/auth/code 	-H 'Content-Type: application/json' 	-d '{"email":"you@example.com"}'
# 成功：{"message":"code_sent"}
# 未配好：503 + error=mail_unavailable
```

示例文件里的 `__SMTP_HOST__` / `__SMTP_FROM__` 会被当作未配置，不会真的去连占位主机。若暂时不想要求验证码，必须显式改回 `false`；这会让注册零门槛，不建议在生产保持关闭。

配置文件的权限是 `root:ftserver 640` —— server 进程只读,root 可改。

## Caddyfile 的两处占位

域名已定为 **ftranslation.cn**。Caddyfile 里 `__DOMAIN__` 出现两次（主域与 `www.`），一条 sed 同时替换：

```bash
sed -i 's/__DOMAIN__/ftranslation.cn/g; s/__ACME_EMAIL__/你的邮箱/g' /etc/caddy/Caddyfile
runuser -u caddy -- caddy validate --config /etc/caddy/Caddyfile
systemctl reload-or-restart caddy
```

## 官网入口防护与回退

项目使用标准版 Caddy，配置和测试基线为 2.11.9。静态官网仅提供首页、图标、robots.txt 和 assets。其他页面返回 404。更新清单、安装包、运营后台和反代仍走各自的路由。登录、刷新令牌、改密及注销账号等小请求的请求体上限为 64 KiB，图片与语音不共用该上限。认证、管理后台和统计事件沿用服务端按 IP 的独立限流。

1. 在仓库根目录运行 `python tools/qa/check-caddy.py --caddy <Caddy可执行文件绝对路径>`。校验入口、下载、反代报错脱敏和异常告警。改首页内联脚本时同步核对 CSP 摘要，避免配色初始化被浏览器阻止。
2. 已配域名的机器会被安装脚本保留原配置。获准上线后，先备份当前 Caddyfile、监测脚本和定时任务。合并全局日志过滤与指令顺序、官网防护块和末尾的公开文件白名单。保留原有下载响应头、额外站点、证书设置和路由。共用进程的系统错误日志也会去掉请求对象。单独更新入口无需重新部署业务服务。
3. 确保 caddy 用户可写 `/var/log/caddy`。以该用户验证候选配置，避免 root 建立服务无法追加的私有日志。先核对 [Caddy 信号重载条件](https://caddyserver.com/docs/command-line#signals)。满足条件时可在低峰对主进程发送 SIGUSR1，注意 [WebSocket 连接可能断开](https://caddyserver.com/docs/caddyfile/directives/reverse_proxy#streaming)。核对首页 CSP、健康状态、后台、双清单、下载 Range、同机站点和新日志。验证失败则恢复备份，复验配置、重载并重复核对。重载被忽略时不能当作生效。
4. [访问日志](https://caddyserver.com/docs/caddyfile/directives/log) 位于 `/var/log/caddy/ft-access.json`，权限 0600。保留来源地址、时间、方法、固定路由分类、状态和耗时，去掉原始 URI、请求头和响应头。8 MiB 或每日轮转，最多 6 个归档，归档最长保留 7 天。旧日志不受新规则影响，历史暴露的凭据需另行轮换。
5. 安装 [检查脚本](ft-web-watch.py) 和 [定时任务](fasttranslation-monitor.cron) 后，含 `log ft_site` 的配置每两分钟检查最近五分钟的记录。用 `journalctl -t ft-web-watch --since "1 hour ago"` 看本地告警，或以 caddy 用户运行 `python3 -I -B /usr/local/bin/ft-web-watch.py` 查看当前汇总。告警覆盖管理鉴权失败、登录注册失败、单个来源大量被拒、限流、服务错误和日志不可读。无自动封禁或外部通知。入口规则不能代替上游带宽防护。

## 页脚的备案号

`site/index.html` 页脚留了 `__ICP_NUMBER__` 占位。管局下发备案号后替换成真实号码（形如 `浙ICP备2026xxxxxx号-1`），链到 https://beian.miit.gov.cn/ ，境内网站底部必须展示。`install.sh` 检测到占位还在时会打印一行警告。

**备案通过之前不要启用 Caddy。** 域名解析过去就是对外开放,而且 ACME 也签不下证书。这段时间调试用 SSH 隧道:

```bash
ssh -L 5080:127.0.0.1:5080 root@YOUR_TAILNET_IP
# 然后本机浏览器访问 http://127.0.0.1:5080/health
```

## 备案下来后:一条命令上线

`go-live.sh` 把「换 Caddyfile 占位 → 填页脚备案号 → `caddy validate` → 启用 Caddy → 逐项断言」收成一条命令,幂等,重复执行等于重新体检:

```bash
bash /root/ftdeploy/go-live.sh --email 你的邮箱 --icp '豫ICP备2026xxxxxx号-1' --expect-ip YOUR_SERVER_IP
```

先看它怎么说,再让它动手 —— `--dry-run` 只做只读诊断(解析、端口、占位符),不改文件、不启 Caddy,发现问题时退出码非 0:

```bash
bash /root/ftdeploy/go-live.sh --email 你的邮箱 --icp '豫ICP备2026xxxxxx号-1' --expect-ip YOUR_SERVER_IP --dry-run
```

它断言五项:80 回 301/308、`https://<域名>/health` 回 `{"status":"ok"}`、证书主体与到期日、页面不含 `__ICP_NUMBER__` 且链到 beian.miit.gov.cn、页面确实带备案号。任一项不过就打印回滚命令(`Caddyfile` 与 `index.html` 都留了 `.bak`)。

脚本会先替你验两个前置:**云解析** `A @ -> 公网 IP` 与 `CNAME www -> 裸域` 已生效、**安全组**放行 80/443。缺一个就直接退出,不碰文件。

> 备案号到手后,别忘了同时把它写进仓库的 `site/index.html`(替换 `__ICP_NUMBER__`)并提交 —— 否则下次 `install.sh` 会把页脚覆盖回占位符。`install.sh` 已经不会覆盖已配好的 `/etc/caddy/Caddyfile`,但站点文件是整目录同步的。

## 远程接入（Tailscale）与安全组

SSH 只走 Tailscale 内网（`100.x`），公网侧看不见 22。2026-11-18 之前用的是「开发机出口 IP `/32`」白名单；宽带是动态 IP，地址从 `.134` 漂到 `.135` 之后 `ssh` 直接超时，白名单方案随之失效。改走 Tailscale 后不再依赖源 IP，换网络、换地点都不受影响。

### 安全组当前状态

入方向（2026-11-18 实测，公网只剩 80 / 443 / ICMP）：

| 端口 | 来源 | 优先级 | 用途 |
|---|---|---|---|
| 22 | `100.104.0.0/16` | 100 | Workbench「文件管理」——走真实 sshd + 实例密码，唯一不依赖 Tailscale 的 SSH 通道 |
| 80 | `0.0.0.0/0` | 1 | ACME HTTP 挑战 + 跳转 443 |
| 443 | `0.0.0.0/0` | 1 | 站点与 API |
| 全部 | `0.0.0.0/0`（ICMP） | 100 | 排查连通性用的 ping |

- **公网 22 一条都不要留**，包括「开发机出口 IP」。动态 IP 被运营商回收再分配后，旧规则会对陌生人继续生效。
- 5080 **不要**对外放行：应用只监听 `127.0.0.1:5080`，调试走 `ssh -L`。
- 镜像自带的 `RDP(3389)`，以及 `3000 / 8888 / 23404` 这类「任何位置 + 优先级 1」的放行一律删掉。阿里云优先级数字越小越优先，留着它们等于以后哪个软件一绑定端口就立刻对公网开门。
- 两条兜底都不经过公网 22：控制台 VNC / 管理终端（实例密码）、Workbench（`100.104.0.0/16`，走云助手 agent）。
- sshd 侧的按来源放行（公网只密钥、内网段可密码）见 `docs/impl/IMPL-v41-60.md` v53。

### 服务器侧安装

```bash
curl -fsSL https://tailscale.com/install.sh | sh
tailscale up                 # 打印一次性的登录链接，在浏览器完成认证
ufw allow in on tailscale0   # 必须：ufw 默认 deny incoming，漏了这条隧道建得起来但包进不来
```

`tailscaled` 由 systemd 托管、默认 enable；客户端（Windows / macOS）装好登录同一账户即可，Windows 服务 `StartType=Automatic`。日常不用手动启动，只有手动「退出」客户端才会断开隧道。

### 连接

```bash
ssh root@YOUR_TAILNET_IP
scp -r publish/ftdeploy root@YOUR_TAILNET_IP:/root/ftdeploy
```

`YOUR_TAILNET_IP` 在 `tailscale status` 里查。

### 远端 Codex（可选）

Codex / Qoder 这类客户端把服务器当远程开发环境时，对远端的要求不同：

- **Qoder**：只要 SSH 通即可。
- **Codex**：codex-managed 连接会在远端拉起 `codex app server`，远端必须装好 Codex CLI 并让它在 login shell 的 `PATH` 里，否则 SSH 认证通过之后仍然连不上：

  ```bash
  curl -sL -o /tmp/c.tgz "https://gh-proxy.com/https://github.com/openai/codex/releases/latest/download/codex-x86_64-unknown-linux-musl.tar.gz"
  tar xzf /tmp/c.tgz -C /tmp
  install -m 755 /tmp/codex-x86_64-unknown-linux-musl /usr/local/bin/codex
  apt-get install -y bubblewrap   # 缺它 app-server 启动即报 could not find bubblewrap
  ```

  认证二选一：把本机 `~/.codex/auth.json` 复制到远端 `/root/.codex/auth.json`（600），或在远端跑 `codex login`。本机重新登录后远端副本不会自动更新，需要重新复制。远端 Codex 以 root 身份运行，沙箱只约束它自己的命令范围，不会阻止它碰 `/opt/fasttranslation`。

- **Windows 客户端**：系统自带的 OpenSSH 会检查私钥 ACL，只要文件对 `Authenticated Users` 可读就拒绝加载（`UNPROTECTED PRIVATE KEY FILE`）。用 `icacls <key> /inheritance:r /grant:r "*<SID>:(R)"` 收窄；Git Bash 自带的 ssh 不做这项检查，容易误判为「密钥没问题」。

- **BaoCode**：连接远程主机时需要与客户端版本匹配的 `baocode-server`，版本号和下载地址见客户端 `remote/servers.json`。服务器解析不了 `dl.baocode.dev` 时会报 `The BaoCode server for Linux x64 could not be downloaded`；本机下载后校验 `sha256`，解压放到 `/root/.baocode-server/<版本号>/baocode-server`（755）即可。2026-11-18 已在服务器上通过 `/etc/systemd/resolved.conf.d/99-ft-dns.conf` 把 DNS 改为 `223.5.5.5` / `119.29.29.29` 并在 `FallbackDNS` 留了 `1.1.1.1` / `8.8.8.8`，阿里云内网默认解析器（`100.100.2.136`）对这类境外域名会失败。

### 验证

验证方法仍然是「门口被丢 / 机器自己拒绝」两分法：临时在机器上起监听，再从本机探测：

```bash
ssh root@YOUR_TAILNET_IP 'nohup timeout 40 python3 -m http.server 443 --bind 0.0.0.0 >/dev/null 2>&1 &'
# 本机对 22/80/443/3000/3389/8888/23404 各发一次 TCP 连接：
#   OPEN     = 安全组放行，且机器有人监听
#   REFUSED  = 安全组放行，但机器无监听（秒回 RST）
#   超时     = 包在阿里云门口就被丢掉
```

公网侧 22 现在应当恒为「超时」；Tailscale 通道单独用 `tailscale ping YOUR_TAILNET_IP` 验证，直连时返回 `pong ... via <ip>:41641`，走中继则会显示 `via DERP(...)`。

### Workbench 与 Tailscale 的 100.64 网段冲突

阿里云 Workbench 的来源 `100.104.0.0/16` 落在 Tailscale 视为自家的 `100.64.0.0/10` 网段里。`tailscaled` 会在 `ts-input` 链顶部插入 `DROP !tailscale0 100.64.0.0/10`，于是 Workbench 的 SSH SYN 到达网卡后被丢掉——安全组放行、ufw 放行，抓包能看见 SYN，服务器却不回 SYN-ACK。

修复方式是在 `ts-input` 顶部插一条 `100.104.0.0/16` 的 ACCEPT，并挂到 `tailscaled.service` 启动之后执行：

```bash
/usr/local/bin/ft-tailscale-workbench-allow.sh    # 幂等;install.sh 已装为 drop-in 的 ExecStartPost
iptables -L ts-input -n | sed -n '3p'             # 第一行规则应为 100.104.0.0/16 -> ACCEPT
```

`install.sh` 会安装 `ft-tailscale-workbench-allow.sh` 与 `tailscaled.service.d/workbench.conf`。`tailscaled` 每次重启都会重建 `ts-input`，所以规则不能只手工加一次。

## 备份与恢复

管理台「网关健康」从服务端读取实时主库、WAL、磁盘可用空间和进程写入指标。各表空间及日增长来自每日备份，不在网关请求里扫描主库。随服务端和管理台一起更新 `/usr/local/bin/ft-backup.sh`；原定时任务不变。使用支持 `-json` 和 `dbstat` 的系统 sqlite3，缺少模块时表分布不可用，但不影响原件和异地备份。

默认的本地备份通过完整性检查并压缩成功后，脚本向 `/var/lib/fasttranslation-health` 原子写入纯汇总（目录 0750、文件 0640，属组取自数据库文件）。服务账号只需读取摘要，不要放开备份目录。北京时间每天保留最后一次，14 个循环槽位；日期不连续不计算日增量。第一次采样前显示未采集，超过 36 小时提示核查；本地成功不代表异地备份完成。使用自定义数据库路径时，需显式设置 `FT_HEALTH_DIR` 为数据库绝对路径加 `.health`，指定运维账号管理的独立目录。回退旧脚本或服务无需改数据库。

```bash
/usr/local/bin/ft-backup.sh        # 手动备份
ls -lh /var/backups/fasttranslation
```

恢复:

```bash
systemctl stop fasttranslation
# WAL/SHM 是旧库的旁路文件；留着会被 SQLite 当成新库的一部分重放，恢复出来的数据是两份混在一起。
rm -f /var/lib/fasttranslation/fasttranslation.db-wal \
	/var/lib/fasttranslation/fasttranslation.db-shm
gunzip -c /var/backups/fasttranslation/fasttranslation-<stamp>.db.gz \
	> /var/lib/fasttranslation/fasttranslation.db
chown ftserver:ftserver /var/lib/fasttranslation/fasttranslation.db
chmod 600 /var/lib/fasttranslation/fasttranslation.db
systemctl start fasttranslation
```

### 异地加密备份（可选，默认关闭）

默认的 `/var/backups/fasttranslation` 与数据库在同一台 ECS 上：整机或云盘丢失时两份一起没。启用后，`backup.sh` 会额外用 age 加密并上传到 OSS，服务器只保存公钥，OSS 上只有密文。

1. 在本机生成 age 密钥（私钥不要放服务器）：

   ```bash
   age-keygen -o ft-backup-age.key
   # stderr 会打印 age1... 公钥
   ```

2. 建一个私有 OSS Bucket（建议与 ECS 同地域），给一个 RAM 用户只授予该 Bucket 下 `FT_OSS_PREFIX/*` 的 `oss:PutObject`；建议开启版本控制与 90 天生命周期。

3. 填 `/etc/fasttranslation/backup.env`（600）：

   ```bash
   FT_BACKUP_OFFSITE=1
   FT_BACKUP_AGE_RECIPIENT=age1...
   FT_OSS_BUCKET=your-private-bucket
   FT_OSS_ENDPOINT=oss-cn-hangzhou.aliyuncs.com
   FT_OSS_PREFIX=fasttranslation
   FT_OSS_ACCESS_KEY_ID=...
   FT_OSS_ACCESS_KEY_SECRET=...
   ```

4. 先演练（只加密、不上传）：

   ```bash
   FT_BACKUP_OFFSITE_DRY_RUN=1 /usr/local/bin/ft-backup.sh
   ```

5. 正式跑一次，确认日志里出现 `offsite backup uploaded: oss://...`。成功上传还会写 `/var/backups/fasttranslation/.offsite-ok`（600）；`ft-monitor.sh` 每小时检查它，超过 `FT_BACKUP_MAX_AGE_HOURS`（默认 36）没更新就告警。本地备份再新也不能证明 OSS 上有可恢复的副本。

从异地副本恢复：

```bash
age --decrypt -i ft-backup-age.key -o fasttranslation.db.gz fasttranslation-<stamp>.db.gz.age
gunzip -c fasttranslation.db.gz > /var/lib/fasttranslation/fasttranslation.db
chown ftserver:ftserver /var/lib/fasttranslation/fasttranslation.db
chmod 600 /var/lib/fasttranslation/fasttranslation.db
```

异地失败不会删本地备份：本地仍保留 14 天，脚本以非零退出，错误留在 `/var/log/ft-backup.log`。私钥丢失则异地副本无法恢复，务必离线备份私钥。启用后若超过 36 小时没有成功上传，`ft-monitor.sh` 会单独报一条异地备份告警，不会被本地备份的正常状态盖住。

## 监控与告警

### 运营后台 → 网关健康 → 服务器健康

- [采集器](ft-host-health.py)依赖 Python 3 和 `flock`。按 [install.sh](install.sh) 安装两份 Python 脚本，使用 `install -d -m 2750 -o caddy -g ftserver /var/lib/fasttranslation-host` 创建摘要目录。把[定时任务](fasttranslation-monitor.cron)中两条 caddy 任务合入现有配置，保留已有业务任务。入口巡检依赖官网脱敏访问日志。
- 先核对 `current.json`、`history.json`、`security.json` 的属组为 ftserver、权限为 0640、时间随任务更新。资源约每 10 秒采样，趋势每分钟保存，安全巡检每两分钟运行。服务端只读这三份文件，无须访问原始日志。旧机器已有的历史数据不会回填。
- 同步服务端与后台页面（含 `server-health.js` 和 `server-health.css`），使用管理员会话检查 `/admin/#gateway` 的资源、趋势和安全摘要。未授权接口请求应被拒绝。采集失败或过期时检查 cron、日志配置、目录属组和时钟。回退时还原配套页面、服务端、脚本及 cron，保留数据库和原始日志。

### 用户转化与留存

1. 先验证数据库备份与服务端，再替换配套官网和管理台资源。数据库初始化幂等新增 `distribution_daily`、`distribution_receipts`、`distribution_downloads` 和 `distribution_day_visitors`，旧版可忽略。核对管理员访问 `GET /api/v1/admin/growth?days=30` 返回汇总，未授权请求被拒绝。官网统计和概览共用 `/site-stats` 的 `transfer`。未授权发布新客户端前，历史安装与首次打开保持缺测。账号转化及留存能从现有注册、实收和网关记录计算。
2. 需要估算官网完整传输时，在安装包域名为 CDN 设置忽略 `ftdl` **缓存键**，同时在请求日志保留这个参数。核实带参数的正式链接仍允许 200 和 206，共用原有缓存，不更改安装包内容、签名或更新清单。只在获得授权后启用对应的实时日志服务。只收集所需字段并限制权限和保留期，不给应用或管理台云账号权限。
3. 按[阿里云实时日志字段](https://help.aliyun.com/zh/cdn/user-guide/fields-in-real-time-logs)提供 `domain`、`method`、`uri`、`uri_param`、`return_code`、`body_bytes_sent` 和 `sent_http_content_range`，为 `domain` 和 `method` 建字段索引。普通访问日志若只有含响应头的大小，不可作为完整传输凭证。请求参数缺失、包大小不符、未知域名、HEAD 和不明确的分段均跳过。导入器只把编号、版本、包大小、起点和长度提交到 `127.0.0.1:5080`，不转发原始日志。
4. 在主机专用虚拟环境 `/opt/fasttranslation-sls` 安装经审核的 [aliyun-log-python-sdk](https://github.com/aliyun/aliyun-log-python-sdk)。只读凭据仅能查询对应日志库。先用进程环境测试 `FT_SLS_ENDPOINT`（区域域名，省略协议）、`FT_SLS_PROJECT`、`FT_SLS_LOGSTORE`、`FT_SLS_ACCESS_KEY_ID`、`FT_SLS_ACCESS_KEY_SECRET`，临时授权还需 `FT_SLS_SECURITY_TOKEN`。管理令牌沿用本机生产配置，不作为命令参数。`--manifest` 读取发布流程已经验签的 v2 清单，导入器只检查结构与版本大小，不独立验签。

```bash
# 默认只预览数量。离线 JSON Lines 也可以经标准输入读取，无需 SLS SDK。
/opt/fasttranslation-sls/bin/python3 -I -B /usr/local/bin/ft-downloads.py --sls \
  --manifest /var/www/fasttranslation-updates/v2/version.json --minutes 120
python3 -I -B /usr/local/bin/ft-downloads.py --package 1.5.15=51241232 < "$NDJSON"
```

5. 预览通过再启用。把上述 `FT_SLS_*` 值写成 JSON 对象，使用原子替换放到 `/etc/fasttranslation/downloads.json`，文件归 root、权限 0600、不可使用符号链接。该文件存在即启用配套任务，不要提前放空文件。发布新版本时可增加 `"packages": ["1.5.15=51241232"]` 字段，核对旧版正式包大小后保留七天，适配跨版本续传。临时授权应在过期前轮换。配置和原始日志都不能入仓。
6. [导入器](ft-downloads.py)每十分钟回查两小时。重叠窗口可重放，日志检查 `rows`、`valid`、`batches` 和 `newlyCompleted`。补导时沿用相同配置，指定 `--settings /etc/fasttranslation/downloads.json --sls --manifest /var/www/fasttranslation-updates/v2/version.json --minutes 10080 --apply`，最长七天。超过十万行时分小窗口或用离线标准输入分批。结果按点击日回写，浏览器保存成功无法从日志验证。没有匹配传输时后台显示“—”。本机合成回归用 `python -B tools/qa/check-downloads.py`。
7. 停用时先移出配置文件，停掉下载日志推送，再按需还原页面和服务，保留数据库。下载链接不依赖统计接口成功。客户端统计关闭后不再补报，已有匿名汇总不反查个人。完整口径与数据保留见[运营指标](../docs/superpowers/specs/2026-12-17-admin-metrics.md)第十节。

### 定时任务

`install.sh` 会安装 `/etc/cron.d/fasttranslation-monitor`。

| 任务 | 频率 | 检查 |
|---|---|---|
| `ft-host-health.py` | 每分钟启动，采 6 次 | 服务器内存、CPU、主网卡与磁盘，写当前值和趋势 |
| `ft-web-watch.py` | 每 2 分钟 | 翻译站近 5 分钟 HTTP 统计和异常告警 |
| `ft-downloads.py` | 配置后每 10 分钟 | 读取近两小时安装包传输区间，用 `flock` 限定单实例 |
| `ft-probe.sh` | 每 15 分钟 | 专用账号登录 → 真实 `/v1/chat/completions` → 200 且译文非空；抓百炼 Key 失效、网关/记账坏掉 |
| `ft-monitor.sh check` | 每小时 | 最新备份 >36h、`/var/lib/fasttranslation` 磁盘 >85%、今日网关已结算与待核对合计 ≥ 预算 80% |
| `ft-monitor.sh digest` | 每天 09:00 CST | 新增注册、30 天活跃、昨日请求/字符/成本、今日已结算与待核对金额、`usage_events` 最早月份 |

告警发到飞书群机器人：进入失败态发一次，持续失败每 6 小时提醒，恢复时补一条。状态文件在 `/var/lib/fasttranslation-monitor/`。

### 首次配置

1. 飞书群 → 群设置 → 群机器人 → 添加「自定义机器人」；安全设置选「自定义关键词」，关键词填 `FastTranslation`。复制 webhook。
2. 填 `/etc/fasttranslation/monitor.env`（`install.sh` 首次安装会从 `deploy/monitor.env.example` 复制，权限 600）：
   - `FT_PROBE_PASSWORD`：用 `openssl rand -hex 16` 生成；
   - `FT_FEISHU_WEBHOOK`：上一步复制的地址。
3. 创建探针账号（注册 → standard 10 年 → 验证登录）：
   ```bash
   bash /usr/local/bin/ft-provision-probe.sh
   ```
   生产开着 `RequireEmailVerification` 时，注册要带一次性验证码，脚本会直接报 `code_missing`：
   - 探针邮箱填一个你能收信的地址（`FT_PROBE_EMAIL`）；
   - `curl -X POST http://127.0.0.1:5080/api/v1/auth/code -H 'Content-Type: application/json' -d '{"email":"<探针邮箱>"}'` 收码；
   - 把码填进 `monitor.env` 的 `FT_PROBE_CODE`，再跑上面的脚本，跑完删掉 `FT_PROBE_CODE` 这一行。
   账号已存在时注册返回 409，脚本继续升档并验证登录，不需要验证码。
4. 手工跑一次，确认飞书群收到：
   ```bash
   /usr/local/bin/ft-probe.sh
   /usr/local/bin/ft-monitor.sh digest
   ```
   调试时可设 `FT_DRY_RUN=1`，只打印不发送。
5. 云监控（可选，但整机挂了只有它能在服务器之外报警）：
   - 报警联系人：手机号 + 邮箱，建联系组；
   - 站点监控：`https://fttranslation.cn/health`，5 分钟，状态码非 200/超时告警；**域名备案与 Caddy 启用后再加**，不要用 `https://IP`（证书不匹配）；
   - ECS 主机监控：CPU >80%、磁盘 >85%；内存/磁盘可能需要云监控插件，没有插件就靠 `ft-monitor.sh` 的 `df` 检查。

### 手工操作

```bash
/usr/local/bin/ft-probe.sh
/usr/local/bin/ft-monitor.sh check
/usr/local/bin/ft-monitor.sh digest
tail -f /var/log/ft-monitor.log
```

`ft-probe.sh` 和 `ft-monitor.sh` 都从 `/etc/fasttranslation/monitor.env` 读配置；真实 webhook 和探针密码只放那里，不进仓库。`ft-monitor.sh` 用 `sqlite3 -readonly` 读生产库（WAL 下不阻塞写入），并用 `jq` 读 `appsettings.Production.json` 里三个预算桶的键——`Server:Gateway:DailyBudgetMicros`（免费）、`PaidDailyBudgetMicros`（会员非语音，仅监控告警，不做网关熔断）、`Speech:DailyBudgetMicros`（免费语音）——逐桶比对今日成本，`0` 表示该桶不设上限；某个键缺失时告警「无法比对」而不是当作不限——缺键等于这一桶没在监控。`bootstrap.sh` 会安装 `jq`。

成本账版本需要同时更新服务端和 `ft-monitor.sh`。先确认服务启动并完成 SQLite 结构升级，再执行新脚本的检查和摘要。回退时使用目标服务端版本配套的脚本。暂停更新期间的实际支出按供应商账单核对。

后台概览单列今日待核对金额。跨日待核对明细用 `GET /api/v1/admin/gateway/reconciliation` 查询。按上游标识、时间和来源核对已出账费用后，用 `POST /api/v1/admin/gateway/reconciliation/{id}/resolve` 登记费用。两条管理接口沿用 `X-Admin-Token` 认证，使用受保护的请求头文件传入令牌。只有供应商确认未计费时才登记零，暂时查不到账单的明细继续保留。

## 运营后台

`admin/` 是一个没有任何构建步骤的静态页：登录后看概览、7/30 天用量、账号（改套餐 / 禁用）、激活码（生成 / 作废）和网关健康。它由 `install.sh` 复制到 `/var/www/fasttranslation-admin`，Caddy 用独立的 `/admin/*` root 提供，和官网的整目录同步互不影响。

访问 `https://<域名>/admin/`，令牌是 `/opt/fasttranslation/appsettings.Production.json` 里的 `Server:AdminToken`。页面只把令牌放在当前标签页的 `sessionStorage`，关闭标签即清除；请求走同域的 `/api/v1/admin/*`，服务端按 IP 限制每分钟 20 次。令牌是共享密钥：轮换时改配置并重启服务，所有已打开的后台会立即失效。

Caddy 对后台额外加了 `Cache-Control: no-store`、`Content-Security-Policy`（只允许同源脚本/样式/请求）、`X-Frame-Options: DENY`、`Referrer-Policy: no-referrer` 和 `X-Robots-Tag: noindex`；`site/robots.txt` 也写了 `Disallow: /admin`。想再加一层遮挡，可按 `deploy/Caddyfile` 里的注释启用 Basic Auth —— 它不能替代后台令牌。

**已填好的 `/etc/caddy/Caddyfile` 不会被 `install.sh` 覆盖。** 第一次升级到带后台的版本时，`install.sh` 会提示 `/admin` 路由缺失；把 `deploy/Caddyfile` 里的 `redir /admin` 与 `handle_path /admin/*` 两段合并进现有配置，或者用 `FT_FORCE_CADDYFILE=1 bash install.sh` 重新铺模板（会覆盖手改）。

## 自动更新清单

桌面发版使用[发布手册](../docs/playbooks/release-and-installer.md)和[统一入口](../tools/qa/release.py)。官网及更新清单的切换独立于应用服务部署，不要为更新桌面版本运行 `install.sh`。

- 只允许更新仓 `main:v2/version.json` 与 ECS `/var/www/fasttranslation-updates/v2/version.json` 两个正式目标。审阅前确认 v2 目录存在、当前两源可读，先核对 Pages 生效，再切 ECS。
- 旧的 `/updates/version.json` 和更新仓根 `version.json` 保持原始字节。每次写入 v2 前后都要逐源比对旧路径与发布前备份。缺失或异常时先查部署和回滚记录，不用新清单填补旧路径。
- 安装包和图片走私有 OSS 与 CDN。官网部署排除 `assets/img/` 和安装包，保持 `/admin/`、API、服务配置和 Caddy 不变。

## 升级

升级就是再跑一遍 `install.sh`:它会自己停服务、拷完再启动(不要手写 stop/cp/start —— 边跑边拷会撞上面那条 Text file busy)。上传目录的铺法与首次部署相同,产物用最新的 `publish/server-linux`:

```bash
bash deploy/build-server.sh
rm -rf /root/ftup && mkdir -p /root/ftup
cp deploy/bootstrap.sh deploy/install.sh deploy/go-live.sh deploy/fasttranslation.service \
   deploy/Caddyfile deploy/backup.sh deploy/fasttranslation-backup.cron deploy/fasttranslation-logrotate \
   deploy/backup.env.example \
   deploy/ft-alert.sh deploy/ft-probe.sh deploy/ft-monitor.sh deploy/ft-web-watch.py deploy/ft-host-health.py deploy/ft-downloads.py \
   deploy/provision-probe.sh deploy/fasttranslation-monitor.cron \
   deploy/ft-tailscale-workbench-allow.sh deploy/tailscaled-workbench.conf \
   deploy/monitor.env.example /root/ftup/
cp -r publish/server-linux /root/ftup/server
cp -r site /root/ftup/site
cp -r admin /root/ftup/admin
tar czf /root/ftup.tgz -C /root/ftup .
scp /root/ftup.tgz root@YOUR_TAILNET_IP:/tmp/
ssh root@YOUR_TAILNET_IP 'rm -rf /root/ftdeploy && mkdir -p /root/ftdeploy && tar xzf /root/ftup.tgz -C /root/ftdeploy && bash /root/ftdeploy/install.sh'
```

`/opt/fasttranslation/appsettings.Production.json` 不在上传目录里,升级不会覆盖服务器上的生产配置。

数据库结构变更由服务端启动时的 `ServerDatabase.Initialize()` 负责。升级前先跑一次备份 —— SQLite 的 `ALTER TABLE` 一旦写坏没有回退路径。

## 日志

```bash
journalctl -u fasttranslation -f          # 应用
journalctl -u caddy -f                    # Caddy(证书申请失败看这里)
cat /var/log/ft-backup.log                # 备份
tail -f /var/log/ft-monitor.log           # 合成探测、资源检查与每日摘要
```

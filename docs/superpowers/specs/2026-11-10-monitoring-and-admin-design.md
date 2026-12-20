# 运维接口与轻量管理后台 — 设计规格

> 状态：草案（2026-11-10）
> 关联：内部账号与计费设计（含定价与成本，不入公开仓）§5 阶段 2、§9 后端选型。
> 本文只写可公开的接口契约与行为。预算金额、成本、告警阈值与防刷细则不在这里，见内部实现计划与生产配置。

## 1. 目标与非目标

目标：单操作员用 `X-Admin-Token` 和同域静态页面，完成账号查询、套餐变更、封禁/启用、激活码管理，并看到注册、活跃、用量与网关健康数据。

非目标：

- 多操作员、角色权限、审计表（先用结构化日志）；
- 单独调整某个账号的额度（额度按套餐档位计算，改额度需要新的 schema 决策）；
- 实时大屏、图表库、Prometheus/Grafana/APM、移动 App；
- 桌面客户端不调用管理接口。

## 2. 认证与暴露面

- 所有 `/api/v1/admin/*` 端点要求请求头 `X-Admin-Token`。服务端用常量时间比较；`Server:AdminToken` 为空时管理面整体关闭（返回 403 `admin_forbidden`）。
- 管理端点按客户端 IP 限流，超限返回 429；限额可配置，默认值见服务端配置。人数快照查询和事件流入口分别独立计数，不挤占人工管理操作额度；事件流另限制授权并发连接数，见[在线与记账活跃](2026-12-17-admin-metrics.md#六v222-增量在线与记账活跃)。
- 管理页面与 API 同源。页面本身不包含 token；操作员在页面里粘贴 token 后存 `sessionStorage`，关闭标签即清除。token 不进 URL、不写 `localStorage`。
- 页面路径 `/admin` 不链接进公开站点，`robots.txt` 禁止抓取，响应带 `noindex`。
- Basic Auth 为可选项，默认关闭；开启时只保护 `/admin*` 页面路径，不保护 `/api/v1/admin/*`，所以 `curl` 调 API 仍只需要 `X-Admin-Token`。
- 管理日志不记录 token、密码、生成的激活码；不记录用户翻译文本。

## 3. 端点

### 3.1 已有（保持不变）

| 方法 | 路径 | 说明 |
|---|---|---|
| `GET` | `/api/v1/admin/metrics` | 账号总数、按套餐分布、30 天活跃数 |
| `POST` | `/api/v1/admin/accounts/{email}/plan` | 改套餐；`days` 为 null 保留到期时间、0 表示永久、正数表示相对天数 |
| `POST` | `/api/v1/admin/codes` | 批量生成激活码，一次最多 200 张；响应是这批码的唯一一次批量返回，未兑换的码可在 `GET /codes` 里找回 |
| `GET` | `/api/v1/admin/codes?status=&limit=&offset=` | 激活码分页；`status` 为 `open`/`used`/`revoked`/`all`，默认 `open` |
| `POST` | `/api/v1/admin/codes/{code}/revoke` | 作废未兑换的码；幂等 |

响应字段沿用现有 `AdminMetricsResponse`、`MessageResponse`、`CreateCodesResponse`、`RedeemCodePageResponse`。

补差价升级复用 `POST /admin/accounts/{email}/plan` 并传 `days: null`：只切换套餐、保留到期时间；`usage_monthly` / `usage_daily` 不动，所以本周期已用字符继续从新套餐额度里扣，不重置。差价由运营在站外收取，服务端不计算金额。后台页面对生效中的 Lite / Pro 账号分别显示「升级 Pro」「升级 Max」入口；套餐的传输名仍是 `light`（Lite）、`standard`（Pro）与 `max`（Max），显示名与存储值不混用。

### 3.2 新增

#### `GET /api/v1/admin/usage?days=`

`days` 默认 7，范围 1–30。按 UTC 日统计。

```json
{
  "days": 7,
  "fromUnix": 1762790400,
  "toUnix": 1763395200,
  "total": { "requests": 0, "chars": 0, "tokensIn": 0, "tokensOut": 0, "costMicros": 0 },
  "bySource": [
    { "source": "gateway", "requests": 0, "chars": 0, "costMicros": 0 }
  ],
  "byDay": [
    { "day": "2026-11-10", "requests": 0, "chars": 0, "costMicros": 0 }
  ],
  "buckets": [
    { "source": "gateway", "costMicros": 0, "budgetMicros": 0, "pendingCostMicros": 0 },
    { "source": "gateway_paid", "costMicros": 0, "budgetMicros": 0, "pendingCostMicros": 0 },
    { "source": "speech_free", "costMicros": 0, "budgetMicros": 0, "pendingCostMicros": 0 }
  ]
}
```

- `costMicros` 与 `budgetMicros` 以微元为单位（`1e-6` 元），保持整数账本。
- 用量与网关成本估算按 UTC 日和来源匿名聚合。网关按上游用量估算成本，不读取供应商账单、不等同实扣。管理页把所选窗口的用量、估算与今日预算分开展示，并提供百炼官方账单入口。注销清理个人流水，不影响匿名汇总及受限来源的预算。活跃账号只统计仍有个人流水的账号。
- `buckets` 只列日预算来源：`gateway`、`gateway_paid`、`speech_free`。按 UTC 日展示已入账的估算 `costMicros`、待核对的估算 `pendingCostMicros` 和预算上限 `budgetMicros`。预算为 `0` 时该桶不限；运行时熔断还包含在途预留。免费语音无待核对账目。
- `bySource[].source` 分别包含免费、会员的非语音 `gateway` / `gateway_paid`，以及免费、会员的语音 `speech_free` / `speech_paid`；`speech` 仅表示历史未拆分语音。会员语音按开场的有效套餐归类，不受免费语音的日预算影响，继续消耗自身套餐月额度，受会话时长与独立语音并发池约束。业务调度头不构成新记账来源。
- `bySource` 是所选窗口的汇总，历史不回填、不中途重新分类。切换开始时当日新的免费语音桶从零统计，历史混合行仍计入总估算但不参与新的免费语音预算。

#### `GET /api/v1/admin/gateway/reconciliation?limit=&offset=`

返回待核对账目的数组，按发起时间与 `id` 排序。默认 50 条，最多 200 条。每条含有 `id`、`source`、`startedAtUnix`、`estimatedCostMicros` 和可为空的 `upstreamRequestId`。跨日账目仍可查询。账目只记录成本与对账标识。

#### `POST /api/v1/admin/gateway/reconciliation/{id}/resolve`

从供应商账单确认实际费用后，提交 `{"costMicros":0}` 或相应微元整数。零表示确认未产生费用。成功返回 200 `{"message":"gateway_charge_resolved"}`。重复提交相同金额不重复入账，重复提交不同金额、单号未知或该笔尚在发送时返回 409 `reconciliation_conflict`。缺少金额、负数或高于 `2147483647` 微元返回 400 `cost_invalid`。有费用时追加到请求发起日的匿名账本，个人用量、请求数和字符数均不追加。

#### `GET /api/v1/admin/overview?from=&to=`

运营概览按北京时间汇总注册、短窗与每日记账活跃、有效权益、成熟注册队列和已核实订单收款。与原有 /metrics 和 UTC 用量独立。字段、缺失语义、收款确认的可选分类和回退方式见[指标与埋点清单](2026-12-17-admin-metrics.md)。

#### `GET /api/v1/admin/site-stats?days=`

独立于账号和网关用量，管理端只读北京日汇总。官网通过同源 `POST /api/v1/site/events` 上报匿名事件，不能读取管理数据。首次归因、去重、下载点击与统计起点见[官网统计](2026-12-17-admin-metrics.md#七官网统计独立于桌面账号)。

#### `GET /api/v1/admin/presence`

与概览共享 `asOfUnix`、`onlineUsers`、`active5m` 的计算规则。前者人数依据已认证桌面端 `POST /api/v1/account/heartbeat` 的两分钟有效心跳，后者依据五分钟网关记账，两者可以独立为零。管理页只读取聚合；客户端不调用管理端点。详见[在线口径与生命周期](2026-12-17-admin-metrics.md#六v222-增量在线与记账活跃)。

#### `GET /api/v1/admin/accounts?query=&plan=&effectivePlan=&limit=&offset=`

- `query` 为邮箱前缀匹配，不做通配符注入；`limit` 默认 50、上限 200；`offset` 用于翻页。
- `plan` 可选，按存储套餐过滤（`free` / `light` / `standard` / `max`；显示名分别是免费 / Lite / Pro / Max）。
- `effectivePlan` 取值相同，但按查询时生效的档位过滤；两者同时传入取交集。管理页默认用后者，过期归免费，永久授权按原档，含禁用账号。先过滤再计数和分页。

```json
{
  "total": 0,
  "items": [
    {
      "email": "user@example.com",
      "plan": "free",
      "effectivePlan": "free",
      "planExpiresAt": null,
      "disabled": false,
      "createdAt": 0,
      "lastSeenAt": 0,
      "monthlyChars": 0
    }
  ]
}
```

- `effectivePlan` 已把过期付费折算回 `free`；`plan` 保留数据库里的原始值。
- `lastSeenAt` 取该账号设备的最大 `last_seen_at`；`monthlyChars` 取该账号当前个人周期的 `usage_monthly`。周期从账号开通日（免费档为注册日，付费档为首次激活日）起算，每满一个自然月归零；有效期内续费或升级不移动周期起点。
- 按 `created_at DESC, email ASC` 排序。

#### `POST /api/v1/admin/accounts/{email}/disable` / `enable`

- 幂等；成功返回 200 `{"message":"account_disabled"}` 或 `{"message":"account_enabled"}`。
- 未知邮箱返回 404 `{"error":"account_missing"}`。
- 语义见 §4。

#### `GET /api/v1/admin/diagnostics`

```json
{
  "startedAtUnix": 0,
  "uptimeSeconds": 0,
  "gateway": {
    "requests": 0,
    "failures": 0,
    "byReason": { "rate_limited": 0 },
    "lastFailureAtUnix": null,
    "lastFailureReason": null
  },
  "speech": {
    "requests": 0,
    "failures": 0,
    "byReason": {},
    "lastFailureAtUnix": null,
    "lastFailureReason": null
  },
  "database": { "sizeBytes": 0, "walBytes": 0 }
}
```

- 计数器是进程内状态，重启清零；不持久化，也不写用户文本。
- 数据库健康为 `database.health` 增量字段，旧 `sizeBytes/walBytes` 与网关、语音计数不变。沿用管理鉴权、限流，仅手动请求，响应不缓存，不返回路径、SQL、访客或账号。旧服务端、无权限、缺样本与读取失败显示不可用，不能当作健康或零。
- 实时空间：主库与 WAL 分列，并显示两者合计和数据库所在卷可用/总容量，不把共享内存、备份文件算进主库。最近一次本地备份以一致快照、完整性检查和压缩成功后原子发布的摘要为准；超过 36 小时提醒。不把本地成功当作异地上传或恢复成功。
- 空间历史：按北京时间每天保留最后一份有效备份摘要，滚动 14 天。日增长是相邻北京日的未压缩快照大小之差，允许负数，遇缺日不跨日计算。表空间为同一快照上 dbstat 统计的业务表及其索引页，排除内部表与空闲页，不扫描线上主库。采样模块不可用时仍可看备份时间和规模，不能影响原备份。
- 写入：只观测本服务启动恢复完成后的数据库操作，不含外部脚本。显式事务有行变更且提交成功计一次；自动提交按有行变更的命令计一次。耗时从执行写事务的 BEGIN 或自动提交命令开始，到成功返回，含锁等待。近 60 秒（启动不足时按实际采样秒）显示每秒成功写入；P95 按窗口内最近至多 4096 个成功样本的第 ⌈0.95n⌉ 个排序值，空窗无百分位。
- 锁与失败按启动以来计：驱动执行命令时观测到 BUSY / LOCKED 后重试或最终报错，按命令计一次锁冲突；另列最终锁失败和全部 SQLite 执行失败，后者包含锁失败。不是 OS 等待时间，也不把慢请求推断成锁冲突。不得改动 SQLite 原有等待、重试和事务行为。
- `byReason` 使用现有网关错误 token（如 `rate_limited`、`budget_exhausted`、`quota_exhausted`）。
- HTTP 网关在读请求体之前执行账号限频，并按[文本、截图和文档分池](2026-10-22-fast-translation-design.md#781-同时翻译与语音发送)控制并发。截图在全站满载时可短暂排队，最终拒绝仍返回 `rate_limited`。文本端点重建非流式上游请求并设置输出上限，即使调用方省略该参数也适用。

### 3.3 HTTP 网关回执

文本、图片和 OCR 调用可发送 `X-FT-Request-Id`，值为非零 UUID 的带连字符形式。同一次自动重试使用同一标识。请求通过限流后若已有发送记录，网关返回 409 `request_already_processed` 与 `X-FT-Request-Outcome: already_processed`。明确的上游拒绝仍允许同一请求重试。未带标识的旧客户端仍受额度和成本登记保护。

发送后结果无法确定时，网关返回 `X-FT-Request-Outcome: pending`。上一进程遗留的发送在启动时进入待核对，在进程运行中超过发送与结算期限的记录也进入待核对。后台按发起日暂计估算费用，个人额度释放预留。收到上述两类回执时，桌面端停止当前操作的自动重试和自带 Key 回落。等待供应商核对的记录继续保留。已完成明细保留至少 30 天，清理明细后匿名汇总账仍可查询。网关不保存正文和译文，重试返回状态回执。

## 4. 禁用语义

- `users.disabled = 1` 后：
  - 所有 Bearer 端点返回 401；认证处理器验签后每次查库按 `disabled` 拒绝，所以不用等 access token 过期。
  - 所有 refresh token 立即吊销；启用后用户必须重新登录。
  - 访问令牌绑定登录会话。移除设备结束该设备的会话，改密、找回密码和禁用结束账号既有会话。升级前的旧会话需要重新登录。
- 网关原有的 `403 {"error":"account_disabled"}` 保留为二道防线。
- 禁用/启用本身是幂等的管理动作；重复调用不会报错。

## 5. 页面

- 页面是纯静态文件：`admin/index.html`、`admin.css`、`admin.js`、`overview.css`、`overview.js`、`site-stats.css`、`site-stats.js`，无构建步骤、无第三方脚本。
- 由 Caddy 从独立目录提供；与 `/api/v1/admin/*` 同源。
- 功能：
  - token 登录与退出（`sessionStorage`）；
  - 默认展示运营概览，套餐分布可进入相应账号列表，待审核数可进入订单处理；
  - 官网统计可看近 7/30/90 天访客与下载趋势，按单日或区间查看来源、设备与入口点击；
  - 最近 7/30 天按日用量；
  - 账号搜索、分页、套餐变更、禁用/启用；
  - 激活码列表、生成、作废。
- 安全头：`Cache-Control: no-store`、`X-Frame-Options: DENY`、`X-Content-Type-Options: nosniff`、`Referrer-Policy: no-referrer`、`Content-Security-Policy: default-src 'self'`。
- 数据渲染用 `textContent`，不用 `innerHTML`；不引第三方字体/脚本。

## 6. 客户端 IP 与限流

- 服务端启用 `ForwardedHeaders`：只处理 `X-Forwarded-For` 与 `X-Forwarded-Proto`，`ForwardLimit = 1`。
- 只有直接对端是 loopback（生产中的 Caddy）时才信任这些头；其他对端直接忽略，避免伪造限流键与日志里的 IP。
- `ForwardLimit = 1` 表示取最后一跳；客户端自带的 `X-Forwarded-For` 会被 Caddy 追加在真实 IP 之前，不会成为限流键。
- 认证与管理限流都按还原后的客户端 IP 分区；额度仍按账号/设备计，不按 IP。

## 7. 错误码

| 错误码 | 场景 |
|---|---|
| `admin_forbidden` | 未配置 `AdminToken` 或令牌错误 |
| `plan_invalid` | 套餐字段不是 `free` / `light` / `standard` / `max` |
| `days_invalid` | 天数越界 |
| `count_invalid` | 批量生成数量越界 |
| `status_invalid` | 激活码查询状态未知 |
| `account_missing` | 邮箱不存在 |
| `redeem_code_invalid` | 激活码规范化后为空 |
| `code_missing` | 激活码不存在 |
| `code_already_redeemed` | 已兑换的码不能作废 |

限流拒绝沿用框架的 429，不额外返回 JSON 错误体。

## 8. 兼容性与部署

- 新端点全部是增量；桌面客户端不调用管理接口，不受影响。
- 禁用语义只影响被禁用的账号；正常账号的 token 生命周期不变。
- 管理页面和 `admin/` 目录只在部署时复制；不进入公开站点的 `index.html`。
- Caddy 增加 `/admin*` 路由后才对外提供页面；未部署时页面不存在，API 仍按 token 保护。
- `ForwardedHeaders` 的修改对直连本地开发无影响；生产只信任 Caddy 的 loopback 连接。

## 9. 隐私与公开仓

- 管理接口只返回账号元数据、用量聚合与错误计数，不返回翻译原文/译文。
- 截图与示例数据必须编造，不使用真实账号、邮箱、订单或 Key 片段。
- 告警脚本与页面不包含服务端密钥；凭据只放服务器上的 root-only 环境文件。

## 10. 未决

- 单独调整账号额度：需要 schema 与 Entitlement 决策，暂不做。
- 审计表：单操作员先用结构化日志；多操作员时再建表。
- Basic Auth：部署时决定是否开启；本规格只约定「开启时只保护页面路径」。

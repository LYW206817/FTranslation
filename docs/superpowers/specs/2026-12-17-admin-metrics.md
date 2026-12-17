# Fast Translation 管理台｜指标与埋点清单

第一阶段盘点基线：本地 master `8b4cc95`，只读代码、建表/迁移与测试。v221 只涉及管理页和服务端；v222 增加已登录桌面端心跳（见第六节）。不接外部分析服务，不改支付渠道。与[运维规格](2026-11-10-monitoring-and-admin-design.md)配套。

## 一、现状与边界

- `admin/index.html` → `admin/admin.js` 的 loadMetrics / loadUsage / loadAccounts → `Api/AccountEndpoints.cs` 的 AdminEndpoints → `Storage/AccountStore.cs`。旧 /metrics 是**未禁用账号的存储档**与近 30 天个人流水去重；旧 /accounts 的 plan 过滤存储值、返回 effectivePlan；/usage 读 UTC 匿名成本账，不能还原个人或切成北京时间。以上三个旧口径保留。
- 以下服务端相对路径均在 `server/FastTranslation.Server` 下。时间来自 `Storage/ServerDatabase.cs` 的 NowUnix（UTC 秒），新指标按 UTC+08:00 北京自然日，日区间左闭右开，今天截至查询秒。人按内部账号 id 而非设备、邮箱、IP 去重。日活不能跨日相加当区间人数。
- `AccountStore.DeleteUser` 所在的注销事务会删除账号和个人流水，订单随外键级联删除；只剩匿名 UTC 成本及防重摘要。下表的**存量**均指查询时仍存在的账号，含禁用（停用不抹历史），注销后重算会变化，已删除历史不可回填。现有明细沿用既有生命周期，不另存人级分析副本。无来源或分母为空用 null / 暂不可用；有完整观测且无事件才是 0。

## 二、P0 首版

|用途与可用性|口径、窗口与键|触发点、来源与最少字段|回填与保留|合成验收例|
|---|---|---|---|---|
|估计即时使用量：近 5 分钟记账活跃、日活；已有数据改查询|短窗 (now−300,now] 去重；每天独立去重。不是在线，不包含仅登录、自带 Key 或匿名追账|Gateway/GatewayEndpoints、DashScopeSpeechGateway → AccountStore.RecordUsage 成功写 usage_events(user_id,created_at)；复用，不新增上报|仅存量个人流水，可重算；无新留存|同人两端三次算 1，恰好 300 秒前不算，未来不算|
|当前在线；v222 补已登录客户端心跳|每 60 秒一次，服务端 (now−120,now] 内仍有效的会话按账号去重，含托盘运行|POST /api/v1/account/heartbeat，身份来自 Bearer；只用会话键和服务端接收秒，不用设备登记时间|进程内仅保留各会话最新值，120 秒失效，定时清理；重启清空，不回填|刚登录且收到心跳、未产生用量：在线 1，活跃 0；用量记账后退出：在线 0，活跃 1|
|按生效权益找账号、看分布；原字段直接可用，需改筛选|同一 now，非免费且到期为 NULL 或 > now 按原档，否则免费。邮箱前缀与档位取交集，再计数和分页|Domain/Entitlement.EffectiveTier；AccountStore.SetPlan / ExtendPlan、RedeemStore、OrderStore.Confirm → users(id,plan,plan_expires_at,disabled)。手工赠送、兑换、续费落同一档，不从购买记录推断|当前快照，注销删除；无并存权益行、无完整变更史，不能追溯来源或过去档位|过期 Pro 和免费各 1，免费总数 2，页长 1 有两页；永久赠送 Lite 算 Lite，禁用单独标|
|今日新增与增长趋势；已有数据改查询|按注册日计存量账号，今日独立于选定趋势范围；不是首次活跃|Api/AuthEndpoints 注册 → AccountStore.CreateUser → users(id,created_at)，无需新事件|可重算存量，注销删除|UTC 15:59:59 与 16:00:00 各注册 1 人，分属两个北京日；未使用也计入|
|新增→首付；缺实单分类，需新事实|D 为北京今天，取 [D−14,D−7) 七个已完整观察的注册日。分母为该批存量账号；分子为该批在 [注册秒,注册秒+168h) 内有首次正额实收的账号，按人只计一次。展示分子/分母和百分比，非今日付款/今日注册|users(id,created_at) 与 orders(user_id,status,confirmed_at,amount_cents,receipt_kind)，沿用下行的确认动作；只含订阅订单，不含站外补差、赠送和测试单|完整覆盖起点之前、观察窗有未分类确认或分母为 0 均不可用；明细随注销删除，不回填旧实付|同批 4 人，1 人两次实付、1 人恰在第 168h 支付、1 人仅测试、1 人未付，结果 1/4 = 25%|
|订阅订单实收；缺分类，需补确认事件|人工核验**足额**才计入，人民币分，按确认日而非下单/提交日入账。fulfilled 且 paid 且正额，每订单 id 一次，未付、待审、取消、测试均不计。非全部渠道、非会计收入|Api/OrderAdminEndpoints → Storage/OrderStore.Confirm；复用 orders.id/status/amount_cents/confirmed_at，仅新增 receipt_kind=paid/test，缺省为未知。无支付回调；提交单号已有唯一约束与摘要防重|不可假定旧订单都是真实支付。自启用后首个完整北京日起可算；某日有未分类则该日及包含它的区间总额不可用。仅匿名日汇总长期保留，明细随注销删除|同日 1234 分确认两次、测试 500 分、待审 800 分，实收 ¥12.34；有未知则非 0 而是缺数据|
|退款与净额；缺来源，暂不可用|未来按成功退款确认日累计人民币分，净额=同窗实收−退款，可为负；取消待审不等于退款|当前 OrderStore.Cancel 只取消未开通单。候选：独立可信退款回执，最少订单关联、退款唯一键摘要、确认秒、成功金额分，累计不得超实收；不采支付凭证|不可回填；未接退款渠道，不新建退款写入口。未来只长期保留匿名日汇总，关联明细按订单生命周期|实收 1000 分、两次相同退款 300 分只扣一次，净 700；当前退款与净额均未知|

## 三、P1 候选（首版仅保留待审核总数和入口）

|用途与可用性|口径与来源、最小字段|保留与回填|验收|
|---|---|---|---|
|激活质量：注册 24 小时内首用；已有数据改查|北京注册日存量账号，已观察 24h 后，首次 usage_events(user_id,created_at) 落在注册后 [0,24h) 的人数 / 同批 users(id,created_at)；复用 RecordUsage|存量可重算，注销删除，分母空为未知|2 人中 1 人重复使用，50%|
|审核积压；已有接口直接查总量，时长需改查|OrderStore.Submit 成功写 orders(id,status,submitted_at)；快照时 pending_review 去重计数、最老等待秒数，展示北京时间|仅当前队列，离队后不能重建任意历史快照；按原订单保留|两单等 30/90 秒，积压 2、最长 90；空队列无最长值|

## 四、增量契约、查询与本地回滚设计（实施前）

1. `GET /api/v1/admin/overview?from=yyyy-MM-dd&to=yyyy-MM-dd` 两端包含，缺省近 14 天，成对、最多 90 天、不得晚于北京今天；非法 400。返回快照、固定成熟队列、每日新增/记账活跃/订单实收、可用边界和原因，只给聚合。用量与预算保留独立 UTC 窗口。复用 AdminPolicy、RequireAdminToken 和同域策略；不含邮箱、账号键、IP、设备、正文、媒体、凭证或付款标识。
2. `GET /api/v1/admin/accounts` 新增 effectivePlan，值与 plan 相同，若同时指定则取交集；现有授权字段不增加。总数、排序（注册倒序、同秒邮箱升序）、分页、DTO 共用快照和判断时刻。复用 usage_events 时间索引、orders 用户索引；注册日加 users(created_at) 索引。限制范围，按日分组而非按天循环查。
3. `POST /api/v1/admin/orders/{id}/confirm?receipt=paid|test` 为已有管理确认增加分类，新界面须显式选择，paid 表示核实到账与订单金额完全一致；测试单仍走原开通路径。旧请求不带参数保持兼容、写未知，非法分类 400。不得把用户提交单号当到账。沿用原确认条件更新、权益延展及事务；仅首次从待审核变为已开通时由 SQLite 触发器同步累计匿名日实收及未知笔数，失败整笔回滚。没有第三方回调或退款来源，不模拟。
4. 仅在独立本地 SQLite 测试。升级前停写并用 SQLite Backup 备份一致快照（WAL 模式不单拷主文件）；幂等添加可空列 orders.receipt_kind、日汇总 order_receipt_daily、覆盖起点 order_receipt_coverage、确认触发器和注册时间索引；不推断旧单。回滚优先换回旧服务和静态页，保留增量结构，旧确认按未知处理。物理回退仅在无新增数据的隔离副本恢复原快照；有新写入不能用旧库覆盖，须先保留匿名账和分类。重复初始化不得重置起点或多记账。
5. 已有测试 `AdminEndpointTests`、`OrderEndpointTests`、`AccountStoreTests` 覆盖旧鉴权、限流、分页、单号去重、重复确认、注销与用量。增补上述边界、空数据、不披露、迁移与重启；最后用合成数据从 /admin/ 登录点验，禁止用线上数据做样例。

## 五、实施后的读取约定

- `overview` 日期最早 1970-01-01。快照 `asOfUnix/today/todayNew/onlineUsers/active5m/active30d/pendingReview/totalUsers/plans` 与所选范围无关，30 天沿用个人流水滚动去重。套餐值按 free/light/standard/max 返回；从分布进入账号列表会重读当前权益。
- `days[]` 按北京日期升序返回 `day/newUsers/activeUsers/paidCents/reason`。只对全部可用的天求区间实收。启用当日不计为完整记录日，`firstReceiptDay` 是可查的第一日。选择较短的已覆盖区间可先看到收款，无需等默认 14 天窗口全部覆盖。
- `cohort` 的 `from/to` 都含当日，`registered` 为分母，`converted` 为可空分子。页面按此计算百分比；不会因操作员切换增长趋势而把未满观察期的注册算进来。
- `reason` 为空表示已观测，否则为 `before_coverage`（早于起点）、`unclassified`（旧调用未分类）或 `empty`（空分母）。请求失败不是空数据。退款及净额仍无数值来源。

## 六、v222 增量：在线与记账活跃

- 客户端登录、注册或恢复完成即发一次无正文心跳，此后每分钟一次，使用现有账号连接与会话续签。退出登录、切号、注销或结束进程停止旧循环；隐藏主窗口进入托盘不停止。传输失败下一周期再试，不因心跳接口失败改变业务状态。不得通过应用退出吊销其他设备。
- 服务端校验 Bearer 与绑定会话后返回 204，无有效身份返回 401。心跳不写入 SQLite，不刷新设备登记时间、不占用业务额度、不产生网关用量。查询时复核未撤销、未过期的会话、未移除设备和未禁用账号，多端与续签仍只计一人。登出在服务端成功撤销后即时剔除；断网、异常退出和休眠最迟在最后一个成功心跳满 120 秒时失效。
- 管理概览增加 `onlineUsers`。可见时每 30 秒只轮询受同一管理认证和限流保护的 `GET /api/v1/admin/presence`，只返回 `onlineUsers/active5m/asOfUnix`，不联动重算趋势。缺字段或获取失败不显示为 0。支持心跳的客户端才计在线，不代表有人正在操作；未升级、未登录客户端不计。服务端重启后需等客户端重新上报，当前仅支持单服务实例。
- 兼容与回退：不需要数据库迁移。旧服务端缺少在线字段时，新页面保留已有活跃值，在线显示“暂不可用”且不启动轮询；新客户端收到心跳 404 不改变登录状态。回退到 v221 不需要恢复数据库。

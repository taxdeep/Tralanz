# Phase 2 实施结果签署单（P2-SIGN-OFF）

| 项目 | 内容 |
|---|---|
| 文档编号 | TRALANZ-P2-SIGNOFF-2026-12-30 |
| 实施周期 | 2026-12-29 ~ 2026-12-30（P2.0–P2.6：Manifest 运行时、自定义字段、作业中心、API v1/OpenAPI/API Key、Webhook、通用分步导入、阶段签署） |
| 代码基线 | HEAD `ceda6fe5`（`main`，含 P2.0–P2.5 与两次生产部署记录）；本签署提交为 P2.6（推送触发 pre-push 自动升版 `0.00.00.EZ → 0.00.00.F0`） |
| 版本 | 基线 `VERSION = InformationalVersion = 0.00.00.EZ`；生产 `CITUS_APP_VERSION = 0.00.00.EY`（已推送至 `origin/main`） |
| 结论 | **通过（含登记例外）PASS WITH EXCEPTIONS**：P2.0–P2.5 功能、测试防线、护栏 G1–G7 + G8、5 个 D7 迁移与两次获批生产部署（`EU`、`EY`）全部落地；Phase 2 新 Settings 页面的登录态视觉复核与列表/作业页生产量级 p95 性能复测未执行、P1 遗留的 CoA/JE 600ms 等四项例外仍未收口，如实登记于 §4（不粉饰为通过） |
| 生产变更 | **两次获批部署**：`0.00.00.EU`（P2.1–P2.3 迁移，2026-12-30）、`0.00.00.EY`（P2.4 + P2.5 迁移，2026-12-30 UTC 跨日）；备份、`pg_dump`、release 目录均已留档；无未批准变更；隔离库/临时文件/临时端口已全部清理 |
| 签署附页 | **附页 A（§7，2026-12-31）**：Phase 3 首批前 UI 例外收口复测——隔离克隆库 `citus_p27_ui` 上的登录态视觉 19 页 0%、`tools/ui-perf` 复测、列表/作业页 SQL p95 与 `EXPLAIN`；含 1 项新发现的 JE 列表 SQL 性能例外与生产误登录 5 条记录的更正登记。补记 **§7.8**：修正 Settings 子页导航误高亮、以合成 PO 补拍 `convert-to-expense` 基线（20 页 × 2 = 40 PNG 全 0%），P1 §4.2 登录态视觉全部收口；P3 首批 JE review 列表 SQL 改写 + D7 覆盖索引实测（p95 ≤82.37 ms）；补记 **§7.9**：`0.00.00.F3` 生产部署（JE 列表修复 + D7 索引 + 导航修正，生产 92 迁移） |

---

## 1. 按 §14 顺序完成情况

| 任务 | 状态 | 交付物 / 结果 |
|---|---|---|
| **P2.0** | ✅ 完成 | `1c6365f9`：`Citus.Platform.Core/Modules` 清单契约（`ModuleManifestV1`、`ModuleManifestValidator` M000–M025 + Kahn 拓扑）、5 个首批清单（`core.platform`/`core.company`/`core.jobs`/`core.extension`/`task`）、`ModuleManifestSynchronizer`（仅 `jsonb_set` 写 `manifest` 节点，保留 SysAdmin 键，降级拒绝）、`ManifestCompanyModuleCatalog`、启用前依赖/迁移检查与禁用前数据探测、`/accounting/platform/modules` 与 SysAdmin 清单页、10 个 `settings.*` 权限令牌、护栏 G7 上线、新增 `Tests.Platform` 入 sln；版本 `ER` |
| **P2.1** | ✅ 完成 | `6c533b9d`：`custom_field_definitions`/`custom_field_values` 两张侧车表；`CustomFieldCatalog`（可扩展实体 + 14 个禁入会计真相实体 + 保留键）、定义/值校验器、字段级权限（`read_permission`/`write_permission` 叠加实体令牌）、全量替换语义；`/accounting/custom-fields` 与 `/accounting/custom-field-values` 端点；Settings → Custom Fields 页与 Customers/Vendors 面板；版本 `ES` |
| **P2.2** | ✅ 完成 | `88814a71`：`platform_jobs`/`platform_job_events` 两表；状态机（6 条合法迁移）、退避 `min(10m, 15s×2^(n-1))`、`FOR UPDATE SKIP LOCKED` 抢占 Worker（并发度 2 + 租约 15min 回收 + 心跳续租 + 1s 取消观察）、幂等键唯一索引、`/accounting/jobs` 全套端点、Settings → Background Jobs 页；`IJobHandler` 登记与测试处理器；版本 `ET` |
| **P2.3** | ✅ 完成 | `d04f48bb`：`platform_api_keys` 表（仅存 SHA-256 hash）；`ApiKeyToken`/`ApiKeyScopes`（6 项）/`ApiKeyAuthenticationFilter`/每 key 300 req/min 限流；`/api/v1`（`/me`、customers 读/创建、custom-fields 读、jobs 读/取消）；`/api/v1/openapi.json`（OpenAPI 3.1，`BearerAuth`/`ApiKeyHeader`、`x-required-scopes`）；Settings → API Keys 页；共用 `CustomerCreationService` 补记审计；版本 `EU`；生产部署 `fee04ef5`（含 nginx `/api/v1/` 反代） |
| **P2.4** | ✅ 完成 | `0b144fc0`：`platform_webhook_subscriptions`/`platform_outbox_events`/`platform_webhook_deliveries` 三表；7 事件目录与信封、`X-Tralanz-Signature: t=…,v1=HMAC-SHA256(secret, ts+"."+rawBody)` 常量时间校验、固定退避 `[1m,5m,30m,2h,6h]` 5 次后死信、`WebhookUrlGuard` SSRF 防护（https、DNS 解析后拒绝私有/回环/保留地址、禁重定向）、secret AES-GCM 加密仅创建/轮换返回一次；`PostgresWebhookStore` 兼 `IPlatformEventPublisher`（作业终态与自定义字段值入 outbox）；`/accounting/platform/webhooks` 7 路由、投递 Worker（并发 4/5s 轮询）、Settings → Webhooks 页；版本 `EW` |
| **P2.5** | ✅ 完成 | `dc3bdd07`：`platform_import_batches`/`platform_import_rows` 两表；RFC 4180 CSV 解析（≤5MB/≤5,000 行/≤200 列）、映射校验、`ImportRowEvaluator`（类型/必填/批内重复/既有业务键）、`ImportWorkflow`；`customers`/`vendors` 导入种类经既有 `CustomerCreationService`/`VendorCreationService`；`import.validate`/`import.commit` 作业处理器（批级 advisory lock、行级独立失败继续、取消在当前行后停并保留已导入、失败可重试且仅处理 `valid` 行）；9 条 `/accounting/imports` 路由（同步≤500/异步入队、409 非法行摘要、`Idempotency-Key`、错误 CSV）；Settings → Imports 列表与 `/settings/imports/new` 6 步向导；版本 `EY` |
| **P2.6** | ✅ 完成 | 本签署单；DoD 逐项勾选（§3）并登记例外（§4）；生产部署记录见 §2.2 与设计 §21/§23；回滚锚点与隔离环境清理记录完整 |

**提交范围**：`415edb0b`（Phase 2 设计）→ `ceda6fe5`（部署记录）共 9 个提交（设计 1 + P2.0–P2.5 实现 6 + 部署记录 2）；版本演进 `ER → ES → ET → EU → EW → EY → EZ`（每次 push 由 pre-push hook 自动 bump 并 amend）；远端 `origin/main` 已同步至 `ceda6fe5`，生产运行 `0.00.00.EY`。

---

## 2. 最终验证摘要（签署基线 `ceda6fe5`，2026-12-30 复跑）

| 项 | 结果 | 证据 |
|---|---|---|
| 解决方案 Release 构建 | ✅ **0 Error / 1 Warning**（既有 `CS8602`，`InventoryActivationWizardPage.razor(27,70)`） | `dotnet build backend/Citus.Accounting.sln -c Release --no-restore -p:SkipCssBuild=true` |
| `Tests.Platform`（新） | ✅ **196 通过 / 4 跳过**（Modules、CustomFields、Jobs、ApiKeys、Webhooks、Imports 等套件；4 项 DB 门控用例在隔离库通过） | 本次复跑 |
| `Tests.UI`（bUnit） | ✅ **118/118 通过**（Phase 1 末 91 → +27：CustomFieldsPanel 5、BackgroundJobs 5、ApiKeys 4、Webhooks 6、Imports 7） | 本次复跑 |
| `Citus.Business.Blazor.Tests` | ✅ **84/84 通过**（Phase 1 末 46 → +38：ModuleFlags 4、CustomField 8、Job 5、ApiKey 5、Webhook 8、Import 8） | 本次复跑 |
| `Citus.Accounting.Api.Tests` | ✅ **292/292 通过**（+27 合约用例：ApiV1 9、Webhook 6、Import 12；路由快照 409 → 418 行） | 本次复跑 |
| `Citus.SysAdmin.Api.Tests` | ✅ **278/278 通过** | 本次复跑 |
| 其余单元测试项目 | ✅ 全绿：Domain 4、Application 90、Platform.Core 13、Reports 8、Infrastructure 5、SharedKernel 72、Company 21/1 skip、GL 27/16 skip、AR 9/26 skip、AP 13/29 skip、CompanyAccess 8/26 skip、Identity 0/10 skip、Inventory 0/22 skip（DB 门控） | 本次复跑 |
| `Citus.Accounting.IntegrationTests` | ✅ 隔离克隆库（`citus_app` + 连接级 bypass）**81/81 全通过**（新增 23 例 DB 门控用例：Manifest 4、CustomFields 3、JobCenter 7、ApiKey 3、Webhook 3、Import 3）；本机无数据库时 78 通过、既有 3 个真实库用例失败（非 Phase 2 改动） | 隔离库复跑（历史记录见 §2.3） |
| 护栏 G1–G7 + G8 | ✅ **PASS**：G1 violations=0、G2 13/13、G3 171/171、G4 检查 89 个迁移文件 0 不合规、G5 53 项目（41 approved / 12 legacy / **unknown_roots=0**）、G7 manifests=5 violations=0、**G8 净室扫描 1,803 文件 0 命中**、G6 `0.00.00.EZ` | `bash tools/check-architecture-guardrails.sh`、`tools/check-version-consistency.sh` |
| D7 迁移纪律 | ✅ 5 个迁移全部为**新建表 + 自有索引/约束**（10 张新表，零既有表/列/约束改动）；各两轮重放幂等；RLS enable+force + `tenant_isolation` 策略 + `citus_app` 四权限/序列授权齐全；G3 inline ALTER 基线保持 171 无新增 | 设计 §19–§23；隔离克隆库 `citus_p20_it`–`citus_p25_it` |
| 生产健康（签署时只读核对） | ✅ 4 服务 `active`；`/system/health`（3000/3010）、`/health`（5088/5089）200；`CITUS_APP_VERSION=0.00.00.EY`；public **188 表**；`schema_migrations` **91 行**；5 张新表 0 行；`/accounting/imports` 等无会话 401；`journalctl -p warning` 无条目 | 部署脚本输出与签署前只读 SSH 核对 |

### 2.1 版本与迁移演进

| 阶段 | 版本 | 提交 | 新增表 | 生产表数 / 迁移行 |
|---|---|---|---|---|
| Phase 1 末（基） | `0.00.00.EQ` | `be7bbedf` | — | 178 / 86 |
| P2.1 | `ES` | `6c533b9d` | `custom_field_definitions`、`custom_field_values` | 部署 EU 时一并应用 |
| P2.2 | `ET` | `88814a71` | `platform_jobs`、`platform_job_events` | 部署 EU 时一并应用 |
| P2.3 | `EU` | `d04f48bb` | `platform_api_keys` | 183 / 89（EU 部署） |
| P2.4 | `EW` | `0b144fc0` | `platform_webhook_subscriptions`、`platform_outbox_events`、`platform_webhook_deliveries` | 部署 EY 时一并应用 |
| P2.5 | `EY` | `dc3bdd07` | `platform_import_batches`、`platform_import_rows` | 188 / 91（EY 部署） |
| P2.6 | `EZ`→`F0` | 本签署 | — | 不变 |

> `schema_migrations` 91 行 = 仓库 89 个迁移文件 + 2 条历史条目（`2026-12-06-fresh-install-completion.sql`、`2026-12-06-runtime-columns-completion.sql`，其 SQL 已不在仓库，Phase 2 之前即存在）；G4 检查的是仓库内 89 个迁移文件，非缺陷。

### 2.2 生产部署与回滚锚点（192.168.2.97）

| 部署 | 版本 | 备份（`/opt/citus/backups/`） | Release（`/opt/citus/releases/`） | 结果 |
|---|---|---|---|---|
| P2.1–P2.3 | `0.00.00.EU` | `release-EU-20261230-141725`（`accounting.dump` 7.9M、publish 全量、`source.tar.gz`、`citus.env`、nginx 配置） | `20261230-141725`（`publish/`、`previous/`、`source/`、构建与冒烟日志） | 178→183 表、86→89 迁移行；5 新表 RLS/策略/权限/索引齐全；4 健康端点、8 页面冒烟、OpenAPI 3.1.1（7 路径）均 200；`/api/v1` 经 nginx 反代生效 |
| P2.4 + P2.5 | `0.00.00.EY` | `release-EY-20261231-001046`（`accounting.dump` 7.6M、publish 全量、`source.tar.gz` 7.4M、`citus.env`、`nginx-citus.conf`）；另有首次中止尝试的 `release-EY-20261231-000452`（EU 源码/dump 备份） | `20261231-001046`（`publish/`、`previous/`、`source/`、构建/迁移/冒烟日志；`previous/` 即 EU 运行产物） | 183→188 表、89→91 迁移行；5 新表 RLS/force/策略/四权限/序列/8 索引+5 主键齐全、0 行；4 健康端点、7 页面冒烟 200；3 个新 API 无会话 401；经 nginx `/health/accounting`、`/api/v1/openapi.json` 200；`journalctl -p warning` 无条目 |

- **回滚锚点**：`EU` 回滚 = `/opt/citus/releases/20261231-001046/previous` + `release-EY-20261231-001046/accounting.dump`（+ `source.tar.gz`）；`EY` 回滚 = `release-EY-20261231-001046/publish`（EU 产物）与 `release-EU-20261230-141725` / `release-EY-20261231-000452` 备份。
- **迁移回滚**：按各迁移文件头逆序 `drop table`（5 个迁移均为纯新增表，无既有表回填）；应用顺序 `custom-fields → job-center → phase2-api-keys → phase2-webhooks → phase2-imports`，回滚逆序。
- **隔离环境清理记录**：Phase 2 隔离克隆库 `citus_p20_it`、`citus_p21_it`、`citus_p22_it`、`citus_p23_it`、`citus_p24_it`、`citus_p25_it` 均在验证后 `dropdb`；远程临时脚本/tarball/日志与本地临时文件已删除；未在生产注入业务测试数据；无遗留临时端口或隔离应用进程。

### 2.3 隔离库验证摘要（不触碰生产）

| 克隆库 | 覆盖迁移 | 迁移幂等 | RLS 跨租户探测（`citus_app`） | 集成测试（经 SSH 隧道） |
|---|---|---|---|---|
| `citus_p20_it` | （无新迁移） | — | 只读核对生产无 `manifest` 节点 | `ManifestPersistenceIntegrationTests` 4/4；`Tests.Platform` DB 门控 4 项 |
| `citus_p21_it` | `custom-fields` ×2 | ✅ 幂等 | C1 1/1、C2 1/1、无上下文 0/0、bypass 2/2 | `CustomFieldsPersistenceIntegrationTests` 3/3 |
| `citus_p22_it` | `job-center` ×2 | ✅ 幂等（178→180） | C1 1/1、C2 1/1、无 0/0、bypass 3/3 | `JobCenterPersistenceIntegrationTests` 7/7 |
| `citus_p23_it` | 三迁移各 ×2 | ✅ 幂等（178→183） | `platform_api_keys`：C1 1、C2 1、无 0、bypass 2 | `ApiKeyPersistenceIntegrationTests` 3/3 |
| `citus_p24_it` | `phase2-webhooks` ×2 | ✅ 幂等（183→186） | C1 1、C2 1、无 0、bypass 2 | 全量 78/78（含 Webhook 3 例） |
| `citus_p25_it` | `phase2-webhooks` + `phase2-imports` 各 ×2 | ✅ 幂等（183→188） | 两表：C1 1/1、C2 1/1、无 0/0、bypass 2/2 | **81/81**（含 Import 3 例） |

---

## 3. 门禁判定（对照设计 §13 DoD）

- [x] **P2.0**：Manifest v1 契约校验/拓扑/同步/目录生成落地；`task` 开关行为回归等价；G7 上线且 `RESULT: PASS (G1-G7, G8)`；`Tests.Platform` 入解决方案且 G5 unknown_roots=0（§18）
- [x] **P2.1**：自定义字段定义/值/校验/字段级权限与 Customers/Vendors 面板；会计真相实体拒绝；跨公司 RLS 测试通过（§19）
- [x] **P2.2**：作业中心表/Worker/API/UI；并发抢占不重复、取消、重试/退避、幂等键、租约回收有集成测试（§20）
- [x] **P2.3**：`/api/v1` 最小资源面 + `/api/v1/openapi.json` + API Key 哈希存储/Scopes/吊销/UI；文档测试覆盖全部路径（§21）
- [x] **P2.4**：Webhook 订阅/outbox/签名投递/重试死信/SSRF 防护/日志 UI；HMAC 向量与本地测试服务端到端通过（§22）
- [x] **P2.5**：Customers/Vendors CSV 分步导入（映射/校验/预览/提交/错误 CSV）走作业中心，幂等与取消验证（§23）
- [x] **迁移**：5 个迁移在隔离克隆库两轮幂等；RLS 跨租户拒绝；无既有表/列改动；生产变更均经用户批准（EU、EY 两次部署）并留备份与回滚锚点（§2.2、§2.3）
- [~] **质量门禁**：Release 0 错（仅既有 CS8602）；`Tests.UI`、`Tests.Platform`、`Business.Blazor.Tests`、相关集成测试全绿；G1–G7 + G8 PASS；**新页面 bUnit 覆盖完成；登录态视觉与列表/作业页 SQL p95 已于附页 A（§7，2026-12-31）复测收口，登录/CoA/JE 不回归复测显示 CoA/JE 仍超 600 ms 预算（无回退），JE 列表 SQL p95 新发现超标**（登记例外 §4.1、§4.2 与 §7.4、§7.5）
- [x] **P2.6**：`P2-SIGN-OFF.md` 记录证据与遗留；回滚锚点与隔离环境清理记录完整（本文件 §2.2、§4）

> 图例：`[x]` 完成；`[~]` 完成但口径需按例外理解（详见 §4）。

---

## 4. 例外与遗留登记（按重要性）

### 4.1 新 Settings 页面登录态视觉确认未执行（质量门禁例外）

- **事实**：Phase 2 新增/改动的 Settings 页面 6 处（`/settings/custom-fields`、`/settings/jobs`、`/settings/api-keys`、`/settings/webhooks`、`/settings/imports`、`/settings/imports/new`）与侧栏导航入口均有 bUnit 交互测试（ImportsPageTests、WebhooksPageTests、ApiKeysPageTests、BackgroundJobsPageTests、CitusCustomFieldsPanelTests）与生产页面 200 冒烟（23KB 级壳页），但**未在隔离环境（克隆库 + 合成账号）运行 `tools/ui-visual/capture.js` 做像素对比**；生产未注入合成账号。
- **影响**：布局漂移、样式回归（尤其向导步骤条、错误行高亮、抽屉表单）只能由 bUnit DOM 断言与人工肉眼确认，缺少像素级防线。
- **收口要求**：在隔离环境（克隆库 + 合成账号）将 6 个新页面加入 `tools/ui-visual` 清单、首拍 `visual-baseline` 并人工确认「新增导航/入口属意图内变化」；Phase 1 遗留的登录态 10 页与 P1.2 三页补拍一并执行（与 §4.2 同批）。
- **状态更新（2026-12-31，附页 A §7.2）**：**已收口** —— 6 个 Settings 页面 + `receive-payment`、`journal-entry-review` 已建立登录态基线，二轮对比 19/19 页 diff 0%；`convert-to-expense` 因克隆库/生产均无采购订单数据保持 SKIP（脚本已参数化，待补拍）。

### 4.2 性能不回归未在 Phase 2 复测；Phase 1 四项例外仍未收口

- **事实**：Phase 2 未运行 `tools/ui-perf`（登录/CoA/JE/PayBills/hotkeys 与新增列表/作业页 p95）。P1 签署单 §4.1–4.4 的四项例外（CoA/JE 首载 600ms 未达；登录态视觉；生产量级 `EXPLAIN` 复测；P1.1 后全量 L2 未重跑）在 Phase 2 **未被处理**。
- **缓解证据**：Phase 2 未改过账引擎与会计表（仅抽共享 `CustomerCreationService`/`VendorCreationService` 与 `PostgresCustomFieldStore.SaveValuesAsync` 同事务 outbox，均为既有路径的审计/事件补充）；列表新增 `ListPaging` 的 6 个端点（imports/webhooks/jobs/custom-fields/api-keys/v1）均带 `company_id` 索引与 `LIMIT/OFFSET`；全量测试以各单元/合约/bUnit 项目 + 隔离库 IntegrationTests 81/81 复跑替代 L2，未重跑 Phase 0 L2 18 工程套件。
- **收口要求**：在隔离环境重跑 `tools/ui-perf`（含新增 Settings 页）与 Phase 0 L2 全量；在生产量级克隆库以 RLS 会话复测列表/作业页 `EXPLAIN`（只读）；对 CoA/JE 600ms 目标作出「调整预算或独立渲染架构项」的书面决定。
- **状态更新（2026-12-31，附页 A §7.3–§7.5）**：`tools/ui-perf` 已复测（登录/PayBills/hotkeys 达标；CoA 1320 ms、JE 992 ms 仍超 600 ms，较 P1.6 无回退且 JE −30.8%）；列表/作业页 SQL p95 与 `EXPLAIN` 已在生产克隆 + 合成量级下完成：5/6 个 P1 列表页与全部 P2 新增列表 ≤46 ms，**新发现 JE review 列表页查询超标**（page1 p95 460 ms、offset 4000 p95 17.3 s，根因 `ledger_entries` 缺 `journal_entry_id` 索引导致每输出行一次 23k 行 Seq Scan）；P1.D7 两个发票/账单索引在 RLS 会话下未被选中（仍达标）。**仍未收口**：JE 列表 SQL 修复、P1 §4.4 全量 L2 重跑、CoA/JE 600 ms 预算决定、`convert-to-expense` 视觉基线。

### 4.3 范围性遗留（按设计决策，非缺陷）

1. **业务过账事件未发射**：按 D-P2-2，P2 仅发射 7 类平台事件（作业终态、导入、自定义字段、测试），`invoice.posted`/`bill.posted` 等过账事件留待后续阶段接入 outbox；过账引擎零改动。
2. **保留期清理作业未建**：`platform_outbox_events`/`platform_webhook_deliveries`/`platform_import_batches` 的 90 天自动清理作业未实现，当前需人工/后续阶段处理。
3. **`/api/v1` 资源面有限**：按 D-P2-3 仅 `/me`、customers 读/创建、customers 自定义字段读、jobs 读/取消；客户更新、发票、账单等写路径留待 P3。
4. **导入种类仅两类**：按 D-P2-4 仅 `customers`/`vendors`；期初科目、库存期初等导入种类随后续阶段接入；QuickBooks 日记账导入保持现状不并入。
5. **测试处理器与 Worker 形态**：按 D-P2-5，Worker 为 Accounting.Api 内 `BackgroundService`（无独立进程/中间件）；单实例多并发抢占已满足，未做分布式队列优先级优化。
6. **Webhook 密码与出站网络**：P2 默认仅 https 且拒绝私有/回环地址（SSRF 防护）；端到端签名投递的自动化验证以捕获型 HTTP 客户端 + 注入 DNS 完成（不开放回环端口），生产环境需目标为公网 https 端点。
7. **导入大小限制**：CSV ≤5MB、≤5,000 行、≤200 列；同步校验 ≤500 行；大规模导入走作业中心异步入队，未做分片/流式上传。

### 4.4 过程记录与更正（如实登记）

1. **P2.5 验证阶段夹具修正**：`ImportCoreTests` 既有业务键夹具需传规范化键（`existing co`）；`ImportContractTests` 修正 `JobStatuses`/`ImportBatchErrorRow` 与 UI 同名类型歧义、`skipInvalid` 后期望为 `skipped=1`；`ImportsPageTests` 适配 bUnit 2.15.2 `UploadFiles` 与 HTML 转义断言；`ImportPersistenceIntegrationTests` 修正失败行之后下一有效行断言。均已修复并全绿。
2. **EY 部署首次尝试中止**：staged 产物校验把 `import.commit`/`import.validate` 误断言到 `Citus.Platform.Core.dll`（实际在 `Citus.Accounting.Api.dll`），脚本在第 5 步中止，**未应用迁移、未停服务、未切 publish、未改库**；修正校验位置后重跑成功（`20261231-001046`），半成品 release 目录已删除、备份保留。与 P1.5 首次部署校验失败同类（脚本断言问题，非产品缺陷）。
3. **P2.4 自测修复**：`WebhookUrlGuard` IPv6 分支曾误拒全部公网 IPv6（改为仅拒绝保留段）；DI 补注册 `WebhookUrlGuardOptions` 单例；集成测试补种 `companies`/`users` 夹具并修正签名验证断言。
4. **P2.3 自测修复**：`ApiKeyToken` 生成测试原用 `Split('_')` 对含 `_` 的随机 secret 有约 49% 失败率，改为 `Split('_', 3)` 并补回归；`ApiV1OperationTransformer` 空值处理消除 CS8602/CS8604。
5. **P2.2 自测修复**：`BackgroundJobsPage` 轮询回调只在 `InvokeAsync` 内 `StateHasChanged` 后正确重渲染（bUnit 轮询用例转绿）；集成测试修正已取消作业的幂等取消/重试断言。
6. **G4 89 与生产 91 行差异说明**：见 §2.1 注（2 条历史迁移条目无对应仓库文件，早于 Phase 2）。
7. **Phase 2 中生产的两次部署**：均为用户明确批准（「接入P2.3，然后部署」→ EU；「把 P2.4 和 P2.5 一起 push 部署到生产」→ EY），无未批准变更；每次部署前 `pg_dump -Fc` 备份，均未注入业务测试数据。

### 4.5 净室与 D7 纪律

- 设计文档 §12 净室声明适用于全阶段；P2.4（§22）与 P2.5（§23）实施记录均含独立净室声明；9 个 Phase 2 提交全部带 `Clean-Room: spec-only (refs: TRALANZ_PHASE2_DESIGN.md …)` trailer。
- 护栏 **G8 净室哨兵扫描 1,803 文件 0 命中**；G7 模块契约 `manifests=5 violations=0`；G3 inline ALTER 基线保持 171 无新增（5 个迁移均为 `create table if not exists` + 自有索引/约束/RLS 块，无任何 `alter table` 既有表）。
- 5 个迁移全部为纯新增（10 张新表），生产与隔离库均应用成功；新表默认 0 行（未注入业务测试数据）。

---

## 5. 证据索引

| 类别 | 位置 |
|---|---|
| 设计与实施记录 | `TRALANZ_PHASE2_DESIGN.md` §1–§17（设计、DoD、任务分解、风险回滚）、§18（P2.0）、§19（P2.1）、§20（P2.2）、§21（P2.3 + EU 部署）、§22（P2.4）、§23（P2.5 + EY 部署）、§24（P2.6 签署记录） |
| 工作日志 | `.workbuddy/memory/2026-12-29.md`（Phase 2 设计、P2.0）、`2026-12-30.md`（P2.1–P2.5、EU/EY 部署） |
| 迁移 | `deploy/migrations/2026-12-30-custom-fields.sql`、`2026-12-30-job-center.sql`、`2026-12-30-phase2-api-keys.sql`、`2026-12-30-phase2-webhooks.sql`、`2026-12-30-phase2-imports.sql`（各含文件头逆序 Rollback） |
| 核心实现 | `backend/src/Citus.Platform.Core/{Modules,CustomFields,Jobs,ApiKeys,Webhooks,Imports}/`；`backend/src/Citus.Platform.Infrastructure/Persistence/Postgres{Job,ApiKey,Webhook,Import,PlatformMetadata}Store.cs` |
| API / 作业 | `backend/src/Citus.Accounting.Api/{Endpoints,Imports,BackgroundServices,Authorization}/`、`ApiV1*.cs` |
| UI | `backend/src/Citus.Ui.Shared/Business/{CustomField,Job,ApiKey,Webhook,Import}Models.cs`；`backend/src/Citus.Business.Blazor/Components/Features/Settings/{CustomFields,BackgroundJobs,ApiKeys,Webhooks,Imports,ImportWizard}Page.razor` |
| 测试 | `backend/src/Tests/Platform/`（200 例）、`backend/src/Tests/UI/`（118 例）、`backend/tests/Citus.Business.Blazor.Tests/`（84 例）、`backend/tests/Citus.Accounting.Api.Tests/`（292 例 + 路由快照 418 行）、`backend/tests/Citus.Accounting.IntegrationTests/`（81 例，含 23 项 Phase 2 集成） |
| 护栏/版本 | `tools/check-architecture-guardrails.sh`（`RESULT: PASS (G1-G7, G8)`）、`tools/check-version-consistency.sh`（`G6 OK`） |
| 部署记录 | 本文件 §2.2；`TRALANZ_PHASE2_DESIGN.md` §21、§23；服务器 `/opt/citus/backups/release-{EU,EY}-*` 与 `/opt/citus/releases/20261230-141725`、`20261231-001046` |
| 前置签署 | `P1-SIGN-OFF.md`（PASS WITH EXCEPTIONS，2026-12-29，四项例外见其 §4；2026-12-31 附页回填见其 §7） |
| 附页 A 证据（2026-12-31） | 本文件 §7；`backend/.tmp/phase1-baseline/2026-12-31/{visual-out1.json, visual-out2.json, perf.json, perf-pass1-invalid-paybills.json, perf-post.json, explain-timings.txt, explain-plans.txt}`（gitignored）；`visual-baseline/` 19 页 × 2 = 38 PNG（入库）；`tools/ui-visual/README.md`、`tools/ui-perf/README.md` |

---

## 6. 签署意见

Phase 2 的平台扩展骨架——Manifest v1 运行时（P2.0）、自定义字段与字段级权限（P2.1）、持久化作业中心（P2.2）、版本化 API v1 / OpenAPI 3.1 / API Key（P2.3）、事务性 outbox Webhook 与 SSRF 防护（P2.4）、通用分步 CSV 导入（P2.5）——均已按设计实现，通过单测/合约/bUnit/隔离库集成测试与护栏 G1–G7 + G8；5 个 D7 迁移全部为纯新增表、在隔离克隆库两轮幂等并通过 RLS 跨租户探测；生产两次获批部署（`EU`、`EY`）健康检查、页面冒烟与只读核对全部通过，备份/回滚锚点与隔离环境清理记录完整；净室护栏 G8 全程 0 命中。

**签署结论：通过（含登记例外，PASS WITH EXCEPTIONS）。**

- 功能与工程门禁满足进入 Phase 3 的前提；
- **§4.1 新页面登录态视觉确认**、**§4.2 性能复测与 P1 遗留四项例外**未收口，不作达标声明，须在 Phase 3 首批功能合入前于隔离环境完成并回填本签署单附页（或由项目负责人书面接受遗留）；
- **§4.3 范围性遗留**（业务过账事件、保留期清理、`/api/v1` 资源面、更多导入种类）按设计决策登记，随后续阶段排期。

> 生产当前运行 `0.00.00.EY`（`origin/main` = `ceda6fe5`，基线版本 `0.00.00.EZ`）；本签署提交推送后经 pre-push 自动升版为 `0.00.00.F0`。

---

## 7. 附页 A — Phase 3 首批前 UI 例外收口复测（2026-12-31，隔离克隆库 `citus_p27_ui`）

> 目的：收口 §4.1（新 Settings 页面登录态视觉）与 §4.2（性能不回归 / P1 遗留 UI 例外）中可执行的 UI 部分；不含 P1 §4.4 全量 L2、不含 CoA/JE 600 ms 预算决策、不含生产部署。本轮未改产品代码与迁移，仅扩展测试工具与视觉基线。全部验证在 192.168.2.97 的隔离克隆库与独立发布实例（`127.0.0.1:5188` API + `127.0.0.1:5313` Web；临时 systemd 单元 `citus-e2e-api`/`citus-e2e-web`、`/opt/citus/e2e-ui/publish`）执行，验证后已全部停止/删除；生产 4 服务未受影响。

### 7.1 隔离环境

| 项 | 内容 |
|---|---|
| 克隆库 | `citus_p27_ui`：`pg_dump citus_accounting | psql`（188 表 / 91 迁移）；生产同源行数：accounts 382、journal_entries 8,557、journal_entry_lines/ledger_entries 23,089；invoices/bills/customers/vendors 与全部 Phase 2 表 0 行 |
| 合成账号 | 仅在克隆库为既有 `U000001`（`lhuang@omnisolu.com`）设置临时密码并改 `display_name`；默认公司会话指向 `C000001`（匹配基线侧栏内容）；生产 `users` 未改动（除 §7.7 记录的误登录已清理） |
| 发布产物 | `/opt/citus/e2e-ui/publish` ← `/opt/citus/publish`（`0.00.00.EY`）副本；`/opt/citus/e2e-ui/{api,web}.env` 指向克隆库、`AppHost__AccountingApiBaseUrl=http://127.0.0.1:5188/`、Web `PublicBaseUrl=http://127.0.0.1:5313/`；已用 `/proc/<pid>/environ` 复核 |
| 结束 | 服务 stop+disable、unit 文件删除、`/opt/citus/e2e-ui` 与 `/tmp/p27_*` 删除、`dropdb citus_p27_ui`；核对见 §7.7 第 7 条 |

### 7.2 视觉门禁（`tools/ui-visual`，1440×900，tolerance 0）

- **工具扩展**（`tools/ui-visual/capture.js`、`README.md`）：清单加入 P1.2 三页 + P2 六页（`receive-payment`、`journal-entry-review`、`convert-to-expense`、`settings-custom-fields`、`settings-jobs`、`settings-api-keys`、`settings-webhooks`、`settings-imports`、`settings-imports-new`）；`path` 支持函数与 `env` 参数化（未设 env 记 `SKIP` 而非失败）；新增 `CITUS_VISUAL_LOGIN_INTERVAL_MS`（本轮 12500 ms，低于 `auth-login` 5 次/60s/IP 限流；首轮未限流时 4 页因 429 报错，限流后全部成功）。
- **第一轮**（`out1`，生产同源克隆数据、默认公司 C000001）：19 页执行、`convert-to-expense` SKIP。原 11 页基线（2026-12-14 采集）差异经人工核对均为**意图内变化**：`login` 0%；`dashboard` 12.07%（侧栏新增 4 项 + 真实 P&L 数据/金额）、`chart-of-accounts` 12.22%、`journal-entry` 10.70%（P1.3 分录模板工具条 + 导航）、`invoices` 1.15%、`bills` 1.02%、`customers` 0.69%、`vendors` 0.67%、`pay-bills` 0.98%、`reconciliation`/`reports` 0.10%（仅导航高度）；diff 图无布局漂移/错位。按约定刷新 `visual-baseline/` 并为 8 个新页面首拍基线（现为 **19 页 × 全页/视口 = 38 PNG**：替换 22 张、新增 16 张）。
- **第二轮**（`out2`，对照新基线）：**19/19 页 `unchanged`，diff 0%**；`convert-to-expense` SKIP（克隆库/生产 `purchase_orders` 均 0 行，无可用 `CITUS_VISUAL_PURCHASE_ORDER_ID`）。
- **证据**：`backend/.tmp/phase1-baseline/2026-12-31/visual-out1.json`、`visual-out2.json`、`out1/current/*.png`（gitignored）；`visual-baseline/` 38 PNG 随本提交入库。
- **结论**：§4.1 的 6 个 Settings 页面 + P1.2 的 `receive-payment`、`journal-entry-review` 已完成登录态像素基线并与基线 0% 一致；`convert-to-expense` 本轮 SKIP（无订单数据，脚本已支持参数化），后于 §7.8 在隔离克隆库以合成 PO 补拍并收口。

### 7.3 性能复测（`tools/ui-perf`，`thresholds.json` 未改）

| 场景 | 阈值 | P1.6（2026-12-29） | 本轮（2026-12-31） | 判定 |
|---|---|---|---|---|
| 登录 FCP 冷/温 | ≤300 / ≤200 | 240 / 120 | **132 / 140** | ✅ PASS |
| CoA 首载 `loadMs` | ≤600 | 1337 | **1320** | ❌ 未达（较 P1.6 −17 ms，无回归） |
| JE 新建首载 `loadMs` | ≤600 | 1434 | **992** | ❌ 未达（较 P1.6 −442 ms / −30.8%） |
| PayBills 切换 `switchMs` | ≤500 | 496（旧标记，见下） | **386** | ✅ PASS |
| hotkeys 输入往返 | ≤25 | 20.9 | **18.2**（复跑 17.8） | ✅ PASS |
| Alt+N 加行 | ≤300 | 49 | **47**（复跑 48） | ✅ PASS |
| Ctrl+S 草稿 | ≤300 | 60 | **112**（复跑 59） | ✅ PASS |
| 有效 TSV 粘贴 | ≤500 | 41 | **82**（复跑 57） | ✅ PASS |
| 问题行 TSV 粘贴 | ≤500 | 37 | **55**（复跑 56） | ✅ PASS |

- 演练断言 15 项全 `true`（Alt+N 行内/页头各仅加一行、Enter 下移、F2 聚焦、Esc 关闭、草稿保存/恢复、有效粘贴平衡、问题行保留高亮不自动配平）；带 `CITUS_PERF_POST_ON_ENTER=1` 的复跑 `ctrlEnterPosted: true`（只在克隆库新增 1 张 JE：C000001 8,515 → 8,516；生产未动）。科目使用克隆库 C000001 的 `110001` / `221000`。
- **`paybills.js` 选择器缺陷与修正**：旧 `readySelector: table.citus-data-table` 只在选定供应商且有待付账单后渲染，空数据/未选供应商的 Pay Bills 页（`tz-doc` 画布）不出现该表。本轮首跑 `waitForSelector` 20 s 超时（`switchMs = 20359 ms`、`tableRows: 0`，留存于 `perf-pass1-invalid-paybills.json`）；改用页面无条件渲染的 `.tz-doc-totals-panel` 并重测得 386 ms PASS。P1.6 的 496 ms / `tableRows: 1` 系旧标记在切换瞬间命中，**与 386 ms 不可直接比较**；以本轮为新口径。相关修改：`tools/ui-perf/paybills.js`（含 `tableRows` → `readyMarkers`）、`tools/ui-perf/README.md`。
- **结论**：登录、PayBills、hotkeys 达标；CoA/JE 首载仍超 600 ms 预算（与 P1 §4.1 一致，无回退；JE 较 P1.6 下降 442 ms）；P1 签署单 §4.1 的「调整预算或独立渲染架构项」决定仍未作出。

### 7.4 列表/作业页 SQL p95 与 `EXPLAIN` 复测（P1 §4.3 收口项）

- **方法**：克隆库 `citus_p27_ui`，`set role citus_app` + `set_config('app.company_id','C000001',false)`（真实 RLS 会话，未开 bypass）；`EXPLAIN (ANALYZE, FORMAT JSON)` 循环取 `Execution Time`，默认 30 次（JE review 查询因耗时缩短：page 20 次、offset 450 5 次、offset 4000 3 次、search 10 次；`import_rows` 全量 10 次）；另存首轮 `EXPLAIN (ANALYZE, BUFFERS, COSTS OFF)` 文本计划。
- **数据**：生产克隆真实数据 = accounts 382（C1 302：active 243、可手工过账 227）、journal_entries 8,557（C1 8,516 含本轮 hotkey 过账 1 张、C2 41）、journal_entry_lines/ledger_entries 23,089；**克隆库中 invoices/bills/customers/vendors 与全部 P2 表为 0 行**（与生产一致），因此按 P1 §7.3 方法在克隆库写入合成数据：C1 5,000 / C2 3,000 行的 customers、vendors、invoices、bills、platform_jobs、platform_api_keys、platform_webhook_subscriptions、platform_import_batches；platform_outbox_events 20,000/10,000；platform_webhook_deliveries 20,000（单订阅）+5,000；platform_import_rows 20,000（单批）+10,000；platform_job_events 20,000（单作业）+1,000；custom_field_definitions 1,500/500；custom_field_values 15,000/2,000。合成数据仅存在于一次性克隆库，已随 `dropdb` 删除。
- **P1 六个列表页（p50 / p95，ms）**：

| 查询 | count | page 1 | deep offset | 搜索 | 判定（p95 ≤100 ms） |
|---|---|---|---|---|---|
| accounts（302 行真实） | 0.45 / 0.59 | 1.32 / 1.47 | 1.75 / 2.00（offset 250 空页） | 1.23 / 1.42 | ✅ |
| customers（5,000 合成） | 6.10 / 6.14 | 14.16 / 14.27 | 14.03 / 14.25（offset 2500） | 23.48 / 23.77 | ✅ |
| vendors（5,000 合成） | 6.10 / 6.15 | 13.57 / 13.66 | 13.56 / 13.66 | 22.85 / 23.14 | ✅ |
| invoices（5,000 合成） | 8.37 / 9.01 | 26.76 / 27.47 | 34.27 / 35.58 | 44.05 / 45.04 | ✅ |
| bills（5,000 合成） | 8.60 / 8.72 | 28.74 / 29.80 | 36.36 / 37.53 | 38.63 / 39.69 | ✅ |
| **journal_entries（8,516 行真实）** | 11.37 / 11.44 | **455.21 / 460.40** | **offset 450：2,861.75 / 2,863.69；offset 4000：17,329.85 / 17,330.57** | **498.47 / 502.74** | ❌ **未达** |

- **发现（新增例外，非 Phase 2 引入）**：`PostgresJournalEntryReviewRepository.ListRecentPageAsync` 的页查询含相关子查询 `(select le.posting_date from ledger_entries le where le.company_id = je.company_id and le.journal_entry_id = je.id limit 1)`；`ledger_entries` 没有 `journal_entry_id` 前导索引（现有 `(company_id, account_id, posting_date desc)`、`(company_id, journal_entry_line_id)` 等），计划对每个输出行做 `Seq Scan on ledger_entries`（23,089 行，每次 4.3–5.5 ms）。由于 `Limit ... offset` 需穿过 `Result(SubPlan)` 逐行取值，开销随偏移线性增长：50 行→~0.46 s、500 行→~2.9 s、4,050 行→~17.3 s。即使去掉该子查询，基础 `GroupAggregate + external merge Sort（4 MB）+ Nested Loop` 自身约 190–210 ms，仍高于 100 ms 目标。
- **建议（P3 首批，需 D7 迁移审批）**：① 新增 `ledger_entries (company_id, journal_entry_id) INCLUDE (posting_date)`，或把 `entry_date` 以一次分组 JOIN/物化列取回；② 降低基础代价（`line_count`/`entry_date` 预计算或覆盖索引），使 JE 列表 p95 回到 ≤100 ms；修复前 JE 列表深翻页（offset 数百以上）在约 8.5k 张 JE 的生产量级下不可接受。
- **P1 D7 索引观察**：`ix_invoices_company_date_created`、`ix_bills_company_date_created` 在本轮 RLS 会话下仍未被计划选中（`Seq Scan + top-N Sort`，p95 27–46 ms，达标），与 P1 §7.3「RLS 估算使优化器低估」预判一致；按 §7.3 约定需决定保留或 `drop index if exists`。本轮未改 schema；建议与 JE 列表修复一并评估。
- **P2 新增列表/作业/设置查询（C1 5,000 行合成、RLS 会话，p95 ms）**：import batches count 7.37 / page 10.08 / deep 9.95；import rows preview 32.11、全批 20,000 行 36.27；jobs count nofilter 7.55 / status 5.08 / pattern 42.63，page 10.04 / status 5.85 / pattern 41.41；api keys 列表（5,000 行）10.28；webhook 订阅列表（5,000 行）10.47；deliveries count 28.90 / page 0.25 / deep(offset 10000) 42.02 / status=failed 10.88；custom field definitions 列表 8.61 / 按实体 2.43；value 点查 0.08。**全部 ≤43 ms < 100 ms**；多数页在 RLS 估算下走 `Seq Scan + top-N Sort`（5,000 行/公司量级仍充足），`deliveries page1` 命中 `ix_platform_webhook_deliveries_subscription`（0.25 ms）、`cf_defs_entity` 命中 `ix_custom_field_definitions_lookup`、`cf_value_get` 命中主键。
- **证据**：`backend/.tmp/phase1-baseline/2026-12-31/explain-timings.txt`（p50/p95/min/max 原表）、`explain-plans.txt`（45 条计划文本），gitignored。

### 7.5 例外状态变更（对照 §4）

| 例外 | 本轮前 | 本轮后 | 说明 |
|---|---|---|---|
| §4.1 新 Settings 6 页登录态视觉 | 未执行 | **已收口** | §7.2：6 页 + P1.2 的 2 页均建立基线且 0% 通过 |
| P1 §4.2 登录态视觉复核（10 页 + 3 页补拍） | 未执行 | **已收口** | §7.2 19 页 + §7.8 `convert-to-expense` 补拍；20 页 × 2 = 40 PNG，二轮 20/20 diff 0% |
| §4.2 / P1 §4.1 性能不回归（ui-perf） | 未复测 | **已复测，CoA/JE 仍未达** | 登录/PayBills/hotkeys 达标；CoA 1320、JE 992（均 >600，较 P1.6 无回退且 JE −30.8%） |
| P1 §4.3 生产量级 `EXPLAIN` 复测 | 未执行 | **已执行，发现 JE 列表超标** | 5/6 个 P1 列表页 ≤46 ms；JE review 列表 page1 460 ms、offset 4000 17.3 s（根因见 §7.4），登记为新例外 |
| P1 §4.4 P1.1 后全量 L2 | 未执行 | **未执行（本轮范围外）** | 仍待隔离库重跑；不因本轮 UI 收口而关闭 |
| CoA/JE 600 ms 预算/渲染架构决定 | 待负责人 | **仍待负责人** | 本轮仅提供最新实测数据 |

### 7.6 本轮提交范围

- 工具与基线：`tools/ui-visual/capture.js`、`tools/ui-visual/README.md`、`tools/ui-perf/paybills.js`、`tools/ui-perf/README.md`、`visual-baseline/`（22 张刷新 + 16 张新增，共 38 张 = 19 页 × 全页/视口）；文档 `P2-SIGN-OFF.md`（本附页）、`P1-SIGN-OFF.md`（§7 回填）、`TRALANZ_PHASE2_DESIGN.md`（§13、§25）、`TRALANZ_PHASE1_DESIGN.md`（§7.3 补记）。
- 未改产品代码、未改迁移/schema、未部署生产；生产仍 `0.00.00.EY`。本提交推送触发 pre-push 版本 bump `0.00.00.F0 → 0.00.00.F1`。

### 7.7 过程记录与更正（如实登记）

1. **隔离实例首次配置错误导致生产写入 5 条失败登录 + 1 条临时锁定（已清理）**：首版临时 systemd 单元用 `EnvironmentFile=/etc/citus/citus.env` + 行内 `Environment=CITUS_ACCOUNTING_DB=...`（值含 `;`），被 systemd 解析截断，隔离 API/Web 实际连到生产库 `citus_accounting` 并调用 5088；两次登录尝试在生产 `account_login_attempts` 写入 5 条失败记录（00:36–00:40）并在 `account_lockouts` 产生 1 条（`U000001`，`temporary_15min`，至 00:55:13）。发现后立即：删除这 5 条 attempt 与 1 条 lockout，核对 `users.status='active'`、`locked_until IS NULL`、`audit_logs` 无新增、`business_sessions` 仍 12 行，生产其余表无变化（invoices 等仍 0 行、P2 表 0 行）；改为完整独立 env 文件并重启，经 `/proc/<pid>/environ` 确认指向 `citus_p27_ui` 与 `127.0.0.1:5188` 后才继续。生产未注入账号、未写入业务数据。
2. **合成种子约束修正**：首两次插入分别触发 `ux_platform_webhook_deliveries_sub_event`（同订阅不能重复事件）与 `ux_platform_import_rows_batch_row`（同批行号唯一），均在事务内回滚，调整合成键后一次成功（最终行数见 §7.4）。
3. **克隆库后台 Worker 插曲**：种子写入大量 outbox 事件后，仍运行的隔离 `citus-e2e-api` Webhook 投递 Worker 开始消费并插入 `platform_webhook_deliveries`；立即停止隔离服务（`citus-e2e-api`/`citus-e2e-web`），投递行数维持种子值 25,000 未增长；视觉/性能实测均发生在种子之前，SQL 计时在服务停止后进行；仅影响一次性克隆库。
4. **EXPLAIN 首跑卡滞**：未缩短迭代次数时 JE 深分页查询（单次 17.7 s × 30 次）导致远程调用 300 s 超时；终止 psql 后按查询设定迭代次数重跑（结果见 §7.4），并确认 JE 深分页为缺陷本身。
5. **`capture.js` 429 限流**：首轮 4 个页面因 `auth-login` 5 次/60s/IP 返回 429 报错；加入 `CITUS_VISUAL_LOGIN_INTERVAL_MS=12500` 后二轮全部通过。
6. **`paybills` 选择器修正**：见 §7.3（旧记录 20359 ms 为超时伪值，留存于 `perf-pass1-invalid-paybills.json`）。
7. **隔离环境清理核对**：单元与 `/opt/citus/e2e-ui`、`/tmp/p27_*` 删除，`citus_p27_ui` drop；生产 4 服务 `active`、`CITUS_APP_VERSION=0.00.00.EY`、188 表 / 91 迁移、`business_sessions=12`、无新增登录记录/锁定（lockouts 仅余 2026-12-10 旧记录 1 条；attempts 共 76 条且当日 0）。另核对到一处部署脚本次序观察（非本轮引入）：`/etc/citus/citus.env` 修改时间（19:12:13）晚于 4 服务启动时间（19:12:03）约 10 s，故运行中进程的环境变量仍为 `CITUS_APP_VERSION=0.00.00.EU`（publish 二进制与库均为 `EY`，`/etc/citus/citus.env` 文件为 `EY`）；下次服务重启即生效，建议后续部署脚本改为写 env 后再启服务或启后 `restart`，本轮未改生产。

### 7.8 UI 残留收口（2026-12-31 第二次隔离批次：导航高亮 + `convert-to-expense` 基线）

- **范围**：用户确认「视觉残留收口」后执行，关闭 §7.2 遗留的最后一页 `convert-to-expense` 无基线，并修正视觉复核中发现的 Settings 子页导航误高亮。同期提交 P3 首批 JE review 列表 SQL 改写 + D7 覆盖索引（`4813336e`，实测 p95 42.05–82.37 ms ≤100 ms，详见其提交说明与 `backend/.tmp/phase1-baseline/2026-12-31/je-rewrite-probe{1,2}.txt`）。
- **代码修正**：`Components/Layout/BusinessNavMenu.razor` 原对所有菜单项使用 `NavLinkMatch.Prefix`，导致 `/settings/*` 子页同时高亮「Company Settings」与其自身（`/tasks/reports/margin` 同理）。新增 `MatchFor(item)`：若存在以 `item.Href + "/"` 开头的更长菜单项则用 `NavLinkMatch.All`（精确匹配），否则保持 `Prefix`，使 `/journal-entry/review/{id}`、`/purchase-orders/{id}/convert-to-expense` 等详情路由仍高亮其父菜单。`Citus.Business.Blazor` 构建 0 错（1 既有 CS8602）、`Citus.Business.Blazor.Tests` 84/84 通过。
- **隔离环境**：克隆库 `citus_p3_ui`（188 表 / 91 迁移，生产同源数据），仅在该库设合成账号与默认公司 C000001；为补拍 `convert-to-expense`，在克隆库插入 1 条合成供应商（`EN0001P3UI0`）、1 张草稿 AP 采购单（`PO-P3UI-0001`，`ap_purchase_orders` / `ap_purchase_order_lines` 各 1 行；注意该页面由 `/accounting/ap/purchase-orders` 读取，与库存侧 `purchase_orders` 表无关）作 `CITUS_VISUAL_PURCHASE_ORDER_ID`。Web 用同源源码副本在 Linux 上重新 publish（含导航修正），指向克隆库与 5188；`/proc/<pid>/environ` 复核后执行。
- **视觉结果**（1440×900，tolerance 0，`CITUS_VISUAL_LOGIN_INTERVAL_MS=12500`）：
  - 第一轮 20 页：13 页 0%；6 个 Settings 子页均 0.27%（仅 Company Settings 高亮移除，人工核对 diff 图确认）、`vendors` 3.23%（仅新增合成供应商行）、`convert-to-expense` NO-BASE（首拍，页面完整渲染 PO 表头/明细/付款字段且高亮 Purchase Orders）。刷新 `visual-baseline/` 为 **20 页 × 全页/视口 = 40 PNG**（替换 38、新增 2）。
  - 第二轮对照新基线：**20/20 页 diff 0%**（`EXIT=0`），P1 §4.2 登录态视觉例外全部收口。
- **测试 harness 观察（非产品缺陷）**：首次把本机 Debug 构建的 `Citus.Business.Blazor.dll` 直接覆盖 Linux publish 产物时，CSS 隔离作用域属性由源码绝对路径哈希生成（Windows 与 Linux 不同），叠加 `.gz`/`.br` 预压缩副本与 `Cache-Control: immutable`，导致 `/settings/imports/new` 的组件级 scoped CSS 未命中；改为在隔离源码副本上按生产同样命令于 Linux 重新 publish 后与基线一致。生产 publish 与源码未做任何改动。
- **证据与清理**：`backend/.tmp/phase1-baseline/2026-12-31/visual-navfix-out{1,2}.json`（gitignored），`visual-baseline/` 40 PNG 入库。隔离单元与 `/opt/citus/e2e-ui`、`/tmp/p3ui*`、`citus_p3_ui` 已全部清理；生产 4 服务 active 且健康端点 200、188 表 / 91 迁移、`business_sessions=12`、`vendors=0`、`ap_purchase_orders=0`、`journal_entries=8556`、`CITUS_APP_VERSION=0.00.00.EY`，未部署任何新代码或迁移。

### 7.9 生产部署 0.00.00.F3（2026-12-31，P3 首批 JE 列表修复 + UI 导航修正）

- **批准与范围**：用户确认「部署 P3 首批到生产」；来源 `origin/main = 8c6e3927`（含 `4813336e` 分页改写 + D7 迁移、`85ea40f1` 导航修正 + 视觉基线、`8c6e3927` `ListRecentAsync`/`FindBySourceAsync` 同形态改写），版本 `0.00.00.F3`。未新增未批准变更；未改 nginx 配置。
- **部署前备份**：`/opt/citus/backups/release-F3-20261231-132622/`（`accounting.dump` 7.99 MB `pg_dump -Fc`、`publish/` 旧产物 303 MB、`source.tar.gz` 7.4 MB、`citus.env`、`nginx-citus.conf`）；release `/opt/citus/releases/20261231-132622/`（`previous/` = 旧 publish、CSS/restore/5 组件构建日志与迁移日志）。
- **流程**：`git archive 8c6e3927` 上传解压覆盖 `/opt/citus/source` → 以 `citus` 用户 `pnpm run css:build` → `dotnet restore`（全部项目 up-to-date，无新包）→ `dotnet publish -c Release --no-restore` 5 组件（business-web、accounting-api、sysadmin-api、sysadmin-web、consoleapp；仅既有 1 条 CS8602 警告）到 release 暂存并核对各 DLL 含 `0.00.00.F3`、`MatchFor` 符号存在、文件数与旧 publish 一致 → 单事务应用 `2026-12-31-phase3-je-review-list-index.sql` 并写 `schema_migrations` 1 行 → 停 4 服务、逐组件 `mv` 切换 `/opt/citus/publish` → `citus.env` 写 `CITUS_APP_VERSION=0.00.00.F3`（其余行 diff 确认未变）→ 先启动 accounting-api/sysadmin-api 再启动 web。
- **结果**：4 服务 `active`，`/proc/<pid>/environ` 均 `CITUS_APP_VERSION=0.00.00.F3`（本次先写 env 后启服务，修正 §7.7 第 7 条记录的「env 晚于启动」观察）；直连 4 健康端点 + 经 nginx 5 入口（`/health/accounting`、`/health/sysadmin`、`/health/sysadmin-web`、`/`、`/api/v1/openapi.json`）均 200；页面冒烟 13 条 200（`/`、`/journal-entry`、`/journal-entry/new`、`/journal-entry/review/{guid}`、`/settings/imports`、`/settings/jobs`、`/settings/webhooks`、`/invoices`、`/bills`、`/customers`、`/chart-of-accounts`、`/reports`、`/pay-bills`；`/journal-entry/review` 无 id 返回 404 属路由参数要求）；`/accounting/imports`、`/accounting/journal-entries` 无会话 401、`/api/v1/me` 401 `application/problem+json`；`journalctl -p warning` 自 13:31:35 无条目、error/exception/fail 计数 0；库 **188 表 / `schema_migrations` 92 行**（新增 `2026-12-31-phase3-je-review-list-index.sql` @ 2026-12-31 13:31:39 EST）、`ix_ledger_entries_company_journal_entry` 存在且 `indisvalid`、1,136 kB、`journal_entries=8,556`、`ledger_entries=23,087`、`business_sessions=12`、`vendors=0`、`ap_purchase_orders=0`；生产只读 `EXPLAIN (ANALYZE)`（`citus_app` + `app.company_id=C000001`）确认 `entry_date` 走 `Index Only Scan using ix_ledger_entries_company_journal_entry`（`Heap Fetches: 0`）。未注入测试数据。
- **回滚锚点**：publish 回退 = `/opt/citus/releases/20261231-132622/previous`（或备份 `publish/`），切回后重启 4 服务；迁移回滚 = `drop index if exists ix_ledger_entries_company_journal_entry; delete from schema_migrations where name='2026-12-31-phase3-je-review-list-index.sql';`；env 版本改回 `0.00.00.EY`。
- **过程更正（如实登记）**：首次 `dotnet restore` 因构建脚本将 `HOME` 设为不存在的 `/home/citus`（`citus` 实际主目录为 `/opt/citus/home`）立即失败，未触碰服务、发布目录与数据库；修正 `HOME`/`DOTNET_CLI_HOME` 后重跑成功。首次冒烟把 `/journal-entry/review` 当作列表页测得 404，核对源码路由为 `/journal-entry/review/{JournalEntryId:guid}` 后改测带 guid 路由，200，非缺陷。
- **清理**：服务器 `/tmp/tralanz-F3-8c6e3927.tar.gz`、`/tmp/p3deploy_build.sh`、`/tmp/p3deploy_swap.sh`、`/tmp/p3deploy_ts` 已删除；本地临时构建/切换脚本与源码包已删除。

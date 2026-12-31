# Phase 2 实施结果签署单（P2-SIGN-OFF）

| 项目 | 内容 |
|---|---|
| 文档编号 | TRALANZ-P2-SIGNOFF-2026-12-30 |
| 实施周期 | 2026-12-29 ~ 2026-12-30（P2.0–P2.6：Manifest 运行时、自定义字段、作业中心、API v1/OpenAPI/API Key、Webhook、通用分步导入、阶段签署） |
| 代码基线 | HEAD `ceda6fe5`（`main`，含 P2.0–P2.5 与两次生产部署记录）；本签署提交为 P2.6（推送触发 pre-push 自动升版 `0.00.00.EZ → 0.00.00.F0`） |
| 版本 | 基线 `VERSION = InformationalVersion = 0.00.00.EZ`；生产 `CITUS_APP_VERSION = 0.00.00.EY`（已推送至 `origin/main`） |
| 结论 | **通过（含登记例外）PASS WITH EXCEPTIONS**：P2.0–P2.5 功能、测试防线、护栏 G1–G7 + G8、5 个 D7 迁移与两次获批生产部署（`EU`、`EY`）全部落地；Phase 2 新 Settings 页面的登录态视觉复核与列表/作业页生产量级 p95 性能复测未执行、P1 遗留的 CoA/JE 600ms 等四项例外仍未收口，如实登记于 §4（不粉饰为通过） |
| 生产变更 | **两次获批部署**：`0.00.00.EU`（P2.1–P2.3 迁移，2026-12-30）、`0.00.00.EY`（P2.4 + P2.5 迁移，2026-12-30 UTC 跨日）；备份、`pg_dump`、release 目录均已留档；无未批准变更；隔离库/临时文件/临时端口已全部清理 |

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
- [~] **质量门禁**：Release 0 错（仅既有 CS8602）；`Tests.UI`、`Tests.Platform`、`Business.Blazor.Tests`、相关集成测试全绿；G1–G7 + G8 PASS；**新页面 bUnit 覆盖完成，但登录态视觉确认未执行、列表/作业页生产量级 p95 与登录/CoA/JE 不回归未在 Phase 2 复测**（登记例外 §4.1、§4.2）
- [x] **P2.6**：`P2-SIGN-OFF.md` 记录证据与遗留；回滚锚点与隔离环境清理记录完整（本文件 §2.2、§4）

> 图例：`[x]` 完成；`[~]` 完成但口径需按例外理解（详见 §4）。

---

## 4. 例外与遗留登记（按重要性）

### 4.1 新 Settings 页面登录态视觉确认未执行（质量门禁例外）

- **事实**：Phase 2 新增/改动的 Settings 页面 6 处（`/settings/custom-fields`、`/settings/jobs`、`/settings/api-keys`、`/settings/webhooks`、`/settings/imports`、`/settings/imports/new`）与侧栏导航入口均有 bUnit 交互测试（ImportsPageTests、WebhooksPageTests、ApiKeysPageTests、BackgroundJobsPageTests、CitusCustomFieldsPanelTests）与生产页面 200 冒烟（23KB 级壳页），但**未在隔离环境（克隆库 + 合成账号）运行 `tools/ui-visual/capture.js` 做像素对比**；生产未注入合成账号。
- **影响**：布局漂移、样式回归（尤其向导步骤条、错误行高亮、抽屉表单）只能由 bUnit DOM 断言与人工肉眼确认，缺少像素级防线。
- **收口要求**：在隔离环境（克隆库 + 合成账号）将 6 个新页面加入 `tools/ui-visual` 清单、首拍 `visual-baseline` 并人工确认「新增导航/入口属意图内变化」；Phase 1 遗留的登录态 10 页与 P1.2 三页补拍一并执行（与 §4.2 同批）。

### 4.2 性能不回归未在 Phase 2 复测；Phase 1 四项例外仍未收口

- **事实**：Phase 2 未运行 `tools/ui-perf`（登录/CoA/JE/PayBills/hotkeys 与新增列表/作业页 p95）。P1 签署单 §4.1–4.4 的四项例外（CoA/JE 首载 600ms 未达；登录态视觉；生产量级 `EXPLAIN` 复测；P1.1 后全量 L2 未重跑）在 Phase 2 **未被处理**。
- **缓解证据**：Phase 2 未改过账引擎与会计表（仅抽共享 `CustomerCreationService`/`VendorCreationService` 与 `PostgresCustomFieldStore.SaveValuesAsync` 同事务 outbox，均为既有路径的审计/事件补充）；列表新增 `ListPaging` 的 6 个端点（imports/webhooks/jobs/custom-fields/api-keys/v1）均带 `company_id` 索引与 `LIMIT/OFFSET`；全量测试以各单元/合约/bUnit 项目 + 隔离库 IntegrationTests 81/81 复跑替代 L2，未重跑 Phase 0 L2 18 工程套件。
- **收口要求**：在隔离环境重跑 `tools/ui-perf`（含新增 Settings 页）与 Phase 0 L2 全量；在生产量级克隆库以 RLS 会话复测列表/作业页 `EXPLAIN`（只读）；对 CoA/JE 600ms 目标作出「调整预算或独立渲染架构项」的书面决定。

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
| 前置签署 | `P1-SIGN-OFF.md`（PASS WITH EXCEPTIONS，2026-12-29，四项例外见其 §4） |

---

## 6. 签署意见

Phase 2 的平台扩展骨架——Manifest v1 运行时（P2.0）、自定义字段与字段级权限（P2.1）、持久化作业中心（P2.2）、版本化 API v1 / OpenAPI 3.1 / API Key（P2.3）、事务性 outbox Webhook 与 SSRF 防护（P2.4）、通用分步 CSV 导入（P2.5）——均已按设计实现，通过单测/合约/bUnit/隔离库集成测试与护栏 G1–G7 + G8；5 个 D7 迁移全部为纯新增表、在隔离克隆库两轮幂等并通过 RLS 跨租户探测；生产两次获批部署（`EU`、`EY`）健康检查、页面冒烟与只读核对全部通过，备份/回滚锚点与隔离环境清理记录完整；净室护栏 G8 全程 0 命中。

**签署结论：通过（含登记例外，PASS WITH EXCEPTIONS）。**

- 功能与工程门禁满足进入 Phase 3 的前提；
- **§4.1 新页面登录态视觉确认**、**§4.2 性能复测与 P1 遗留四项例外**未收口，不作达标声明，须在 Phase 3 首批功能合入前于隔离环境完成并回填本签署单附页（或由项目负责人书面接受遗留）；
- **§4.3 范围性遗留**（业务过账事件、保留期清理、`/api/v1` 资源面、更多导入种类）按设计决策登记，随后续阶段排期。

> 生产当前运行 `0.00.00.EY`（`origin/main` = `ceda6fe5`，基线版本 `0.00.00.EZ`）；本签署提交推送后经 pre-push 自动升版为 `0.00.00.F0`。

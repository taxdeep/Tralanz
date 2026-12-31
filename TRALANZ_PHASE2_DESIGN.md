# Tralanz ERP 升级 — Phase 2 详细设计说明书
## 平台扩展骨架：模块契约、自定义字段、作业中心、开放 API 与 Webhook、通用分步导入

| 项目 | 内容 |
|---|---|
| 文档编号 | TRALANZ-P2-DESIGN-2026-12-29 |
| 对应主计划 | `TRALANZ_ERP_FUNCTIONAL_PLAN.md` §6 Phase 2、§5.1–§5.8、§8 D1–D6（重点 D6 两步收敛） |
| 前置门禁 | `P1-SIGN-OFF.md`（有条件通过，2026-12-29） |
| 代码基线 | HEAD `7ea344db`（`main`） |
| 版本基线 | 本地 `VERSION = 0.00.00.EQ`，生产 `0.00.00.EQ`；Phase 2 首个实现提交递增为 `0.00.00.ER` |
| 阶段性质 | **设计说明书**：本文档不修改任何生产代码、数据库或配置；确认 §16 决策后按 §14 顺序实施 |
| 净室 | 见 §12；所有实现提交带 `Clean-Room: spec-only` trailer，须通过护栏 G8 |

---

## 0. 执行摘要

Phase 2 不新增会计业务域，建设「平台扩展骨架」：让后续模块**不改核心代码**即可注册导航/权限/字段/事件，让长任务与外部集成有**统一的持久化承载**。按 D6「两步收敛」，本轮只做第一收敛：

1. **Manifest 运行时（P2.0）**：模块契约校验、拓扑排序、启动同步到既有 `platform_modules`（保留 SysAdmin JSON 键、禁止静默降级）、公司开关目录由清单生成、启停门禁；护栏新增 **G7 模块契约完整性**。
2. **自定义字段与字段级权限（P2.1）**：公司级字段定义 + 值存储（侧车表，不改任何既有表）+ 类型/校验 + 读/写权限令牌；首批接入 Customers / Vendors 页面。
3. **作业中心（P2.2）**：持久化作业表、进度/取消/重试/幂等、PostgreSQL `SKIP LOCKED` 抢占、进程内后台 Worker、公司级作业页面。
4. **版本化 API v1 + OpenAPI + API Key/Scopes（P2.3）**：`/api/v1/*` 最小资源面（客户只读/创建、作业只读与取消）、`/api/v1/openapi.json`、公司绑定 API Key（仅存哈希）与 Scope 校验。
5. **Webhook（P2.4）**：订阅管理、事务性 outbox、HMAC-SHA256 签名、指数退避重试、死信与投递日志；P2 只发平台事件，业务过账事件延后（见 §8.2）。
6. **通用分步导入（P2.5）**：CSV 上传 → 字段映射 → 校验预览 → 提交（走作业中心、逐行幂等、可下载错误行）；首批 Customers / Vendors。

**明确不做（按 D6 与主计划）**：视图继承（`ViewExtension`）、声明式工作流/状态机（E8）、审批引擎（E9）延至 P2.5/P3；不做 Studio 式无代码构建器；不修改 Posting / FX / Tax / Inventory 引擎；不修改任何既有表/列/约束；不做业务过账事件的 Webhook 发射（待过账引擎钩子专项评审）。

---

## 1. 入口条件与继承约束

| 条件 | 状态 |
|---|---|
| Phase 1 已签署 | ✅ `P1-SIGN-OFF.md`（有条件通过；§4 例外登记仍跟踪） |
| 生产运行 `0.00.00.EQ`，4 服务 active | ✅ 2026-12-29 只读核对 |
| G1–G6 + G8 护栏 PASS（G3=171、G4=84/0、G8=0 命中） | ✅ 基线 |
| 测试防线可用 | ✅ `Tests.UI`（bUnit 91 例）、`Citus.Business.Blazor.Tests`（46 例）、`tools/ui-perf`、`tools/ui-visual` |
| 隔离库与部署脚本经验 | ✅ `deploy/migrations` + 克隆库 + 合成测试账号流程已多次演练 |

**继承的硬约束**：

- **公司隔离第一**：所有含公司数据的表 `company_id char(7) not null`，启用并强制 RLS `tenant_isolation`（模式沿用 `2026-12-28-journal-entry-templates.sql`），`citus_app` 授权；无公司归属的平台元数据不落业务行。
- **会计真相零触碰**：不写 `journal_entries` / `ledger_entries` / `ar_open_items` / `ap_open_items` / `fx_revaluation_batches`；一切业务写入经既有应用服务/存储/Posting 引擎；G2 基线不得新增命中。
- **数据库只加不改**：Phase 2 全部迁移只**新建表与自有索引**；**不 ALTER 任何既有表**（自定义字段用侧车值表，见 §5）。
- **命名与落点**：不新增项目根（G5 不变）；平台契约/服务落 `Citus.Platform.Core`，持久化落 `Citus.Platform.Infrastructure`，端点落 `Citus.Accounting.Api/Endpoints` 与 `BackgroundServices`，UI 落 `Citus.Business.Blazor` / `Citus.Ui.Shared` / `Citus.SysAdmin.Blazor`；测试落既有 `Tests.UI`、`Citus.Accounting.IntegrationTests` 及新增 `backend/src/Tests/Platform`（`Tests.*` 类别内）。
- **权限单一真源**：继续使用 `CompanyMembershipPermissionCatalog` 细粒度令牌与 `[HasPermission]`；新增能力只向该目录追加令牌并同步 `CompanyMembershipPermissionPresets`，不建平行权限体系。
- **前端纪律**：Blazor Server + Radzen；复用 `Citus*` / `TzDoc*` 共享组件；客户端不承载权威校验。
- **净室**：只以公开文档、公开标准与本仓库规格为输入；见 §12。

---

## 2. 现状复核（代码实证，2026-12-29）

| 项 | 实测事实 | 对 Phase 2 的含义 |
|---|---|---|
| 平台元数据表 | `platform_modules(id, module_key unique, json jsonb)`、`platform_entities(entity_name unique, module_key, storage_table, json, ...)` 已存在（`2026-05-12-platform-runtime-support.sql`） | 直接复用；Manifest 运行时只是写入 `json.manifest` 子节点与校验，不建新注册表 |
| 当前注册模块 | `CitusPlatformKernel.GetBuiltInModules()` 仅 3 个 SysAdmin 元数据键：`platform` / `accounting` / `sysadmin`；`PlatformModuleManifest` 是简单 record（无版本/依赖/开关/过账契约） | 需扩展契约模型（Manifest v1，已在 `TRALANZ_MODULE_MANIFEST_V1.md` 定义）并新增 `core.jobs` / `core.extension` / `task` 的声明式清单 |
| 模块开关 | `company_module_flags` + `CompanyModuleFlagCatalog.Options`（静态仅 `task`）；`PostgreSqlCompanyModuleFlagStore.ListAsync/SetEnabledAsync` 与 `CompanyModuleFlagWorkflow` 直接读静态 `Options`；API 门禁 `RequireModuleEnabled` 未启用返回 404；导航 `NavMenuItem.ModuleKey` 过滤 | 目录需改为「由 Manifest 生成的提供者」，但 `task` 行为必须逐字节等价；静态 `Task` 常量保留兼容 |
| 权限 | 细粒度令牌 `module.resource.action`（如 `ar.invoice.view`、`settings.modules.toggle`）在 `CompanyMembershipPermissionCatalog`；旧 8 个粗粒度令牌仍在用 | 新能力追加令牌 + 预设同步；`HasPermission` 扩展沿用 |
| 审计 | `audit_logs(company_id, actor_type, actor_id, entity_type, entity_id uuid, action, payload, created_at)`；各存储直接 INSERT | 新能力统一写 `audit_logs`；新表主键用 uuid 可直接满足 `entity_id uuid` |
| 后台作业 | 全仓无 `IHostedService` / `BackgroundService` / `Channel`（代码检索 0 命中） | 作业中心与 Webhook 投递是纯新增；首个 Hosted Service 落 `Citus.Accounting.Api` |
| API 鉴权 | 业务 API 走三头会话（SessionToken / UserId / ActiveCompanyId），`BusinessRouteGuard` 校验令牌、公司绑定、公司只读、维护态 | `/api/v1` 的 API Key 鉴权必须复用这些校验语义（公司绑定、只读/维护态），不得削弱既有守卫 |
| 版本化 API / OpenAPI / Key / Webhook / 自定义字段 / 导入 | 无 `/api/v1` 映射、无 OpenAPI 文档、无 API Key 表/代码、无 Webhook 表/代码、无自定义字段表/代码；`QuickBooks Journal Import` 仅有迁移与专用导入代码（不具通用性） | 全部为新建；导入框架不改既有 QuickBooks 导入 |
| 迁移护栏 | G3 仅统计 `*Repository.cs`/`*Store.cs` 中 inline `alter table`（基线 171）；迁移文件在 `deploy/migrations/YYYY-MM-DD-*.sql` | 新表迁移不触发 G3；禁止在任何新 Repository/Store 里写 inline DDL |
| 测试工程 | `backend/src/Tests/UI`（bUnit）、`backend/tests/Citus.Accounting.IntegrationTests`（PostgreSQL 夹具）、`Citus.Business.Blazor.Tests` | 新纯逻辑测试落新建 `backend/src/Tests/Platform`（`Tests.*`），DB/RLS 用例补进既有 IntegrationTests 夹具 |

---

## 3. 架构与代码落点

```
Citus.Business.Blazor / Citus.SysAdmin.Blazor / Citus.Ui.Shared
        │  （Settings 页面、共享面板/进度条、客户端服务）
        ▼
Citus.Accounting.Api
  Endpoints/Platform*Endpoints.cs      /accounting/* 管理与查询端点
  Endpoints/ApiV1Endpoints.cs          /api/v1/* 版本化开放端点
  BackgroundServices/JobWorkerService.cs
  BackgroundServices/WebhookDispatcherService.cs
  Authorization/ApiKeyAuthentication.cs
        │
        ▼
Citus.Platform.Infrastructure (PostgreSQL)
  Persistence/Postgres*Repository.cs   Manifest 同步、字段、作业、Key、Webhook、导入
        │
        ▼
Citus.Platform.Core
  Modules/         Manifest v1 record、校验器、拓扑排序、ModuleRegistry、Manifest 声明
  Extension/       CustomField 定义/校验/权限、Import 契约、Webhook 事件契约
  Jobs/            Job 契约、IJobHandler、状态机纯逻辑
```

- **依赖方向**：`Infrastructure → Core`；`Api → Infrastructure/Core/Modules`；UI 只经 API 客户端；`Citus.Platform.Core` 不引用 `Modules.*` / `Engines.*` / UI（满足 G1）。
- **不新增项目根**：全部落在现有合法根或 `Tests.*` 下。
- **共享原语**：分页复用 `ListPaging` / `X-Total-Count`；CSV 复用 `CsvText`（RFC 4180）；提示复用 `CitusPager` / `CitusDataGrid` / `CitusPageHeader` / `CitusFormField`；密钥加密复用 `IPlatformSecretProtector`。

---

## 4. Manifest 运行时（P2.0）

### 4.1 契约模型

`Citus.Platform.Core.Modules.ModuleManifestV1`（不可变 record）按 `TRALANZ_MODULE_MANIFEST_V1.md` §3 字段：

- 身份：`SchemaVersion=1`、`Id`（`^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)*$`，长度 ≤ 64）、`Name`、`Category`（`core|engine|business|platform|ai|connector`）、`Version`（语义化三段）。
- 展示：`Display { Title, NavSection, Icon }`；`NavSection` 必须是权威文档 §21.1 的 8 组之一。
- 装配：`DependsOn[]`、`Activation { Mode: always_on|company_flag|policy_table, DefaultEnabled, TogglePermission }`。
- 治理：`Schema.Migrations[]`、`Permissions[]`、`Entities[]`、`NavContributions[]`。
- 强制：`PostingContract`（非空；纯查询/配置模块填 `none`）、`ExtensionPoints[]`、`UninstallPolicy`（`block_if_data_exists|metadata_only`）。

**首批声明**：`core.platform`、`core.company`（always_on）、`core.jobs`、`core.extension`（always_on）、`task`（company_flag，`defaultEnabled=false`，`togglePermission=settings.modules.toggle`）。其余 24 个基线模块的清单随对应阶段落地；`TRALANZ_MODULE_MANIFEST_V1.md` §4 的 29 个 ID 作为后续验收基线，不在 P2.0 一次写死。

### 4.2 加载、校验与拓扑

- 各模块以 `IModuleManifest` 实现（DI 注册）；`ModuleRegistry` 单例在启动时收集全部实现并校验：
  1. `Id` 重复即失败；正则/枚举/语义化版本不合法即失败；
  2. `DependsOn` 必须指向已注册 ID 且无环（Kahn 拓扑排序；有环启动失败并列出环路径）；
  3. `company_flag` 的 `defaultEnabled` 必须为 `false`；
  4. `PostingContract` 为空失败；非 `none` 时必须包含 `Engines.Posting` 字样；
  5. `NavContributions.moduleKey` 必须等于自身 `Id`（或 `always_on` 时为 null）；
  6. `Schema.Migrations` 路径必须匹配 `deploy/migrations/YYYY-MM-DD-*.sql`（不要求文件运行时存在，部署流水线校验）；
  7. `Permissions` 必须存在于 `CompanyMembershipPermissionCatalog.KnownTokens`（P2.0 第一步扩展该目录暴露 `KnownTokens`）。
- 任一失败：启动抛出带完整错误清单的异常（fail-fast，容器健康检查失败），并写错误日志；不允许带病启动。

### 4.3 同步到 `platform_modules`（只加不改）

- 写入策略：按 `module_key` `INSERT ... ON CONFLICT (module_key) DO UPDATE SET json = jsonb_set(platform_modules.json, '{manifest}', @manifest, true), updated_at = now()`——**只替换/新增 `manifest` 子节点，保留 SysAdmin 既有键**（当前 `PostgresPlatformMetadataRepository.UpsertModuleAsync` 是整段覆盖，需新增专用 `UpsertManifestNodeAsync`，不改旧行为）。
- **禁止静默降级**：读取既有 `json->'manifest'->>'version'`；若既有版本高于当前清单版本，记录错误并启动失败（除非显式配置 `Platform:AllowManifestDowngrade=true`，默认 false）。
- 执行位置：SysAdmin 启动引导（`PlatformCoreBootstrapper` 旁）执行同步；Accounting.Api 启动时只做本地校验与内存注册表，不写元数据（避免双写与权限依赖）。

### 4.4 开关目录与生命周期门禁

- `ICompanyModuleCatalog`（单例，由 `ModuleRegistry` 生成）提供 `Options`（仅 `activation.mode == company_flag` 的清单）与 `NormalizeKey/IsKnown`。
- `PostgreSqlCompanyModuleFlagStore`、`CompanyModuleFlagWorkflow` 构造注入该目录；`CompanyModuleFlagCatalog.Task` 常量保留，`task` 的列表/开关/审计结果与现状完全一致（回归测试锁定）。
- **启用门禁**：`dependsOn` 中的 `company_flag` 依赖须已在本公司启用；`always_on` 视为满足；迁移须已记录在 `schema_migrations`（以文件名匹配；表不存在时跳过该检查并记 warning）。不满足返回 409 与可读原因。
- **禁用门禁**：先用模块声明的 `IModuleDataProbe.HasBusinessDataAsync(companyId)` 检查（`task` 探针：存在未删除 task 即阻断）；阻断返回 409，不改变开关。无探针的模块默认允许禁用（只隐藏功能，不删数据）。
- **卸载语义**：`block_if_data_exists` 下若探针发现数据则拒绝；否则只移除 `platform_modules` 中该模块的 `manifest` 节点并清理导航贡献，不删业务数据。P2 仅提供应用服务与测试，不暴露破坏性 HTTP 端点。

### 4.5 API / UI

- `GET /accounting/platform/modules`（会话 + `settings.modules.toggle` 或 owner）：返回内存注册表清单与公司启用状态（只读）。
- SysAdmin `ModulesPage` 显示：版本、依赖、激活模式、过账契约、卸载策略、最后同步时间；公司功能开关页展示清单描述与依赖提示。
- 新模块注册演示测试：测试工程注册一个 fixture `IModuleManifest`，断言进入目录/校验/拓扑结果且不修改任何产品清单。

### 4.6 护栏 G7（模块契约完整性）

- `tools/check-architecture-guardrails.sh` 新增 **G7**：扫描 `backend/src/**/ModuleManifests/*.cs`（约定清单文件目录）中的每个清单声明，要求同时出现 `PostingContract`、`UninstallPolicy`、`Activation`、`DependsOn`、`Version`、`SchemaVersion` 且 `Id` 字面量符合正则；扫描 `deploy/migrations` 中存在被声明的迁移（若声明）——基线 0，失败即 FAIL。最终输出统一为 `RESULT: PASS (G1-G7, G8)`。
- 运行时完整性由 `ModuleRegistry` 校验测试兜底（G7 只是静态哨兵，不替代运行时校验）。

---

## 5. 自定义字段与字段级权限（P2.1）

### 5.1 存储（决策 D-P2-1：侧车表，推荐）

```sql
create table if not exists custom_field_definitions (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) not null references companies(id) on delete cascade,
  entity_name text not null,
  field_key text not null,
  label text not null,
  field_type text not null,
  options jsonb not null default '[]'::jsonb,
  validation jsonb not null default '{}'::jsonb,
  read_permission text null,
  write_permission text null,
  display_order int not null default 0,
  is_active boolean not null default true,
  created_at timestamptz not null default now(),
  created_by_user_id char(7) null references users(id) on delete set null,
  updated_at timestamptz not null default now(),
  updated_by_user_id char(7) null references users(id) on delete set null,
  constraint custom_field_definitions_type_chk
    check (field_type in ('text','textarea','number','decimal','date','boolean','select')),
  constraint custom_field_definitions_key_chk
    check (field_key ~ '^[a-z][a-z0-9_]{0,39}$')
);
create unique index if not exists ux_custom_field_definitions_key
  on custom_field_definitions (company_id, entity_name, lower(field_key));
create index if not exists ix_custom_field_definitions_lookup
  on custom_field_definitions (company_id, entity_name, is_active, display_order);

create table if not exists custom_field_values (
  company_id char(7) not null references companies(id) on delete cascade,
  entity_name text not null,
  entity_id uuid not null,
  values jsonb not null default '{}'::jsonb,
  updated_at timestamptz not null default now(),
  updated_by_user_id char(7) null references users(id) on delete set null,
  primary key (company_id, entity_name, entity_id)
);
```

两表均启用 RLS（`tenant_isolation` + `force` + `citus_app` 授权，模式同 D7 迁移）。

**为什么不 ALTER 既有表**：主计划 §5.5 要求「不修改核心表结构」；侧车表对任意白名单实体零 DDL 扩展、可整体回滚、避免 `invoices`/`bills` 等大表加列重写；读路径仅按需批量查询。代价是列表宽表筛选不在 P2 范围（如需，P2.5 再评估投影）。

### 5.2 白名单与保护规则

- 可扩展实体白名单（按 `platform_entities.entity_name`）：P2 首批 `customers`、`vendors`；后续批次可扩展到 `invoices`、`bills`、`items`、`quotes`、`sales_orders`、`purchase_orders`、`expenses`（扩展需改代码白名单 + 测试）。
- **永久禁止**：`journal_entries`、`journal_entry_lines`、`ledger_entries`、`ar_open_items`、`ap_open_items`、`fx_revaluation_batches`、`accounts`、`tax_codes`、`companies`、`users` 等会计真相/身份实体；尝试定义返回 422。
- `field_key` 不得与实体自身核心列名冲突（代码维护保留名集合，按实体从 `CitusPlatformKernel` 的 `CoreEntityDefinition.Fields[].Name` 读取）；不覆盖任何核心/金额/汇率/科目字段。
- 定义变更只影响后续读取；停用（`is_active=false`）保留历史值不再展示/校验；`DELETE` 仅允许未产生任何值的定义（有值时只能停用）。

### 5.3 值类型与校验（服务端权威）

| 类型 | JSON 表示 | 校验 |
|---|---|---|
| `text` | string | `maxLength`（默认 500）、可选 `pattern`（正则长度≤200） |
| `textarea` | string | `maxLength`（默认 4000） |
| `number` | 整数 number | `min`/`max` |
| `decimal` | string 十进制文本 | `precision`（1–18）/`scale`（0–6）、`min`/`max`（按十进制字符串比较） |
| `date` | `yyyy-MM-dd` string | 严格日期解析 |
| `boolean` | bool | — |
| `select` | string | 必须在 `options[].value` 内；`options` 唯一、≤200 项 |

- 必填 `validation.required=true` 的字段在定义启用时必须有值；`defaultValue` 在新建实体面板初始化时作为客户端建议值，不落库直到保存。
- 未知字段键 → 422；停用字段的提交值忽略（不报错）；只做全量替换 `PUT`（提交的键集合为最终值集合，未提交的可写字段视为清空）。
- 实体必须存在且属于当前公司（通过既有实体读取服务校验）；不存在返回 404。

### 5.4 字段级权限

- `read_permission` / `write_permission` 取值为 `CompanyMembershipPermissionCatalog.KnownTokens`（空 = 继承实体现有权限：能看客户即可读，能编辑客户即可写）。
- 服务端过滤：读取时无 `read_permission` 的字段**不出现在响应中**（不是返回 null）；写入包含无 `write_permission` 的字段键 → 403。
- UI：`CitusCustomFieldsPanel` 只渲染服务端返回的可见字段；无写权限时只读。
- 不引入缓存：自定义字段值不进 `CompanyDictionaryCache`，避免跨权限泄漏。

### 5.5 API 与 UI

- 定义管理（`settings.custom_fields.view/manage`）：
  - `GET /accounting/custom-fields?entityName=&includeInactive=`（分页可复用列表分页约定；返回定义，权限字段原样给管理员）
  - `POST /accounting/custom-fields`、`PUT /accounting/custom-fields/{id}`、`POST /accounting/custom-fields/{id}/deactivate|activate`、`DELETE /accounting/custom-fields/{id}`
- 值读写（继承实体权限 + 字段级权限）：
  - `GET /accounting/custom-field-values/{entityName}/{entityId}`
  - `PUT /accounting/custom-field-values/{entityName}/{entityId}`
  - 每次写入写 `audit_logs`（`action = custom_field_value.updated`，payload 含前后值，排除无权限字段）。
- UI：Settings 新增 **Custom Fields** 页（列表/新建/编辑/启停/排序）；Customers、Vendors 编辑页底部挂载 `CitusCustomFieldsPanel`；保存随实体保存动作一起提交，失败时显示字段级错误。

### 5.6 验收

- bUnit：面板可见/只读/隐藏字段渲染；纯逻辑：各类型校验、未知键、必填、停用字段处理。
- 集成（隔离库）：定义 CRUD 与重名索引；值 upsert 与审计；不同公司互不可见（RLS 双会话）；无 `read_permission` 的用户读不到字段；跨公司 `entity_id` 拒绝；会计真相实体被拒 422。
- 回归：客户/供应商既有保存、列表与权限测试不变。

---

## 6. 作业中心（P2.2）

### 6.1 存储

```sql
create table if not exists platform_jobs (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) null references companies(id) on delete cascade,
  job_type text not null,
  display_name text not null default '',
  status text not null default 'queued',
  progress smallint not null default 0,
  payload jsonb not null default '{}'::jsonb,
  result jsonb null,
  error_message text null,
  attempts int not null default 0,
  max_attempts int not null default 3,
  idempotency_key text null,
  priority int not null default 100,
  available_at timestamptz not null default now(),
  cancel_requested boolean not null default false,
  lease_expires_at timestamptz null,
  created_by_user_id char(7) null references users(id) on delete set null,
  created_at timestamptz not null default now(),
  started_at timestamptz null,
  completed_at timestamptz null,
  constraint platform_jobs_status_chk
    check (status in ('queued','running','succeeded','failed','cancelled')),
  constraint platform_jobs_progress_chk check (progress between 0 and 100)
);
create unique index if not exists ux_platform_jobs_idempotency
  on platform_jobs (company_id, job_type, idempotency_key)
  where idempotency_key is not null;
create index if not exists ix_platform_jobs_claim
  on platform_jobs (status, priority, available_at, created_at)
  where status = 'queued';
create index if not exists ix_platform_jobs_company_created
  on platform_jobs (company_id, created_at desc);

create table if not exists platform_job_events (
  id bigserial primary key,
  job_id uuid not null references platform_jobs(id) on delete cascade,
  company_id char(7) null,
  level text not null default 'info',
  message text not null,
  data jsonb not null default '{}'::jsonb,
  created_at timestamptz not null default now()
);
create index if not exists ix_platform_job_events_job
  on platform_job_events (job_id, id);
```

RLS：两张表按公司隔离（`company_id is null` 的系统作业仅 `bypass_company_filter` 可见；公司会话只能看本公司）。

### 6.2 状态机与不变量

```
queued ──▶ running ──▶ succeeded
  │           ├──────▶ failed（永久错误或 attempts >= max_attempts）
  │           ├──────▶ queued（可重试错误且 attempts < max_attempts，available_at = now + backoff）
  │           └──────▶ cancelled（cancel_requested 在检查点被观察到）
  └──────────▶ cancelled
```

- 状态只允许上述迁移；终态（succeeded/failed/cancelled）不可再变更（`retry` 是把 failed/cancelled 重新入队为新尝试：`status='queued', attempts=0, cancel_requested=false, available_at=now()`，保留事件与 `retry_of` 记录在事件中）。
- 所有迁移写 `platform_job_events`；`succeeded/failed/cancelled` 终态同时发平台事件（§8.2）。
- `progress` 单调不减（0–100）；完成时写 100。

### 6.3 Worker（`JobWorkerService` Hosted Service）

- 位于 `Citus.Accounting.Api`，随 API 进程启动；单实例内并发度 `Platform:Jobs:MaxConcurrency`（默认 2）。
- 抢占：`WITH next AS (SELECT id FROM platform_jobs WHERE status='queued' AND available_at <= now() ORDER BY priority, created_at FOR UPDATE SKIP LOCKED LIMIT 1) UPDATE platform_jobs j SET status='running', attempts=attempts+1, started_at=now(), lease_expires_at=now()+interval '15 minutes', progress=0 FROM next WHERE j.id=next.id RETURNING j.*`。
- 心跳：处理期间每 30s 更新 `lease_expires_at`；崩溃/关机后租约到期由清扫逻辑重新入队（若 attempts < max_attempts，否则 failed）。
- 取消：取消 API 置 `cancel_requested=true`；Worker 以 1s 轮询数据库标志（或 PG `LISTEN/NOTIFY` 作为优化）触发 `CancellationToken`，处理器在检查点响应 → `cancelled`。
- 退避：`delay = min(10 minutes, 15s × 2^(attempts-1))`；永久错误抛 `JobPermanentException` 直接 failed；未知 `job_type` 直接 failed（不重试）。
- 处理器契约：`IJobHandler { string JobType; Task<JobResult> ExecuteAsync(JobContext ctx, CancellationToken ct); }`；`JobContext` 提供 `CompanyId/JobId/Payload/ReportProgress(percent, message)/Event(message, data)`；DI 按 `JobType` 注册并校验唯一。
- 至少一次语义：崩溃重跑可能重复执行处理器，处理器必须幂等（按作业 id/业务幂等键）。
- 关闭：`HostedService` 收到停止信号后停止抢占，等待在跑作业 ≤30s；超时则交给租约清扫。

### 6.4 API 与 UI

- `POST /accounting/jobs`（创建；支持 `Idempotency-Key` 头；同公司同 `job_type` 同 key 返回已有作业 200）
- `GET /accounting/jobs?status=&q=&page=&pageSize=`（复用 `ListPaging`，`X-Total-Count`）
- `GET /accounting/jobs/{id}`、`GET /accounting/jobs/{id}/events`
- `POST /accounting/jobs/{id}/cancel`、`POST /accounting/jobs/{id}/retry`
- 权限：`settings.jobs.view`（列表/详情/事件）、`settings.jobs.manage`（取消/重试）；创建由受信服务端路径调用（未来 API v1 可暴露受控创建）。
- UI：Settings → **Background Jobs** 页（状态筛选、搜索、`CitusDataGrid`/分页条、进度条、Retry/Cancel、事件抽屉；存在 queued/running 时 2s 轮询，否则停止）。导航加入 Settings 组（始终可见，由权限控制页面操作）。
- P2.2 不预置业务处理器；在测试工程注册测试处理器验证；首批真实处理器为 P2.4 `webhook.test` 与 P2.5 `import.commit`。

### 6.5 验收

- 纯逻辑：状态机合法/非法迁移、退避计算。
- 集成（隔离库）：并发抢占不重复；幂等键去重；重试与最大次数；永久失败；取消；租约回收；跨公司不可见；`audit_logs` 记录创建/取消/重试。
- bUnit：作业页面筛选/按钮/轮询启停；API 分页头一致。

---

## 7. 版本化 API v1 + OpenAPI + API Key/Scopes（P2.3）

### 7.1 API Key

```sql
create table if not exists platform_api_keys (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) not null references companies(id) on delete cascade,
  name text not null,
  key_prefix text not null,
  key_hash text not null unique,
  scopes text[] not null default '{}'::text[],
  created_by_user_id char(7) null references users(id) on delete set null,
  created_at timestamptz not null default now(),
  last_used_at timestamptz null,
  expires_at timestamptz null,
  revoked_at timestamptz null,
  revoked_by_user_id char(7) null references users(id) on delete set null,
  constraint platform_api_keys_name_not_blank_chk check (length(btrim(name)) > 0)
);
create index if not exists ix_platform_api_keys_company
  on platform_api_keys (company_id, created_at desc);
```

- 令牌格式 `trz_<8位前缀>_<32字节随机 Base64URL>`；库内只存 SHA-256 十六进制 `key_hash` 与 `key_prefix`；明文仅在创建响应中出现一次。
- Scope 语法：`<resource>:<read|write>`；P2 白名单：`customers:read`、`customers:write`、`jobs:read`、`jobs:write`、`custom_fields:read`、`custom_fields:write`；`write` 不隐含 `read`（需同时授予）。
- 鉴权：仅 `/api/v1` 组使用 `ApiKeyAuthenticationFilter`：读 `Authorization: Bearer <token>` 或 `X-Api-Key`；哈希查表 → 校验未吊销、未过期、公司存在且非维护态（写请求）；解析出 `ApiKeyPrincipal { KeyId, CompanyId, Scopes }`，设置 `app.company_id` 供 RLS；作用域不足 403；失败 401（统一文案，不区分原因）。
- 复用现有守卫语义：维护态阻止写（503）；公司只读（inactive）阻止写（409）；限流按 key 维度（复用现有 RateLimiter，新增策略）。
- 管理 API（会话 + `settings.api_keys.view/manage`）：`GET/POST /accounting/platform/api-keys`、`POST /accounting/platform/api-keys/{id}/revoke`；创建/吊销写 `audit_logs`；UI：Settings → **API Keys** 页（创建弹窗仅显示一次明文、Scope 复选、吊销确认）。
- `last_used_at` 更新做节流（同一 key 最多每 60s 写一次，进程内 `ConcurrentDictionary` 记录），避免每请求一次写放大。

### 7.2 `/api/v1` 最小资源面（P2）

| 方法 | 路径 | Scope | 说明 |
|---|---|---|---|
| GET | `/api/v1/me` | 任意有效 key | 返回 key 名称、公司、scope |
| GET | `/api/v1/customers?page=&pageSize=&q=` | `customers:read` | 复用服务端分页客户查询；响应 `{ items, page, pageSize, total }` |
| GET | `/api/v1/customers/{id}` | `customers:read` | 公司内客户详情；越权/不存在 404 |
| POST | `/api/v1/customers` | `customers:write` | 经既有客户创建服务（同 UI 路径校验/审计），返回 201 + `Location` |
| GET | `/api/v1/jobs?status=&page=&pageSize=` | `jobs:read` | 公司作业列表（同 `/accounting/jobs` 投影） |
| GET | `/api/v1/jobs/{id}` | `jobs:read` | 作业详情与事件摘要 |
| POST | `/api/v1/jobs/{id}/cancel` | `jobs:write` | 取消；幂等（已取消/已终态返回 409 或现状） |
| GET | `/api/v1/customers/{id}/custom-fields` | `custom_fields:read` | 只返回该 key 所属公司可见字段（字段级 `read_permission` 无法映射到 key，P2 规则：只返回 `read_permission is null` 的字段，避免泄露限制字段） |

- 响应与错误：成功按上表；错误统一 RFC 7807 ProblemDetails（`type/title/status/detail/traceId`）；版本前缀固定 `/api/v1`，未来破坏性变更走 `/api/v2`。
- 现有 `/accounting/*` 端点**不变**；UI 继续使用会话鉴权；`/api/v1` 与业务写路径共用同一应用服务，不绕过权限/审计/过账。

### 7.3 OpenAPI

- `GET /api/v1/openapi.json` 返回 OpenAPI 3.1 文档（匿名只读，无敏感信息），说明 `ApiKey` security scheme、Scope、分页参数、ProblemDetails。
- 实现优先使用 .NET 10 内置 OpenAPI（若项目未引用 `Microsoft.AspNetCore.OpenApi` 则加入该包）；每个 v1 端点必须有 `.WithName`、`.WithTags`、`.Produces`/`.ProducesProblem` 与 Scope 元数据，文档由端点元数据生成而非手写两份。
- 测试：生成文档并断言包含上表全部路径与方法、包含 `X-Total-Count`/分页参数、无未标注 scope 的端点；未认证获取文档 200。

### 7.4 验收

- 集成（隔离库）：key 创建只存哈希；错误/过期/吊销 key 401；Scope 不足 403；A 公司 key 读不到 B 公司客户；只读公司 POST 409；维护态写 503；`POST /api/v1/customers` 走既有校验并写审计。
- bUnit：API Keys 页面创建后明文仅显示一次、吊销确认。

---

## 8. Webhook（P2.4）

### 8.1 存储

```sql
create table if not exists platform_webhook_subscriptions (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) not null references companies(id) on delete cascade,
  name text not null,
  target_url text not null,
  event_types text[] not null default '{}'::text[],
  secret_encrypted text not null,
  is_active boolean not null default true,
  description text not null default '',
  created_at timestamptz not null default now(),
  created_by_user_id char(7) null references users(id) on delete set null,
  updated_at timestamptz not null default now(),
  updated_by_user_id char(7) null references users(id) on delete set null,
  constraint platform_webhook_subscriptions_url_chk check (target_url ~ '^https?://'),
  constraint platform_webhook_subscriptions_events_chk check (cardinality(event_types) > 0)
);
create unique index if not exists ux_platform_webhook_subscriptions_name
  on platform_webhook_subscriptions (company_id, lower(btrim(name)));
create index if not exists ix_platform_webhook_subscriptions_active
  on platform_webhook_subscriptions (company_id, is_active);

create table if not exists platform_outbox_events (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) not null references companies(id) on delete cascade,
  event_type text not null,
  payload jsonb not null default '{}'::jsonb,
  occurred_at timestamptz not null default now(),
  created_at timestamptz not null default now()
);
create index if not exists ix_platform_outbox_events_company_type
  on platform_outbox_events (company_id, event_type, occurred_at desc);

create table if not exists platform_webhook_deliveries (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) not null references companies(id) on delete cascade,
  subscription_id uuid not null references platform_webhook_subscriptions(id) on delete cascade,
  event_id uuid not null references platform_outbox_events(id) on delete cascade,
  event_type text not null,
  status text not null default 'pending',
  attempts int not null default 0,
  next_attempt_at timestamptz not null default now(),
  last_status_code int null,
  last_error text null,
  response_excerpt text null,
  created_at timestamptz not null default now(),
  completed_at timestamptz null,
  constraint platform_webhook_deliveries_status_chk
    check (status in ('pending','succeeded','failed','dead_letter')),
  constraint ux_platform_webhook_deliveries_sub_event unique (subscription_id, event_id)
);
create index if not exists ix_platform_webhook_deliveries_due
  on platform_webhook_deliveries (status, next_attempt_at)
  where status in ('pending','failed');
```

RLS 同公司隔离；`secret_encrypted` 用 `IPlatformSecretProtector` 加密，任何 API 都不回传（仅返回 `hasSecret=true` 与展示前缀）。

### 8.2 事件目录与发射

- **P2 平台事件**（`event_types` 白名单）：
  - `job.succeeded` / `job.failed` / `job.cancelled`
  - `import.completed` / `import.failed`
  - `custom_field_value.updated`
  - `webhook.test`
- **业务过账事件**（如发票/账单/凭证过账）不在 P2 发射：过账引擎零改动；待 P2.5/P3 设计 `Engines.Posting` 领域事件钩子并评审事务边界后再加入目录。
- 发射：`IWebhookEventPublisher.PublishAsync(companyId, eventType, payload, DbTransaction? tx = null)`：向 `platform_outbox_events` 插入一行（若调用方有事务则同事务写入，否则独立事务）；事件写入成功后由投递 Worker 为每个匹配的活跃订阅生成 `platform_webhook_deliveries`（唯一约束保证重复扫描不重复生成）。载荷只含必要业务字段，不含密钥/令牌/完整单据敏感字段。
- Payload 信封：`{ id, type, companyId, occurredAt, data }`。

### 8.3 投递（`WebhookDispatcherService` Hosted Service）

- 循环每 5s 抢占到期投递（`FOR UPDATE SKIP LOCKED LIMIT 20`），同机并发度默认 4。
- 请求：`POST target_url`，头：
  - `Content-Type: application/json`
  - `X-Tralanz-Event-Id`、`X-Tralanz-Event-Type`、`X-Tralanz-Delivery-Id`、`X-Tralanz-Timestamp`（Unix 秒）
  - `X-Tralanz-Signature: t=<ts>,v1=<hex(HMAC-SHA256(secret, ts + "." + rawBody))>；可按需再带 v0 兼容旧密钥（P2 不做密钥轮换）。
- 成功判定：2xx；3xx 不跟随（重定向视为失败）；超时 10s；读响应体上限 4KB 存 `response_excerpt`。
- 重试：网络错误/408/425/429/5xx 可重试；其他 4xx 直接 `dead_letter`；退避 `[1m, 5m, 30m, 2h, 6h]`（最多 5 次重试后 dead_letter）。`status` 在等待重试期间为 `failed`。
- SSRF 防护：默认只允许 `https://`（配置 `Platform:Webhooks:AllowHttp=true` 仅用于隔离/测试），解析 DNS 后拒绝回环/私有/链路本地/保留地址（可配置主机白名单 `Platform:Webhooks:AllowedHosts`）；禁止重定向；连接与读取超时分离。
- 至少一次投递：重复由 `X-Tralanz-Event-Id` 供消费方去重；不保证顺序。
- 运维：dead_letter 可在 UI 手动重试（重置 `pending`、attempts=0，仅 `settings.webhooks.manage`）；事件/投递保留 90 天，清理由后续作业处理器补充（P2 不做自动清理，仅索引支持）。

### 8.4 API 与 UI

- 管理（`settings.webhooks.view/manage`）：
  - `GET/POST /accounting/platform/webhooks`、`PUT /accounting/platform/webhooks/{id}`、`DELETE /accounting/platform/webhooks/{id}`（有未终态投递时仅允许停用，不物理删除）
  - `POST /accounting/platform/webhooks/{id}/test`（入队 `webhook.test` 作业或直接生成测试投递；返回 delivery id）
  - `GET /accounting/platform/webhooks/{id}/deliveries?status=&page=&pageSize=`
  - `POST /accounting/platform/webhooks/deliveries/{id}/retry`
  - 订阅创建时服务端生成 32 字节随机 secret，仅创建响应返回一次明文；更新可轮换 secret（旧 secret 立即失效）。
- UI：Settings → **Webhooks** 页：订阅列表/编辑（URL、事件多选、启用）、测试按钮、投递日志（状态/尝试次数/响应码/错误摘要/重试）。
- 审计：`webhook.subscription.created|updated|deleted|tested`、`webhook.delivery.retried`；不记录 secret 明文或完整签名。

### 8.5 验收

- 纯逻辑/单元：HMAC 签名向量（固定 ts/body/secret）、退避序列、可重试状态码分类、URL/DNS 防护判定（注入解析器）。
- 集成（隔离库 + 本地测试 HTTP 服务）：订阅→事件→投递成功；5xx 重试到死信；4xx 直接死信；跨公司隔离；secret 不出现在查询响应；取消/停用生效。
- bUnit：订阅表单、投递日志状态渲染。

---

## 9. 通用分步导入（P2.5）

### 9.1 存储

```sql
create table if not exists platform_import_batches (
  id uuid primary key default gen_random_uuid(),
  company_id char(7) not null references companies(id) on delete cascade,
  kind text not null,
  status text not null default 'uploaded',
  file_name text not null default '',
  row_count int not null default 0,
  valid_count int not null default 0,
  invalid_count int not null default 0,
  imported_count int not null default 0,
  skipped_count int not null default 0,
  mapping jsonb not null default '{}'::jsonb,
  summary jsonb not null default '{}'::jsonb,
  job_id uuid null references platform_jobs(id) on delete set null,
  created_by_user_id char(7) null references users(id) on delete set null,
  created_at timestamptz not null default now(),
  validated_at timestamptz null,
  completed_at timestamptz null,
  constraint platform_import_batches_status_chk
    check (status in ('uploaded','validated','committing','completed','failed','cancelled'))
);
create index if not exists ix_platform_import_batches_company
  on platform_import_batches (company_id, created_at desc);

create table if not exists platform_import_rows (
  id bigserial primary key,
  batch_id uuid not null references platform_import_batches(id) on delete cascade,
  company_id char(7) not null,
  row_number int not null,
  raw jsonb not null default '{}'::jsonb,
  normalized jsonb not null default '{}'::jsonb,
  status text not null default 'pending',
  errors jsonb not null default '[]'::jsonb,
  constraint platform_import_rows_status_chk
    check (status in ('pending','valid','invalid','imported','skipped')),
  constraint ux_platform_import_rows_batch_row unique (batch_id, row_number)
);
create index if not exists ix_platform_import_rows_batch_status
  on platform_import_rows (batch_id, status, row_number);
```

RLS 同公司隔离；两表由导入服务与作业处理器写入。

### 9.2 导入种类（P2 首批）

- `customers` 与 `vendors`：字段集由现有客户/供应商写入契约暴露的可编辑字段派生（显示名/编号策略/邮箱/电话/地址/默认币种等既有字段；不新增主数据字段）；必填字段缺失在映射/校验阶段报错。
- 种类注册：`IImportKind { string Kind; IReadOnlyList<ImportField> Fields; Task<ImportRowValidation> ValidateAsync(ImportRowContext, ct); Task<ImportRowOutcome> CommitAsync(ImportRowContext, ct); }`；内部调用既有客户/供应商应用服务/存储（与 UI 新建同路径：编号服务、校验、审计），**不直接写表、不触碰任何会计表**。
- 后续种类（期初科目、库存期初等）随对应阶段接入；QuickBooks 日记账导入保持现状，不并入。

### 9.3 流程

1. **上传**：`POST /accounting/imports`（multipart CSV；UTF-8/BOM 兼容；≤5MB、≤5,000 行；RFC 4180 解析复用 `CsvText`）→ 建批 `uploaded`，解析首行为列名，其余写入 `platform_import_rows(raw)`；超限/无表头/解析失败 422 且不落批。
2. **映射**：`POST /accounting/imports/{id}/map`，提交 `{ csvColumn -> kindField }`；服务端按种类字段定义校验重复/必填/未知映射，返回 422 明细；状态保持 `uploaded`。
3. **校验**：`POST /accounting/imports/{id}/validate`：同步（≤500 行）或异步入队 `import.validate` 作业（>500 行）；逐行按映射归一化并校验类型、必填、批内重复与既有主数据重复（按种类定义的业务键）；写 `normalized/status/errors` 与计数；有有效映射时状态转 `validated`。非法行不阻塞其他行校验。
4. **预览**：`GET /accounting/imports/{id}` 返回计数、前 50 行明细、错误摘要；错误行可用 `GET /accounting/imports/{id}/errors.csv` 导出（原列 + error 列，RFC 4180）。
5. **提交**：`POST /accounting/imports/{id}/commit`（`Idempotency-Key`；默认 `skipInvalid=false` → 存在 `invalid_count>0` 返回 409 与错误摘要；显式 `skipInvalid=true` 时跳过非法行）。状态 `validated → committing`，入队 `import.commit` 作业；处理器按 `row_number` 顺序处理 `valid` 行，每行独立事务：成功后行 `imported`、失败（如并发重名）行 `invalid` 并继续；每行更新进度；结束汇总写 `summary`（imported/skipped/failed），全部完成转 `completed`（存在行级失败仍为 completed 并附 summary；基础设施异常使作业失败则批次 `failed`，可重试）。
6. **取消**：仅 `uploaded`/`validated` 可直接 `POST .../cancel` → `cancelled`；`committing` 时取消作业，处理器在当前行结束后停止，已导入行保留（明确提示部分导入），批次 `cancelled` 且 summary 记录已导入数。
7. **幂等**：`commit` 重复调用返回当前作业/状态；重试作业只处理仍为 `valid` 的行，已 `imported` 行跳过；种类业务键防止重复实体。

### 9.4 API 与 UI

- 端点（`settings.imports.view/manage`）：上表 + `GET /accounting/imports/kinds`（字段定义）、`GET /accounting/imports?page=&pageSize=`（批次列表）。
- UI：Settings → **Imports** 页 + 向导 `/settings/imports/new`：步骤条（上传 → 映射 → 校验 → 预览 → 提交 → 结果），映射用下拉绑定列；预览表格高亮错误行；提交后显示作业进度与结果；错误 CSV 下载。复用 `CitusPageHeader`、`CitusDataGrid`、`CitusPager`；不新增骨架。
- 审计：`import.batch.created|validated|committed|cancelled`（payload 计数，不含原始行内容）。

### 9.5 验收

- 纯逻辑：CSV 边界（引号/换行/BOM/空行）、映射校验、归一化与类型错误。
- 集成（隔离库 + 作业 Worker）：上传→映射→校验→提交全流程；`skipInvalid` 开关；重复提交幂等；行级失败不中断并计数准确；取消后部分导入计数正确；跨公司隔离；错误 CSV 内容。
- bUnit：向导步骤切换、错误高亮、提交后状态展示。

---

## 10. 迁移清单（全部为新建表 + 自有索引，无既有表改动）

| 迁移文件（`deploy/migrations/`） | 内容 | 回滚（写在文件头） |
|---|---|---|
| `2026-12-30-custom-fields.sql` | `custom_field_definitions`、`custom_field_values`、索引、RLS | `drop table if exists custom_field_values; drop table if exists custom_field_definitions;` |
| `2026-12-30-job-center.sql` | `platform_jobs`、`platform_job_events`、索引、RLS | `drop table if exists platform_job_events; drop table if exists platform_jobs;` |
| `2026-12-30-phase2-api-keys.sql` | `platform_api_keys`、索引、RLS | `drop table if exists platform_api_keys;` |
| `2026-12-30-phase2-webhooks.sql` | `platform_webhook_subscriptions`、`platform_outbox_events`、`platform_webhook_deliveries`、索引、RLS | 按依赖逆序 drop |
| `2026-12-30-phase2-imports.sql` | `platform_import_batches`、`platform_import_rows`、索引、RLS | 按依赖逆序 drop |

- 全部遵循 D7 模板：`create table if not exists`、索引 `if not exists`、RLS 块以 `citus_app` 角色存在性守卫、`force row level security`、`tenant_isolation` 策略；可重复执行。
- 迁移日期为实现当日；若实施跨日，以创建日期命名并同步本表。
- 部署纪律沿用：先 `pg_dump`、先隔离库重放两轮验幂等、生产另行批准后应用。

---

## 11. 权限、审计与安全

**新增权限令牌**（追加到 `CompanyMembershipPermissionCatalog` 与 `CompanyMembershipPermissionPresets`：Owner 默认全量；其他预设默认不含，由管理员按需授予；旧令牌与既有成员权限不变）：

| 令牌 | 用途 |
|---|---|
| `settings.custom_fields.view` / `settings.custom_fields.manage` | 自定义字段定义查看/管理 |
| `settings.jobs.view` / `settings.jobs.manage` | 作业中心查看/取消/重试 |
| `settings.api_keys.view` / `settings.api_keys.manage` | API Key 查看/创建/吊销 |
| `settings.webhooks.view` / `settings.webhooks.manage` | Webhook 查看/管理/重试 |
| `settings.imports.view` / `settings.imports.manage` | 导入批次查看/上传/提交 |

**审计动作**（`audit_logs`）：`module.enabled|disabled`、`custom_field.definition.created|updated|activated|deactivated|deleted`、`custom_field_value.updated`、`job.created|cancelled|retried`、`api_key.created|revoked`、`webhook.subscription.created|updated|deleted|tested`、`webhook.delivery.retried`、`import.batch.created|validated|committed|cancelled`。

**安全不变量**：

- 所有公司数据表 RLS 强制；所有新端点从会话/API Key 解析公司，不接受请求体中的 `companyId` 覆盖。
- 新表不存明文密钥：API Key 仅哈希；Webhook secret 加密存储且仅创建/轮换时返回一次。
- 日志与审计不写令牌、secret、完整请求头；ProblemDetails 不泄露内部异常堆栈。
- 后台 Worker 只按已登记 `JobType` 执行，不接受任意类型/委托输入。
- `/api/v1` 与 `/accounting` 共用应用服务与权限/审计门禁；不因 API Key 绕过公司只读、维护态、Posting 规则。

---

## 12. 净室声明

- **参考输入**：仅公开产品文档与可观察能力（Sage 50 / QuickBooks / NetSuite / Odoo 公开帮助与开发者文档中关于模块清单与开关、自定义字段、后台作业队列、API Key/Scope、Webhook 订阅与重试、CSV 分步导入的用户可见行为），以及公开标准：RFC 4180（CSV）、RFC 7807（Problem Details）、OpenAPI 3.1、HMAC-SHA256、语义化版本。访问日期：2026-12-29。仅用于提炼能力目标与可观察契约。
- **声明**：未读取、复制、翻译或改名复用任何参考产品的源码、内部 schema、UI 文案、测试夹具或许可证片段。Manifest v1 运行时、侧车自定义字段模型、作业状态机与 Worker、API Key/Scope、Webhook outbox/HMAC/重试、分步导入均为 Tralanz 依据本仓库规格与公开标准的独立设计；表名、类名、路由与文案均为原创命名（遵循权威文档 §28.5）。实现提交带 `Clean-Room: spec-only (refs: TRALANZ_PHASE2_DESIGN.md §12)` trailer，护栏 G8 须保持 0 命中。

---

## 13. 验收标准（Phase 2 DoD）与测试策略

**DoD 清单**（全部满足方可签署 `P2-SIGN-OFF.md`）：

- [x] P2.0：Manifest v1 契约校验/拓扑/同步/目录生成落地；`task` 开关行为回归等价；G7 上线且 `RESULT: PASS (G1-G7, G8)`；新增 `Tests.Platform` 入解决方案且 G5 unknown_roots=0（实施记录见 §18）
- [x] P2.1：自定义字段定义/值/校验/字段级权限与 Customers/Vendors 面板；会计真相实体拒绝；跨公司 RLS 测试通过（实施记录见 §19）
- [x] P2.2：作业中心表/Worker/API/UI；并发抢占不重复、取消、重试/退避、幂等键、租约回收有集成测试（实施记录见 §20）
- [x] P2.3：`/api/v1` 最小资源面 + `/api/v1/openapi.json` + API Key 哈希存储/Scopes/吊销/UI；文档测试覆盖全部路径（实施记录见 §21）
- [x] P2.4：Webhook 订阅/outbox/签名投递/重试死信/SSRF 防护/日志 UI；HMAC 向量与本地测试服务端到端通过（实施记录见 §22）
- [x] P2.5：Customers/Vendors CSV 分步导入（映射/校验/预览/提交/错误 CSV）走作业中心，幂等与取消验证（实施记录见 §23）
- [x] 迁移：5 个迁移在隔离克隆库两轮幂等；RLS 跨租户拒绝；无既有表/列改动；生产变更均经用户批准（`EU`、`EY` 两次部署，见 §21/§23 与 `P2-SIGN-OFF.md` §2.2）
- [~] 质量门禁：Release 0 错（仅既有 CS8602）；`Tests.UI`、`Tests.Platform`、`Business.Blazor.Tests`、相关集成测试全绿；G1–G7 + G8 PASS；新页面 bUnit 覆盖完成；**登录态视觉确认与性能不回归复测（列表/作业页 p95 <100ms、登录/CoA/JE 不回退 >10%）登记为例外**（`P2-SIGN-OFF.md` §4.1–§4.2）；**2026-12-31 附页 A 复测更新**：视觉 19 页 0% 收口（`convert-to-expense` 无数据 SKIP），ui-perf 复测登录/PayBills/hotkeys 达标、CoA 1320 ms/JE 992 ms 仍未达 600 ms（无回退，JE −30.8%），P1 列表 SQL p95 5/6 页达标、**JE review 列表（真实 8,516 JE）新发现超标（page1 460 ms、offset 4000 17.3 s，根因 `ledger_entries` 缺 `journal_entry_id` 索引）**，P1 §4.4 全量 L2 仍未重跑（见 §24/§25）
- [x] P2.6：`P2-SIGN-OFF.md` 记录证据与遗留；回滚锚点与隔离环境清理记录完整（见 §24）

**签署结果（2026-12-30）**：见 `P2-SIGN-OFF.md` — **通过（含登记例外，PASS WITH EXCEPTIONS）**：P2.0–P2.5 功能、测试防线、护栏 G1–G7 + G8、5 个 D7 迁移与两次获批生产部署（`EU`、`EY`）全部落地；新 Settings 页面登录态视觉确认与性能复测未执行、P1 遗留四项例外仍未收口，如实登记于签署单 §4。

**测试分层**：

| 层 | 载体 | 覆盖 |
|---|---|---|
| 纯逻辑单测 | 新建 `backend/src/Tests/Platform` | Manifest 校验/拓扑、字段校验、状态机/退避、HMAC、CSV/映射 |
| bUnit | `backend/src/Tests/UI` | 新 Settings 页面/面板/向导步骤 |
| 集成（PostgreSQL 隔离库） | `backend/tests/Citus.Accounting.IntegrationTests`（或新增平台夹具） | 迁移幂等、RLS 跨租户、Worker 抢占/取消/重试、Webhook 投递、导入提交、API Key 鉴权 |
| API 合约 | 集成测试内 `WebApplicationFactory`/HttpClient 或隔离实例 | `/api/v1` 状态码、Scope、ProblemDetails、OpenAPI 文档断言 |
| 浏览器/视觉 | `tools/ui-perf`、`tools/ui-visual`（隔离环境 + 合成账号） | 新 Settings 页面与受影响页面的视觉确认（新增导航/入口属意图内变化，`--allow` 人工确认） |

---

## 14. 实施任务分解（按顺序）

| 任务 | 内容 | 依赖 | 交付物 | 验证 | 回滚 |
|---|---|---|---|---|---|
| **P2.0** | Manifest 运行时（§4）+ G7 + 权限目录追加令牌骨架 | 本文档确认 | `Platform.Core/Modules` 契约/注册表/清单；`platform_modules` 同步；开关目录提供者；`Tests.Platform`；护栏 G7；版本 `ER` | 单测 + 隔离库 `platform_modules` 同步（保留 SysAdmin 键）+ `task` 回归 + G7 PASS | 清单提供者可回退为静态目录；`platform_modules` 只增 `manifest` 节点，可清空该节点 |
| **P2.1** | 自定义字段 + 字段级权限（§5） | P2.0 | 迁移、核心校验、存储、端点、Settings 页、客户/供应商面板 | 单测/bUnit/隔离库 RLS/权限矩阵 | drop 两张新表；移除页面挂载 |
| **P2.2** | 作业中心（§6） | P2.0 | 迁移、Worker、API、Settings 页、测试处理器 | 并发/取消/重试/幂等/租约集成测试；bUnit | 停用 Worker 注册；drop 两表 |
| **P2.3** | API v1 + OpenAPI + API Key（§7） | P2.0、P2.2 | 迁移、鉴权过滤器、v1 端点、OpenAPI 文档、Settings 页 | 鉴权/Scope/公司隔离/文档覆盖测试 | 关闭 `/api/v1` 映射与过滤器；drop Key 表 |
| **P2.4** | Webhook（§8） | P2.2（作业中心事件）、P2.3 可选 | 迁移、outbox/投递 Worker、管理/日志端点、Settings 页 | HMAC 向量、本地 HTTP 端到端、重试/死信/SSRF | 停用投递 Worker；drop 三表 |
| **P2.5** | 通用分步导入（§9） | P2.2、P2.1（可选字段联动） | 迁移、导入种类/端点/作业处理器、向导页 | 全流程集成测试、幂等/取消、错误 CSV | 隐藏入口；drop 两表 |
| **P2.6** | 阶段签署 `P2-SIGN-OFF.md` | 全部 | 签署单 + 证据摘要 + 部署与回滚预案 | DoD 全勾选或登记例外 | — |

**顺序理由**：Manifest 先行（其余能力都要注册权限/导航/开关）；字段与作业无相互依赖可先后；API Key/OpenAPI 依赖作业读投影；Webhook 依赖作业事件与 outbox；导入复用作业中心并调用既有主数据服务。每完成 1–2 个任务跑一次全量构建 + 测试 + 护栏。

---

## 15. 风险与回滚

| 风险 | 等级 | 对策 |
|---|---|---|
| 动态开关目录改变 `task` 行为或遗漏键 | 中 | 目录由清单生成后保留 `CompanyModuleFlagCatalog.Task`；对列表/开关/404 门禁做等价回归测试 |
| Manifest 同步覆盖 SysAdmin 既有 `platform_modules.json` | 高 | 专用 `jsonb_set` 只写 `manifest` 节点；禁止静默降级；隔离库实测既有键保留 |
| 自定义字段造成跨权限/跨租户数据泄漏 | 高 | 侧车表 RLS + 服务端字段过滤（无读权限字段不返回）+ 不缓存受限值 + 跨公司集成测试 |
| 作业重复执行/卡死 | 中 | `SKIP LOCKED` 抢占 + 租约回收 + 处理器幂等要求；取消/重试有状态机测试 |
| Webhook SSRF / 密钥泄露 / 无限重试 | 高 | 默认 https + 私有/回环地址拒绝 + 禁重定向 + 固定退避与死信上限；secret 加密且仅显示一次；禁止日志记录 |
| API Key 被暴力或越权 | 中 | 256-bit 随机令牌、仅存哈希、按 key 限流、Scope 最小化、公司只读/维护态沿用、吊销即时生效 |
| 导入部分成功造成误解 | 中 | 批次 summary 明确 imported/skipped/failed；默认有非法行禁止提交；取消后保留已导入并显著提示；重试幂等 |
| 新增权限令牌影响既有预设 | 低 | 仅 Owner 预设默认追加；其他预设不变；既有成员授权不迁移不改写 |
| 迁移/RLS 遗漏或锁表 | 中 | 全部新表（无既有表锁）；隔离库两轮幂等 + `citus_app` 双会话 RLS 实测；`pg_dump` 后应用 |
| 后台 Worker 与 API 生命周期耦合 | 中 | 关闭等待 ≤30s + 租约回收；可配置并发度；异常不使 API 进程崩溃 |

**回滚总则**：每项能力均可通过“关闭 DI 注册/端点映射 + 新表保留”软回退；彻底回滚按迁移文件头 `drop table` 逆序执行；不涉及任何既有表，故无需数据回填或反向迁移。

---

## 16. 待确认决策（建议项为推荐）

| 编号 | 决策点 | 推荐 | 备选 |
|---|---|---|---|
| **D-P2-1** | 自定义字段值存储 | **侧车表 `custom_field_values`（零 ALTER、易回滚）** | 在 `customers`/`vendors`/`invoices`/`bills` 等表加 `custom_fields jsonb` 列（查询更直接，但触碰既有表） |
| **D-P2-2** | P2 Webhook 事件范围 | **仅平台事件（作业/导入/自定义字段/测试），业务过账事件延后** | P2 即接 `invoice.posted`/`bill.posted`（需改过账提交路径，违反会计零触碰边界，不建议） |
| **D-P2-3** | `/api/v1` P2 资源面 | **客户只读/创建 + 作业只读/取消 + 自定义字段只读 + `/me`** | 同时暴露发票/账单（写路径多、审计与过账风险大，建议 P3） |
| **D-P2-4** | 导入首批种类 | **Customers + Vendors（不触碰会计/过账）** | 加入科目表/期初凭证（涉及会计规则，建议 P3） |
| **D-P2-5** | 作业 Worker 形态 | **Accounting.Api 内 `BackgroundService` + PostgreSQL 抢占/租约（无新增进程/中间件）** | 独立 Worker 服务（部署组件 +1，P2 无必要） |
| **D-P2-6** | 字段级权限模型 | **沿用现有权限令牌，字段定义上配置 `read_permission`/`write_permission`（空=继承实体权限）** | 新建角色/字段权限表（与既有权限体系重复） |
| **D-P2-7** | 新增权限令牌默认归属 | **仅 Owner 预设默认包含；其他角色由管理员按需授予** | 同时默认授予 Accountant/Controller（扩大默认权限面） |

> 如无异议，按推荐项执行；回复确认（或指定调整项）后开始 **P2.0** 实现。

---

## 17. 附录：关键文件索引（参考现状）

| 类别 | 位置 |
|---|---|
| 模块清单规范 | `TRALANZ_MODULE_MANIFEST_V1.md` |
| 平台元数据表/仓储 | `deploy/migrations/2026-05-12-platform-runtime-support.sql`、`Citus.Platform.Core/Modules/PlatformModuleManifest.cs`、`Citus.Platform.Infrastructure/Persistence/PostgresPlatformMetadataRepository.cs` |
| 内置内核清单 | `Citus.Platform.Core/BuiltIn/CitusPlatformKernel.cs`、`Services/PlatformCoreBootstrapper.cs` |
| 模块开关 | `Modules/Company/FeatureManagement/CompanyModuleFlagCatalog.cs`、`CompanyModuleFlagWorkflow.cs`、`Infrastructure/PostgreSQL/Company/PostgreSqlCompanyModuleFlagStore.cs`、`Citus.Accounting.Api/Authorization/RequireModuleEnabledExtensions.cs` |
| 权限目录 | `Modules/CompanyAccess/Memberships/CompanyMembershipPermissionCatalog.cs`、`CompanyMembershipPermissionPresets.cs` |
| API 守卫 | `Citus.Accounting.Api/BusinessRouteGuard.cs`、`Authorization/AccountingGroupGuardExtensions.cs` |
| 审计表 | `deploy/migrations/2026-05-08-platform-account-profile.sql`（`audit_logs`） |
| 迁移模板（RLS） | `deploy/migrations/2026-12-28-journal-entry-templates.sql` |
| 分页/CSV 原语 | `backend/src/SharedKernel/Persistence/ListPaging.cs`、`Citus.Ui.Shared/Business/CsvText.cs` |
| 现有客户/供应商写入 | `Citus.Accounting.Api/Endpoints/CompanyMasterDataEndpoints.cs`、`Services/CustomerClient.cs`、`VendorClient.cs` |
| 护栏脚本 | `tools/check-architecture-guardrails.sh`（G7 预留） |

---

## 18. P2.0 实施记录（2026-12-29，版本 `0.00.00.ER`）

**范围**：Manifest v1 运行时 + G7 + 权限令牌骨架；未新增 SQL 迁移（复用既有 `platform_modules` / `platform_entities` / `schema_migrations`），未改任何既有表/列/约束。

**落地内容**：

| 模块 | 交付 |
|---|---|
| 契约与校验 | `Citus.Platform.Core/Modules`：`ModuleManifestV1`、`ModuleManifestVersion`（三段语义化）、`ModuleManifestValidator`（M000–M025，Kahn 拓扑 + 字典序稳定，环带路径）、`ModuleRegistry`（构造即失败）、`IModuleManifest` |
| 清单声明 | 5 个首批清单：`core.platform` / `core.company` / `core.jobs` / `core.extension`（always_on）与 `task`（company_flag，`togglePermission=settings.modules.toggle`，dependsOn `core.company,core.platform`，迁移 `deploy/migrations/2026-05-19-task-module-and-permission-catalog.sql`，10 个 `task.*` 权限） |
| 同步 | `IModuleManifestStore` + `ModuleManifestSynchronizer`；`PostgresPlatformMetadataRepository.SyncManifestNodeAsync` 在事务内仅 `jsonb_set` 写 `json.manifest`（保留 SysAdmin 既有顶层键）、相同版本相同内容为 `Unchanged` 不重写、版本回退默认抛 `ModuleManifestDowngradeException`（`Platform:AllowManifestDowngrade=true` 显式放行）；SysAdmin 启动时同步并 fail-fast；`PlatformCoreBootstrapper` 返回 `ManifestModulesSynced` |
| 目录与门禁 | `ManifestCompanyModuleCatalog` 由清单生成 `company_flag` 目录（`task` 行为等价，`CompanyModuleFlagCatalog.Task`/`Static` 保留兼容）；`CompanyModuleFlagWorkflow` 启用前校验 company_flag 依赖已启用 + 清单声明的迁移已记录于 `schema_migrations`（表不存在记 warning 跳过），禁用前调用 `IModuleDataProbe`（`TaskModuleDataProbe`：`tasks` 存在未作废行即阻断）；阻断抛 `ModuleActivationBlockedException`，SysAdmin 与业务两处 PUT 映射 409 `{ message, reasons }` |
| 端点 | `GET /accounting/platform/modules`（`settings.modules.toggle`）返回目录 + 状态 + `dependsOn`；SysAdmin `GET /core/module-manifests` 返回注册表 + 已同步节点；`GET /accounting/company/module-flags` 摘要增 `dependsOn` |
| 权限 | `CompanyMembershipPermissionCatalog.KnownTokens => AllTokens`；追加 10 个 `settings.*` 令牌（`custom_fields` / `jobs` / `api_keys` / `webhooks` / `imports` 的 `view|manage`）；Owner 预设自动包含，其他预设不变 |
| UI | 业务 Settings → Modules 与 SysAdmin 公司功能页显示 `Depends on`；`ModuleFlagsClient` 解析 409 `{ message, reasons }`；SysAdmin Modules 页新增「Module contracts (Manifest v1)」表（版本/激活/依赖/过账契约/卸载策略/最近同步） |
| 护栏 | `G7` 模块契约完整性上线（扫描 `ModuleManifests/*.cs`：必备字段、id 字面量、声明的迁移文件存在；当前 manifests=5 violations=0）；`G8` 保持 0 命中；输出 `RESULT: PASS (G1-G7, G8)` |

**规格修订**：模块 `id` 由 `^[a-z][a-z0-9_]{0,63}$` 修订为 `^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)*$`（长度 ≤ 64，允许点分命名空间，如 `core.platform`），`ModuleManifestValidator`、G7 脚本、`TRALANZ_MODULE_MANIFEST_V1.md` §3 与本文件 §4 同步。

**验证证据**：

- 构建：`dotnet build backend/Citus.Accounting.sln -c Release -p:SkipCssBuild=true` → 0 Error / 1 既有 warning（`InventoryActivationWizardPage.razor` CS8602）。
- 新增 `backend/src/Tests/Platform/Tests.Platform.csproj` 入解决方案（G5 projects=53 approved=41 legacy_roots=12/12 unknown_roots=0）。
- 单测：`Tests.Platform` 38 通过 + 4 项 DB 门控用例（无环境变量时跳过，见下条隔离库实测）；`Citus.Platform.Core.Tests` 39 通过；`SysAdmin.Api.Tests` 278 通过（含为无库宿主注入内存 `IModuleManifestStore`）；`Accounting.Api.Tests` 265 通过（路由快照基线补录 P1.3 模板路由 + `GET /accounting/platform/modules`）；`Business.Blazor.Tests` 50 通过（含新增 4 项 `ModuleFlagsClient` 409/403/非 JSON/成功用例）；`Tests.UI` 未触及。
- 隔离库（192.168.2.97，克隆库 `citus_p20_it` + `citus_app` 经 SSH 隧道，不触碰生产）：`ManifestPersistenceIntegrationTests` 4/4 通过——① 附加 `manifest` 节点到既有 SysAdmin 行且顶层键保留；② 新行 Inserted → 重复 Unchanged（`updated_at` 不变）→ 升版本 Updated → 降版本拒绝且库内版本不变 → 显式 `allowDowngrade` 放行；③ `PostgreSqlSchemaMigrationStatusReader` 识别已记录/缺失迁移、`TaskModuleDataProbe` 对无数据公司返回 false；④ `task` 开关全链路：清单目录 → 真实 `PostgreSqlCompanyModuleFlagStore` 启用（sysadmin）→ 禁用（owner）→ 落库状态与 `DependsOn` 一致。另只读核对生产：4 服务 active、`/system/health` 200、`platform_modules` 3 行 0 个 `manifest` 节点（未被修改）。克隆库与临时脚本已清理。
- 护栏：`bash tools/check-architecture-guardrails.sh` → `RESULT: PASS (G1-G7, G8)`（G2 13/13、G3 171/171、G4 84/0、G7 5/0、G8 1687 文件 0 命中）；`check-version-consistency.sh` → `G6 OK (0.00.00.ER)`。

**未包含 / 留待后续**：`Tests.UI` 未新增 bUnit（本次 UI 改动仅为展示字段与表格，无交互逻辑变更）；`Platform:AllowManifestDowngrade` 仅建议在事故回退时开启；生产部署未执行（未获批准）。

---

## 19. P2.1 实施记录（2026-12-30，版本 `0.00.00.ES`）

**范围**：自定义字段定义 + 侧车值存储 + 服务端校验 + 字段级权限 + Settings 管理页 + Customers/Vendors 挂载；仅新增 2 张侧车表（`custom_field_definitions` / `custom_field_values`），零既有表/列/约束改动。

**落地内容**：

| 模块 | 交付 |
|---|---|
| 迁移 | `deploy/migrations/2026-12-30-custom-fields.sql`：两张侧车表 + 唯一索引 `ux_custom_field_definitions_key (company_id, entity_name, lower(field_key))` + 查询索引 `ix_custom_field_definitions_lookup` + `type_chk` / `key_chk` 约束 + 两表 `tenant_isolation` RLS（enable + force，`citus_app` 授权）；文件头含 Rollback |
| 白名单与保护 | `Citus.Accounting.Application/CustomFields/CustomFieldCatalog.cs`：可扩展实体 `customers`/`vendors`；14 个永久禁止实体（`journal_entries`/`journal_entry_lines`/`ledger_entries`/`ar_open_items`/`ap_open_items`/`fx_revaluation_batches`/`accounts`/`tax_codes`/`companies`/`users` 等）定义返回 422；保留键 = `CitusPlatformKernel` 内置实体字段 + 实体真实存储列 + `id/company_id` |
| 定义校验 | `CustomFields/CustomFieldDefinitionValidator.cs`：类型白名单（7 种）、key 正则 `^[a-z][a-z0-9_]{0,39}$`、select 选项（必填/≤200/非空/去重）、按类型启用规则（maxLength/pattern/min/max/precision/scale）、权限令牌必须属于 `KnownTokens`、defaultValue 按类型试算；稳定错误码 `CF_*` |
| 值校验 | `CustomFields/CustomFieldValueValidator.cs`：`text/textarea/number/decimal(字符串)/date(yyyy-MM-dd)/boolean/select` 服务端权威校验；decimal 拦截指数与超 scale/整数位；pattern 200ms 超时保护；空串/null 视为清空 |
| 字段级权限与用例 | `CustomFields/CustomFieldAccess.cs` + `CustomFieldWorkflow.cs`：实体令牌为外层门禁（customers → `ar.customer.view/edit`，vendors → `ap.vendor.view/edit`），定义上的 `read_permission`/`write_permission` 叠加；读取时无读权限字段从响应中省略；写入含不可写字段先于值校验返回 403；未知键 422；停用字段提交值静默忽略；全量替换（提交的可写字段集合即最终集合，未提交=清空；不可写字段与停用定义的历史值保留）；审计 before/after 仅含调用者可读字段；重复键映射 409；有值定义删除返回 `HasValues`→409 |
| 存储 | `Citus.Accounting.Infrastructure/Persistence/PostgresCustomFieldStore.cs`：全部语句带 `company_id`；创建/更新捕获 23505 → `CustomFieldDuplicateKeyException`；删除在事务内 `for update` + `values ? field_key` 判定占用；值 upsert 与 `audit_logs`（`actor_type='user'`, `entity_type='custom_field_value'`, `entity_id`=uuid 文本, `action='custom_field_value.updated'`, payload `{entityName, entityId, before, after}`）同事务 |
| 端点 | `Citus.Accounting.Api/Endpoints/CustomFieldsEndpoints.cs`：`GET/POST /accounting/custom-fields`、`PUT /accounting/custom-fields/{id}`、`POST .../{id}/activate|deactivate`、`DELETE .../{id}`（`settings.custom_fields.view/manage`）；`GET/PUT /accounting/custom-field-values/{entityName}/{entityId}`（无静态令牌，按实体 + 字段权限动态判定）；422 返回 `{ message, fieldErrors, issues }` |
| UI | `Citus.Ui.Shared`：Wire 模型（`CustomFieldModels.cs`）、草稿映射（`CustomFieldDraft.cs`）、`Patterns/CitusCustomFieldsPanel.razor`（只渲染服务端返回字段，不可写/只读禁用，字段级错误）；`Citus.Business.Blazor`：`Services/CustomFieldClient.cs`、Settings → Custom Fields 页（列表/实体筛选/含停用、新建/编辑/启停/删除、select 选项与各类型规则、权限令牌下拉取 `/accounting/permissions/registry`）、侧栏入口；Customers/Vendors 新建页底部与详情 Profile 页（只读/编辑）挂载面板，保存随实体保存一起提交，字段错误就地展示（新建时实体已创建则把重试路由到更新，避免重复创建） |

**规格澄清**：§5.3 “全量替换” 按字面语义落地——提交的可写字段集合为最终值集合，未提交的可写字段视为清空；不可写字段与停用定义的历史值保持不动。“必填”只对调用者有权写入的字段强制（无权写字段的缺失不阻断他人保存）。

**验证证据**：

- 构建：`dotnet build backend/Citus.Accounting.sln -c Release -p:SkipCssBuild=true` → 0 Error / 1 既有 warning（`InventoryActivationWizardPage.razor` CS8602）。
- 单测：`Citus.Accounting.Application.Tests` 90 通过（新增 `CustomFieldDefinitionValidatorTests` / `CustomFieldValueValidatorTests` / `CustomFieldWorkflowTests` 共 73 例：白名单与禁入、保留键、类型与规则、权限矩阵、不可读字段省略、未知键/停用/必填/全量替换、审计过滤、跨公司 404）；`Citus.Business.Blazor.Tests` 58 通过（新增 `CustomFieldClientTests` 8 例）；`Tests.UI` 96 通过（新增 `CitusCustomFieldsPanelTests` 5 例；`ListPagingTests` 注册新客户端后 10/10）；`Tests.Platform` 38 通过 / 4 DB 门控跳过；`Citus.Accounting.Api.Tests` 265 通过（路由快照补录 8 条自定义字段路由）。
- 隔离库（192.168.2.97，克隆库 `citus_p21_it`，不触碰生产）：迁移两轮应用成功（幂等 NOTICE）；两表 `rls/force=true/true`、`tenant_isolation` 策略各 1、`citus_app` 四权限齐全、2 个索引存在；以 `citus_app` 在同一事务内双公司写入探测：C1 仅见 1/1、C2 仅见 1/1、无 `app.company_id` 见 0/0、`app.bypass_company_filter=true` 见 2/2（回滚，克隆库新表 0 行）；`CustomFieldsPersistenceIntegrationTests` 3/3 通过——① 迁移幂等 + RLS/索引/约束；② 定义 CRUD、重复键异常、跨公司隔离、有值删除 `HasValues`；③ 值 upsert 全量替换 + `audit_logs` 行字段与 payload 校验 + 有值定义删除阻断。实测发现并修复 `DeleteDefinitionAsync` 在 reader 未释放时 rollback 导致的 `NpgsqlOperationInProgressException`，以及审计 `entity_id` 按 `audit_logs.entity_id text` 传字符串。清理后核对生产：4 服务 active、`/system/health` 200、生产库无 `custom_field_*` 表、`schema_migrations` 86 行未变。
- 护栏：`bash tools/check-architecture-guardrails.sh` → `RESULT: PASS (G1-G7, G8)`（G2 13/13、G3 171/171、G4 85/0、G5 unknown_roots=0、G7 5/0、G8 1709 文件 0 命中）；`check-version-consistency.sh` → `G6 OK (0.00.00.ES)`。

**未包含 / 留待后续**：列表页宽表按自定义字段筛选/排序（§5.1 已注明留待 P2.5 评估）；自定义字段值不进 `CompanyDictionaryCache`（按 §5.4）；生产迁移与部署未执行（未获批准）。

---

## 20. P2.2 实施记录（2026-12-30，版本 `0.00.00.ET`）

**范围**：持久化作业中心——2 张新表（`platform_jobs` / `platform_job_events`）+ 状态机/退避 + 抢占式 Worker + 公司会话 API + Settings → Background Jobs 页；零既有表/列/约束改动；不预置业务处理器（按 §6.4，测试工程内注册处理器验证）。

**落地内容**：

| 模块 | 交付 |
|---|---|
| 迁移 | `deploy/migrations/2026-12-30-job-center.sql`：两表 + `platform_jobs_status_chk` / `platform_jobs_progress_chk` + `ux_platform_jobs_idempotency (company_id, job_type, idempotency_key) where idempotency_key is not null` + `ix_platform_jobs_claim (status, priority, available_at, created_at) where status='queued'` + `ix_platform_jobs_company_created (company_id, created_at desc)` + `ix_platform_job_events_job (job_id, id)` + 两表 `tenant_isolation` RLS（enable + force，`company_id is null` 仅 bypass 可见）+ `citus_app` 四权限与事件序列 usage/select；文件头含 Rollback |
| 契约与状态机 | `Citus.Platform.Core/Jobs/`：`JobStatuses`（queued/running/succeeded/failed/cancelled + `IsKnown/IsActive/IsTerminal/IsRetryable`）、`JobStateMachine`（6 条合法迁移；`EnsureTransition` 拒绝其它；`ShouldRetry(attempts,maxAttempts)`；`ComputeRetryDelay = min(10min, 15s×2^(attempts-1))`）、`JobContracts`（`IJobHandler` / `JobContext`（`ReportProgressAsync`/`EventAsync`，进度钳制 0–100，空事件消息拒绝）/ `JobResult` / `JobPermanentException` / `JobHandlerCatalog`（JobType `^[a-z][a-z0-9_.-]{0,99}$`，重复注册构造即失败））、`JobModels`、`IPlatformEventPublisher`（终态事件 `job.succeeded/job.failed/job.cancelled`；P2.2 注册 `NullPlatformEventPublisher`，P2.4 outbox 接管） |
| 业务校验 | `JobWorkflow`（`IJobStore` 之上）：jobType 归一化+格式、displayName ≤200、idempotencyKey ≤200、priority 0–1000、maxAttempts 1–10；列表 status 白名单 + 分页钳制（上限 200）；取消：仅当 store 报告 `Transitioned`（queued 直接 cancelled）时补发 `job.cancelled` 平台事件，发布失败不撤消取消 |
| Worker 引擎 | `JobWorkerEngine`：`ProcessNextAsync` = `ClaimNextAsync` → 未注册 job_type 直接 failed（不重试）→ 执行 handler（1s 轮询 `cancel_requested` 触发 `CancellationToken`，30s 心跳续租，处理器 token 不绑定宿主停止令牌以免关机被记为失败）→ 成功/取消/永久失败/可重试失败（`JobResult.Failure`/异常，`ShouldRetry` 决定 `RescheduleAsync` 或 failed）→ 终态发布平台事件（尽力而为）；`RecoverExpiredLeasesAsync` 对租约过期作业按 attempts 重入队或 failed 并发布 `job.failed`；`Interrupted`：宿主停止期间处理器抛异常时保持 running 留给租约回收 |
| 托管服务与配置 | `Citus.Accounting.Api/BackgroundServices/JobWorkerService`（`BackgroundService`：`Platform:Jobs:MaxConcurrency` 默认 2 个抢占循环 + 1 个租约清扫循环；空闲 1s、清扫 30s、心跳 30s、取消轮询 1s、租约 15min、关机等待 ≤30s）；`JobWorkerOptions`（含 `WorkerEnabled` 软开关，测试宿主设为 false）；DI `AddPlatformJobCenter` 注册 store / catalog / engine / workflow / hosted service，`TryAddSingleton<IPlatformEventPublisher>(Null)` 便于 P2.4 覆盖 |
| 存储 | `Citus.Platform/Infrastructure/Persistence/PostgresJobStore`（同时实现 `IJobStore` 与 `IJobQueueStore`）：`EnqueueAsync` 用 `on conflict (company_id, job_type, idempotency_key) where idempotency_key is not null do nothing` + 回查（同公司同 type 同 key 返回已有作业且不改写），同事务写 `Job queued` 事件与 `audit_logs`（`entity_type='job'`, `entity_id`=job uuid 文本, `action='job.created'`）；公司侧方法全部带 `company_id` 过滤；`ClaimNextAsync` 用 `with next as (select id ... for update skip locked limit 1) update ... set status='running', attempts=attempts+1, started_at=now(), lease_expires_at=now()+interval, progress=0` 并写 `Job started`；`ReportProgressAsync` 用 `greatest(progress, least(@p,100))` 保证单调；`RescheduleAsync` 写 warning 事件；`RequestCancelAsync`（`for update`：queued → cancelled + `job.cancelled` 审计/事件；running → 置 `cancel_requested` + `Cancellation requested` 事件 + `job.cancelled` 审计 `outcome=cancel_requested`；已 cancelled 幂等返回不改写；failed/succeeded → `NotCancellable`）、`RequestRetryAsync`（仅 failed/cancelled → `status='queued', attempts=0, progress=0, cancel_requested=false, available_at=now(), started_at/completed_at/lease_expires_at/error_message/result=null` + `Job retried` 事件含 `retryOf`/`previousStatus`/`previousAttempts` + `job.retried` 审计） |
| 端点 | `Citus.Accounting.Api/Endpoints/PlatformJobsEndpoints.cs`（挂在 `/accounting` 组）：`POST /accounting/jobs`（`Idempotency-Key` 头优先于 body key；新建 201 + Location，幂等重放 200，校验失败 422）、`GET /accounting/jobs?status=&q=&page=&pageSize=`（复用 `ListPaging`，回写 `X-Total-Count`，未知 status 422）、`GET /accounting/jobs/{id}`、`GET /accounting/jobs/{id}/events`、`POST .../cancel`（200 取消/已请求取消，404，终态 409）、`POST .../retry`（200 重新入队，404，非 failed/cancelled 409）；权限 `settings.jobs.view`（GET 全部）/ `settings.jobs.manage`（POST 全部，含创建）；公司身份仅取签名业务会话 |
| UI | `Citus.Ui.Shared/Business/JobModels.cs`（`JobStatuses` + `JobSummary` / `JobEventSummary`）；`Citus.Business.Blazor/Services/JobClient.cs`（列表读 `X-Total-Count` 失败降级为空页、事件失败降级为空表、取消/重试映射 404/409 `{message}`）；`Components/Features/Settings/BackgroundJobsPage.razor`（`/settings/jobs`：状态筛选 + 搜索 + 分页条、进度条、Attempts、Retry/Cancel 按钮、事件抽屉、存在 queued/running 时 2s 轮询并在无活动行后停止）；`BusinessShellState` Settings 导航新增 Background Jobs；`CoreJobsModuleManifest.Schema.Migrations` 登记本迁移；`shell.css` 新增 `.citus-job-progress` |
| 测试 | `Tests.Platform/Jobs/*`（+65 例：契约/目录、状态机 6 合法 × 非法矩阵/退避上限、引擎成功/可重试退避→最大次数/异常/永久失败/取消/关机中断/租约回收发布、Workflow 校验与错误映射）；`Tests.UI/BackgroundJobsPageTests`（+5：行渲染/筛选搜索参数/取消重试/事件抽屉/轮询启停）；`Citus.Business.Blazor.Tests/JobClientTests`（+5）；`JobCenterPersistenceIntegrationTests`（7 例，DB 门控：迁移幂等+RLS/约束/索引、幂等键+公司隔离+审计、6 并发抢占不重复、引擎成功/退避/最大次数、永久与未知类型不重试、取消观察+终态守卫+幂等取消+审计、租约回收与续租） |

**规格澄清**：

- §6.4 “创建由受信服务端路径调用”落地为 `POST /accounting/jobs` 需公司会话 + `settings.jobs.manage`（未来 API v1 复用 `JobWorkflow` 暴露受控创建）；`Idempotency-Key` 头优先于请求体 `idempotencyKey`。
- “取消幂等”语义：对已 `cancelled` 作业再次取消返回 200 `cancelled` 且 `Transitioned=false`（不新增事件/审计/平台事件）；`failed`/`succeeded` 取消返回 409；`retry` 仅接受 `failed`/`cancelled`。
- 退避按“刚失败的这次尝试”计：`attempts=1 → 15s`、`2 → 30s`、…、`7+ → 600s`（与 §6.3 公式一致）。
- 验证中发现并修复两处：① `BackgroundJobsPage` 轮询回调只更新字段未触发渲染，改为在 `InvokeAsync` 内显式 `StateHasChanged()`（bUnit 轮询用例由 FAIL 转 PASS）；② 集成测试原把“已取消”作业当作“不可取消/不可重试”守卫对象，与同用例稍后的幂等取消/重试断言矛盾，改为：已取消作业再取消断言幂等（`Transitioned=false`、无新事件/审计），新增 `test.ok` 成功作业断言 cancel→`NotCancellable`、retry→`NotRetryable`。

**验证证据**：

- 构建：`dotnet build backend/Citus.Accounting.sln -c Release -p:SkipCssBuild=true` → 0 Error / 1 既有 warning（`InventoryActivationWizardPage.razor` CS8602）。
- 单测：`Tests.Platform` 103 通过 / 4 DB 门控跳过（新增 65 例）；`Tests.UI` 101 通过（新增 `BackgroundJobsPageTests` 5 例）；`Citus.Business.Blazor.Tests` 63 通过（新增 `JobClientTests` 5 例）；`Citus.Accounting.Api.Tests` 265 通过（路由快照补录 6 条作业路由，宿主工厂注入 `Platform:Jobs:WorkerEnabled=false`）。
- 隔离库（192.168.2.97，克隆库 `citus_p22_it`，不触碰生产）：`pg_dump citus_accounting` 克隆（86 迁移行 / 178 表 / 所有者与授权与生产一致）；迁移两轮应用成功（幂等 NOTICE）；两表 `rls/force=true/true`、`tenant_isolation` 策略各 1、4 个自有索引 + 2 主键、`citus_app` 四权限与序列 usage/select 齐全、表数 178→180；以 `citus_app` 会话探测：C1 仅见 1/1、C2 仅见 1/1、无 `app.company_id` 见 0/0、`bypass_company_filter=true` 见 3/3（含系统作业；探测行已清理）；`JobCenterPersistenceIntegrationTests` 7/7 通过（经 SSH 隧道对克隆库以 `citus_app` + 连接级 `bypass_company_filter` 运行）。实测发现并修复集成测试的终态守卫断言矛盾（见上）。清理后核对生产：克隆库已删除、临时文件已清、4 服务 active、4 个健康端点 200、生产库 86 迁移行且无 `platform_job*` 表。
- 护栏：`bash tools/check-architecture-guardrails.sh` → `RESULT: PASS (G1-G7, G8)`（G2 13/13、G3 171/171、G4 86/0、G5 53 项目 41 approved 12 legacy unknown_roots=0、G7 5/0、G8 1731 文件 0 命中）；`check-version-consistency.sh` → `G6 OK (0.00.00.ET)`。

**未包含 / 留待后续**：真实业务处理器（`webhook.test` 归 P2.4、`import.commit` 归 P2.5）；多实例分布式限流/队列优先级抢占优化（当前 `FOR UPDATE SKIP LOCKED` 单队列已满足多实例安全）；生产迁移与部署未执行（未获批准）。

---

## 21. P2.3 实施记录（2026-12-30，版本 `0.00.00.EU`）

**范围**：版本化 `/api/v1` 最小资源面 + API Key 哈希存储/Scopes/吊销 + OpenAPI 3.1 文档 + Settings → API keys 页；仅新增 1 张平台表（`platform_api_keys`），零既有表/列/约束改动；既有 `/accounting/*` 端点路径与行为保持不变（客户创建逻辑抽出为共享服务并补记审计）。

**落地内容**：

| 模块 | 交付 |
|---|---|
| 迁移 | `deploy/migrations/2026-12-30-phase2-api-keys.sql`：`platform_api_keys`（id uuid pk / company_id char(7) fk cascade / name / key_prefix / key_hash unique / scopes text[] / created_by_user_id / created_at / last_used_at / expires_at / revoked_at / revoked_by_user_id）+ `platform_api_keys_name_not_blank_chk` + `ix_platform_api_keys_company (company_id, created_at desc)` + `tenant_isolation` RLS（enable + force，`app.bypass_company_filter='true'` 或 `company_id::text = app.company_id`）+ `citus_app` 四权限；文件头含 Rollback |
| 令牌与 Scope | `Citus.Platform.Core/ApiKeys/`：`ApiKeyToken`（`trz_<8 位小写字母数字>_<32 字节 Base64URL(43 字符)>`，SHA-256 小写十六进制 hash，`LooksLikeToken` 格式校验）、`ApiKeyScopes`（白名单 6 项：customers/jobs/custom_fields × read/write；`write` 不隐含 `read`；`TryNormalize` trim+lower+去重排序+未知拒绝）、`ApiKeyValidationPolicy`（revoked 优先于 expired；未知/吊销/过期/缺失统一 401） |
| 核心用例与存储 | `ApiKeyWorkflow`（名称 ≤120 非空、scope 归一化、过期时间必须晚于当前；创建时生成令牌并只持久化 hash+prefix，明文仅出现在创建响应）；`IApiKeyStore` + `PostgresApiKeyStore`（创建/吊销同事务写 `audit_logs`：`entity_type='api_key'`、`action='api_key.created'|'api_key.revoked'`、`entity_id`=key uuid 文本、`actor_type` user/system；管理查询全部带 `company_id`；`FindByHashAsync` 跨租户按 hash 查询后同事务 `set_config('app.company_id')` 再读 `companies(legal_name, entity_number, status)`；`TouchLastUsedAsync` 条件更新 `last_used_at < now()-60s` 且未吊销） |
| 鉴权与限流 | `ApiKeyAuthenticationFilter`（`/api/v1` 组端点过滤器：读 `Authorization: Bearer` 优先，其次 `X-Api-Key`；格式/查找失败/吊销/过期统一 401 ProblemDetails；写方法在维护态 503、公司非 `active` 409；缺少所需 scope 403；`ApiKeyPrincipal` 写入 `ApiKeyContextAccessor`；`last_used_at` 60s 节流 `ApiKeyUsageTracker`）与每 key 限流策略 `"api-key"`（300 req/min，分区键为令牌 SHA-256；拒绝时 `/api/v1` 返回 problem+json 429） |
| `/api/v1` 端点 | `ApiV1Endpoints`（`/api/v1` 组，仅 API Key、无业务会话；公司身份只取 principal）：`GET /me`；`GET /customers`（`page/pageSize/q`，回写 `X-Total-Count`，仅 active）、`GET /customers/{customerId}`、`POST /customers`（与 `/accounting/customers` 共用 `CustomerCreationService`：校验、币种控制科目开通、搜索投影失效、`customer.created` 审计（API Key 归因 `actor_type='api_key'`，payload 含 `source='api_v1'`、`apiKeyId`、`keyPrefix`，不含令牌）、唯一键冲突 409、校验 422）；`GET /customers/{customerId}/custom-fields`（`CustomFieldWorkflow.GetValuesForApiKeyAsync`：仅返回启用且无 `read_permission` 的字段，未知客户 404）；`GET /jobs`（`status/page/pageSize`，`X-Total-Count`，未知 status 422）、`GET /jobs/{jobId}`（含事件摘要）、`POST /jobs/{jobId}/cancel`（幂等 200、404、终态 409）；全部错误为 RFC 7807 `application/problem+json`（`type=https://tralanz.app/problems/{unauthorized|forbidden|not-found|conflict|validation-failed|service-unavailable}`、`title`、`status`、`detail`、`traceId`） |
| 管理 API 与 UI | `PlatformApiKeysEndpoints`（`/accounting/platform/api-keys`：GET `settings.api_keys.view`；POST 与 `{id}/revoke` 需 `settings.api_keys.manage`；创建 201 + Location 返回明文 `token` 一次，摘要/吊销响应永不含令牌）；`Citus.Ui.Shared/Business/ApiKeyModels.cs`（`ApiKeySummary`/`ApiKeyStatuses`/`ApiKeyScopeCatalog`）；`ApiKeyClient`；`Settings/ApiKeysPage.razor`（`/settings/api-keys`：列表含前缀/scopes/状态/最近使用/过期；新建抽屉（名称、scope 复选、可选过期）；创建后「API key created」抽屉仅显示一次明文并可复制，关闭即清除；吊销需抽屉确认）；Settings 导航新增 API Keys |
| OpenAPI | `Microsoft.AspNetCore.OpenApi 10.0.16` + `ApiV1OpenApi.cs`：`GET /api/v1/openapi.json`（匿名，OpenAPI 3.1，`info.title="Tralanz Platform API"`，仅保留 `/api/v1/*` 路径，注册 `BearerAuth`/`ApiKeyHeader` 两个 security scheme）；操作转换器从 `ApiKeyScopeMetadata` 写 `x-required-scopes` 与 `security`，为列表端点补 `page/pageSize(/q|status)` 查询参数、为分页端点补 `X-Total-Count` 响应头；`/api/v1/me` 的 `x-required-scopes=[]`（任意有效 key） |
| 测试 | `Tests.Platform/ApiKeys/*`（+27：令牌格式/hash/非法格式矩阵（含 secret 含 `_`/`-` 回归）、scope 白名单与归一化、过期/吊销矩阵、Workflow 只存 hash 与公司隔离/吊销幂等）；`Tests.UI/ApiKeysPageTests`（+4：列表渲染、新建→明文仅显示一次、422 校验保留抽屉、吊销确认）；`Citus.Business.Blazor.Tests/ApiKeyClientTests`（+5）；`Citus.Accounting.Api.Tests/ApiV1ContractTests`（+9：统一 401、Bearer/X-Api-Key 与 `last_used_at` 节流、403 与 write 不隐含 read、公司隔离列表/详情/404、共享创建与 API Key 审计、维护 503 / 只读公司 409 / 读放行、作业列表/详情/取消、自定义字段读权限过滤、OpenAPI 文档断言）；`ApiKeyPersistenceIntegrationTests`（3 例，DB 门控：迁移幂等+RLS/约束/索引/授权、只存 hash+创建/吊销审计+按 hash 解析公司、`last_used_at` 节流与吊销后不再更新） |

**规格澄清**：

- 令牌 secret 使用标准 Base64URL 字母表（含 `-`/`_`），分隔符语义为“前两个 `_`”；`LooksLikeToken` 仅校验 scheme/8 位前缀/secret 字符集与长度，鉴权只按完整令牌 SHA-256 查表，不依赖解析 secret。
- 管理端点复用 P2.0 已追加的 `settings.api_keys.view` / `settings.api_keys.manage`（Owner 预设默认包含），未新增权限令牌。
- 会话路径 `POST /accounting/customers` 抽取为共享 `CustomerCreationService`，行为保持不变并补记 `customer.created` 审计（`source='session'`）。
- 自测发现并修复：`ApiKeyTokenAndScopeTests.Generated_token_matches_documented_format_and_hash` 原用 `Split('_')` 对含 `_` 的随机 secret 约 49% 概率失败，改为 `Split('_', 3)` 并新增含 `-`/`_` secret 的回归用例；`ApiV1OperationTransformer` 对可空 `operation.Extensions` 与 `SerializeToNode` 结果补空值处理（消除 CS8602/CS8604 警告）。

**验证证据**：

- 构建：`dotnet build backend/Citus.Accounting.sln -c Release -p:SkipCssBuild=true` → 0 Error / 1 既有 warning（`InventoryActivationWizardPage.razor` CS8602）。
- 单测：`Tests.Platform` 130 通过 / 4 DB 门控跳过（新增 27）；`Tests.UI` 105 通过（新增 4）；`Citus.Business.Blazor.Tests` 68 通过（新增 5）；`Citus.Accounting.Application.Tests` 90 通过；`Citus.Accounting.Api.Tests` 274 通过（新增 9；路由快照补录 12 条：`/api/v1/*` 8 条 + `/api/v1/openapi.json` + `/accounting/platform/api-keys` GET/POST + `POST /accounting/platform/api-keys/{id}/revoke`）。
- 隔离库（192.168.2.97，克隆库 `citus_p23_it`，不触碰生产）：`pg_dump citus_accounting` 克隆（178 表）；P2.1/P2.2/P2.3 三个迁移各应用两轮成功（幂等 NOTICE），表数 178→183；5 张新表 `rls/force=true/true`、`tenant_isolation` 策略各 1、`citus_app` 四权限齐全；以 `citus_app` 探测 `platform_api_keys`：C1 见 1/1、C2 见 1/1、无 `app.company_id` 见 0/0、`bypass_company_filter=true` 见 2/2（探测行已回滚）；`ApiKeyPersistenceIntegrationTests` 3/3 通过（经 SSH 隧道对克隆库以 `citus_app` + 连接级 bypass 运行；克隆库补授 database CREATE 后执行）。清理后克隆库与临时文件已删除。
- 护栏：`bash tools/check-architecture-guardrails.sh` → `RESULT: PASS (G1-G7, G8)`（G2 13/13、G3 171/171、G4 87/0、G5 53 项目 41 approved 12 legacy unknown_roots=0、G7 5/0、G8 1757 文件 0 命中）；`check-version-consistency.sh` → `G6 OK (0.00.00.EU)`。

**生产部署（2026-12-30，192.168.2.97，`0.00.00.EU`，P2.1–P2.3 迁移一并应用）**：

- 本地提交 `d04f48bb`（带 `Clean-Room: spec-only` trailer；未 push）。
- 备份：`/opt/citus/releases/20261230-141725`（`publish/`、`previous/`、`source/` 与构建/冒烟日志）；`/opt/citus/backups/release-EU-20261230-141725`（`accounting.dump` 7.9M `pg_dump -Fc`、`publish/` 全量、`source.tar.gz`、`citus.env`、`citus.conf`）。
- 流程：同步 `git archive HEAD` 源码 → `pnpm run css:build` → `dotnet restore Citus.Accounting.sln`（引入 `Microsoft.AspNetCore.OpenApi 10.0.16` / `Microsoft.OpenApi`）→ `dotnet publish -c Release --no-restore -p:SkipCssBuild=true` 5 组件（accounting-api/business-web/consoleapp/sysadmin-api/sysadmin-web，0 error，产物含 `0.00.00.EU` 与 OpenAPI DLL）→ 单事务 `psql -1` 应用 P2.1/P2.2/P2.3 三迁移并写入 `schema_migrations` 3 行 → 停 4 服务、rsync 切换 publish、写入 `CITUS_APP_VERSION=0.00.00.EU`、启动 4 服务 → nginx 增加 `location /api/v1/` 反代到 `127.0.0.1:5088`（已备份原配置，`nginx -t` 通过并 reload；`deploy/ubuntu24/common.sh` 模板同步补该 location）。
- 结果：4 服务 active；`/health`（5088/5089）、`/`（3000/3010）、`/system/health`（3000/3010）均 200；`GET /api/v1/openapi.json`（本地与经 nginx `http://192.168.2.97`）200，`openapi=3.1.1`、`paths=7`、`securitySchemes=[ApiKeyHeader, BearerAuth]`、各操作 `x-required-scopes` 正确；`GET /api/v1/me` 无 key/伪 key 均 401 `application/problem+json`（统一 detail + `traceId`）；`GET /accounting/platform/api-keys` 无会话 401；页面 `/`、`/settings/api-keys`、`/settings/jobs`、`/settings/custom-fields`、`/chart-of-accounts`、`/invoices`、`/bills`、`/journal-entry/new` 均 200；库 178→183 表、`schema_migrations` 86→89、5 张新表 `rls/force=true/true` + `tenant_isolation` 策略各 1 + `citus_app` 四权限 + 索引齐全、三表 0 行；4 服务部署后 `journalctl` 无 error/exception/fail 行。
- 未向生产注入业务测试数据（未创建 API Key/客户/作业）；`/api/v1` 真实 Key 调用链路由合约测试与隔离库集成测试覆盖。

**未包含 / 留待后续**：客户更新/发票/账单等更多 `/api/v1` 资源（按 D-P2-3 留待 P3）；webhook 事件接管由 P2.4 负责。

---

## 22. P2.4 实施记录（2026-12-30，版本 `0.00.00.EW`）

**净室声明**：本功能的规格来自本文档 §8 的可观察行为、状态契约、投递与签名不变式；实现仅依据本规格与自研代码独立完成，未读取、复制或改写任何参考产品的源码、内部 schema、UI 文案素材或测试夹具。

**范围**：三张新表（订阅、outbox 事件、投递台账）+ 事务性 outbox 发布 + HMAC-SHA256 签名投递/重试/死信 + SSRF 防护 + 管理/日志端点与 Settings → Webhooks 页；零既有表/列/约束改动；过账引擎零改动，业务过账事件不在 P2 发射；生产未部署、未 push（待批准）。

**落地内容**：

| 模块 | 交付 |
|---|---|
| 迁移与清单 | `deploy/migrations/2026-12-30-phase2-webhooks.sql`：`platform_webhook_subscriptions`（name/target_url/event_types/secret_encrypted/is_active/description/审计列 + URL、events、name、secret 非空约束 + `ux_platform_webhook_subscriptions_name`、`ix_platform_webhook_subscriptions_active`）、`platform_outbox_events`（company_id/event_type/payload jsonb/occurred_at + `ix_platform_outbox_events_company_type`）、`platform_webhook_deliveries`（status/attempts/next_attempt_at/last_status_code/last_error/response_excerpt/completed_at + 状态与 attempts 检查 + `ux_platform_webhook_deliveries_sub_event` + `ix_platform_webhook_deliveries_due` 部分索引与 `ix_platform_webhook_deliveries_subscription`）；三表 `tenant_isolation` 强制 RLS（enable + force，`app.bypass_company_filter='true'` 或 `company_id::text = app.company_id`）+ `citus_app` 四权限；文件头含逆序 Rollback；`CoreExtensionModuleManifest` 登记迁移 |
| 核心规则 | `Citus.Platform.Core/Webhooks/`：`WebhookEventCatalog`（7 事件白名单、归一化、信封 `{ id, type, companyId, occurredAt, data }`）；`WebhookSignature`（`X-Tralanz-Signature: t=<unix>,v1=<hex(HMAC-SHA256(secret, ts + "." + rawBody))>`，常量时间比较）；`WebhookRetryPolicy`（2xx 成功、3xx 不跟随、408/425/429/5xx 与网络错误可重试、其余 4xx 直接 `dead_letter`，退避 `[1m, 5m, 30m, 2h, 6h]` 共 5 次重试）；`WebhookUrlGuard`（默认仅 https、`AllowHttp` 仅测试、DNS 解析后拒绝回环/私有/链路本地/CGNAT/保留 IPv4 与 IPv6、`AllowedHosts` 白名单）；`WebhookSubscriptionWorkflow`（生成 `whsec_` + 32 字节 Base64URL）；`WebhookDispatcherEngine`（每轮重新 SSRF 校验、构造 6 个请求头、截断响应摘录/错误） |
| 存储与事件 | `PostgresWebhookStore`（实现 `IWebhookStore` + `IPlatformEventPublisher`）：secret 经 `IPlatformSecretProtector` AES-GCM 加密，列表与详情只回 `HasSecret=true` + 脱敏前缀；订阅 CRUD/测试投递/日志分页/死信重试均写 `audit_logs`（`webhook.subscription.created|updated|deleted|tested`、`webhook.delivery.retried`）；`PublishOutboxAsync`/`WriteOutboxAsync(connection, transaction, ...)` 事务性写 outbox；`ClaimDueDeliveriesAsync` 同事务 fan-out 匹配活跃订阅并以 `for update of d skip locked` 抢占；`IPlatformEventPublisher` 从 P2.2 Null 实现切换为该存储，作业终态事件进入 outbox；`PostgresCustomFieldStore.SaveValuesAsync` 同事务写 `custom_field_value.updated` outbox（best-effort、不含字段值） |
| API 与投递服务 | `PlatformWebhooksEndpoints`（`/accounting/platform/webhooks` 7 条路由；`settings.webhooks.view/manage`；删除有未终态投递时 409；secret 仅创建与轮换响应一次性返回；deliveries 写 `X-Total-Count`）；`HttpWebhookClient`（10s 超时、`AllowAutoRedirect=false`、响应摘录上限 4KB）；`WebhookDispatcherService`（Hosted Service，并发度 4、轮询 5s、批次 20、优雅停机 15s，`Platform:Webhooks:WorkerEnabled` 软开关）；`AddPlatformWebhooks` 完成 DI 注册 |
| UI | `Citus.Ui.Shared/Business/WebhookModels.cs`（7 事件目录、状态常量、订阅/投递模型）；`WebhookClient`（失败降级、422/409 错误消息解析）；`Settings/WebhooksPage.razor`（`/settings/webhooks`：订阅表格、新建/编辑抽屉含事件多选与轮换 secret、一次性明文密钥抽屉、投递日志抽屉含状态筛选与死信重试、删除确认抽屉）；Settings 导航新增 Webhooks |
| 测试 | `Tests.Platform/Webhooks/WebhookCoreTests`（+40：RFC 4231 HMAC 向量、签名验证/篡改、退避序列、状态码分类、注入 DNS 的 SSRF IPv4/IPv6/AllowedHosts 矩阵、事件目录、订阅校验、Dispatcher 成功/重试/4xx/SSRF/传输错误耗尽/响应截断）；`Tests.UI/WebhooksPageTests`（+6）；`Citus.Business.Blazor.Tests/WebhookClientTests`（+8）；`Citus.Accounting.Api.Tests/WebhookContractTests`（+6：401、校验与一次性 secret、轮换与停用、测试投递/日志分页/重试、删除守卫、权限矩阵，路由快照补 7 条至 409 行）；`Citus.Accounting.IntegrationTests/WebhookPersistenceIntegrationTests`（+3，DB 门控：迁移幂等/RLS/约束/索引/授权、secret 加密与跨公司隔离、outbox fan-out 与签名投递端到端） |

**规格澄清与自测修复**：

- 由于 §8.3 的 SSRF 防护始终拒绝回环/私有地址，端到端签名投递的自动化测试采用真实数据库 outbox→fan-out→抢占链路 + 捕获型 `IWebhookHttpClient` 与注入 DNS 解析器，验证 HMAC、信封与结果落库；不依赖开放回环 HTTP 端口。
- 修复：`WebhookUrlGuard` IPv6 分支曾误拒全部公网 IPv6，改为仅拒绝特定保留段后 `return false`，未知地址族仍 fail closed；DI 补注册 `WebhookUrlGuardOptions` 单例值以解决激活失败；`WebhookPersistenceIntegrationTests` 补种 `companies`/`users` 夹具行，修正重复抢占断言与签名验证中的 `t=`/secret 混淆。

**验证证据**：

- 构建：`dotnet build backend/Citus.Accounting.sln -c Release -p:SkipCssBuild=true` → 0 Error / 1 既有 warning（`InventoryActivationWizardPage.razor` CS8602）。
- 单测：`Tests.Platform` 170 通过 / 4 DB 门控跳过（新增 40）；`Tests.UI` 111 通过（新增 6）；`Citus.Business.Blazor.Tests` 76 通过（新增 8）；`Citus.Accounting.Api.Tests` 280 通过（新增 6）；其余测试项目全绿。
- 隔离库（192.168.2.97 克隆库 `citus_p24_it`，不触碰生产）：`pg_dump -Fc` 克隆生产库（183 表），P2.4 迁移应用两轮均成功（第二轮幂等 NOTICE），表数 183→186；三张新表 `rls/force=true/true`、`tenant_isolation` 策略各 1、`citus_app` 四权限、5 个索引齐全；以 `citus_app` 经 SSH 隧道 + 连接级 bypass 运行 `Citus.Accounting.IntegrationTests` 78/78 全通过（含新增 3 例与既有 3 个需要 DB 的用例）；RLS 跨公司探测 C1=1、C2=1、无 `app.company_id`=0、bypass=2（探测事务已回滚）；清理后克隆库删除、生产仍为 183 表 / 89 迁移行。
- 护栏：`bash tools/check-architecture-guardrails.sh` → `RESULT: PASS (G1-G7, G8)`（G2 13/13、G3 171/171、G4 88/0、G5 53 项目 41 approved 12 legacy unknown_roots=0、G7 5/0、G8 1779 文件 0 命中）；`check-version-consistency.sh` → `G6 OK (0.00.00.EW)`。

**未包含 / 留待后续**：业务过账事件（发票/账单/凭证）与 90 天事件/投递自动清理作业；生产部署与远端推送待批准。

---

## 23. P2.5 实施记录（2026-12-30，版本 `0.00.00.EX`）

**净室声明**：本功能的规格来自本文档 §9 的可观察行为、状态契约与验收标准；实现仅依据本规格、公开标准（RFC 4180、RFC 7807）与自研代码独立完成，未读取、复制或改写任何参考产品的源码、内部 schema、UI 文案素材或测试夹具。

**范围**：两张新表（`platform_import_batches` / `platform_import_rows`）+ 纯逻辑 CSV 解析/映射校验/行评估 + 导入种类 `customers`/`vendors`（经既有主数据创建服务）+ `import.validate`/`import.commit` 作业处理器 + 9 条 `/accounting/imports` 端点 + Settings → Imports 列表页与 6 步向导；零既有表/列/约束改动；不触碰任何会计表；生产未部署、未 push。

**落地内容**：

| 模块 | 交付 |
|---|---|
| 迁移与清单 | `deploy/migrations/2026-12-30-phase2-imports.sql`：`platform_import_batches`（status 检查约束、非负计数与 `kind` 非空检查、`job_id` → `platform_jobs`、`created_by_user_id` → `users`、`ix_platform_import_batches_company`）、`platform_import_rows`（`bigserial` 主键、行状态检查、`row_number > 0`、`ux_platform_import_rows_batch_row (batch_id, row_number)`、`ix_platform_import_rows_batch_status`、`ix_platform_import_rows_company`）、两表 `tenant_isolation` 强制 RLS（enable + force）+ `citus_app` 四权限与序列 usage/select；文件头含逆序 Rollback；`CoreJobsModuleManifest.Schema.Migrations` 登记 |
| 纯逻辑（`Citus.Platform.Core/Imports/`） | `ImportCsv`（RFC 4180：UTF-8 BOM、CRLF/LF/CR、引号内逗号/双引号/换行、补空列、跳过空行、不 trim 单元格；≤5,000 行/≤200 列；重复/空表头、列数溢出、未闭合引号抛 `ImportCsvException`）；`ImportFieldRules`（trim/currency 大写、必填/Email/3 位币种/MaxLength、`CanonicalText`、`BuildBusinessKey`）；`ImportKindCatalog`（构造即校验 kind 格式/字段/业务键/重复）；`ImportRowEvaluator`（按行号映射取值、种类校验、既有业务键与批内重复检查，批内重复按首次出现行号报错）；`ImportWorkflow`（映射校验、批次校验编排并写回计数/状态、错误 CSV 构造） |
| 存储（`PostgresImportStore`） | 全部查询带 `company_id`；`CreateBatchAsync` 同事务写批次 + 逐行 `raw` + `import.batch.created` 审计（payload 仅计数/元数据）；`SaveMappingAsync` 保存映射并把批次/行重置为 `uploaded`/`pending`；`ApplyValidationAsync` `for update` 锁批次后批量写 `normalized/status/errors` 并转 `validated`（`import.batch.validated`）；`TransitionToCommittingAsync` 支持 `validated|failed → committing`、`skipInvalid` 将 `invalid` 转 `skipped`、`summary.commitAttempt` 递增（`import.batch.committed`）；`SetJobIdAsync`、`ResumeFailedAsync`、`GetNextValidRowAsync`（仅 `valid` 且 `row_number > after`）、`MarkRowImportedAsync`/`MarkRowFailedAsync`（条件更新防重复计数，行失败错误截断至 1,000 字符）、`MarkCompletedAsync`（写 summary `imported/skipped/failed/completed`）、`MarkFailedAsync`（写 `error/failed`）、`MarkCancelledAsync`（保留已导入计数，`import.batch.cancelled`）、`AcquireBatchLockAsync`（`pg_advisory_lock(hashtextextended('platform_import_batch:'||id,0))` 并在释放时解锁） |
| 导入种类与作业 | `CustomerImportKind`（字段：displayName 必填/200、defaultCurrencyCode 必填/3 位币种、email/phone/addressLine/city/provinceState/postalCode/country/taxId/notes；业务键 `displayName`；提交经 `CustomerCreationService` 复用编号/币种开通/搜索投影失效/`customer.created` 审计）；`VendorImportKind`（同样字段经 `VendorCreationService` 走既有 `IVendorStore`/审计）；`ImportJobHandlers`：`ImportValidateJobHandler`（`import.validate`，重读批次调用 `ImportWorkflow.ValidateBatchAsync`）与 `ImportCommitJobHandler`（`import.commit`，批级 advisory lock、逐行 `GetNextValidRowAsync` → `kind.CommitAsync` → `MarkRowImportedAsync`/`MarkRowFailedAsync`、每行上报进度、检查取消标志在当前行后停止并 `MarkCancelledAsync`、行级失败继续、基础设施异常 `MarkFailedAsync`、终态 best-effort 发布 `import.completed`/`import.failed`） |
| 端点 | `PlatformImportsEndpoints`（`settings.imports.view` / `settings.imports.manage`，公司与会话仅来自签名业务会话）：`GET /accounting/imports/kinds`、`GET /accounting/imports?page=&pageSize=`（`X-Total-Count`）、`POST /accounting/imports`（multipart CSV：≤5MB、合法 UTF-8、解析失败 422 不落批）、`GET /accounting/imports/{id}`（前 50 行明细 + 错误摘要 + 列名）、`POST .../map`、`POST .../validate`（≤500 同步返回详情，>500 入队 `import.validate` 返回 202 `{batchId, jobId}`，重复调用复用活动作业）、`GET .../errors.csv`（原列 + `error` 列，`text/csv` 附件）、`POST .../commit`（`Idempotency-Key` ≤200；`skipInvalid=false` 且 `invalid_count>0` 返回 409 `{message, invalidCount, errors:[{rowNumber, errors}]}`；状态转 `committing` 后入队 `import.commit`，幂等键 `import.commit:{batchId}:{attempt}`；重复提交返回当前作业/状态）、`POST .../cancel`（`uploaded|validated` 直接 `cancelled`；`committing` 请求取消作业并在处理器当前行结束后转 `cancelled`） |
| UI | `Citus.Ui.Shared/Business/ImportModels.cs`（批次/行/种类 DTO、状态与错误展示辅助）；`ImportClient`（kinds/list/get/upload/map/validate/commit/cancel/errors.csv，失败降级与 422/409 错误结构解析）；`JobClient.GetAsync`；`Settings/ImportsPage.razor`（`/settings/imports`：批次列表、状态徽标与计数、分页、Review 抽屉含错误列表/错误行高亮预览/错误 CSV 下载/取消、committing 活动行 2s 轮询）；`Settings/ImportWizardPage.razor`（`/settings/imports/new`：步骤条 Upload → Mapping → Validate → Preview → Commit → Result；映射下拉按列名猜字段、校验结果显示与错误行高亮、`skipInvalid` 勾选、异步入队/提交轮询、`failed` 重试提交、`cancelled` 部分导入提示、下载错误 CSV）；Settings 导航新增 Imports |
| 测试 | `Tests.Platform/Imports/ImportCoreTests`（26 例：CSV 边界/畸形矩阵、字段规则、业务键、目录校验、映射校验、行评估含既有/批内重复、`ValidateBatchAsync` 状态与竞争、错误 CSV）；`Tests.UI/ImportsPageTests`（7 例：列表与 Review 抽屉/错误高亮/下载、取消、活动轮询、向导全流程、409 摘要、异步校验轮询、取消部分导入提示）；`Citus.Business.Blazor.Tests/ImportClientTests`（8 例）；`Citus.Accounting.Api.Tests/ImportContractTests`（12 例：401/权限矩阵、kinds、上传校验、映射校验、同步校验与 errors.csv、501 行异步入队与复用、commit 409/`skipInvalid`/幂等、幂等头/终态守卫、取消、跨公司隔离）；路由快照补 9 条至 418 行；`Citus.Accounting.IntegrationTests/ImportPersistenceIntegrationTests`（3 例，DB 门控：迁移两轮幂等/RLS/约束/索引/序列授权、批次全生命周期与跨公司隔离/RLS/审计计数、失败重试/取消/作业绑定守卫） |

**规格澄清与自测修复**：

- 校验分批：§9.3 第 3 步“≤500 同步 / >500 入队”按数据行数判定；异步入队与提交均复用作业中心幂等键，重复 `validate` 复用同一活动作业。
- 行状态与计数语义：`skipInvalid=true` 时提交前把 `invalid` 行转 `skipped`（`skipped_count` 与 `invalid_count` 分离）；提交期行级失败把该行标 `invalid` 并递增 `invalid_count`，批次仍 `completed`，`summary` 记 `{imported, skipped, failed, completed}`；`failed` 仅表示基础设施异常，重试只处理仍为 `valid` 的行；`committing` 取消保留已导入行，`summary` 记 `cancelled=true` 与 `imported/skipped/failed`。
- 错误 CSV：列顺序取上传时保存在 `summary.columns` 的原表头并追加 `error` 列，按 RFC 4180 转义，仅导出 `invalid`/`skipped` 且有错误的行。
- 权限映射：所有端点静态要求 `settings.imports.view`（GET）或 `settings.imports.manage`（POST）；公司归属只来自签名业务会话，不接受请求体覆盖。
- 自测发现并修复：`ImportCoreTests` 既有业务键夹具需传入已规范化的键（`existing co`），与 `CanonicalText` 契约一致；`ImportContractTests` 修正 `JobStatuses` 与 UI 同名类型歧义、静态常量限定及 `skipInvalid` 后 `skippedCount` 期望为 1；`ImportsPageTests` 适配 bUnit 2.15.2 的 `UploadFiles` API、HTML 转义断言（`Upload &amp; continue`）并为向导错误下载补桩；`ImportPersistenceIntegrationTests` 修正失败行之后下一个有效行号断言（跳过 `invalid` 行）。

**验证证据**：

- 构建：`dotnet build backend/Citus.Accounting.sln -c Release --no-restore -p:SkipCssBuild=true` → 0 Error / 1 既有 warning（`InventoryActivationWizardPage.razor` CS8602）。
- 单测：`Tests.Platform` 196 通过 / 4 DB 门控跳过（新增 26）；`Tests.UI` 118 通过（新增 7）；`Citus.Business.Blazor.Tests` 84 通过（新增 8）；`Citus.Accounting.Api.Tests` 292 通过（新增 12）；其余无库单元测试项目全绿（`Citus.Accounting.Domain.Tests` 4、`Citus.Accounting.Application.Tests` 90、`Citus.Platform.Core.Tests` 13、`Citus.SysAdmin.Api.Tests` 278、`Tests.Reports` 8、`Tests.SharedKernel` 72、`Tests.Infrastructure` 5、`Tests.Company` 21/1 skip、`Tests.GL` 27/16 skip、`Tests.AR` 9/26 skip、`Tests.AP` 13/29 skip、`Tests.CompanyAccess` 8/26 skip、`Tests.Inventory` 22 skip）。本机无数据库运行 `Citus.Accounting.IntegrationTests` 时 78 通过、既有 3 个依赖真实库的 `PostgreSqlReceiptInventoryCostLayerEmissionIntegrationTests` 用例失败（非本次改动）；接入隔离克隆库后 81/81 全通过。
- 隔离库（192.168.2.97 克隆库 `citus_p25_it`，不触碰生产）：克隆生产库（183 表 / 89 迁移行），P2.4 与 P2.5 两个待部署迁移各应用两轮成功（第二轮幂等 NOTICE），表数 183→188；5 张新表 `rls/force=true/true`、`tenant_isolation` 策略各 1、`citus_app` 四权限、`platform_import_rows_id_seq` usage/select、导入表 3 个自有索引 + 2 主键齐全；以 `citus_app` 探测导入两表：C1 见 1 批次/1 行、C2 见 1/1、无 `app.company_id` 见 0/0、`bypass_company_filter=true` 见 2/2（探测行已回滚/清理）；经 SSH 隧道 + `citus_app` + 连接级 bypass 运行 `Citus.Accounting.IntegrationTests` 81/81 全通过（含新增 3 例与既有 78 例）。清理后克隆库与临时文件删除；只读核对生产：4 服务 active、`/health` 与 Web `200`、生产库仍 183 表 / 89 迁移行、无 `platform_import_*` 与 `platform_webhook_*`/`platform_outbox_events` 表、`CITUS_APP_VERSION=0.00.00.EU` 未变。
- 护栏：`bash tools/check-architecture-guardrails.sh` → `RESULT: PASS (G1-G7, G8)`（G2 13/13、G3 171/171、G4 89/0、G5 53 项目 41 approved 12 legacy unknown_roots=0、G7 5/0、G8 1803 文件 0 命中）；`check-version-consistency.sh` → `G6 OK (0.00.00.EX)`。

**生产部署（2026-12-30，192.168.2.97，`0.00.00.EY`，P2.4 + P2.5 迁移一并应用）**：

- 远端推送：`git push origin main` 经 pre-push 自动把版本 `0.00.00.EX` 升为 `0.00.00.EY` 并 amend P2.5 提交为 `dc3bdd07`；远端 `fee04ef5..dc3bdd07` 同时包含 P2.4（`0b144fc0`）与 P2.5（`dc3bdd07`）。
- 归档包：`git archive --format=tar dc3bdd07`（20M）。
- 备份：`/opt/citus/backups/release-EY-20261231-001046`（`accounting.dump` 7.6M `pg_dump -Fc`、`publish/` 全量、`source.tar.gz` 7.4M、`citus.env`、`nginx-citus.conf`）；另有首次（因 staged 校验针错位中止、未动服务/数据库/迁移）尝试产生的 `release-EY-20261231-000452` 备份（EU 源码与 dump），其半成品 release 目录已删除。
- 流程：同步源码（版本 `0.00.00.EY`）→ `pnpm run css:build` → `dotnet publish -c Release --no-restore -p:SkipCssBuild=true` 5 组件（business-web/accounting-api/sysadmin-api/sysadmin-web/consoleapp，均 0 error）→ staged 产物校验（`/settings/imports`、`/settings/imports/new`、`/settings/webhooks`、`/imports/kinds`、`/errors.csv`、`/platform/webhooks`、`import.commit`、`import.validate`、`X-Tralanz-Signature` 与版本串命中）→ 逐迁移单事务 `psql -v ON_ERROR_STOP=1 --single-transaction -f` 应用 `2026-12-30-phase2-webhooks.sql`、`2026-12-30-phase2-imports.sql` 并各写 `schema_migrations` 一行 → 保留 `appsettings*.json`、停 4 服务、切换 publish（旧 publish 移入 `20261231-001046/previous`）、启 4 服务 → 写入 `CITUS_APP_VERSION=0.00.00.EY`。
- 结果：4 服务 active；`/system/health`（3000/3010）、`/health`（5088/5089）均 200；页面 `/`、`/settings/imports`、`/settings/imports/new`、`/settings/webhooks`、`/settings/jobs`、`/settings/custom-fields`、`/invoices` 均 200（23,017–23,107 字节）；库 183→188 表、`schema_migrations` 89→91；5 张新表 `rls=true force=true` + `tenant_isolation` 策略各 1 + `citus_app` 四权限 + `platform_import_rows_id_seq` usage/select，8 个自有索引/唯一索引与 5 个主键齐全，5 张新表 0 行；`GET /accounting/imports`、`/accounting/imports/kinds`、`/accounting/platform/webhooks` 无会话均 401；经 nginx `/health/accounting`、`/api/v1/openapi.json` 200；部署后 `journalctl -p warning` 无条目；远程临时文件（tarball/部署脚本/旧探测脚本）与本地临时文件已清理；未向生产注入业务测试数据。
- 回滚锚点：`/opt/citus/releases/20261231-001046/previous`（EU publish）+ 备份目录 `accounting.dump` 与 `source.tar.gz`；迁移回滚按两 SQL 文件头逆序 drop。

**未包含 / 留待后续**：期初科目/库存期初等更多导入种类随后续阶段接入；P2.6 阶段签署见 `P2-SIGN-OFF.md`。

---

---

## 24. P2.6 阶段签署记录（2026-12-30，版本 `0.00.00.EZ` → 签署提交推送后 `0.00.00.F0`）

- 签署单：`P2-SIGN-OFF.md`（TRALANZ-P2-SIGNOFF-2026-12-30），结论 **通过（含登记例外，PASS WITH EXCEPTIONS）**。
- 基线：`ceda6fe5`（含 P2.0–P2.5 与 EU/EY 两次部署记录）；签署前复跑 Release 构建 0 Error / 1 既有 warning（`InventoryActivationWizardPage` CS8602）、全量测试（`Tests.Platform` 196 通过 / 4 DB 门控跳过、`Tests.UI` 118、`Citus.Business.Blazor.Tests` 84、`Citus.Accounting.Api.Tests` 292、`Citus.SysAdmin.Api.Tests` 278、其余无库项目全绿；`Citus.Accounting.IntegrationTests` 本机无库 78 通过 + 既有 3 例需真实库失败，隔离克隆库 81/81 全通过）、护栏 `RESULT: PASS (G1-G7, G8)`（G4 89/0、G8 1803 文件 0 命中）、G6 `0.00.00.EZ`。
- 生产：运行 `0.00.00.EY`（188 表 / 91 迁移行，5 张 Phase 2 新表 0 行）；EU 与 EY 部署的备份、release/回滚锚点与隔离克隆库清理记录见 `P2-SIGN-OFF.md` §2.2–§2.3。
- 登记例外（详见 `P2-SIGN-OFF.md` §4）：新 Settings 页面登录态视觉确认未执行；性能不回归未在 Phase 2 复测且 P1 四项例外（CoA/JE 600ms、登录态视觉、生产量级 `EXPLAIN`、P1.1 后全量 L2）未收口；范围性遗留按 D-P2-2/3/4（业务过账事件、保留期清理、`/api/v1` 资源面、更多导入种类）。
- 净室：Phase 2 全部 9 个提交带 `Clean-Room: spec-only` trailer；G8 1803 文件 0 命中。

---

## 25. P2.7（附页 A）UI 例外收口复测记录（2026-12-31，版本 `0.00.00.F0` → 推送后 `0.00.00.F1`）

> P2.6 签署后按用户指示继续「P2.7 = UI 部分」：对 `P2-SIGN-OFF.md` §4.1、§4.2 与 P1 遗留的 UI/性能可执行项做隔离环境复测与回填；不涉及产品代码/迁移改动，不部署生产。完整证据表见 `P2-SIGN-OFF.md` §7（附页 A），P1 签署单 §7 同步回填。

- **隔离环境**：192.168.2.97 克隆库 `citus_p27_ui`（`pg_dump citus_accounting | psql`，188 表/91 迁移，生产同源数据）+ 克隆 `publish`（`0.00.00.EY`）+ 临时 systemd 单元 `citus-e2e-api`（127.0.0.1:5188）/`citus-e2e-web`（127.0.0.1:5313）+ 克隆库合成账号（`U000001` 临时密码，默认公司 C000001）。结束已 stop/disable、删除 unit 与 `/opt/citus/e2e-ui`、`/tmp/p27_*`、`dropdb citus_p27_ui`；生产 4 服务/版本/表数/sessions 复核未变（`0.00.00.EY`）。
- **视觉（`tools/ui-visual`）**：`capture.js` 增 9 页清单（P1.2 三页 + P2 六页：receive-payment、journal-entry-review、convert-to-expense、settings-custom-fields/jobs/api-keys/webhooks/imports/imports-new）、`path` 函数 + `env` 参数化（缺 env 记 SKIP）、`CITUS_VISUAL_LOGIN_INTERVAL_MS` 限流节奏（12500 ms 避开 auth-login 5/60s）。首轮 19 页捕获（生产同源克隆数据）：原 11 页差异 0.1%–12.2% 均为意图内（侧栏导航新增、真实仪表盘金额、JE 模板工具条），人工核对后刷新基线；8 个新页面首拍基线。二轮对照新 `visual-baseline/`（19 页 × 全页/视口 = 38 PNG）：**19/19 页 diff 0%**，`convert-to-expense` SKIP（无 PO 数据）。
- **性能（`tools/ui-perf`）**：login FCP 132/140 ms PASS；CoA 1320 ms（P1.6 1337，FAIL vs 600，无回退）；JE 992 ms（P1.6 1434，FAIL vs 600，−30.8%）；PayBills 386 ms PASS（修正 `readySelector` → `.tz-doc-totals-panel`；旧 `table.citus-data-table` 仅在选供应商后出现，首跑 20359 ms 为 20 s 超时伪值；P1.6 的 496 ms 用旧标记，口径不可比）；hotkeys 输入往返 18.2 ms、Alt+N 47、Ctrl+S 112、有效/问题粘贴 82/55 全 PASS，15 项演练断言全 true，`CITUS_PERF_POST_ON_ENTER=1` 复跑 `ctrlEnterPosted: true`（仅克隆库 +1 张 JE）。
- **SQL p95 / `EXPLAIN`（P1 §4.3）**：`citus_app` + `app.company_id='C000001'` RLS 会话，`EXPLAIN (ANALYZE, FORMAT JSON)` 取 Execution Time（30 次默认；JE 深分页 3 次等）；真实数据 accounts 382、JE 8,557、ledger 23,089；克隆库中 invoices/bills/customers/vendors 与全部 P2 表为 0 行，按 P1 §7.3 方法合成 C1 5,000/C2 3,000 行及 P2 各表量级数据后再测。
  - **达标**：accounts 0.59 / customers 6–24 / vendors 6–23 / invoices 9–45 / bills 9–40 ms（p95，count/page/deep/搜索）；P2 新增查询全部 ≤43 ms（import batches 7–10、import rows 32–36、jobs 5–43、api keys 10.28、webhook subs 10.47、deliveries 0.25–42、custom fields 0.08–8.61）。
  - **未达（新发现）**：JE review 列表（`PostgresJournalEntryReviewRepository.ListRecentPageAsync`）p95 page1 **460 ms**、offset 450 **2.86 s**、offset 4000 **17.33 s**、搜索 503 ms；计划 `Limit → Result(SubPlan 1 每输出行一次) → Sort → GroupAggregate → external merge Sort(4MB) → Nested Loop`，`SubPlan` 为 `ledger_entries` 无 `journal_entry_id` 索引导致的 23,089 行 Seq Scan（每次 4.3–5.5 ms），OFFSET 越大执行次数越多；去子查询基础代价仍约 190–210 ms。非 Phase 2 引入（P1.5 SQL 未变），建议 P3 首批以 D7 新增 `ledger_entries (company_id, journal_entry_id) INCLUDE (posting_date)` 或改写聚合修复。
  - **P1 D7 索引观察**：`ix_invoices_company_date_created`、`ix_bills_company_date_created` 在 RLS 会话下仍未被选中（Seq Scan + top-N，仍达标），与 P1 §7.3 预判一致；保留/移除决定待负责人。
- **例外状态**：§4.1 收口；P1 §4.2 视觉基本收口（`convert-to-expense` 待补拍）；性能复测完成（CoA/JE 仍超预算，无回退）；P1 §4.3 `EXPLAIN` 完成并新增 JE 列表例外；P1 §4.4 全量 L2 仍未重跑；CoA/JE 预算决定仍待负责人。
- **过程更正（如实登记）**：① 隔离实例首版 env 配置被 systemd 截断，一度连到生产库/5088，产生 5 条失败登录与 1 条 15 分钟临时锁定（`U000001`），已删除并核对 `users` active/`locked_until` null/`audit_logs` 无新增/`business_sessions` 12 行、生产无其他写入；② 合成种子两次唯一约束冲突已回滚修正；③ 种子后仍运行的克隆 Webhook Worker 开始投递合成 outbox，已立即停服且投递行数维持 25,000；④ EXPLAIN 首跑 JE 深分页 30 次导致 300 s 超时，缩短迭代重跑；⑤ 详见 `P2-SIGN-OFF.md` §7.7。
- **提交范围**：`tools/ui-visual/{capture.js,README.md}`、`tools/ui-perf/{paybills.js,README.md}`、`visual-baseline/*.png`（38 张）、`P2-SIGN-OFF.md`、`P1-SIGN-OFF.md`、`TRALANZ_PHASE2_DESIGN.md`、`TRALANZ_PHASE1_DESIGN.md`；净室 trailer `Clean-Room: spec-only`，护栏复跑须保持 PASS（G1–G7, G8）。未部署生产（生产仍 `0.00.00.EY`）。

---

## 26. 签署后 UI 残留收口与 P3 首批 JE 列表性能修复（2026-12-31）

> 本段为签署后的跟踪记录，不改变 P2.6 签署结论。两项改动均已在隔离克隆库实测并本地提交，未部署生产（生产仍 `0.00.00.EY`、91 迁移）。

- **JE review 列表（P3 首批，提交 `4813336e`）**：`PostgresJournalEntryReviewRepository.ListRecentPageAsync` 改为先分页再对页内行计算 `line_count` / `entry_date`；新增 D7 只加不改迁移 `deploy/migrations/2026-12-31-phase3-je-review-list-index.sql`（`ix_ledger_entries_company_journal_entry (company_id, journal_entry_id) INCLUDE (posting_date)`）。克隆库 RLS 会话、真实 C000001 8,515 JE / 23,002 ledger 实测：新旧 page1 50 行完全一致；p95 由 477 ms / 2,907 ms（page1 / offset 450）降至 **42.05 / 42.05 ms**，offset 4000 42.24 ms，全量匹配搜索 82.37 ms，全部 ≤100 ms。见 `P2-SIGN-OFF.md` §7.4 新发现例外的修复。
- **UI 残留收口（`P2-SIGN-OFF.md` §7.8）**：`BusinessNavMenu.razor` 对作为更长菜单项前缀的条目改用 `NavLinkMatch.All`，修复 `/settings/*` 子页「Company Settings」重复高亮；隔离克隆库以合成 AP 采购单补拍 `convert-to-expense` 基线。刷新 `visual-baseline/` 为 20 页 × 2 = 40 PNG，二轮 20/20 diff 0%，P1 §4.2 登录态视觉例外全部关闭。`Citus.Business.Blazor.Tests` 84/84、护栏 PASS。
- **`ListRecentAsync` / `FindBySourceAsync` 同形态改写（提交 `8c6e3927`，推送版本 `0.00.00.F3`）**：两方法由「全量 `left join journal_entry_lines + group by + 排序` 后 `limit @take` / `limit 1`」改为「内层派生表 `p` 先 on `journal_entries` 排序 + `limit`，外层对当页行取 `entry_date`（`ledger_entries ... limit 1`）与 `line_count`（`count(*)::int`）」；过滤/排序键不变、未加 id tiebreak。克隆库 RLS 实测：`list25`/`list100`/`find_existing` 新旧结果顺序一致（`except all` 双向 0 差异）、`find_missing` 0 行；p95 `list25` 172.59 → 41.04 ms、`list100` 42.44 ms、`find` 1.55 → 1.10 ms。证据 `backend/.tmp/phase1-baseline/2026-12-31/je-rewrite-probe3.{sql,txt}`。
- **生产部署 `0.00.00.F3`（2026-12-31，批准后执行，详见 `P2-SIGN-OFF.md` §7.9）**：备份 `/opt/citus/backups/release-F3-20261231-132622/`、release `/opt/citus/releases/20261231-132622/`；5 组件重新 publish（0 error / 1 既有 CS8602 警告）、单事务应用 `2026-12-31-phase3-je-review-list-index.sql` 并写 `schema_migrations`、停服切换 publish、先写 `CITUS_APP_VERSION=0.00.00.F3` 再启 4 服务。结果：4 服务 active 且进程 environ 为 F3；4 直连健康端点 + 5 nginx 入口 200；13 页面冒烟 200；库 **188 表 / 92 迁移行**、`ix_ledger_entries_company_journal_entry` 有效（1,136 kB）、`journal_entries=8,556`、`ledger_entries=23,087`、`business_sessions=12`、`vendors=0`、`ap_purchase_orders=0`；`journalctl -p warning` 无条目；RLS 只读 `EXPLAIN` 确认 `entry_date` 走 Index Only Scan（Heap Fetches 0）。回滚锚点 = release `previous/`（或备份 `publish/`）+ 删索引/迁移行；临时文件已清理。

---

*文档结束。Phase 2 已按 §14 顺序完成 P2.0–P2.6 并签署（见 `P2-SIGN-OFF.md`）；§25–§26 为签署后的附页 A（P2.7 UI 例外收口复测）、UI 残留/P3 首批修复与生产部署 `0.00.00.F3` 的跟踪记录。*

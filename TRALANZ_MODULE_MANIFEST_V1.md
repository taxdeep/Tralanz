# Tralanz ERP — Module Manifest v1 规范与模块基线清单

| 项目 | 内容 |
|---|---|
| 文档编号 | TRALANZ-P0-MANIFEST-V1-2026-12-27 |
| 阶段 | Phase 0 / P0.3 定稿（**仅规范，不含运行时代码**；Manifest 加载器属 P2 `Extension Engine`） |
| 上位文档 | `TRALANZ_PHASE0_DESIGN.md` §4.3、`TRALANZ_ERP_FUNCTIONAL_PLAN.md` §8 |
| 兼容基线 | HEAD `76070e4b`、`VERSION=0.00.00.EO` |

---

## 1. 设计原则

1. **兼容优先**：完全复用现网已存在的模块注册表、实体注册表、公司开关目录、API 门禁与导航过滤，**不引入平行开关体系、不新增开关表**。
2. **声明式**：模块以不可变清单描述依赖、激活、权限、导航、过账契约与卸载策略；P2 运行时读取。
3. **先护栏后扩展**：`postingContract` 与 `uninstallPolicy` 为强制字段，任何涉及金额的模块不得绕过 `Engines.Posting`。
4. **默认关闭**：所有 `company_flag` 模块 `defaultEnabled=false`，按公司灰度；禁用后核心财务与历史会计数据零影响。

---

## 2. 与现网机制的逐项核对（P0.3 验证）

| 现网机制 | 精确位置 | 实测事实 | Manifest v1 映射 |
|---|---|---|---|
| 系统模块注册表 | `deploy/migrations/2026-05-12-platform-runtime-support.sql`；`backend/src/Citus.Platform.Core/BuiltIn/CitusPlatformKernel.cs`；`Modules/PlatformModuleKeys.cs` | 表 `platform_modules(module_key text unique, json jsonb)`；现注册 `platform` / `accounting` / `sysadmin` 三个 **SysAdmin 元数据键**；实体元数据限制 `module_key` maxLength 80 | 启动时按 `id` upsert，并在 `json` 中追加 `manifest` 子节点；保留原 `json` 结构，不破坏 SysAdmin 读取。`id` 正则限长 64，不会与 80 上限冲突；三个 SysAdmin 键为保留元数据命名空间，与业务模块 `id` 同表不冲突 |
| 实体注册表 | `platform_entities(entity_name, module_key, storage_table, json)` | 描述实体、归属模块、存储表、字段与权限 | `entities[]` 对应 `entity_name`，归属 `id` |
| 公司开关表 | `company_module_flags(company_id char(7), module_key varchar(64), enabled bool, updated_at, updated_by)`；`Infrastructure/PostgreSQL/Company/PostgreSqlCompanyModuleFlagStore.cs` | 主键 `(company_id, module_key)`；`IsEnabledAsync` 无目录校验、直接读表；`SetEnabledAsync` 以 `CompanyModuleFlagCatalog.Options` 为权威；`ListAsync` 由目录驱动可见列表，未启用默认 `false` | `activation.mode=company_flag` 的模块 `id` **必须**等于 `company_module_flags.module_key`；开关状态与审计沿用现有实现 |
| 开关白名单目录 | `Modules/Company/FeatureManagement/CompanyModuleFlagCatalog.cs` | `Options` 当前仅 `task` 一项；`NormalizeKey` = trim + lowercase + 白名单校验；注释明确 AR/AP/GL/Inventory 为 always-on 不入门禁 | Phase 0 仍手工维护单一 `task`；P2 由 `activation.mode == company_flag` 的清单生成 `Options`。`NormalizeKey` 逻辑（trim+lowercase）与 `id` 正则一致 |
| API 门禁 | `Citus.Accounting.Api/Authorization/RequireModuleEnabledExtensions.cs` | `.RequireModuleEnabled(CompanyModuleFlagCatalog.Task)`；未启用返回 **404**（非 403，避免泄露模块存在性）；未知键 fail-closed | 新增模块端点统一使用 `.RequireModuleEnabled("<manifest.id>")` |
| UI 门禁 | `Citus.Ui.Shared/Navigation/NavMenuItem.cs`（`string? ModuleKey`）、`BusinessShellState.NavigationSections`、`Components/Layout/BusinessNavMenu.razor` | `ModuleKey` 非空时按 `ShellState.IsModuleEnabled` 过滤；整组无可见项则隐藏；当前 8 组导航、38 个菜单项，唯一带 `ModuleKey` 的为 `"task"`（2 项） | `navContributions[].moduleKey` 与 `NavMenuItem.ModuleKey` 一致；`navContributions[].section` 对应权威文档 §21.1 的 8 组之一 |
| 库存策略激活 | `company_inventory_policies` + `/company/inventory/activate` | 不走 module flag | `activation.mode=policy_table`，`id=ops.inventory`，不进 `CompanyModuleFlagCatalog` |
| 权限目录 | `permission_registry`（SysAdmin 权限体系） | 权限键按模块注册 | `permissions[]` 注册到现有权限体系，不新造权限框架 |

---

## 3. Manifest 字段规范（v1）

### 3.1 示例：现网唯一可选模块 `task`

```json
{
  "schemaVersion": 1,
  "id": "task",
  "name": "Task",
  "category": "business",
  "version": "1.0.0",
  "display": { "title": "Tasks", "navSection": "Tasks", "icon": "Activity" },
  "dependsOn": ["core.company", "core.platform"],
  "activation": {
    "mode": "company_flag",
    "defaultEnabled": false,
    "togglePermission": "Modules.Task.Toggle"
  },
  "schema": {
    "migrations": ["deploy/migrations/2026-05-19-task-module-and-permission-catalog.sql"]
  },
  "permissions": ["Tasks.Read", "Tasks.Write", "Tasks.Post"],
  "entities": ["task", "task_line"],
  "navContributions": [
    { "section": "Tasks", "title": "Tasks", "href": "tasks", "moduleKey": "task" },
    { "section": "Tasks", "title": "Margin Report", "href": "tasks/reports/margin", "moduleKey": "task" }
  ],
  "postingContract": "Tasks -> Engines.Posting (SourceType=TaskDirectCost)",
  "extensionPoints": [],
  "uninstallPolicy": "block_if_data_exists"
}
```

### 3.2 字段约束

| 字段 | 约束 | 说明 |
|---|---|---|
| `schemaVersion` | 固定 `1`；升级须显式 bump 并提供迁移 | 为 P2 演进预留 |
| `id` | `^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)*$`、长度 ≤ 64，小写（允许点分命名空间，如 `core.platform`） | **必须与 `company_module_flags.module_key`、`RequireModuleEnabled(...)`、`NavMenuItem.ModuleKey` 完全一致**（`company_flag` 模式） |
| `name` / `display.title` | 人类可读；`display.navSection` 必须是权威文档 §21.1 的 8 组之一 | 导航受 §21.2 禁止项约束 |
| `category` | `core \| engine \| business \| platform \| ai \| connector` | 对应白名单根类别 |
| `version` | 语义化三段，单调递增 | 禁止静默降级 |
| `dependsOn` | 模块 `id` 列表，禁止循环依赖；安装/启用按拓扑序 | 启用前置检查 |
| `activation.mode` | `always_on` / `company_flag` / `policy_table` | `always_on` 不进开关目录；`company_flag` 进 `CompanyModuleFlagCatalog`；`policy_table` 走策略表（库存） |
| `activation.defaultEnabled` | `company_flag` **必须为 `false`** | 灰度原则 |
| `activation.togglePermission` | 权限键 | 关闭写权限即不可切换 |
| `schema.migrations` | 相对路径列表，指向 `deploy/migrations/YYYY-MM-DD-*.sql`；幂等、无 inline ALTER | 复用迁移框架与 `ALTER_TABLE_BASELINE=168` 护栏 |
| `permissions` | 权限键列表 | 注册到 `permission_registry` |
| `entities` | `platform_entities.entity_name` 列表 | 复用实体注册表 |
| `navContributions` | `{section, title, href, moduleKey}` 列表 | 合并进 `BusinessShellState.NavigationSections` |
| `postingContract` | **必填**；`none` 仅允许纯查询/配置模块；其余声明 SourceType 与 `Engines.Posting` 入口 | 强制唯一过账入口 |
| `extensionPoints` | 声明式扩展点列表（P2 消费） | 扩展严禁写入会计真相字段 |
| `uninstallPolicy` | `block_if_data_exists`（默认）/ `cascade_metadata_only`；含过账数据不可卸载 | 卸载只清元数据与导航，不删会计数据 |

### 3.3 注册与生命周期语义（P2 实现契约）

1. **注册**：启动扫描 `IModuleManifest` → 拓扑排序 → upsert `platform_modules(module_key=id, json)`，`json.manifest` 追加清单，保留 SysAdmin 既有键。
2. **幂等与版本**：相同 `id` 已存在时按 `version` 比较；禁止静默降级；仅允许新增字段，禁止删除已注册键。
3. **目录同步**：`CompanyModuleFlagCatalog.Options` 由 `activation.mode == company_flag` 的清单生成，杜绝「API 门禁有键、目录无键、导航不显示」三类漂移。
4. **启用前置**：`dependsOn` 全部启用 + 迁移已应用 + 权限已注册。
5. **禁用前置（P2）**：无未过账单据、无未结算开项、无未关闭期间；禁用后历史凭证与报表完全保留。
6. **卸载前置**：`block_if_data_exists`；仅清元数据与导航，不删任何会计数据。

---

## 4. 模块基线清单（规范化后 29 个唯一 ID）

> **相对 `TRALANZ_PHASE0_DESIGN.md` §4.3.4 的两处规范化修正（Phase 0 核对现网代码后发现）**：
> 1. 原表 `svc.tasks` 与现网 `CompanyModuleFlagCatalog.Task = "task"`、`NavMenuItem.ModuleKey = "task"`、`RequireModuleEnabled(CompanyModuleFlagCatalog.Task)` 不一致 → **规范 ID 改为 `task`**（`svc.*` 仅作逻辑分组，不作物理 key）。
> 2. 原表 `fin.ar` / `fin.ap` 合并在一行，导致「28 行」实为 29 个唯一 ID → **拆分为两行**，清单按 29 个唯一 ID 定稿。
>
> 下表 `flag_key` 列给出实际进入 `company_module_flags.module_key` / `RequireModuleEnabled` 的值；`—` 表示不经该门。

| 模块 ID | 名称 | 类别 | 激活模式 | flag_key | 阶段 | 过账契约 |
|---|---|---|---|---|---|---|
| `core.company` | 公司/账簿/日历/货币 | core | always_on | — | 已有 | none |
| `core.platform` | 身份/权限/RLS/审计 | core | always_on | — | 已有 | none |
| `core.jobs` | 异步作业/导入/通知 | platform | always_on | — | P2 | none |
| `core.extension` | 自定义字段/Webhook | platform | always_on | — | P2 | none |
| `eng.posting` | 过账引擎 | engine | always_on | — | 已有 | Posting 本体 |
| `eng.fx` | 汇率与重估 | engine | always_on | — | 已有 | FX 重估凭证 |
| `eng.tax` | 销售税引擎 | engine | always_on | — | 已有 | 税额快照 |
| `eng.numbering` | 编号引擎 | engine | always_on | — | 已有 | none |
| `fin.gl` | 总账/科目/期间 | business | always_on | — | 已有 | Posting |
| `fin.ar` | 应收开项与收款 | business | always_on | — | 已有 | Posting |
| `fin.ap` | 应付开项与付款 | business | always_on | — | 已有 | Posting |
| `fin.bank` | 银行对账 | business | always_on | — | 已有 | Posting |
| `fin.taxreturn` | 销售税申报 | business | always_on | — | 已有 | Posting |
| `fin.budget` | 预算与维度 | business | company_flag | `fin_budget` | P3 | none |
| `fin.consolidation` | 集团合并 | business | company_flag | `fin_consolidation` | P3 | 抵销凭证经 Posting |
| `fin.reports` | 报表中心/BI | business | always_on | — | 已有(+P3) | none |
| `fin.assets` | 固定资产 | business | company_flag | `fin_assets` | P4 | 折旧/处置经 Posting |
| `comm.sales` | 销售链 | business | always_on | — | 已有 | Posting |
| `comm.purchase` | 采购链 | business | always_on | — | 已有 | Posting |
| `comm.crm` | 线索商机 | business | company_flag | `comm_crm` | P4 | none（转 Quote 后经 Posting） |
| `ops.inventory` | 库存与成本 | business | **policy_table** | —（`company_inventory_policies`） | 已有(+P3) | Inventory Costing → Posting |
| `ops.manufacturing` | BOM/工单 | business | company_flag | `ops_manufacturing` | P4（按 D2 收窄） | 发料/完工经 Posting |
| `ops.quality` | 质检 | business | company_flag | `ops_quality` | P5 | none |
| `ops.projects` | 项目 | business | company_flag | `ops_projects` | P4 | 项目成本/计费经 Posting |
| `ops.subscriptions` | 订阅/周期单据 | business | company_flag | `ops_subscriptions` | P4 | 周期开票经 Posting |
| `task` | 任务/工时 | business | **company_flag（现网已启用键）** | **`task`** | 已有 | 直接成本经 Posting |
| `svc.helpdesk` | 服务工单 | business | company_flag | `svc_helpdesk` | P5 | none |
| `people.hr` | 员工/考勤/报销 | business | company_flag | `people_hr` | P5（按 D3 收窄） | 报销经 Posting；薪资不在本轮 |
| `ai.unity` | UnitySearch / unityAI | ai | always_on（建议默认关） | — | 已有(+P4) | none（仅建议层） |

**flag_key 命名约定**：现网唯一键 `task` 不含命名空间前缀，保持不变；未来新增 `company_flag` 模块统一使用小写 + 下划线（如 `fin_budget`），仍满足 `CompanyModuleFlagCatalog.NormalizeKey` 的 trim+lowercase 规则。所有 `company_flag` 在 P2 前**不得**写入 `CompanyModuleFlagCatalog.Options`，Phase 0 保持现网唯一 `task`。

**模块 id 命名空间 ≠ 物理项目根白名单**：`fin.* / comm.* / ops.* / people.* / ai.*` 只是模块 id 命名空间；物理代码仍落在 `TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md` §3.5 / §28.5 已批准根下（如 `Modules.GL`、`Modules.Inventory`），新增根须同批修订权威文档与 `NAMING_WHITELIST_REFACTOR_PLAN.md`，否则按 §28.4 停止并回报 `No approved target path found.`

---

## 5. P0.3 验收结论

- [x] Manifest v1 字段规范与 `platform_modules` / `platform_entities` / `company_module_flags` / `CompanyModuleFlagCatalog` / `RequireModuleEnabledExtensions` / `NavMenuItem` / `BusinessNavMenu` / `company_inventory_policies` 逐项核对通过。
- [x] `task` 作为现网唯一 `company_flag` 的真实键写清；修正 §4.3.4 的 `svc.tasks` 漂移与 `fin.ar`/`fin.ap` 合并行。
- [x] `postingContract`、`uninstallPolicy`、`activation.defaultEnabled=false` 强制约束已写入规范。
- [x] 未新增任何开关表、未修改任何业务代码或数据库 schema。

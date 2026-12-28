# Tralanz ERP 升级 — Phase 0 详细设计说明书
## 治理、规范与全量回归基线

| 项目 | 内容 |
|---|---|
| 文档编号 | TRALANZ-P0-DESIGN-2026-12-27 |
| 对应主计划 | `TRALANZ_ERP_FUNCTIONAL_PLAN.md` §6 Phase 0、§8 决策 D1–D6 |
| 基准日期 | 2026-12-27 |
| 阶段性质 | **设计说明书（本阶段不修改任何生产代码、数据库或配置）**；Phase 0 的实施按本文档在下一步获批后执行 |
| 代码基线 | HEAD `76070e4b`（`chore: bump version to 0.00.00.EO`，2026-12-14），分支 `main` |
| 生产基线 | 192.168.2.97，已部署 `0.00.00.EF`（4 服务运行中） |
| 本地工具 | `dotnet 10.0.204` 可用；**本地无 `psql`**，数据库类验证须使用独立测试库克隆 |

---

## 0. 执行摘要

Phase 0 不交付任何新业务功能，只做四件事，为 Phase 1–5 的 97 条在范围功能建立**不可破坏的底座**：

1. **锁定 6 项决策（§1）**：全部采用「不重写、不并行、先护栏后扩张、可选模块默认关闭」的最稳妥口径。
2. **消除两处已发现的版本/文档漂移**：`VERSION=0.00.00.EO` 与 `Directory.Build.props:InformationalVersion=0.00.00.EM` 不一致；权威文档 §21.1 导航结构与实际代码 8 组导航不一致。
3. **定稿 Module Manifest v1 规范（§4.3）**：兼容现有 `platform_modules` / `company_module_flags` / `CompanyModuleFlagCatalog` / `RequireModuleEnabled`，所有后续模块必须声明依赖、激活模式、权限、过账契约与卸载策略。
4. **建立可复现的全量回归基线（§4.5）与 6 条机检护栏（§4.6）**：任何 Phase 1+ 改动都必须与基线对比零退化，才允许进入下一阶段。

**白名单结构迁移（§4.4）结论：本阶段只评估、不执行**。理由是 12 个历史项目承载全部运行时与 UI，迁移风险高、对业务扩张零增益；改为「新代码强制白名单 + 旧代码仅必要修改 + P5 后独立结构批次评估」。

---

## 1. D1–D6 最稳妥决议

| # | 决策点 | 最稳妥决议 | 相对主计划推荐 | 风险控制 |
|---|---|---|---|---|
| **D1** | 域扩张优先级 | **采纳推荐**：P3 企业财务+库存闭环 → P4 资产/项目/CRM/制造 → P5 HR/门户/服务；**增加阶段门禁**：每阶段必须完成全量回归 + 会计不变式验收后才允许启动下一阶段，禁止跨阶段并行开新域 | 采纳 + 阶段门禁 | 一次只改变一类风险面 |
| **D2** | 制造深度 | **收窄**：P4 仅交付 BOM 与生产工单（发料/完工入库经现有 Inventory + Posting Engine）；**MRP、工序卡、委外、车间看板全部后移至 P5+** 且按需启用 | 比推荐更保守（MRP 后移） | 避免最复杂的净需求/预留逻辑冲击已验证的库存 Phase D |
| **D3** | HR / 薪资 | **收窄**：P5 仅员工主数据、考勤/请假与员工报销；**薪资计算与工资过账列为 P5 末独立评审项，本轮默认不做**，建议外部薪资系统经 API 导入汇总凭证 | 比推荐更保守（薪资延后评审） | 薪资涉及地区合规与敏感数据，避免过早承诺 |
| **D4** | POS / 电商 | **明确非目标**（本轮不实施）；仅保留 P6 之后市场驱动评估与外部商城 API 集成边界 | 采纳 | 与 B2B 财务定位一致 |
| **D5** | 前端路线 | **采纳推荐**：保留 Blazor Server + Radzen，做客户端优化 + 标准化 REST API；不做 WASM / React 全量重写；P5 仅评估只读 PWA | 采纳 | 实测输入往返 25–29ms，重写无收益 |
| **D6** | 扩展机制深度 | **两步收敛**：P2 先落地 manifest + 自定义字段 + Webhook + 作业中心；**视图继承与声明式工作流延后至 P2.5/P3**；**不做 Studio 式无代码应用构建器**；扩展严禁写入会计真相字段 | 比推荐更保守（分步） | 先保证扩展不破坏账，再谈 UI 自定义 |

**共同护栏（适用于全部决策）**：
- 所有新增模块默认 `disabled`，按公司灰度开启，关闭后核心财务与历史数据零影响。
- 所有新增业务单据**必须**通过 `Engines.Posting` 入账，禁止自算汇率或直写 `ledger_entries`。
- 每阶段产出可回滚的迁移与版本记录，先 `pg_dump` 再部署。

---

## 2. Phase 0 目标、范围与非目标

### 2.1 目标

| 编号 | 目标 | 可验证结果 |
|---|---|---|
| G0-1 | 决策与权威文档对齐 | 主计划 §8 标记为已决议；权威文档 §21.1 与代码导航一致；版本漂移消除 |
| G0-2 | 模块规范定稿 | `Module Manifest v1` 规范文档 + 28 个模块基线清单，与现有 DB/代码机制完全兼容 |
| G0-3 | 白名单迁移风险有结论 | 《白名单结构迁移评估》含现状清单、风险分级、分批策略、明确「Phase 0 不执行」 |
| G0-4 | 全量回归基线落盘 | 编译、单元/集成测试、会计不变式 SQL 断言、UI/性能、健康检查五类证据齐全 |
| G0-5 | 架构护栏可机检 | 6 条护栏中有明确检查命令/钩子位置与允许基线 |
| G0-6 | Phase 1 入口门禁明确 | 交付 `P0-SIGN-OFF` 清单，全部通过方可进入 P1 |

### 2.2 范围（本阶段允许改动的文件类别）

- 文档：`TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md`（仅 §21.1 / §3.5 / §28.5 的治理修订）、`NAMING_WHITELIST_REFACTOR_PLAN.md`（状态说明）、`TRALANZ_ERP_FUNCTIONAL_PLAN.md`（§8 决议）
- 版本一致性：`VERSION` 与 `backend/Directory.Build.props`（对齐到单一值）
- 护栏脚本/钩子：新增只读检查脚本，不改动业务源码与数据库 schema
- 证据产物：`backend/.tmp/phase0-baseline/<date>/`（已被 `.gitignore` 忽略）

### 2.3 明确非目标

- 不新增/修改任何业务页面、领域服务、Posting/FX/Tax/Inventory 引擎代码。
- 不执行数据库迁移，不触碰生产库 192.168.2.97 的数据，不执行生产部署。
- 不执行白名单项目结构迁移（只评估）。
- 不实现 Manifest 运行时代码（那是 P2 的 `Extension Engine`；Phase 0 只定规范与基线清单）。

---

## 3. 现状基准确认（可核查事实）

### 3.1 版本与部署基线（含已发现的漂移）

| 项 | 实测值 | 处理 |
|---|---|---|
| `VERSION` | `0.00.00.EO` | 保留为 Phase 0 起始基线 |
| `backend/Directory.Build.props` `<InformationalVersion>` | **`0.00.00.EM`** | **漂移**：与 `VERSION` 相差 2 个 base-36 位；来源为 `76070e4b` 仅 bump 了 `VERSION`。P0.2 对齐至 `0.00.00.EO`（或在首次 Phase 0 提交时由 pre-push 钩子统一 bump 到 `0.00.00.EP`） |
| 生产服务器 | 192.168.2.97，已部署 `0.00.00.EF` | 仅只读健康检查，不做部署 |
| 版本钩子 | `deploy/git-hooks/pre-push` → `bump-version.sh`，四段 `X.XX.XX.YY`（YY base-36），每次 push 自动 bump 并 `git commit --amend --no-verify` | 保留机制；补一条「VERSION == InformationalVersion」一致性检查 |
| 部署包 | `deploy_now.py` 上传 `tralanz-deploy.tar` → `/opt/citus/source` → `deploy/git-hooks/deploy.sh` → 4 服务健康检查 | Phase 0 不调用 |

### 3.2 工程结构基线

**已符合白名单的根（现网可用）**：
`SharedKernel`、`Modules/{GL,AR,AP,Company,CompanyAccess,Reports}`、`Engines/{Posting,FX,Numbering}`、`Infrastructure/PostgreSQL`、`Connectors/FX`、`Tests/{GL,AR,AP,Company,CompanyAccess,Reports,Inventory,Identity,Infrastructure,SharedKernel,Shared}`。

**未迁移的历史项目（12 个，见 `NAMING_WHITELIST_REFACTOR_PLAN.md` §2）**：
`Citus.Accounting.{Api,Application,Domain,Infrastructure}`、`Citus.Business.Blazor`、`Citus.SysAdmin.{Api,Blazor}`、`Citus.Ui.Shared`、`Citus.Platform.{Core,Infrastructure}`、`Citus.ConsoleApp`、`Citus.Gateway`。

**其他现状**：
- `Modules/Inventory` 下已有 `Citus.Modules.Inventory.Application.Contracts` / `Domain.Shared` 两个细分项目（命名带 `Citus.` 前缀，位于白名单根下，属于过渡态）。
- `backend/Citus.Accounting.sln` 中存在重复的解决方案文件夹名（Reports / GL / Company / Tests 等），需在结构批次整理，Phase 0 不动。

### 3.3 模块开关与元数据基线

| 机制 | 位置 | 现状 |
|---|---|---|
| 系统模块注册表 | `platform_modules(module_key text unique, json jsonb)`；`Citus.Platform.Core/BuiltIn/CitusPlatformKernel.cs` | SysAdmin 元数据，system-scoped，`module_key` 唯一 |
| 实体注册表 | `platform_entities(entity_name, module_key, storage_table, json)` | 描述实体、归属模块、表、字段、权限 |
| 公司开关 | `company_module_flags(company_id char(7), module_key varchar(64), enabled bool, updated_at, updated_by)`；`Infrastructure/PostgreSQL/Company/PostgreSqlCompanyModuleFlagStore.cs` | 主键 `(company_id, module_key)` |
| 白名单目录 | `Modules/Company/FeatureManagement/CompanyModuleFlagCatalog.cs` | **仅 `task` 一个键**；`NormalizeKey` 做 trim + lowercase + 白名单校验；注释明确「AR/AP/GL/Inventory 为 always-on，不经过此门」 |
| API 门禁 | `Citus.Accounting.Api/Authorization/RequireModuleEnabledExtensions.cs` | `.RequireModuleEnabled("task")` 等 |
| UI 门禁 | `BusinessShellState.NavigationSections` + `BusinessNavMenu.razor` | `NavMenuItem.ModuleKey` 非空时按 `ShellState.IsModuleEnabled` 过滤；整组无可见项则隐藏 |
| 库存激活 | `company_inventory_policies` + `/company/inventory/activate` 向导 | **不走 module flag**，属于策略表激活 |
| 设置页 | `Settings/ModulesPage.razor` | 列出 flag 并允许切换，受 `ShellState.AreWritesBlocked` 约束 |

**结论**：Manifest v1 必须**复用上述五处已有机制**，不引入平行开关体系。

### 3.4 测试与构建基线

- 本地 `dotnet 10.0.204`；构建 CSS 需 pnpm（本机缺失），历史稳定构建参数为 `-p:SkipCssBuild=true`；部署环境处理 CSS 构建。
- `backend/Citus.Accounting.sln` 含 20+ 测试项目，分两类：
  - **纯内存/单元测试**：Domain / Application / Platform.Core / SharedKernel / Identity 等，本地可直接跑。
  - **PostgreSQL 集成测试**：Tests.GL / AR / AP / Company / CompanyAccess / Inventory / Reports / Infrastructure 等，需 `CITUS_ACCOUNTING_DB` 指向测试库；README 说明需先执行 `pwsh tools/sync-test-db.ps1` 同步 `deploy/migrations/*.sql`。
- `deploy/git-hooks/pre-push` 的 `ALTER_TABLE_BASELINE=168`：禁止在 `*Repository.cs` / `*Store.cs` 新增 inline `alter table`，schema 演进必须走 `deploy/migrations/NNNN_*.sql`。
- **本地无 `psql`**：Phase 0 基线采集时，DB 类检查通过受控 SSH 在测试库克隆上执行（或由具备 psql 的环境执行），**严禁直接用生产库做破坏性校验**。

### 3.5 UI 与性能基线（来自实测，Phase 0 复核不改动）

| 指标 | 已记录基准 | Phase 0 复核口径 |
|---|---|---|
| 登录 FCP（冷 / 温） | 348ms / 220ms | 同 Playwright 方法，允许噪声 ±60ms |
| CoA 首载 | 1259ms / 1655 节点 / 50 行 / 100 icon 按钮 | 同上 |
| Journal Entry 首载 | 949ms / 1270 节点 | 同上 |
| Pay Bills 切换 | 866ms / 1101 节点 | 同上 |
| 输入往返（LAN） | 25–29ms | 同上 |
| 静态资源总量 | ≈147KB（gzip/br） | 同上 |
| 视觉基线 | `visual-baseline` ~ `visual-p58` 截图目录 | 归档为 P0 快照，不作为 P1 前的新基线 |

---

## 4. Phase 0 交付物设计

### 4.1 D0-1 权威文档与导航一致性修订

**现状冲突**：`TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md` §21.1 定义 5 组（Core / Sales & Get Paid / Expense & Bills / Accounting / Settings），并禁止顶级 Banking；实际 `BusinessShellState.NavigationSections` 为 8 组。

**修订设计（只改 §21.1，不改业务含义）**：

| 权威文档 §21.1 新结构 | 与代码对应 | 治理说明 |
|---|---|---|
| Core：Dashboard、Journal Entry、Invoices、Bills | 现有 Core 有 Dashboard/Invoices/Bills；JE 在 Accounting | 允许 JE 保留在 Accounting（业务语义归属），不强制移动以免破坏习惯 |
| Tasks（可选，`ModuleKey=task`） | 现有 Tasks 组 | 正式纳入权威结构 |
| Sales & Get Paid | 现有同名组 | 保持 |
| Expense & Bills | 现有同名组 | 保持 |
| Warehouse | 现有 Warehouse 组 | 正式纳入权威结构，归属 §3.5 `Inventory` 代码边界 |
| Banking | 现有 Banking 组 | **解除「禁止顶级 Banking」条款**，记录理由：QuickBooks 风格 Bank Reconcile / Register 已成为核心财务操作 |
| Accounting | 现有 Accounting 组 | 保持 Reports 归属 Accounting |
| Settings | 现有 Settings 组 | 保持 |

**继续有效的禁止项**：禁止重新引入顶级 `Contacts`；禁止把 `Reports` 移出 `Accounting`；禁止破坏业务语义的导航变动。

**同步修订**：`TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md` §3.5 / §28.5 的白名单根随 §4.3 模块清单做「受控扩展说明」（不改现有根名，只规定新根须经同一治理流程）；`NAMING_WHITELIST_REFACTOR_PLAN.md` 顶部状态补充「Phase 0 决定采用绞杀者策略，不执行批量迁移」。

### 4.2 D0-2 版本治理基线

1. **对齐漂移**：将 `VERSION` 与 `backend/Directory.Build.props` 的 `<InformationalVersion>` 统一为同一四段值；首次 Phase 0 提交由 pre-push 钩子自动 bump 后两者应同步推进。
2. **新增一致性检查（护栏 G6）**：在 `deploy/git-hooks/pre-push` 的版本 bump 前后校验 `VERSION == InformationalVersion`，不一致则阻断并提示修复；部署时校验 `VERSION` 与 `/etc/citus/citus.env` 中 `CITUS_APP_VERSION` 一致。
3. **版本—阶段映射记录**（写入本阶段签署单，不改动版本方案本身）：

| 阶段 | 起始版本标记 | 说明 |
|---|---|---|
| Phase 0 基线 | `0.00.00.EO`（EM 漂移待对齐） | 现网已部署 `0.00.00.EF` |
| Phase 1 起 | 每次 push 自动 bump | 沿用 `X.XX.XX.YY` base-36 进位，不引入语义化版本 |

4. **回滚锚点**：记录 `76070e4b` 为 Phase 0 前代码锚点，生产回滚使用旧 `/opt/citus/publish` 目录 + `pg_dump` 备份。

### 4.3 D0-3 Module Manifest v1 规范（核心交付）

#### 4.3.1 设计原则

- **兼容优先**：直接映射到现有 5 处机制，不新增平行开关表。
- **声明式**：模块用不可变清单描述自身，运行时由 P2 的 `Extension Engine` 读取；Phase 0 只定规范与基线清单。
- **先护栏后扩展**：清单中的 `postingContract` 与 `uninstallPolicy` 是强制字段，确保会计真相不被绕过。

#### 4.3.2 Manifest 字段规范（v1）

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
    { "section": "Tasks", "title": "Tasks", "href": "tasks", "moduleKey": "task" }
  ],
  "postingContract": "Tasks -> Engines.Posting (SourceType=TaskDirectCost)",
  "extensionPoints": [],
  "uninstallPolicy": "block_if_data_exists"
}
```

| 字段 | 约束 | 与现状映射 |
|---|---|---|
| `schemaVersion` | 固定 `1`；升级需显式 bump 并提供迁移 | 为 P2 演进预留 |
| `id` | `^[a-z][a-z0-9_]{0,63}$`，小写；**必须与 `company_module_flags.module_key`、`RequireModuleEnabled(...)`、`NavMenuItem.ModuleKey` 完全一致** | 现有 `task` 即符合 |
| `category` | `core \| engine \| business \| platform \| ai \| connector` | 对应白名单根类别 |
| `dependsOn` | 模块 id 列表，禁止循环依赖；安装/启用按拓扑序 | 新增 |
| `activation.mode` | `always_on`（核心会计/引擎，不进开关目录）/ `company_flag`（进 `CompanyModuleFlagCatalog`）/ `policy_table`（如库存的 `company_inventory_policies`） | 与现有注释完全兼容 |
| `activation.defaultEnabled` | `company_flag` 必须为 `false` | 灰度原则 |
| `schema.migrations` | 相对路径列表，指向 `deploy/migrations/YYYY-MM-DD-*.sql`；幂等、无 inline ALTER | 复用迁移框架 |
| `permissions` | 权限键列表，注册到 `permission_registry` | 复用现有权限体系 |
| `entities` | 实体名，对应 `platform_entities.entity_name` | 复用注册表 |
| `navContributions` | 导航项，合并进 `BusinessShellState.NavigationSections` | 复用 `BusinessNavMenu` 过滤 |
| `postingContract` | **必填**（`none` 仅允许纯查询/配置模块）；声明该模块产生凭证的 SourceType 与引擎入口 | 强制唯一过账入口 |
| `uninstallPolicy` | `block_if_data_exists`（默认）/ `cascade_metadata_only`；**任何含过账数据的模块不可卸载** | 历史诚实 |

#### 4.3.3 注册与生命周期语义（P2 实现契约，Phase 0 定规范）

1. **注册**：启动时扫描 `IModuleManifest` 实现 → 拓扑排序 → upsert `platform_modules(module_key, json)`；`json` 保留现有结构并追加 `manifest` 子节点，**不破坏 SysAdmin 读取**。
2. **幂等与版本**：相同 `module_key` 已存在时按 `version` 比较；禁止静默降级；仅允许新增字段，禁止删除已注册键。
3. **开关目录同步**：`CompanyModuleFlagCatalog.Options` 由 `activation.mode == company_flag` 的清单生成（Phase 0 阶段仍为手工维护的单一 `task`；P2 改为清单驱动），杜绝「API 门禁有键、目录无键、导航不显示」三类漂移。
4. **启用前置检查**：`dependsOn` 全部启用 + 迁移已应用 + 权限已注册。
5. **禁用前置检查（P2）**：无未过账单据、无未结算开项、无未关闭期间；禁用后历史凭证与报表**完全保留**。
6. **卸载前置检查**：`block_if_data_exists`；卸载只清元数据与导航，不删任何会计数据。

#### 4.3.4 28 个模块基线清单与激活模式

| 模块 ID | 名称 | 类别 | 激活模式 | 阶段 | 过账契约 |
|---|---|---|---|---|---|
| `core.company` | 公司/账簿/日历/货币 | core | always_on | 已有 | none |
| `core.platform` | 身份/权限/RLS/审计 | core | always_on | 已有 | none |
| `core.jobs` | 异步作业/导入/通知 | platform | always_on | P2 | none |
| `core.extension` | 自定义字段/Webhook | platform | always_on | P2 | none |
| `eng.posting` | 过账引擎 | engine | always_on | 已有 | Posting 本体 |
| `eng.fx` | 汇率与重估 | engine | always_on | 已有 | FX 重估凭证 |
| `eng.tax` | 销售税引擎 | engine | always_on | 已有 | 税额快照 |
| `eng.numbering` | 编号引擎 | engine | always_on | 已有 | none |
| `fin.gl` | 总账/科目/期间 | business | always_on | 已有 | Posting |
| `fin.ar` / `fin.ap` | 应收/应付开项 | business | always_on | 已有 | Posting |
| `fin.bank` | 银行对账 | business | always_on | 已有 | Posting |
| `fin.taxreturn` | 销售税申报 | business | always_on | 已有 | Posting |
| `fin.budget` | 预算与维度 | business | company_flag | P3 | none |
| `fin.consolidation` | 集团合并 | business | company_flag | P3 | 抵销凭证经 Posting |
| `fin.reports` | 报表中心/BI | business | always_on | 已有(+P3) | none |
| `fin.assets` | 固定资产 | business | company_flag | P4 | 折旧/处置经 Posting |
| `comm.sales` | 销售链 | business | always_on | 已有 | Posting |
| `comm.purchase` | 采购链 | business | always_on | 已有 | Posting |
| `comm.crm` | 线索商机 | business | company_flag | P4 | none（转 Quote 后经 Posting） |
| `ops.inventory` | 库存与成本 | business | **policy_table** | 已有(+P3) | Inventory Costing → Posting |
| `ops.manufacturing` | BOM/工单 | business | company_flag | P4（按 D2 收窄） | 发料/完工经 Posting |
| `ops.quality` | 质检 | business | company_flag | P5 | none |
| `ops.projects` | 项目 | business | company_flag | P4 | 项目成本/计费经 Posting |
| `ops.subscriptions` | 订阅/周期单据 | business | company_flag | P4 | 周期开票经 Posting |
| `svc.tasks` | 任务/工时 | business | **company_flag（现有 `task`）** | 已有 | 直接成本经 Posting |
| `svc.helpdesk` | 服务工单 | business | company_flag | P5 | none |
| `people.hr` | 员工/考勤/报销 | business | company_flag | P5（按 D3 收窄） | 报销经 Posting；薪资不在本轮 |
| `ai.unity` | UnitySearch / unityAI | ai | always_on（建议默认关） | 已有(+P4) | none（仅建议层） |

**白名单根扩展治理**：§4.2 主计划的 `fin.* / comm.* / ops.* / people.* / ai.*` 是**模块 id 命名空间**，不是新建项目根类别。物理代码仍落在权威文档 §3.5 / §28.5 已批准的 `Modules.<RootName>` / `Engines.<RootName>` 根下（例如预算落 `Modules.GL` 或经批准新增的 `Modules.Budget`，不得自造 `Modules.Finance` 之类新根）。**任何新增根名必须先在 §3.5 / §28.5 与 `NAMING_WHITELIST_REFACTOR_PLAN.md` 同批修订，否则按 §7 规则停止并回报 `No approved target path found.`**。

### 4.4 D0-4 白名单项目结构迁移评估（只评估，不执行）

| 分组 | 项目 | 风险 | 判断 |
|---|---|---|---|
| A 运行时宿主 | `Citus.Accounting.Api`、`Citus.SysAdmin.Api`、`Citus.ConsoleApp`、`Citus.Gateway` | **高**：DI 注册、端点映射、nginx/systemd 发布路径全部耦合 | 不迁移 |
| B 领域/应用/基础设施 | `Citus.Accounting.{Domain,Application,Infrastructure}`、`Citus.Platform.{Core,Infrastructure}` | **高**：命名空间与类型引用跨全仓，测试项目同步受影响 | 不迁移 |
| C UI | `Citus.Business.Blazor`、`Citus.SysAdmin.Blazor`、`Citus.Ui.Shared` | **高**：Razor 命名空间、CSS 构建链、视觉基线回归面大 | 不迁移 |
| D 已合规白名单根 | `Modules/*`、`Engines/*`、`Infrastructure/PostgreSQL`、`Connectors/FX`、`SharedKernel`、`Tests/*` | 低 | **作为 P1–P5 全部新代码的唯一落点** |
| E 过渡态 | `Modules/Inventory/Citus.Modules.Inventory.*` | 中 | 保持，结构批次统一收口 |

**采用策略：绞杀者 + 新代码强制白名单**
1. Phase 0 修订 `NAMING_WHITELIST_REFACTOR_PLAN.md` 顶部状态，明确「不执行批量迁移、新代码白名单强制、旧代码仅必要修改」。
2. 新增能力一律落在 D 组白名单根；若需新根，走 §4.3 的治理流程。
3. 完整迁移仅在 P5 之后、且自动化依赖图检查 + 全量回归基线齐备时作为独立批次重新评估；数据库标识符 `citus_*` 永不重命名。

### 4.5 D0-5 全量回归基线设计

**证据目录**：`backend/.tmp/phase0-baseline/<YYYY-MM-DD>/`（已 gitignore，不入库；签署单只记录摘要与结论）。

| 层 | 检查内容 | 执行方式 | 通过标准 |
|---|---|---|---|
| **L0 编译** | 全解决方案 Release 构建 | `dotnet build backend/Citus.Accounting.sln -c Release -p:SkipCssBuild=true` | Exit 0，错误 0；记录警告数与既有可空警告清单（`build.log`） |
| **L1 单元测试** | 全部纯内存测试项目 | `dotnet test <project> -c Release --logger "trx;LogFileName=<name>.trx"` | 全绿；记录每项目用例数/通过数/跳过数 |
| **L2 数据库集成** | Tests.GL / AR / AP / Company / CompanyAccess / Inventory / Reports / Infrastructure 等 | 在**独立测试库克隆**上设置 `CITUS_ACCOUNTING_DB`，执行 `pwsh tools/sync-test-db.ps1` 后逐项目 `dotnet test` | 全绿；记录 `schema_migrations` 已应用清单与待应用数（应为 0）；**禁止指向生产库** |
| **L3 会计不变式断言** | 只读 SQL 断言集（见下） | 对测试库克隆执行 `sql-assertions.sql` | 全部返回 0 异常行 |
| **L4 UI/性能复核** | 登录 FCP、CoA、JE、PayBills、输入往返 | 沿用 `AUDIT_UI_UX_PERF_BASELINE.md` 的 Playwright 轮询法（非固定 sleep） | 与已记录基准偏差在 ±60ms 噪声内；截图存 `perf.json` 与快照目录 |
| **L5 部署健康（只读）** | 192.168.2.97 四服务状态与健康端点 | SSH 只读查询 `systemctl is-active` + `curl` 4 个 health URL + `CITUS_APP_VERSION` | 4 服务 active，4 端点 200；记录 `health.json`；不做任何部署 |

**L3 会计不变式断言清单（只读）**：
```sql
-- A1 借贷平衡：任何 journal_entries 的借贷合计必须相等
select count(*) from journal_entries je
join (select journal_entry_id, sum(debit) d, sum(credit) c
      from journal_entry_lines group by journal_entry_id) l
  on l.journal_entry_id = je.id
where l.d <> l.c;                                    -- 期望 0

-- A2 孤儿过账行：ledger_entries 必须能关联到已存在分录行
select count(*) from ledger_entries le
left join journal_entry_lines jl on jl.id = le.journal_entry_line_id
where jl.id is null;                                 -- 期望 0

-- A3 多币种凭证快照完备：原币≠本位币的已过账行须有 FX 快照来源
-- （按实际表字段在 P0.5 定稿具体 SQL，期望 0 异常行）

-- A4 开项与核销一致：ar_open_items / ap_open_items 的未核销额非负
select count(*) from ar_open_items where amount_remaining < 0;  -- 期望 0
select count(*) from ap_open_items where amount_remaining < 0;  -- 期望 0

-- A5 已用科目本位币锁定：存在过账行的科目本位币与快照一致性
-- （按实际 accounts / company_fx_rate_snapshots 字段在 P0.5 定稿）
```
> A3 / A5 的具体列名在 P0.5 由实际表结构确认后定稿，不臆造字段；若发现既有异常，仅记录为「基线已存在」，**Phase 0 不修复、不隐藏**。

### 4.6 D0-6 架构护栏与机检规则

| 编号 | 护栏 | 检查方式 | 基线 / 动作 |
|---|---|---|---|
| **G1** | 依赖方向：`Engines` 不引用 `Modules`，`Modules` 不引用 UI 项目 | 解析 `*.csproj` `ProjectReference` 的只读脚本 | 违规即阻断 |
| **G2** | 唯一过账入口：业务模块不得直接 `INSERT INTO journal_entries` / `ledger_entries` | grep 白名单扫描 `*Repository.cs` / `*Store.cs` / `*Service.cs` | 新增违规阻断；既有引用逐条登记基线 |
| **G3** | Schema 演进归属迁移文件 | 现有 `pre-push` 钩子 `ALTER_TABLE_BASELINE=168` | 保持 168，不新增 inline ALTER |
| **G4** | 迁移文件规范 | 文件名 `YYYY-MM-DD-*.sql`；幂等（`IF NOT EXISTS`/`WHERE`）；先 `pg_dump` 再应用 | 不符合则拒收 |
| **G5** | 命名白名单 | 新项目/根须位于 §3.5/§28.5 批准根；新增根须同批修订权威文档 | 否则回报 `No approved target path found.` |
| **G6** | 版本一致性 | `VERSION` == `Directory.Build.props:InformationalVersion` == 部署 `CITUS_APP_VERSION` | 不一致阻断（修复当前 EO vs EM 漂移） |
| **G7**（建议） | 模块契约完备 | P2 实现 Manifest 加载器后：每个含金额的模块必须声明 `postingContract` | 缺失阻断 |

---

## 5. 验收标准（Phase 0 DoD）

全部满足方可签署进入 Phase 1：

- [ ] 主计划 §8 已记录 D1–D6 最稳妥决议；本文档 §1 与之完全一致。
- [ ] 权威文档 §21.1 与实际 8 组导航一致；§3.5/§28.5 与 `NAMING_WHITELIST_REFACTOR_PLAN.md` 状态已同步。
- [ ] `VERSION` 与 `InformationalVersion` 一致（并记录实际值）。
- [ ] Module Manifest v1 规范与 28 个模块基线清单已定稿；与 `CompanyModuleFlagCatalog` / `company_module_flags` / `RequireModuleEnabled` 兼容点逐条核对通过。
- [ ] 《白名单结构迁移评估》已归档，明确 Phase 0 不执行迁移。
- [ ] L0–L5 基线证据齐全，L0/L1/L2/L3 全绿，L4 在噪声内，L5 只读 4/4 健康。
- [ ] G1–G6 护栏检查脚本可执行，当前基线违规数为 0 或已登记例外清单。
- [ ] 回滚锚点 `76070e4b` 与生产 `pg_dump` 备份路径已记录。
- [ ] **未发生任何生产代码/数据库/配置变更（除授权的版本与文档对齐）**。

---

## 6. 实施任务分解（获批后执行）

| 任务 | 内容 | 依赖 | 验证 |
|---|---|---|---|
| **P0.1** | 文档治理：修订权威文档 §21.1 / §3.5 / §28.5、`NAMING_WHITELIST_REFACTOR_PLAN.md`、主计划 §8 | — | 文档 diff 评审通过；与实际导航逐项一致 |
| **P0.2** | 版本对齐：统一 `VERSION` 与 `InformationalVersion`；pre-push 增加 G6 一致性检查 | P0.1 | 本地模拟 bump 后两者一致；`CITUS_SKIP_VERSION_HOOK=1` 不绕过人工校验 |
| **P0.3** | Manifest v1 规范与 28 模块基线清单定稿（独立规范文档或并入本文档 §4.3） | P0.1 | 与 `CompanyModuleFlagCatalog.cs`、`PostgreSqlCompanyModuleFlagStore.cs`、`RequireModuleEnabledExtensions.cs` 逐项核对 |
| **P0.4** | 白名单结构迁移评估归档 + 护栏脚本 G1/G2（只读检查脚本，放入 `tools/`） | P0.1 | 脚本输出违规数为 0 或例外清单；不改动业务代码 |
| **P0.5** | 全量回归基线 L0–L4：本地编译/单测 + 独立测试库克隆集成测试 + L3 断言定稿 + Playwright 性能复核 | P0.2 | 证据落 `backend/.tmp/phase0-baseline/<date>/`；L3 A3/A5 列名定稿 |
| **P0.6** | 生产只读健康 L5 + 签署单 `P0-SIGN-OFF` | P0.5 | 4/4 健康，版本记录，回滚锚点确认 |

> 顺序原则：**先文档与版本，再规范与护栏，最后基线采集**；任何一步出现既有异常，只记录不修复，留待对应阶段处理。

---

## 7. 风险、依赖与回滚预案

| 风险 | 等级 | 对策 |
|---|---|---|
| 基线采集需要 DB 但本地无 psql | 中 | 使用独立测试库克隆 + 受控 SSH 执行；严禁指向生产库；测试库与生产数据隔离 |
| 版本自动 bump 钩子导致多次提交/amend | 中 | Phase 0 文档改动集中一次提交；模拟检查用 `CITUS_SKIP_VERSION_HOOK=1`；提交后再核对 VERSION 一致性 |
| 权威文档修订被误读为「允许新模块名」 | 中 | §4.3 明确规定模块 id 命名空间 ≠ 项目根白名单；新增根须同批修订 |
| 历史基线本身存在会计异常 | 高 | 只读断言如实记录，不隐藏、不在 Phase 0 修复；若发现 Critical 异常则暂停 Phase 1 并单独上报 |
| 白名单迁移评估与旧计划冲突 | 低 | 在 `NAMING_WHITELIST_REFACTOR_PLAN.md` 顶部写明状态变更与理由 |
| 生产误部署 | 高 | Phase 0 明确只读；任何部署须另行批准并先 `pg_dump` |

**回滚**：Phase 0 仅文档与版本文件变更（无代码/DB/部署），回滚 = `git checkout 76070e4b -- <改动文件>`；生产无需回滚，保留 `0.00.00.EF` 运行态。

---

## 8. Phase 1 入口条件

Phase 0 签署通过后，Phase 1（录入效率与性能）方可启动，且必须遵守：

1. 范围限定在 UI 骨架收敛、快捷键/分录模板/批量粘贴、服务端分页与渲染优化；**不触碰 Posting / FX / Tax / Inventory 引擎与数据库结构**。
2. 每个 UI 改动对比 `visual-baseline` 与 P0 性能基线；L0–L5 回归零退化。
3. 新代码只允许落在 §4.4 D 组白名单根。
4. 遵循 D5：不引入 WASM/React 重写。

---

## 附录：关键文件与命令索引

| 类别 | 位置 |
|---|---|
| 主计划 | `TRALANZ_ERP_FUNCTIONAL_PLAN.md`（§6 Phase 0、§8 决策） |
| 权威文档 | `TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md`（§3.5、§21.1、§28.5、§29） |
| 命名计划 | `NAMING_WHITELIST_REFACTOR_PLAN.md` |
| 导航与开关 | `backend/src/Citus.Business.Blazor/State/BusinessShellState.cs`、`Components/Layout/BusinessNavMenu.razor`、`backend/src/Modules/Company/FeatureManagement/CompanyModuleFlagCatalog.cs`、`backend/src/Citus.Accounting.Api/Authorization/RequireModuleEnabledExtensions.cs` |
| 模块元数据 | `backend/src/Citus.Platform.Core/BuiltIn/CitusPlatformKernel.cs`、`backend/src/Infrastructure/PostgreSQL/Company/PostgreSqlCompanyModuleFlagStore.cs`、`deploy/migrations/2026-05-12-platform-runtime-support.sql`、`2026-05-19-task-module-and-permission-catalog.sql` |
| 版本与钩子 | `VERSION`、`backend/Directory.Build.props`、`deploy/git-hooks/pre-push`、`deploy/git-hooks/bump-version.sh` |
| 测试与性能基线 | `README.md`（测试库同步说明）、`tools/sync-test-db.ps1`、`AUDIT_UI_UX_PERF_BASELINE.md`、`AUDIT_UI_UX_REPORT.md` |
| 证据目录 | `backend/.tmp/phase0-baseline/<YYYY-MM-DD>/`（gitignored） |

**核心命令（P0.5 执行）**：
```bash
dotnet build backend/Citus.Accounting.sln -c Release -p:SkipCssBuild=true
dotnet test  <each-test-project> -c Release --logger "trx;LogFileName=<name>.trx"
pwsh tools/sync-test-db.ps1          # 仅对独立测试库克隆
```

---

*文档结束。待确认后按 §6 顺序实施 Phase 0，完成后提交 `P0-SIGN-OFF` 再进入 Phase 1。*

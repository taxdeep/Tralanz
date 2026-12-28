# Tralanz ERP — 白名单项目结构迁移评估（Phase 0 / P0.4）

| 项目 | 内容 |
|---|---|
| 文档编号 | TRALANZ-P0-WHITELIST-ASSESS-2026-12-27 |
| 结论 | **Phase 0 不执行批量迁移**；采用「新代码强制白名单 + 旧代码仅必要修改 + P5 后独立结构批次再评估」的绞杀者策略 |
| 上位文档 | `TRALANZ_PHASE0_DESIGN.md` §4.4；权威文档 §3.5 / §28.5；`NAMING_WHITELIST_REFACTOR_PLAN.md` |

---

## 1. 现状清单（HEAD `76070e4b`）

### 1.1 已符合白名单的根（现网可用）

`SharedKernel`、`Modules/{GL,AR,AP,Company,CompanyAccess,Reports,Inventory,UnitySearch,...}`、`Engines/{Posting,FX,Numbering}`、`Infrastructure/PostgreSQL`、`Connectors/FX`、`Tests/{GL,AR,AP,Company,CompanyAccess,Reports,Inventory,Identity,Infrastructure,SharedKernel,Shared}`。

### 1.2 未迁移的历史项目（12 个）

`Citus.Accounting.{Api,Application,Domain,Infrastructure}`、`Citus.Business.Blazor`、`Citus.SysAdmin.{Api,Blazor}`、`Citus.Ui.Shared`、`Citus.Platform.{Core,Infrastructure}`、`Citus.ConsoleApp`、`Citus.Gateway`。

### 1.3 过渡态

`Modules/Inventory/Citus.Modules.Inventory.Application.Contracts` / `Domain.Shared`（位于白名单根下但带 `Citus.` 前缀）；`backend/Citus.Accounting.sln` 存在重复解决方案文件夹名（Reports / GL / Company / Tests 等）。

---

## 2. 风险分级与判断

| 分组 | 项目 | 风险 | 主要耦合点 | 判断 |
|---|---|---|---|---|
| A 运行时宿主 | `Citus.Accounting.Api`、`Citus.SysAdmin.Api`、`Citus.ConsoleApp`、`Citus.Gateway` | **高** | DI 注册、端点映射、nginx/systemd 发布路径、`core.hooksPath`/`deploy.sh` 路径 | 不迁移 |
| B 领域/应用/基础设施 | `Citus.Accounting.{Domain,Application,Infrastructure}`、`Citus.Platform.{Core,Infrastructure}` | **高** | 命名空间与类型引用跨全仓，20+ 测试项目同步受影响 | 不迁移 |
| C UI | `Citus.Business.Blazor`、`Citus.SysAdmin.Blazor`、`Citus.Ui.Shared` | **高** | Razor 命名空间、CSS 构建链、`visual-baseline` 视觉回归面 | 不迁移 |
| D 已合规白名单根 | `Modules/*`、`Engines/*`、`Infrastructure/PostgreSQL`、`Connectors/FX`、`SharedKernel`、`Tests/*` | 低 | — | **P1–P5 全部新代码的唯一落点** |
| E 过渡态 | `Modules/Inventory/Citus.Modules.Inventory.*` | 中 | 命名前缀与 §28.5 语法不一致 | 保持，结构批次统一收口 |

**核心理由**：12 个历史项目承载全部运行时与 UI，批量迁移的回归风险极高，而对 ERPNext 功能矩阵覆盖的业务增益为零；Phase 1–5 的目标是提高录入效率与补齐业务域，不应同时承担一次全仓命名空间重写。

---

## 3. 采用策略与执行边界

1. **Phase 0 只评估不执行**：`NAMING_WHITELIST_REFACTOR_PLAN.md` 顶部状态已补充本决议；§3–§6 保留为目标映射参考，不是 Phase 0 的执行顺序。
2. **新代码强制白名单**：所有新增能力落在 D 组；若需新根，必须先在权威文档 §3.5 / §28.5 与 `NAMING_WHITELIST_REFACTOR_PLAN.md` 同批修订，否则按 §28.4 停止并回报 `No approved target path found.`
3. **旧代码仅必要修改**：Phase 1–5 允许在旧项目中做性能/录入效率的最小改动，避免顺带重构命名空间。
4. **模块 id 命名空间 ≠ 物理项目根**：`fin.* / comm.* / ops.* / people.* / ai.*` 仅为 `Module Manifest v1` 的逻辑 id，不新建 `Modules.Finance` 等物理根（详见 `TRALANZ_MODULE_MANIFEST_V1.md` §4）。
5. **未来批次解锁条件**：P5 之后，且自动化依赖图检查（G1）+ 全量回归基线（L0–L5）+ 会计不变式断言（L3）齐备时，作为独立批次重新评估；数据库标识符 `citus_*` **永不重命名**。

---

## 4. 归档状态

- [x] 现状清单、风险分级、分批策略、明确「Phase 0 不执行」已归档。
- [x] 权威文档 §3.5 / §28.5 与 `NAMING_WHITELIST_REFACTOR_PLAN.md` 状态已同步。
- [x] 机检护栏 G1–G6 已实现于 `tools/check-architecture-guardrails.sh` + `tools/check-version-consistency.sh`，当前新增违规数 = 0：
  - G1 依赖方向违规 0（允许 `Modules/*/*.Blazor.csproj → Citus.Ui.Shared` 原子层例外）。
  - G2 直接写账本 13 处 / 4 文件，全部登记为既有基线；其中 `PostgreSqlExpenseStore.cs` 的 2 处 `INSERT INTO journal_entries/ledger_entries` 属**遗留绕过候选**，留待后续阶段专项核查，Phase 0 不修复。
  - **G3 既有漂移**：`deploy/git-hooks/pre-push` 阈值仍为 `168`（Phase 0 不改），HEAD `76070e4b` 实测 `171`（净 +3，自 `5f37d580` 设定基线后新增：ProvisioningRepository +6、SysAdminAuthRepository +2、UnitySearchProjectionStore -5）。已登记为例外；**下一次 push 会被 pre-push 阻断**，需在进入 Phase 1 推送前把这些 inline ALTER 移入 `deploy/migrations/` 或经评审正式调整基线。
  - G4 迁移文件名 82/82 合规；G5 51 个 csproj 中 39 个在批准根、12 个历史根、未知根 0；G6 版本一致 `0.00.00.EO`。

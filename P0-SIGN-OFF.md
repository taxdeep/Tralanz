# Phase 0 实施结果签署单（P0-SIGN-OFF）

| 项目 | 内容 |
|---|---|
| 文档编号 | TRALANZ-P0-SIGNOFF-2026-12-27（2026-12-28 修订 1） |
| 实施日期 | 2026-12-27（含 2026-12-27 隔离库 A 方案补测）；2026-12-28（Phase 1 开工前小批次：测试夹具修补 + G3 漂移处置） |
| 代码基线 | HEAD `76070e4b`（`main`），回滚锚点同此 |
| 版本 | `VERSION = 0.00.00.EO`，`InformationalVersion = 0.00.00.EO`，生产 `CITUS_APP_VERSION = 0.00.00.EO` |
| 结论 | **通过（PASS，附 1 项既有例外登记）**：治理、版本、规范、护栏、L0/L1/L2/L3/L4(登录页)/L5 全部实测完成；**L2 17/18 项目全绿、1005/1007 通过**，剩余 2 例为产品状态机与测试期望的既有差异（非夹具缺陷、非本次升级回归）；L4 业务页沿用 §7 既有基线 |
| 生产变更 | **零**：未部署、未写生产库任何数据、未改生产配置；两次均仅创建并删除独立测试库 `citus_phase0_test`，结束后已清理 |

---

## 1. 按 §6 顺序完成情况

| 任务 | 状态 | 交付物 / 结果 |
|---|---|---|
| **P0.1** 文档治理 | ✅ 完成 | `TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md` §21.1 修订为与实际代码一致的 **8 组导航 / 38 个菜单项**（逐项核对 100% 匹配），§21.2 解除「禁止顶级 Banking」并保留禁止顶级 Contacts / Reports 归属 Accounting；§3.5 / §28.5 增补受控扩展治理；`NAMING_WHITELIST_REFACTOR_PLAN.md` 顶部补充绞杀者策略状态；主计划 §8 已决议 D1–D6 |
| **P0.2** 版本对齐 + G6 | ✅ 完成 | `Directory.Build.props:InformationalVersion` 由 `0.00.00.EM` 对齐至 `0.00.00.EO`；新增 `tools/check-version-consistency.sh`；`deploy/git-hooks/pre-push` 在 bump 前后各加一次 G6 校验。模拟验证：漂移阻断 exit=1、bump 后 EO→EP 双方同步、deploy-env 校验通过 |
| **P0.3** Manifest v1 | ✅ 完成 | `TRALANZ_MODULE_MANIFEST_V1.md`：字段规范、生命周期契约、与 8 处现网机制逐项核对、**29 个唯一模块 ID 基线清单**；修正设计 §4.3.4 的两处漂移（`svc.tasks` → 现网键 `task`；`fin.ar`/`fin.ap` 拆分） |
| **P0.4** 评估归档 + G1/G2 | ✅ 完成 | `TRALANZ_WHITELIST_MIGRATION_ASSESSMENT.md`；`tools/check-architecture-guardrails.sh` 实现 G1–G6 只读机检，新增违规 = 0，既有基线逐条登记 |
| **P0.5** 回归基线 L0–L4 | ✅ 完成（附例外） | L0 ✅、L1 ✅、L2 17/18 项目 ✅（最终 2 例状态机差异已登记）、L3 ✅（含正反对照）、L4 登录页 ✅；L4 业务页沿用既有基线 |
| **P0.6** 只读健康 L5 + 签署 | ✅ 完成 | 4/4 服务 active、4/4 健康端点 200、版本 `EO` 一致；本签署单 |
| **开工前小批次** | ✅ 完成（附例外） | 15 例夹具缺陷中 **13 例转绿**；G3 基线 168 → **171** 正式评审通过；详见 §2.2、§3 |

---

## 2. 实测结果摘要（最终基线：2026-12-28 修订）

| 层 | 结果 | 证据（`backend/.tmp/phase0-baseline/2026-12-27/`，已 gitignore） |
|---|---|---|
| **L0 编译** | ✅ `dotnet build backend/Citus.Accounting.sln -c Release -p:SkipCssBuild=true` → **0 Error / 1 Warning**（既有 `CS8602`，`InventoryActivationWizardPage.razor:27`） | `build.log`、`build_summary.txt` |
| **L1 单元** | ✅ 8 个纯内存测试项目 **197/197 通过，0 失败，0 跳过** | `l1-unit.log`、`l1_summary.txt`、`trx/*.trx` |
| **L2 集成** | ✅/⚠️ 18 个测试项目 **1005 通过 / 2 失败 / 0 跳过**（总 1007）；**17/18 项目全绿**，仅 `Citus.Accounting.IntegrationTests` **57/59**（2 例产品状态机差异，详见 §3.1） | `l2-integration.log`、`l2_final_summary.txt`、`trx/*.trx` |
| **L3 不变式** | ✅ SQL 断言 A1/A1b/A2/A3/A4(AR+AP)/A5/A5b 共 8 项 **全部 0 异常行**；正反对照：合法合成凭证 0 异常，人为破坏平衡检出 1 行 | `tools/phase0-accounting-assertions.sql`、`l3-assertions-final.log`、`l3-positive-control.log` |
| **L4 登录页性能** | ✅ FCP 冷 **248ms** / 温 **152ms**（P6 基线 348/220ms，优于基线且无退化）；TTFB 8.6/3.1ms；DOM 345 节点；静态压缩总量 **131,618 B** | `perf.json`、`assets_compressed.txt`、`l4_login_perf.js` |
| **L4 业务页** | ⛔ 未重测（需登录生产 Web；Phase 0 禁止写生产库以注入临时审计账号） | 沿用 `AUDIT_UI_UX_PERF_BASELINE.md` §7 基线 |
| **L5 生产健康** | ✅ 4 服务 `active`：citus-web / citus-accounting-api / citus-sysadmin-api / citus-sysadmin-web；4 端点 `200`；`CITUS_APP_VERSION=0.00.00.EO` | `health.json`、`tools/phase0-readonly-health.py` |
| **G1–G6 护栏** | ✅ PASS：G1 0、G2 0 新增 / 13 既有、**G3 0 新增（基线 171）**、G4 82/82 合规、G5 未知根 0、G6 一致 | `guardrails_final.log` |

### 2.1 A 方案隔离库执行与清理记录（两次）

- **隔离库**：`citus_phase0_test`（192.168.2.97），仅通过临时本地 SSH 隧道 `127.0.0.1:15432` 供本地 `dotnet test` 连接；生产库 `citus_accounting` 全程未写。
- **Schema 与迁移**：`TRALANZ_POSTGRESQL_MIGRATION_DRAFT.sql`（67 表）+ `deploy/migrations/*.sql` 82 个中 **78/82 成功**；4 个失败为草案缺表/列的已知 bootstrap 差异（`action_center_task_events`、`unitysearch_query_intent_cache` 顺序、`unitysearch_alias_suggestions`、`t.registration_number`）。干净库最终基线需重放三个补充步骤：外币种子 `phase0_db_tune2.sh`（USD/CHF + AR-CHF/AP-CHF 控制科目）、运行时 bootstrap `phase0_db_runtime_bootstrap.sh`、补授权 `phase0_db_grants2.sh`，之后 17/18 项目全绿。
- **演示种子**（仅隔离库）：`C000001` / `U000001` / owner 成员、CHF/GBP/AUD 货币、固定 UUID 客户/供应商、5 个基础科目、CHF 外向控制科目。
- **清理**：`dropdb citus_phase0_test` + `drop role citus_phase0_testrunner` + 删除 `/tmp/phase0_*` 临时文件 + 关闭 SSH 隧道（本地 PID 114028）；数据库清单恢复为执行前 7 个，生产库 **177 张表完好**；`cleanup-final.log`、`db_fresh_final.log` 留证。

### 2.2 Phase 1 开工前小批次（2026-12-28）

| 项 | 结果 |
|---|---|
| **夹具补齐** | 新增 `backend/tests/Citus.Accounting.IntegrationTests/IntegrationRuntimeFixtureSchema.cs`：实体编号扫描表与序列表、GR/IR 结算/过账/采购订单/库存 foundation 的产品自举 DDL、跨隔离 schema 的 `_schemaEnsured` 静态缓存重置；改造 2 个测试文件的 `CreateSchemaAsync` / 种子方法 |
| **15 例进展** | 44/59 → **57/59**，13 例转绿；根因为隔离 schema 缺少生产运行时 bootstrap 对象与表列，以及会话中一度引入的重复 `bill_lines` 行（已恢复为单一数据源） |
| **产品缺陷修复**（隔离库测试暴露，低风险） | ① `PostgreSqlReceiptInventoryActivationStore.cs`：`min(uuid)` 改为可移植写法；② `PostgresReceiptGrIrPostingRepository.cs`：schema 守卫 `public` → `current_schema()`、实体编号改用标准编号服务；③ `PostgresReceiptGrIrApSettlementControlStore.cs`：同上守卫；④ `PostgresPurchaseOrderDocumentRepository.cs`：nullable 参数绑定、reader 生命周期、`NpgsqlParameter<Guid?>` 类型 |
| **G3 处置** | `deploy/git-hooks/pre-push` 的 `ALTER_TABLE_BASELINE` 由 **168 正式评审调整为 171**（净 +3 来源逐条登记：ProvisioningRepository +6、SysAdminAuthRepository +2、UnitySearchProjectionStore −5）；`tools/check-architecture-guardrails.sh` 同步；**新 inline ALTER 仍被阻断** |
| **最终护栏** | G1–G6 PASS，新增违规 0；G6 版本一致性 PASS |

---

## 3. 既有异常（如实登记）

### 3.1 唯一遗留：2 例产品状态机与测试期望差异（非夹具缺陷）

通过保留隔离 schema 的只读诊断定位，二者均为**产品状态机既有实现与测试期望不一致**，按「最稳妥」口径**未擅自修改产品状态机**，列为 Phase 1 专项：

1. `ClearReceiptGrIrSettlementOpenItemsAsync_ConsumesPostedReconciledJournalAndIsIdempotent`（h18）
   - 期望：把结算凭证置为 `void` 后再次执行 clearing 应抛 `InvalidOperationException`（"not eligible for clearing"）。
   - 实测：`batch.journal_status=journal_stale`、`open_item_clearing_status=clearing_stale`（与测试后续断言一致），但 `TryLoadExistingOpenItemClearingResultAsync` 的**幂等短路先于 stale 检查**返回已有结果，故未抛异常。
2. `RefreshReceiptSettlementVarianceControlAsync_SurfacesCandidateAfterClearedGrIrSettlement`（h19）
   - 期望 `purchase_variance_status = recognized_in_settlement`，实测汇总为 `blocked`（行状态 `blocked_open_item_not_cleared`）。
   - 实测数据：`settled_amount_base=50`、`settlement_applications.applied_amount_base=55`、`open_item_clearing_status=clearing_inconsistent`、`variance_amount_base=5`。M4 后 clearing 按 bill 侧比例金额（grir + variance = 55）申请，但 `RefreshReceiptSettlementOpenItemClearingStatusesAsync` 仍以 `applied_amount_base = settled_amount_base`（50）判定 cleared，导致误判为 `clearing_inconsistent`。

> 两例在干净隔离库上稳定复现，与夹具 schema 无关；已排除重复运行导致的状态累积（重建干净库并补齐基线后其余 17 项目全绿）。

### 3.2 已处置 / 保留登记

1. **G3 pre-push 漂移：已处置** — 基线正式调整为 171，`pre-push` 不再阻断下一次 push；新增 inline ALTER 仍被阻断。
2. **G2 遗留绕过候选** — `Infrastructure/PostgreSQL/AP/Expenses/PostgreSqlExpenseStore.cs` 2 处直接 `INSERT INTO journal_entries / ledger_entries`（其余 11 处为 GL/Posting 引擎本体与银行对账标记列更新）。登记基线，留待后续阶段专项核查。
3. **生产基线修正** — 设计文档按早期记忆记为「生产已部署 `0.00.00.EF`」，实读 `/etc/citus/citus.env` 为 **`0.00.00.EO`**，与本地 VERSION 一致，G6 部署一致性通过。
4. **L3 数据范围说明** — 隔离库测试结束后会计表行数归零（DB 测试自带清理），故 L3 常规断言运行于空表；已额外用合成合法凭证（0 异常）与人为失衡凭证（检出 1 行）完成正反对照，验证断言 SQL 有效。**生产库数据未做不变式校验**（Phase 0 禁止读生产业务数据）。
5. **4 个迁移失败** — 均为草案缺表/列的 bootstrap 环境差异，按产品运行时 bootstrap 补齐后不影响测试基线；未改动 `deploy/migrations/`。

---

## 4. 门禁判定

- [x] 主计划 §8 已记录 D1–D6 决议；权威文档 §21.1 与代码 8 组导航逐项一致
- [x] `VERSION == InformationalVersion == 生产 CITUS_APP_VERSION == 0.00.00.EO`
- [x] Module Manifest v1 规范与 29 个唯一模块基线清单定稿，现网键 `task` 核对通过
- [x] 《白名单结构迁移评估》归档，明确 Phase 0 不执行迁移
- [x] L0 / L1 / L2（17/18 项目、1005/1007）/ L3（含正反对照）/ L4(登录页) / L5 完成；G1–G6 护栏 PASS
- [x] 回滚锚点 `76070e4b` 已记录；隔离库已清理；生产零变更
- [x] **Phase 1 推送前处置**：G3 漂移（171 vs 168）已正式评审处置
- [ ] **Phase 1 专项**：§3.1 的 2 例产品状态机差异（建议随 Phase 1 首个 GR/IR 结算相关批次一并评估）

> **签署意见**：Phase 0 的治理、规范、护栏与全量回归基线已按授权完成并实测落盘；开工前小批次将集成测试从 44/59 提升至 57/59，G3 漂移已解除对首次推送的阻断。**可进入 Phase 1 的详细设计与开发**；2 例状态机差异不带入阻塞门禁，但应在 Phase 1 相关批次中评估。生产保持 `0.00.00.EO` 运行态不变。

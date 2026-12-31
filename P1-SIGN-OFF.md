# Phase 1 实施结果签署单（P1-SIGN-OFF）

| 项目 | 内容 |
|---|---|
| 文档编号 | TRALANZ-P1-SIGNOFF-2026-12-29 |
| 实施周期 | 2026-12-28 ~ 2026-12-29（P1.0–P1.6，含 D7 迁移与两次获批生产部署） |
| 代码基线 | HEAD `be7bbedf`（`main`，含 `b859f734` P1.6 与 `be7bbedf` 测试夹具修补） |
| 版本 | `VERSION = 0.00.00.EQ`，`InformationalVersion = 0.00.00.EQ`，生产 `CITUS_APP_VERSION = 0.00.00.EQ` |
| 结论 | **有条件通过（PASS WITH EXCEPTIONS）**：P1.0–P1.6 功能、测试防线、护栏、D7 迁移与获批部署全部落地；**CoA/JE 首载 <600ms 目标未达**（A/B 证明无回归，根因为隔离 VM 的 Blazor Server 水合）；登录态视觉复核、生产量级 `EXPLAIN` 复测与 P1.1 后全量 L2 列为 Phase 2 首批前收口项（详见 §4） |
| 生产变更 | **两次获批部署**：`0.00.00.EO → EP`（2026-12-28）、`EP → EQ`（2026-12-29）；备份、`pg_dump` 与 release 目录均已留档；无未批准变更；隔离库/目录/端口已全部清理 |

---

## 1. 按 §10 顺序完成情况

| 任务 | 状态 | 交付物 / 结果 |
|---|---|---|
| **P1.0** | ✅ 完成 | `fb44a8ae`：h18（幂等短路仅在 `Cleared && Posted`）、h19（clearing 状态与分配共用 bill 侧比例金额 SQL 常量）；同提交含隔离 schema 夹具 bootstrap、PO/收货 3 个低风险缺陷修复、新增负差异/部分核销/数量缺失 3 例测试。隔离库 L2 18 工程 **1010/1010**（目标 1007，新增 3 例后全绿），IntegrationTests 62/62；L3 8 条断言 0 异常 |
| **P1.1** | ✅ 完成 | `3b395987`：`backend/src/Tests/UI/Tests.UI.csproj`（bUnit 2.15.2 + xUnit，已入 sln，G5 projects=52）；`tools/ui-perf/`（`login/coa/je/paybills/hotkeys` + `run.js` + `thresholds.json`）与 `tools/ui-visual/capture.js` 入库；修复既有产品缺陷 `CitusDataGrid` 选中绑定（`Value/ValueChanged` + `SelectedItemsChanged`）使发票批量多选可用；login 页视觉 diff 0% 实测 |
| **P1.2** | ✅ 完成 | `b3ac54f7`：`ReceivePaymentPage`、`ExpenseFromPurchaseOrderPage` 全页迁 `tz-doc` 骨架；`JournalEntryReviewPage` 只迁审核动作条/字段区（lines 保持只读表格）；panel 不迁理由清单见设计 §5.1；新增 `DocumentSkeletonSmokeTests`（3 例） |
| **P1.3** | ✅ 完成 | `959da246` + `4d68ddfe`：D7 `journal_entry_templates` 表 + API/存储/客户端/UI；全局快捷键层 `citus-hotkeys.js`（`Ctrl+S` 草稿、`Ctrl+Enter` 过账、`Alt+N` 加行、`F2` 聚焦、`Esc` 关闭）；JE 行网格 Enter/删除回焦；分录模板、重复上次手工 JE、TSV 粘贴（问题行保留并高亮，不自动补平）；隔离库端到端 14 项断言全过 |
| **P1.4** | ✅ 完成 | `fcd91a4e`：`CsvText`（RFC 4180）、`ListCsvExport` 三套投影、`CitusBulkBar`、`CitusDataGrid` 多选复选框列；Invoices / Bills / JE 三列表只读导出选中 CSV + 清除，刷新/切筛选清空选择；不做批量状态变更 |
| **P1.5** | ✅ 完成 | `e6ad513d`：6 个存储 `ListPageAsync`（SQL `LIMIT/OFFSET` + `COUNT`、白名单排序、参数化转义 `ILIKE`）；6 个端点可选 `page/pageSize/q/sort` + `X-Total-Count`，不传 `page` 保持旧全量路径；`CitusPager`；CoA / Invoices / Bills / JE / Customers / Vendors 接入服务端分页与搜索；CoA 种子门禁改 `X-Total-Count == 0`、父科目改 `AccountPicker` |
| **P1.6** | ✅ 完成 | `b859f734` + `be7bbedf`：`BusinessShellState` 新增 `ShellChangeKind` 分类事件并保留 `OnChanged` 兜底；`CompanyDictionaryCache`（scoped、公司+版本键、并发共享、失败不缓存、写后失效）；JE 新建/发票/账单/`AccountPicker` 并行取数与缓存；JE/发票/账单行稳定 `@key`；`tools/ui-perf` 增补 `interactiveMs` / `domInteractiveMs`；隔离环境 EQ vs P1.6 A/B 实测（§8.2） |
| **P1.7** | ✅ 完成 | 本签署单 |

**提交范围**：`76070e4b`（Phase 0 基）→ `be7bbedf` 共 16 个提交；版本演进 `EO → EP`（`941aacea`）→ `EQ`（`e6ad513d`）；本地 `main` 领先 `origin/main` 57 个提交（未 push）。

---

## 2. 最终验证摘要（签署基线 `be7bbedf`，2026-12-29 复跑）

| 项 | 结果 | 证据 |
|---|---|---|
| 解决方案 Release 构建 | ✅ **0 Error / 1 Warning**（既有 `CS8602`，`InventoryActivationWizardPage.razor(27,70)`） | `dotnet build backend/Citus.Accounting.sln -c Release -p:SkipCssBuild=true` |
| bUnit 工程 `Tests.UI` | ✅ **91/91 通过**（10 个测试类：Chrome 6、Money 5、PageHeader 3、Grid 8、Skeleton 5、QuickEntry 8、BulkExport 10、BulkPage 4、Paging 10、P1.6 Rendering 8） | 本次复跑 |
| `Citus.Business.Blazor.Tests` | ✅ **46/46 通过**（含 `be7bbedf` 修复的 3 例 `AccountPickerSelectionTests`） | 本次复跑 |
| 护栏 G1–G6 + G8 | ✅ **PASS**：G3 `171/171`、G4 `84/0`、G5 `52`（approved 40、legacy 12、unknown 0）、**G8 净室扫描 1,661 文件 0 命中**、G6 `0.00.00.EQ` | `tools/check-architecture-guardrails.sh`、`tools/check-version-consistency.sh` |
| L2 集成 | ✅ 最近全量：18 工程 **1010/1010**（P1.0，隔离库 `citus_phase0_test`）；P1.1 后未重跑全量（§4.4） | 2026-12-28 工作日志 / 设计 §3.3 |
| L3 会计不变式 | ✅ A1/A1b/A2/A3/A4(AR+AP)/A5/A5b 共 8 项 0 异常；正反对照通过（P1.0 隔离库） | `tools/phase0-accounting-assertions.sql` |
| D7 迁移 | ✅ 隔离库两次重放幂等；`journal_entry_templates` 约束/RLS/跨租户拒绝验证通过；`ix_invoices_company_date_created`、`ix_bills_company_date_created` 与真实排序一致（无索引 16–22ms / 7.3ms → 0.44ms / 0.36ms）；无收益的日记账表达式索引已剔除 | 设计 §7.3、§5.2 |
| 生产健康（签署时只读核对） | ✅ 4 服务 `active`；`/system/health` 200；`CITUS_APP_VERSION=0.00.00.EQ`；public 178 表；`journal_entry_templates` 0 行；两个 P1 索引存在；`/opt/citus/e2e-p16` 不存在、临时端口 5188/5189/5313/5314 关闭 | 本次只读 SSH 核对 |
| 生产部署 | EP：备份 `/opt/citus/backups/release-EP-20261228-221421`、release `/opt/citus/releases/20261228-221421`；EQ：备份 `/opt/citus/backups/release-EQ-20261229-193019`、release `/opt/citus/releases/20261229-193019`；均含 publish/env/source/`pg_dump`，4 健康端点与页面冒烟 200 | `d4d167fa`、`cd0fa30a`、设计 §7.6 |

### 2.1 性能实测（§9 指标）

| 指标 | 目标 | P0 基线 | Phase 1 实测 | 判定 |
|---|---|---|---|---|
| 登录 FCP 冷 / 温 | <300 / <200 ms | 248 / 152 ms | **240 / 120 ms**（隔离 A/B） | ✅ |
| CoA 首载 | **<600 ms** | 1259 ms | **1337 ms**（EQ 1375 → P1.6 1337，−38 ms） | ❌ 未达（§4.1） |
| JE 首载 | **<600 ms** | 949 ms | **1434 ms**（EQ 1832 → P1.6 1434，**−398 ms / −21.7%**） | ❌ 未达（§4.1） |
| PayBills 切换 | <500 ms | 866 ms | **496 ms**（EQ 489 → P1.6 496，+7 ms） | ✅ |
| 输入往返（hotkeys） | ≤25 ms | 25–29 ms | **20.9 ms**（P1.3 隔离演练 22 ms） | ✅ |
| 列表分页 SQL（2k 行/公司量级） | p95 <100 ms | 未测 | 合成 5,000 行：索引有序扫描 0.36–0.44 ms；RLS 会话下发票 ~16 ms / 账单 ~22 ms | ✅（生产量级复测待做，§4.3） |

- 证据：`backend/.tmp/phase1-baseline/2026-12-28/perf.json`（P1.1 login）、`2026-12-29/perf.json`（P1.3 hotkeys 演练）、`2026-12-29/perf-p16-ab.json`（EQ vs P1.6 同机同库 A/B；隔离库 `citus_p16_e2e` 为生产克隆 + 合成账号，验证后已删）。
- P1.3 演练附加延迟：`Alt+N` 49/48 ms（行内/页头，不双触发）、`Ctrl+S` 60 ms、有效粘贴 41 ms、问题粘贴 37 ms，均低于 300/500 ms 预算；14 项断言全 `true`。

---

## 3. 门禁判定（对照设计 §9 DoD）

- [x] **P1.0**：h18/h19 转绿；L2 18 工程 1010/1010（≥1007）；L3 8 项 0 异常；G1–G6 PASS；改动限定在 GR/IR 结算 ControlStore、3 个相关存储（Phase 0 预批次遗留）与测试夹具/用例，无 schema 变更
- [x] **bUnit 工程入库**：`Tests.UI` 已入 sln；91 例覆盖 §4 的纯逻辑（TSV/快捷键/CSV/分页数学/ShellState+缓存）、组件渲染（TzDoc 工具栏/动作条/PageHeader/Money/DataGrid 多选/分页条）、页面冒烟（骨架 3 页、批量 3 页、分页 6 页）与 JE 快速录入
- [ ] **`tools/ui-perf` 与 `tools/ui-visual` 入库且结果可复现；`visual-baseline` 对比通过**：脚本与阈值已入库，login 页视觉 0% 与全部 perf 场景均已实跑；**登录后 10 页视觉未跑**（无隔离账号时未执行，§4.2）
- [x] **单据骨架收口**：2 页全迁 + JE Review 部分迁移完成；panel 页不迁理由清单在设计 §5.1；三页 `citus-panel`/`CitusPageHeader` 计数 0
- [x] **快速录入**：全局快捷键、JE 行网格键盘、分录模板、重复上次、TSV 粘贴均有单测（`JournalEntryQuickEntryTests` 8）与隔离 Playwright 端到端演练（14 断言）
- [x] **列表批量**：Invoices / Bills / JE 三处多选 + 只读 CSV 导出 + 清除，刷新/筛选后清空
- [x] **服务端分页**：CoA / Invoices / Bills / JE / Customers / Vendors 服务端分页与搜索；不传 `page` 的旧全量路径保留；`X-Total-Count` 一致
- [ ] **性能**：登录、页面切换、输入往返、分页 SQL 达标；**CoA <600ms、JE <600ms 未达**（§4.1，有 A/B 无回归证据与根因说明）
- [~] **生产变更 / 清理 / 护栏**：生产零未批准变更（EP、EQ 两次部署均经用户批准并留备份）；隔离库/目录/端口清理完毕；G1–G6 + G8 无新增违规
- [x] **回滚锚点与备份**：`P0-SIGN-OFF` 锚点 `76070e4b`；EP/EQ 部署前 `pg_dump`、publish/env/source 备份与 release 目录均已记录；D7 两迁移回滚语句在各迁移文件头

> 图例：`[x]` 完成；`[ ]` 未完成/未达；`[~]` 完成但口径需按例外理解。

---

## 4. 例外与遗留登记（按重要性）

### 4.1 CoA / JE 首载 600ms 目标未达（性能指标例外）

- **事实**：隔离环境 A/B 实测 CoA 1337 ms、JE 1434 ms（EQ 基 1375 / 1832 ms），远高于 600 ms 预算；同一 VM 上登录 FCP 240/120 ms、PayBills 496 ms 均达标，说明测量方法与环境本身正常。
- **归因证据**：两页 `fcp ≈108 ms`、`domInteractive ≈100 ms`，耗时集中在 Blazor Server 水合/电路建立后的稳定等待阶段（约 1.3–1.4 s）；P1.6 范围（分类事件、并行取数、字典缓存、稳定行键）已使 JE 下降 398 ms（−21.7%）、CoA 下降 38 ms，无回归。
- **判定**：不在本阶段继续扩大范围（需预渲染/交互模式调整等渲染架构级改动）；**本签署单不对该两项作达标声明**。建议作为 Phase 2 首批的独立渲染架构项，或在更接近生产的客户端/网络条件下复测后由负责人书面调整预算。

### 4.2 登录态视觉门禁与受影响页面人工确认未完成

- `tools/ui-visual/capture.js` 的 11 页基线中仅有 `login` 页完成实测 diff（0%，2026-12-28）；其余 10 页需隔离测试账号，P1.1 阶段未运行；P1.3/P1.6 的隔离环境虽运行了 perf/hotkeys，但未跑视觉。
- P1.2 迁移的 `receive-payment`、`convert-to-expense`、`journal-entry/review` 三页不在 11 页基线内，需补入清单并新建基线。
- P1.4/P1.5 对 `/invoices`、`/bills`、`/customers`、`/vendors`、`/chart-of-accounts` 新增选择列、搜索框、分页条，属**意图内视觉变化**，按规定应以 `--allow` 重拍并人工确认「仅新增控件、布局未漂移」；尚未执行。
- **收口要求**：在隔离环境（克隆库 + 合成账号）运行 `capture.js` 全量 + 三页补拍，人工确认后归档 `visual.json` 与 diff PNG。

### 4.3 生产量级 `EXPLAIN` 复测未执行

- §7.3 的 RLS 提示：租户策略 `current_setting(...)` 使优化器对 5,000 行公司仅估算约 50 行，当前规模下仍可能选择 `Seq Scan + Sort`（发票 ~16 ms / 账单 ~22 ms，仍低于 100 ms 目标）。
- D7 索引定义已在隔离库验证（去 `id` 改 `created_at` 列、剔除无收益日记账索引）；P1.5 已把 `LIMIT/OFFSET` 落到 SQL，但**尚未用生产量级/生产克隆数据在 RLS 会话下复测**。若无收益，按迁移注释 `drop index if exists` 移除。该复测只读，不触碰生产数据。

### 4.4 全量 L2 未在 P1.1–P1.6 后重跑

- 最近一次全量 L2 为 P1.0 的 1010/1010（隔离库 schema）。此后 P1.1–P1.6 未改会计过账引擎（仅新增模板存储/端点、列表分页只读 SQL 与 UI/壳层），但 P1.3 新增了表与端点、P1.5 改了 6 个列表仓储的分页分支，**应在 Phase 2 首个合并前于隔离库重跑一次全量 L2** 以免集成回归被 UI 测试掩盖。
- 本次签署前复跑：Release 构建 0 错、Tests.UI 91/91、`Citus.Business.Blazor.Tests` 46/46、护栏 G1–G6 + G8 PASS、G6 一致。

### 4.5 测试与过程更正记录（如实登记）

1. **P1.6 报告 46/46 的夹具遗漏**：`AccountPicker` 在 P1.6 新增注入 `CompanyDictionaryCache`，但 `Citus.Business.Blazor.Tests/AccountPickerSelectionTests.cs` 的独立 `HtmlRenderer` 容器未注册该服务，导致 3 例失败（此前 46/46 应为旧二进制结果）。已于 `be7bbedf` 注册 `BusinessShellState` + `CompanyDictionaryCache`，复跑 46/46 通过。
2. **P1.1 修复的既有产品缺陷**：`CitusDataGrid` 选中绑定原先把 `SelectedItems` 透传给 Radzen 6（未知参数），且缺 `SelectedItemsChanged`，导致 `/invoices` 渲染抛错；已修复并纳入测试。
3. **P1.2 发现的既有遗留（未改）**：`CustomerProfilePage` 跳转 `/receive-payment?customerId=…`，但 `ReceivePaymentPage` 不读该 query（迁移前即如此），留待后续单据批次。
4. **P1.5 部署首次校验失败**：`citus-pager` 标记误断言到 `Citus.Business.Blazor.dll`（实际在 `Citus.Ui.Shared.dll`），中止于切服前、生产未受影响；修正后重跑成功。
5. **P1.0 测试总数**：DoD 写 1007/1007，实际因新增 3 例（负差异/部分核销/数量缺失）为 1010/1010，全部通过。

### 4.6 净室与 D7 纪律

- P1.3–P1.6 设计章节均含净室声明，实现提交带 `Clean-Room: spec-only` trailer；护栏 **G8 扫描 1,661 文件 0 命中**。
- D7 仅新增 `journal_entry_templates` 表与 2 个只读索引，无既有表/列/约束改动；生产已随 EP 应用，模板表保持 0 行（未注入测试数据）；G3 inline ALTER 基线维持 171，无新增。

---

## 5. 证据索引

| 类别 | 位置 |
|---|---|
| 设计与实施记录 | `TRALANZ_PHASE1_DESIGN.md` §1.3、§3、§4、§5.1–5.5、§6.1–6.2、§7.1–7.6、§8.1–8.2、§9 |
| 工作日志 | `.workbuddy/memory/2026-12-28.md`、`2026-12-29.md` |
| 性能证据（gitignored） | `backend/.tmp/phase1-baseline/2026-12-28/perf.json`、`2026-12-29/perf.json`、`2026-12-29/perf-p16-ab.json`、`2026-12-28/visual/visual.json` |
| 性能/视觉工具 | `tools/ui-perf/`（README、thresholds、5 场景 + `run.js`）、`tools/ui-visual/capture.js` |
| 迁移 | `deploy/migrations/2026-12-28-journal-entry-templates.sql`、`deploy/migrations/2026-12-28-phase1-list-paging-indexes.sql` |
| 护栏/版本 | `tools/check-architecture-guardrails.sh`、`tools/check-version-consistency.sh` |
| 部署记录 | `TRALANZ_PHASE1_DESIGN.md` §7.6；提交 `d4d167fa`（EP）、`cd0fa30a`（EQ）；服务器 `/opt/citus/backups/` 与 `/opt/citus/releases/` |
| 前置签署 | `P0-SIGN-OFF.md`（PASS，2026-12-28 修订 1） |

---

## 6. 签署意见

Phase 1 的录入效率（P1.3 快捷键/模板/重复/粘贴）、列表只读批量（P1.4）、服务端分页与搜索（P1.5）、渲染优化（P1.6）与 h18/h19 例外批次（P1.0）均已按设计实现并通过自动化防线、护栏与隔离环境实测；D7 只加不改迁移已落盘并随获批部署上线；净室护栏 G8 全程 0 命中。

**签署结论：有条件通过（PASS WITH EXCEPTIONS）。**

- 功能与工程门禁满足进入 Phase 2 的前提；
- **§4.1 的 CoA/JE 600ms 指标未达**不粉饰为通过，需作为独立渲染架构项排期或在生产近似条件下复测后调整预算；
- **§4.2 登录态视觉复核、§4.3 生产量级 `EXPLAIN` 复测、§4.4 P1.1 后全量 L2** 应在 Phase 2 首批功能合入前于隔离环境完成并回填本签署单附页（或由项目负责人书面接受遗留）。

> 生产当前运行 `0.00.00.EQ`，本地 `main` 领先 `origin/main` 57 个提交未 push；推送将触发 pre-push 版本 bump（EQ → ER）与 G6 校验，需按发布纪律另行执行。

---

## 7. 附页 — 例外收口回填（2026-12-31，详见 `P2-SIGN-OFF.md` §7 附页 A）

> 背景：Phase 2（P2.6）签署时 §4.1–§4.4 四项例外仍未收口；2026-12-31 在隔离克隆库 `citus_p27_ui`（生产 `0.00.00.EY` 克隆 + 合成账号 + 独立发布实例，验证后已清理）对其中 UI/性能可执行部分完成复测。本回填不修改原签署结论（仍为 PASS WITH EXCEPTIONS），仅更新各项状态。

| 例外 | 状态（2026-12-31） | 结果摘要 |
|---|---|---|
| §4.1 CoA/JE 600 ms 未达 | **仍未达（无回退）** | `tools/ui-perf` 隔离复测：CoA 1320 ms（P1.6 1337）、JE 992 ms（P1.6 1434，−442 ms / −30.8%）；登录 FCP 132/140 ms、PayBills 386 ms（新标记口径）、hotkeys 往返 18.2 ms 等均达标；预算/渲染架构决定仍待负责人 |
| §4.2 登录态视觉（10 页 + P1.2 三页补拍） | **已收口** | `tools/ui-visual` 在克隆环境捕获 19 页并刷新 11 页基线 + 8 页首拍（差异均为意图内）；二次隔离批次以合成 AP 采购单补拍 `convert-to-expense` 并修正 Settings 子页导航误高亮，`visual-baseline/` 现 20 页 × 2 = 40 PNG，二轮 **20/20 页 diff 0%**（见 `P2-SIGN-OFF.md` §7.8） |
| §4.3 生产量级 `EXPLAIN` 复测 | **已执行；5/6 列表页达标，JE review 列表新发现超标** | RLS 会话（`citus_app` + `app.company_id`）下：accounts/customers/vendors/invoices/bills 列表 count/page/deep/搜索 p95 全部 ≤46 ms（真实 accounts 382 行；invoices 等生产 0 行，按 P1 §7.3 方法写入 5,000 行/公司合成数据）；**JE review 列表（真实 8,516 JE / 23,089 ledger）p95 460 ms（page1）、2.86 s（offset 450）、17.33 s（offset 4000）**。根因：`ledger_entries` 无 `journal_entry_id` 前导索引，相关子查询按输出行做 23k 行 Seq Scan（每次 4.3–5.5 ms），OFFSET 越大执行次数越多；去掉子查询基础聚合+外排仍约 190–210 ms。建议 P3 首批修复（新增覆盖索引或 SQL 改写；需 D7 审批）。另：P1 的两个 D7 索引（`ix_invoices_company_date_created`、`ix_bills_company_date_created`）在 RLS 会话下仍未被选中（Seq Scan + top-N，达标），按 §7.3 约定去留待决定 |
| §4.4 P1.1 后全量 L2 | **未执行（本轮范围外）** | 仍需在隔离库重跑 Phase 0 L2 18 工程套件；不因本轮 UI 收口而关闭 |

- 证据：`P2-SIGN-OFF.md` §7（附页 A，含 §7.8 UI 残留收口）与 `backend/.tmp/phase1-baseline/2026-12-31/`（gitignored）；`visual-baseline/` 40 张 PNG 与 `tools/ui-visual/capture.js`、`tools/ui-perf/paybills.js`、`BusinessNavMenu.razor` 随后续提交入库。
- 过程更正（生产误登录 5 条 + 临时锁定 1 条已清理等）详见 `P2-SIGN-OFF.md` §7.7；P2.7 附页 A 批次未改产品代码/迁移，§7.8 仅改导航高亮并新增 D7 索引文件（未部署），生产仍 `0.00.00.EY`。

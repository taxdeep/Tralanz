# Tralanz ERP 升级 — Phase 1 详细设计说明书
## 录入效率、性能与 UI 收敛（含 h18/h19 例外批次）

| 项目 | 内容 |
|---|---|
| 文档编号 | TRALANZ-P1-DESIGN-2026-12-28 |
| 对应主计划 | `TRALANZ_ERP_FUNCTIONAL_PLAN.md` §6 Phase 1、§7.2、§8 D1–D6 |
| 前置门禁 | `P0-SIGN-OFF.md`（PASS，2026-12-28 修订 1）；入口条件见 §1 |
| 基准日期 | 2026-12-28 |
| 代码基线 | HEAD `be7bbedf`（`main`，含 Phase 0 / D7 / P1.0–P1.6 与测试夹具修补） |
| 生产基线 | 192.168.2.97 已部署 `0.00.00.EQ`（2026-12-29，含 P1.3 / P1.4 / P1.5，4 服务 active；无新增迁移，D7 两迁移保持已应用；部署前 `0.00.00.EP`） |
| 阶段性质 | **设计说明书**：本文档不修改任何生产代码、数据库或配置；确认后按 §10 顺序实施 |

---

## 0. 执行摘要

Phase 1 不新增业务域，只做两件事：**把录入效率做到 Sage 50 / QuickBooks 的水平**，**把列表与首屏性能做到目标线**，并用自动化防线把 UI 质量固定住。范围严格继承 P0 已签署口径：

1. **P1.0 例外批次（先做）**：处理 P0 遗留的 2 例 GR/IR 结算缺陷（h18 / h19）。只改 1 个文件 + 测试，无 schema 变更；完成后 L2 目标 **1007/1007**。
2. **P1.1–P1.6（按序）**：测试防线（bUnit + Playwright 入库）→ 单据骨架收口 → 快速录入（快捷键/分录模板/重复/批量粘贴）→ 列表批量操作 → 服务端分页与查询投影 → 渲染与首屏优化。

两条边界必须写明：

- **会计语义零改动**：不触碰 Posting / FX / Tax / Inventory 引擎，不改变任何既有会计规则；P1.0 是唯一会计相邻改动，单独批次、单独门禁。
- **数据库只做加法**：分录模板需要 1 张新表（§5.2），分页可能需要若干只读索引（§7.3）；**不修改任何既有表/列/约束**。这是对 P0 §8「不触碰数据库结构」的受控例外，**已确认（记为 D7，只加不改）**，两个迁移文件见 §1.3 / §5.2 / §7.3。

---

## 1. 入口条件与继承约束

### 1.1 已满足 / 待满足的入口条件

| 条件 | 状态 |
|---|---|
| P0 签署 PASS，L0–L5 基线落盘 | ✅ 已满足（`P0-SIGN-OFF.md`） |
| G1–G6 护栏 PASS（G3 基线 171，G6 版本一致） | ✅ 已满足 |
| L2 18 项目 1005/1007，仅 h18/h19 为产品状态机差异 | ✅ 已登记为 P1.0 |
| Phase 0 工作区改动已提交（独立提交、版本可追溯） | ⏳ **实施 P1.0 前先做**（见 §1.2） |
| D7 数据库「只加不改」例外确认 | ✅ 已确认（2026-12-28）；两个迁移已落盘，隔离库实测待 P1.3 |

### 1.2 关于工作区未提交修改

当前 `git status` 显示 Phase 0 的文档、护栏脚本、版本对齐与夹具修复均未提交（HEAD 仍为 `76070e4b`）。**在开始任何 Phase 1 改动前，先把 Phase 0 交付物单独提交一次**（提交会触发 pre-push 自动 bump 版本，需按 G6 复核 `VERSION == InformationalVersion`）。否则 Phase 1 的改动与 Phase 0 混在同一工作区，回滚粒度会失效。

### 1.3 D7（已确认：只加不改）

| 项 | 内容 |
|---|---|
| 状态 | **已确认（2026-12-28）**：只加不改；表结构与索引迁移已先落盘，见下方与 §5.2 / §7.3 |
| 例外内容 | 仅**新增**对象：`deploy/migrations/2026-12-28-journal-entry-templates.sql`（`journal_entry_templates` 表）+ `deploy/migrations/2026-12-28-phase1-list-paging-indexes.sql`（2 个只读索引；1 个日记账候选索引经 EXPLAIN 实测无收益后已剔除，见 §7.3）；不改任何既有表/列/约束，不改会计真相表 |
| 理由 | 主计划 §3.2 把「分录模板」列为 P1 能力，持久化模板必须有存储；服务端分页达到 <600ms 目标需要列表复合索引 |
| 边界 | 全走 `deploy/migrations/YYYY-MM-DD-*.sql`，幂等、可回滚（`drop table if exists` / `drop index if exists`）；生产部署另行批准并先 `pg_dump` |
| 回退 | 两个迁移各自的回滚语句写在文件头注释中 |

### 1.4 继承的硬约束

- 新代码落白名单根；新增测试工程放 `backend/src/Tests/UI/`（`Tests/*` 为已批准根），不新造 `Modules.Finance` 类根。
- 所有 UI 改动必须通过 `TzDoc*` / `Citus*` 共享组件，不得复制粘贴单据骨架。
- 不使用 WASM / React 重写（D5）；保留 Blazor Server + Radzen。
- 任何写路径仍由后端唯一权威；前端只做试算与提示，**不自动补平、不自动过账**。
- **净室原则（2026-12-29 起）**：P1.3–P1.6 及后续开发只以公开行为、公开标准与本文档规格为输入，不接触 / 不复制任何参考实现源码、schema、文案或素材；新设计补「净室声明」，提交按需带 `Clean-Room: spec-only` trailer；新代码须通过护栏 G8（见 `TRALANZ_CLEAN_ROOM_POLICY.md`）。

---

## 2. 现状复核（代码实证，2026-12-28）

| 项 | 实测 | 含义 |
|---|---|---|
| 单据骨架 | `tz-doc` 出现在 **21** 个 razor 文件；仍有 **15** 个页面只用 `citus-panel`（Banking 3、Counterparty 2、Payments 1（ReceivePayment）、JE Review 1、Reconciliation 1、ReportViewer 1、SalesOverview 1、Expenses 1（PO→Expense）、Settings 2、Tasks 1、Warehouses 1） | 两代并存仍在；但其中**多数是列表/报表/工作台页**，本就不该改成单据画布——按 §4 分类处置，不做全站一刀切 |
| CSS 规模 | `Citus.Ui.Shared/Styles/shell.css` **4375 行**；`tokens.css` 163 行；`Business.Blazor` 局部 CSS 若干 | 收敛重点在 tokens 与选择器清理，不在重写 |
| 键盘 | 全仓 `Ctrl/Meta` 处理仅出现在 `JournalEntryCreatePage.razor`（Enter→下一行、Ctrl/Cmd+Enter 保存） | 无全局快捷键层 |
| JE 录入 | 无分录模板、无「重复上次分录」、无 Excel 批量粘贴 | 快速录入三项全部待建 |
| 列表批量 | 仅 `InvoicesPage.razor` 有 `citus-bulk-bar`（多选 + 导出 CSV + 清除）；`CitusDataGrid` 已支持多选透传 | 可复用，不需重造组件 |
| 分页 | CoA：`AccountClient.ListAsync(includeInactive: true)` 拉全量 → 内存排序 → 客户端 50 行分页（`ChartOfAccountsPage.razor`）；发票：`InvoiceClient.ListAsync` 拉全量；JE 列表：`RadzenDataGrid PageSize=25` 但数据全量在前端 | 现状是「客户端分页」，目标 <600ms 需服务端分页 + 投影 |
| API 契约 | 列表端点如 `InvoiceCreditNoteEndpoints.cs` → `repository.ListAsync(companyId, includeDrafts)`，返回完整数组，无 page/pageSize | 需加法式扩展，见 §7.1 |
| 测试防线 | 全仓**无 bUnit**；`Citus.Business.Blazor.Tests` 为服务层测试；Playwright 1.66.1 + Node 22.23.4 可用，但性能脚本只在 gitignored 的 `.tmp/phase0-baseline/2026-12-27/l4_login_perf.js`；`visual-baseline/` 有 22 张 PNG 但未接入任何门禁 | 需要把脚本入库并建 bUnit 工程 |
| 性能基线 | 登录 FCP 冷 248ms / 温 152ms（已达标）；CoA 1259ms；JE 949ms；PayBills 866ms；输入往返 25–29ms | 达标项只冻结不优化；其余按 §11 目标推进 |

---

## 3. P1.0 GR/IR 结算 2 例缺陷处置（例外批次）

> 文件：`backend/src/Citus.Accounting.Infrastructure/Persistence/PostgresReceiptGrIrApSettlementControlStore.cs`（下称 ControlStore）+ `backend/tests/Citus.Accounting.IntegrationTests/PostgreSqlReceiptInventoryCostLayerEmissionIntegrationTests.cs`（h18、h19）。**无 schema 变更、无迁移**。

### 3.1 h18：幂等短路先于 stale 检查

**现状路径**（`ClearReceiptSettlementOpenItemsAsync`，ControlStore L356–462）：
1. 加锁 → 刷新 journal 状态与 clearing 状态（`RefreshReceiptSettlementOpenItemClearingStatusesAsync` 会把已 cleared 但凭证作废的批次置为 `clearing_stale`）；
2. L387 先调用 `TryLoadExistingOpenItemClearingResultAsync`，**只要已有 application 记录就返回旧结果**；
3. L409–424 的批次状态 / journal 状态 / clearing 状态校验永远走不到。

**业务语义应有的三态**（按测试与现有状态机推导）：

| 场景 | 期望 |
|---|---|
| 批次 `cleared` 且凭证 `posted`，重复调用 | **幂等**：返回既有结果，不重复写 application（h18 前两次调用即此） |
| 批次 `clearing_stale`（凭证已 void），再调用 clearing | **拒绝**：抛 `InvalidOperationException`，消息含 `not eligible for clearing`（h18 第三次调用） |
| 批次 `reversed` / `blocked_*` / `clearing_inconsistent`，调用 clearing | 拒绝（现有行为，保持不变） |

**修复设计**（调整顺序，不改状态机语义）：
```
加锁 → 刷新 journal 状态 → 刷新 clearing 状态
header = LoadOpenItemClearingBatchHeaderAsync(...)
if header == null → throw "settlement batch was not found"
if header.BatchStatus != "posted" → throw（原消息不变）
if header.OpenItemClearingStatus == Cleared:
      if header.JournalStatus != Posted → throw "... clearing status 'cleared' ... not eligible for clearing."
      existing = TryLoadExistingOpenItemClearingResultAsync(...)
      if existing == null → throw（内部不一致，防御）
      return existing
if header.OpenItemClearingStatus != NotCleared → throw
      "GR/IR settlement batch AP open-item clearing status '{x}' is not eligible for clearing."
if header.JournalStatus != Posted → throw（保留原 journal 消息，纵深防御）
→ LoadOpenItemClearingAllocationsAsync → 逐条 Apply → MarkCleared → 刷新 → 方差 upsert → Load 结果
```
要点：
- `clearing_stale` 命中 `!= NotCleared` 分支，消息为 `clearing status 'clearing_stale' is not eligible for clearing.`，满足 h18 的 `Assert.Contains("not eligible for clearing")`。
- 幂等判定条件显式包含 `Cleared && Posted`，不再「有记录就短路」。
- `ReverseReceiptSettlementOpenItemClearingAsync` 不动（它的 stale 语义由自身 header 校验承担，h18 反转路径断言已验证）。

### 3.2 h19：clearing 状态判定仍按 GR/IR 侧金额

**根因**（两个函数口径不一致）：
- 分配金额口径（M4 引入，正确）：`LoadOpenItemClearingAllocationsAsync`（L1446–1519）按 **bill 侧比例金额** 计算 = `settled_quantity * round(bill_line.line_amount * bill.fx_rate, 6) / bill_line.quantity`（quantity 缺失/≤0 时回退 `batch_line.settled_amount_base`）。本例 = 55（grir 50 + variance 5），凭证已由 M4 记 5 到 PPV，AP 开项应清零。
- 状态判定口径（未随 M4 更新，缺陷）：`RefreshReceiptSettlementOpenItemClearingStatusesAsync`（L668–767）把 `settlement_applications.applied_amount_base`（55）与 `batch.settled_amount_base`（50）比等；不等 → 落 `when applied > 0 then clearing_inconsistent` → 变方差状态 `blocked_open_item_not_cleared` → 汇总 `blocked`（测试期望 `recognized_in_settlement`）。

**修复设计**（单一公式来源，两个调用点共用）：
1. 在 ControlStore 提取一个 SQL 片段常量（如 `BillSideClearingAmountSql`），表达与 `LoadOpenItemClearingAllocationsAsync` 完全一致的 bill 侧比例公式（含 quantity 回退分支与 `round(...,6)`），使分配与判定**不可能再漂移**；
2. `RefreshReceiptSettlementOpenItemClearingStatusesAsync` 的 `batch_truth` CTE 中，用同一公式按 `batch.id` 聚合出 `expected_clearing_amount_base`，把 6 处 `round(batch_truth.settled_amount_base, 6)` 替换为 `round(batch_truth.expected_clearing_amount_base, 6)`；
3. 判定分支不动：`applied = expected 且 expected > 0` → 按 journal 状态给 `cleared / clearing_stale / clearing_inconsistent`；`applied > 0 且不等` → `clearing_inconsistent`。

**现在与修复后对照（本例）**：applied 55、expected 55 → `cleared` → 方差 `recognized_in_settlement`（h19 断言全绿：AP 开项 0 / closed）。

**边界用例（新增测试）**：

| 用例 | 输入 | 期望 |
|---|---|---|
| 零差异（已有 h18） | bill 50 / grir 50 | cleared，方差 no_variance |
| 正差异（h19） | bill 55 / grir 50 | cleared，variance 5 recognized |
| 负差异（新增） | bill 45 / grir 50 | cleared，variance −5 recognized（公式对负差异天然成立） |
| 部分核销（新增） | 人为只写部分 application | `clearing_inconsistent`，阻塞原因 `clearing_amount_mismatch` |
| 数量口径缺失（新增） | bill_line.quantity 为 null | 回退 `settled_amount_base`，cleared |

风险：该公式依赖 `bills` / `bill_lines` 当前值——已过账账单不可改，草稿无 clearing，不构成漏洞；若未来引入账单修订，需重新评估（记入 Phase 3 风险清单）。

### 3.3 P1.0 验收
- 目标文件仅 ControlStore + 测试；`dotnet test`（隔离库）= **1007/1007**；L3 断言 0 异常；G1–G6 PASS；全套回归无新增失败。
- 回滚：单文件 revert，无迁移、无数据形态变化。

**实施记录（2026-12-28，已完成）**
- 代码：`PostgresReceiptGrIrApSettlementControlStore.cs` 提取 `BillSideClearingAmountSql` 常量，分配查询与 `RefreshReceiptSettlementOpenItemClearingStatusesAsync` 的 `expected_clearing_amount_base` 共用；`ClearReceiptSettlementOpenItemsAsync` 改为先读 header、仅 `Cleared && Posted` 走幂等短路，其余非 `NotCleared` 抛 `not eligible for clearing`。
- 实测补丁：负差异用例暴露 `amount_exceeded` 门槛仍用 GR/IR 侧金额与 AP 开项比较（50 > 45 误判），已把该 lateral 的 `alloc.amount_base` 同步改为 `BillSideClearingAmountSql`；`blocked_journal_*` 拒绝消息保留 `journal status 'x'` 字样以兼容既有 h16 断言（同时含 `not eligible for clearing`）。
- 新增测试（同文件）：`..._RecognizesNegativePurchaseVarianceAndClearsAp`、`..._FlagsPartiallyWrittenClearingApplicationAsInconsistent`、`..._FallsBackToSettledAmountWhenBillQuantityMissing`；`SeedBillLineAsync` 的 quantity 改为可空。
- 验证：完整解决方案 `-p:SkipCssBuild=true` 构建 0 错 0 警告；隔离库 `citus_phase0_test`（全量迁移重放 80 通过 / 4 已知基线失败）上 **L2 18 工程 1,010 通过 / 0 失败 / 0 跳过**（原 1007 + 新增 3；`Citus.Accounting.IntegrationTests` 62/62，含 h18、h19 转绿）；L3 8 项断言全 0 异常；G1–G6 PASS。
- 生产库未触碰（177 表、无 Phase 1 对象），隔离库与临时文件验证后清理。

---

## 4. P1.1 测试防线（bUnit + Playwright 入库）

**原则**：先建防线，再改 UI。P1.0 之后立即做，P1.2–P1.6 每个任务跑一遍。

| 项 | 设计 |
|---|---|
| bUnit 工程 | 新建 `backend/src/Tests/UI/Tests.UI.csproj`（`Tests/*` 白名单根；`Microsoft.NET.Sdk.Razor` + xunit + bunit；`ProjectReference` 指向 `Citus.Business.Blazor` / `Citus.Ui.Shared`），纳入 `backend/Citus.Accounting.sln` |
| bUnit 测试范围 | ① 纯逻辑优先：JE 行编辑状态机（增/删行/回车跳格/平衡校验）、TSV 粘贴解析、快捷键 reducer、CSV 导出投影；② 组件渲染冒烟：`TzDocToolbar`、`TzDocActionBar`、`CitusMoney`、`CitusDataGrid` 多选透传、`CitusPageHeader` |
| Playwright 性能 | 把 `.tmp` 的 `l4_login_perf.js` 方法（性能 entry 轮询，不固定 sleep）吸收为 `tools/ui-perf/{hotkeys.js,login.js,coa.js,je.js,paybills.js}`，统一输出 `perf.json`，阈值内失败退出 |
| Playwright 视觉 | `tools/ui-visual/capture.js`：按现有 `visual-baseline/` 的页面清单重拍，与基线逐页 diff，输出 diff PNG 与百分比到 `backend/.tmp/phase1-baseline/<date>/`；阈值「非意图页面 diff = 0，意图页面人工确认」 |
| 证据 | `backend/.tmp/phase1-baseline/<date>/`（gitignored）；摘要写入 Phase 1 签署单 |

**不做**：不把 Playwright 塞进 pre-push 钩子（过慢、依赖浏览器），改为每批次提交前本地跑一次 + 阶段末跑全量。

**实施记录（2026-12-28）**

- **bUnit 工程**：新增 `backend/src/Tests/UI/Tests.UI.csproj`（`Microsoft.NET.Sdk.Razor` + bUnit 2.15.2 + xUnit；引用 `Citus.Business.Blazor` / `Citus.Ui.Shared`），已加入 `Citus.Accounting.sln`（护栏 G5：projects 52、unknown_roots 0）。`dotnet test backend/src/Tests/UI/Tests.UI.csproj -c Release -p:SkipCssBuild=true` → **24/24 通过**：
  - `TzDocToolbar`：标题/副标题/自定义 actions、有 `BackHref` 才渲染返回链接（ghost small）、空白副标题不渲染；
  - `TzDocActionBar`：主按钮文案、`ErrorHint`、`LeftActions`、`OnSave` 回调、`Disabled` 拦截、`IsSaving` → loading + disabled；
  - `CitusMoney`：`MoneyFormat.Normalize/EditFormat/Amount` 纯逻辑 + 渲染（千分位、公司小数位、币种大写、emphasis、`Left`、自定义 class、默认右对齐 style）；
  - `CitusPageHeader`：eyebrow/title/subtitle、空白省略、`TitleSuffix`、`Actions`；
  - `CitusDataGrid`：默认单选透传、多选 `SelectedItems` → Radzen `Value`、`ValueChanged` → `SelectedItemsChanged` 回传、行渲染数量。
  - 纯逻辑清单中 TSV 粘贴解析 / 快捷键 reducer / CSV 导出投影尚无对应纯函数（分别在 P1.3 / P1.4 落地，届时进本工程）；JE 行编辑现状仍由 `Citus.Business.Blazor.Tests`（46 通过）覆盖。
- **P1.1 防线发现的既有产品缺陷（最小修复，2 文件）**：`CitusDataGrid` 原本把 `SelectedItems` 原样传给 Radzen 6 的 `RadzenDataGrid`，但 Radzen 6 的选中绑定是 `Value`/`ValueChanged`，未知参数被 `Attributes` 捕获（既不亮选中行也不回传）；且 `InvoicesPage` 使用 `@bind-SelectedItems` 而 `CitusDataGrid` 没有 `SelectedItemsChanged` 参数，渲染 `/invoices` 时 Blazor 会抛 “does not have a property matching the name 'SelectedItemsChanged'”。修复：`CitusDataGrid` 新增 `SelectedItemsChanged` 参数并映射到 Radzen `Value`/`ValueChanged`；`InvoicesPage._selectedInvoices` 类型改为 `IList<InvoiceListRow>` 以匹配 `EventCallback<IList<TItem>>`。无 schema、无会计影响；P8 的发票批量导出多选由此真正可用。
- **Playwright 性能**：`tools/ui-perf/` —— `perf-lib.js`（共享 harness：登录、DOM 稳定轮询、页面加载/路由切换测量、阈值判定、`perf.json` 合并与上一基线 delta）、`thresholds.json`（§9 预算）、`login.js`/`coa.js`/`je.js`/`paybills.js`/`hotkeys.js`、`run.js`、`README.md`、`package.json`（playwright 1.66.1）。`login.js` 在服务器对 `127.0.0.1:3000` 实跑：**fcpCold 176ms / fcpWarm 128ms**（预算 300/200）→ PASS；`run.js --only login` 复跑验证合并 + delta（冷 140 / 温 132）；缺少凭据时 `coa.js` 退出码 2 并给出指引（已实测）。
- **Playwright 视觉**：`tools/ui-visual/capture.js` + `README.md`：11 页清单与 `visual-baseline/` 对齐，1440×900 全页 + 视口截图；diff 在 Chromium canvas 内逐像素比较（无额外 npm 依赖）；非意图页要求 diff=0% 且尺寸一致，`--allow` 页标 MANUAL 并产出 diff PNG。`--pages login` 实跑：**0 差异像素 / 1,416,960 比较像素（diff 0%，尺寸 1440×984 一致）** → PASS。
- **证据**：`backend/.tmp/phase1-baseline/2026-12-28/perf.json`、`.../visual/visual.json`（gitignored，摘要进 Phase 1 签署单）。
- **未实跑项（如实登记）**：`coa.js`/`je.js`/`paybills.js`/`hotkeys.js` 与视觉的登录后 10 页需要测试账号；Phase 0 的临时 perf 账号已删除，本轮不向生产注入账号，故未运行。首次实跑（P1.2 隔离环境或既有测试公司）时同步确认 `a.citus-nav-menu__link[href="pay-bills"]`、`.citus-journal-lines__amount-input` 等选择器。

---

## 5. P1.2 单据骨架收口与快速录入

### 5.1 单据骨架收口（分类处置，不做全站一刀切）

| 页面类别 | 骨架 | 处置 |
|---|---|---|
| 可编辑/可过账单据（Create/Edit/Detail 表单） | `tz-doc` 画布 | 已迁移 21 文件；**P1.2 已补迁**：`ReceivePaymentPage.razor`、`ExpenseFromPurchaseOrderPage.razor`（全页）；`JournalEntryReviewPage.razor` 只迁「审核动作条/字段区」，journal lines 仍为只读表格（详见本节实施记录） |
| 列表/工作台/报表/设置/对账 | `citus-panel` + `CitusFormSection` / `CitusDataGrid` | **保持 panel**，不迁 tz-doc（避免为统一而统一）：Banking 3、Counterparty 2、Reconciliation、ReportViewer、SalesOverview、Settings 2、TaskMarginReport、Warehouses |
| 共享原子 | `tokens.css` | 剩余局部尺寸/间距覆盖收敛到 `--citus-*` token；`shell.css` 只做「零引用选择器清理」（先用 grep 证据确认无引用再删，不批量重排） |

**DoD**：无页面同时引入两套骨架；`CitusFormField` / `CitusPageHeader` / `CitusMoney` / `CitusCurrencyPicker` 为唯一表单/金额/币种入口；视觉 diff 仅命中意图页面。

**P1.2 实施记录（§5.1 骨架收口，2026-12-28）**

- **迁移范围（3 文件）**：`Components/Features/Payments/ReceivePaymentPage.razor`、`Components/Features/Expenses/ExpenseFromPurchaseOrderPage.razor` 全页迁 `tz-doc`；`Components/Features/JournalEntry/JournalEntryReviewPage.razor` 只迁审核动作条与字段区，journal lines 仍为只读 `citus-data-table`（不改可编辑行网格）。
- **`ReceivePaymentPage`**：4 个 `citus-panel` → `tz-doc-editor-page` + `TzDocToolbar`（Back → dashboard）+ 3 个 `tz-doc-region`（客户/日期/币种 · 存款/合计/备注 · Apply 网格）+ 合计 `tz-doc-totals-panel` + `TzDocActionBar`（Reset 进 `LeftActions`）。Currency/Memo 改 `CitusInput`；Original/Balance/Totals 改 `CitusMoney`。**保留原生输入**：`Total to Bank` 与每行 `Payment` 仍为 `<input @oninput>`，因为分配逻辑在每次按键重算（改成失焦才触发会改变现金驱动模式的手感与顺序）；`Deposit to (Bank)` 保持原生 `<select>`（选项含 `code + name` 拼接，与 `AccountPicker` 契约不同）。
- **`ExpenseFromPurchaseOrderPage`**：2 列 grid + 4 panel → `tz-doc`；PO 事实改 `tz-doc-header-grid` 只读字段（`citus-form-field__input--readonly`）；lines 改 `citus-data-table--compact` + `CitusMoney`；付款方式改用共享 `PaymentMethodSelect`（删除本地 `<select>` 与 `ChangeEventArgs` handler，签名改 `ValueChanged` → `string`）；付款字段用 `tz-doc-field-row`（条件显示 Cheque # / Reference #）；底部 `TzDocActionBar`，Cancel 进 `LeftActions`。提交契约（`ExpenseUpsertPayload`）与校验文案未改。
- **`JournalEntryReviewPage`**：全局 `TzDocToolbar`（`Actions` 槽放 "Read-only review" badge，Back → journal-entry）；4 张 `CitusStatCard` 原样保留在 `tz-doc-region` 内（原子组件，非 panel 骨架）；`Journal facts` / `Source linkage` 由 `citus-keyvalue` 表改 `tz-doc-header-grid` 只读字段；`Why this page exists` 保留。生命周期动作按两个新计算属性分支：`_isPosted && _isManualJournal` → 粘性 `tz-doc-action-bar`（Copy 菜单 / Void / Edit，及两种 inline confirm 与 `_lifecycleError`），原面板「Lifecycle actions」标题 + 说明文案移入动作条左组；`_isPosted && !_isManualJournal` → 说明 region（文案与源单据链接不变）；`_isLockedStatus` 驱动 voided/reversed 双 Alert。新增 `_isPosted` / `_isManualJournal` / `_isLockedStatus`，业务逻辑（ConfirmVoid/ConfirmEdit/Copy/跳转）零改动。
- **验证**：Release 构建 0 错 1 既有警告（`InventoryActivationWizardPage.razor(27,70) CS8602`）；`backend/src/Tests/UI` 新增 `DocumentSkeletonSmokeTests`（3 例：bUnit 渲染三页，stub `HttpMessageHandler` + 真实 DI（`BusinessShellState` 会话上下文、各 `*Client`、`UnitySearchPickerService`、`NotificationService`/`CitusToastService`），`JSInterop.Mode = Loose` 让 Radzen 控件 no-op）：断言三页都有 `tz-doc-editor-page`、`.citus-panel` 与 `citus-keyvalue` 计数为 0、动作条主按钮文案/禁用态、Review 页 4 张 `CitusStatCard` 与 Void/Edit 动作条 → **27/27 通过**（原 24 + 新 3）；`Citus.Business.Blazor.Tests` **46/46**；护栏 G1–G6 **PASS**（G3 171、G4 84/0、G5 projects=52）。
- **反向检查**：三个文件 `citus-panel=0`、`CitusPageHeader=0`；全仓带 `tz-doc` 的 razor 文件仍无一含 `citus-panel`。
- **未实跑项（如实登记）**：视觉门禁的 11 页基线（2026-12-14）不含 `receive-payment`、`convert-to-expense`、`journal-entry/review` 这三页，本轮无测试账号也未新拍；三页的浏览器级视觉确认与 §4 未实跑项同批，留待隔离环境首次实跑，届时把它们补进 `tools/ui-visual` 清单并新建基线。
- **发现的既有遗留（未改，不属骨架迁移）**：`CustomerProfilePage` 跳转 `/receive-payment?customerId=…`，但 `ReceivePaymentPage` 未读取该 query 参数（迁移前即如此）。

### 5.2 分录模板（D7 已确认，迁移已落盘）

迁移文件：`deploy/migrations/2026-12-28-journal-entry-templates.sql`（幂等，仅新增对象）。

```sql
create table if not exists journal_entry_templates (
  id                 uuid primary key default gen_random_uuid(),
  company_id         char(7) not null references companies(id) on delete cascade,
  name               text not null,
  description        text null,
  lines              jsonb not null default '[]'::jsonb,
  is_active          boolean not null default true,
  created_at         timestamptz not null default now(),
  created_by_user_id char(7) null references users(id) on delete set null,
  updated_at         timestamptz not null default now(),
  updated_by_user_id char(7) null references users(id) on delete set null,
  constraint journal_entry_templates_name_not_blank_chk check (length(btrim(name)) > 0),
  constraint journal_entry_templates_lines_array_chk check (jsonb_typeof(lines) = 'array')
);

-- 名称公司内唯一（大小写/首尾空格不敏感）：表达式唯一索引，非表约束
create unique index if not exists ux_journal_entry_templates_company_name
  on journal_entry_templates (company_id, lower(btrim(name)));

create index if not exists ix_journal_entry_templates_company_active
  on journal_entry_templates (company_id, is_active, updated_at desc);
```

- RLS：沿用新表 house pattern（`tenant_isolation` 策略 + `force row level security` + `citus_app` 授权）；以 `pg_roles` 存在性守卫，开发/测试库无 `citus_app` 时仍可干净应用表结构。
- `lines` 仅存**行模板**：`{ lineNumber, accountId, accountCode, accountName, direction, amountMode: fixed|blank, amount, description, memo }`；账户存 `account_id` + 快照码/名（改名后按 id 生效，快照仅展示）。
- 套用模板 = 生成**新草稿**：日期默认取当前开放期间内今天（无开放期间则置空并提示），绝不过账、绝不修改模板。
- 同一行模板金额为 `blank` 时，套用后该行为空待填（不自动补平）。
- 权限：复用 JE 写权限；模板 CRUD 无独立会计影响，仅公司内可见（`company_id` 过滤 + RLS）。
- 回滚：`drop table if exists journal_entry_templates;`（无其他对象依赖）。

### 5.3 快速录入（Sage 50 / QuickBooks 精华，控制在 P1 范围内）

| 能力 | 设计 | 边界 |
|---|---|---|
| 全局快捷键层 | 新增 `wwwroot/js/citus-hotkeys.js`：单次注册 `keydown`；只处理已注册组合（`Ctrl/Cmd+S` 保存草稿、`Ctrl/Cmd+Enter` 过账、`Alt+N` 新增行、`F2` 聚焦查找、`Esc` 关闭浮层），通过 `data-citus-hotkey` 属性或事件与当前页交互；输入框内保留原生编辑键，浏览器默认键（`Ctrl+R/F5/Ctrl+T` 等）不拦截 | 不做全局命令面板；UnitySearch 的 `Ctrl+K` 沿用现状不动 |
| JE 行网格键盘 | 在现有 `citus-journal-entry.js`（Enter→下一格）上补齐：`Alt+N` 行尾加行、`Tab` 按列序、`Esc` 还原当前格、删除行后焦点回上一行 | 不改借贷算法 |
| 平衡提示 | 底部差额实时展示 + 过账按钮禁用；**不自动补平、不自动塞行** | 后端仍最终校验 |
| 重复上次分录 | 新建 JE 时提供「重复上次」：读取当前公司最近一笔手工 JE（非冲销/非模板生成）的行，生成新草稿；日期置今天/开放期间 | 只读历史，不复用凭证号 |
| Excel 批量粘贴 | JE 行网格监听 `paste`：解析 TSV（列序：科目编码 / 借方 / 贷方 / 摘要，可在粘贴提示中固定说明）；按公司科目编码精确匹配（区分 inactive 则提示）；未匹配行**保留原样并高亮**，不静默丢弃；金额按公司金额小数位解析，拒绝非法数字并标红 | 不访问剪贴板 API 权限、不写文件 |

**测试**：TSV 解析与科目解析为纯函数（bUnit/单元测试全覆盖）；快捷键与粘贴用 Playwright 端到端验证（需登录测试公司，使用隔离库/既有测试公司，不碰生产）。

### 5.4 净室声明（P1.3 快速录入，2026-12-29 补记）

- **参考输入**：Sage 50 / QuickBooks 公开产品文档与可观察录入行为（快捷键、分录模板、重复上次、表格粘贴）；仅用于提炼功能目标与交互契约，来源说明见 `TRALANZ_ERP_FUNCTIONAL_PLAN.md` 附录 A。
- **输入类型**：仅公开文档、可观察行为与 Tralanz 自有权威文档 / 规格 / 自研代码。
- **声明**：未使用任何参考产品源码、内部 schema、UI 文案素材或测试夹具；快捷键层、行网格键盘、模板 UI、重复上次、TSV 解析与科目匹配均为 Tralanz 独立实现。实现提交带 `Clean-Room: spec-only` trailer，护栏 G8 须为 0 命中。

### 5.5 P1.3 实施记录（2026-12-29）

- **后端**：新增 `IJournalEntryTemplateStore` / `PostgresJournalEntryTemplateStore`（公司隔离 CRUD，名称唯一冲突转友好消息，JSONB 行模板，沿用 `GlJournalPost` 权限与会话公司身份）；`IJournalEntryReviewRepository.GetLastManualJournalAsync` 读取最近一笔 `source_type='manual_journal' AND status='posted'`（排除冲销/作废补偿）及其行；`JournalEntryTemplatesEndpoints` 暴露 `GET/POST/PUT/DELETE accounting/journal-entry-templates`、`GET accounting/journal-entry-templates/{id}`、`GET accounting/journal-entry-repeat/last`，并注册到 `/accounting` 组。
- **前端**：新增 `JournalEntryTemplateClient` 与纯函数 `JournalEntryQuickEntryLogic`（TSV 解析、精确科目匹配、快捷键 reducer、模板套用/保存、重复上次、平衡计算）；`JournalEntryCreatePage` 接入模板工具条、重复上次、TSV 粘贴高亮（未匹配/非激活/非法金额行原样保留并在提示中列出，绝不静默丢弃、不自动补平）、Alt+N 加行、删除行焦点回上一行、公司作用域浏览器草稿保存/恢复（Ctrl+S，明确提示“未过账”）；`CitusButton` / `TzDocActionBar` 增加可选 `DataHotkey` / `PrimaryHotkey`；新增 `wwwroot/js/citus-hotkeys.js` 单次注册、仅拦截已注册组合，扩展 `citus-journal-entry.js` 支持账号格聚焦、表格粘贴与本地草稿。
- **验证**：`Tests.UI` **48/48**（原 27 + 新增 13 例纯逻辑 + 2 例页面冒烟/粘贴）、`Citus.Business.Blazor.Tests` **46/46**；解决方案 Release 构建 0 错 1 既有 CS8602 警告；隔离库 `citus_p13_test` 重放 D7 模板迁移两次幂等、模板 CRUD/重名 23505/RLS 跨租户拒绝/重复上次查询（排除 `manual_journal_void` 补偿）全部验证通过，库已清理；护栏 **G1–G6 + G8 PASS**（G8 扫描 1,650 文件 0 命中）。
- **hotkeys.js 端到端实跑（2026-12-29，隔离环境）**：在 192.168.2.97 上以独立目录发布 P1.3、克隆 `citus_accounting` 到临时库 `citus_p13_e2e` 并仅在该库设置合成测试账号，临时 systemd 单元监听 5188/5313；生产服务、生产库与生产账号全程未动，验证后清理。`tools/ui-perf/hotkeys.js` 扩展为完整演练：Alt+N（行内与页头各 +1 行、不双触发）、Enter 跳格、F2 聚焦账户、Esc 关闭下拉、Ctrl+S 公司作用域草稿与 Restore draft、有效两行平衡 TSV 粘贴、问题行 TSV（未匹配科目 + 非法金额保留并高亮、不自动补平）、可选 Ctrl+Enter 过账。Blazor `@oninput` 不保证重写 `value` 属性，往返延迟改为观测 `tz-doc-totals-panel` 重渲染。实测 **PASS**：`inputRoundTripMs` 22 ms（≤25）、Alt+N 49/48 ms、Ctrl+S 60 ms、有效/问题粘贴 41/37 ms，14 项演练断言全部为 true（含 Ctrl+Enter 过账成功跳转）；证据 `backend/.tmp/phase1-baseline/2026-12-29/perf.json`（gitignored）。
- **仍未实跑**：登录后 10 页视觉与 `coa.js`/`je.js`/`paybills.js` 仍待隔离测试环境执行；生产环境不注入测试账号。

---

## 6. P1.3 列表批量操作（只读动作，保守）

- 复用 `CitusDataGrid` 多选 + `citus-bulk-bar` 模式，扩展到：**Bills 列表、Journal Entries 列表**（与 Invoices 同构）。
- P1 只允许**只读批量**：导出选中为 CSV、清除选择、统计条数。**不做**批量过账 / 批量作废 / 批量删除（会计状态变更不在本阶段，留给 P2 审批与作业中心）。
- DoD：3 个列表页具备多选 + 导出，选择状态刷新后清空，导出内容与当前筛选一致。

### 6.1 净室声明（P1.4 列表批量，2026-12-29 补记）

- **参考输入**：Sage 50 / QuickBooks 等公开产品文档与可观察的列表多选、CSV 导出行为，仅用于确认交互目标；CSV 序列化规则依据 RFC 4180 公开约定。
- **声明**：未使用任何参考产品源码、内部 schema、UI 文案素材或测试夹具；CSV 文本编码、导出投影、`CitusBulkBar` 与 `CitusDataGrid` 多选复选框列均为 Tralanz 独立实现。实现提交带 `Clean-Room: spec-only` trailer，护栏 G8 须为 0 命中。

### 6.2 P1.4 实施记录（2026-12-29）

- **共享导出纯逻辑**：新增 `backend/src/Citus.Ui.Shared/Business/CsvText.cs`（RFC 4180 转义、CRLF 记录、纯函数）与 `backend/src/Citus.Business.Blazor/Services/ListCsvExport.cs`（发票/账单/日记账三套投影，日期 `yyyy-MM-dd`，金额按公司 `MoneyDecimals` 以不变文化固定小数位）；`InvoicesPage` 改用共享实现，导出列与旧版一致。
- **共享批量条**：新增 `backend/src/Citus.Ui.Shared/Patterns/CitusBulkBar.razor`（选中数 + Export CSV + Clear，沿用 `.citus-bulk-bar` 样式）；三个列表页统一使用。
- **多选复选框列**：Radzen 6 多选不自动生成选择列，`CitusDataGrid` 在 `SelectionMode=Multiple` 时前置 48px 复选框列（表头全选/三态、行勾选）；多选模式下默认 `AllowRowSelectOnRowClick=false`（仅复选框切换选择，行内单据链接保持纯导航），单选页行为不变。`InvoicesPage` 因此新增可见选择列（意图内视觉变化）。
- **页面**：`InvoicesPage`、`BillsPage`、`JournalEntryPage` 均具备多选 + 导出选中 + 清除；每次加载/切换筛选后重置 `SelectedItems`，不保留跨刷新选择。
- **边界**：只读批量，不做批量过账/作废/删除；未改动任何后端 API、会计引擎或数据库（无迁移）。
- **验证**：`Tests.UI` **73/73**（原 48 + `ListBulkExportTests` 16 + `CitusDataGrid` 选择列/勾选/全选 5 + `ListBulkPageTests` 4，覆盖三页勾选→导出 CSV 内容/文件名→清除，以及 Bills 切换筛选后清空选择）；`Citus.Business.Blazor.Tests` **46/46**；解决方案 Release 构建 0 错 1 既有警告；护栏 **G1–G6 + G8 PASS**（G8 扫描 1,655 文件 0 命中）。
- **未实跑 / 待人工确认**：登录态 Playwright 与视觉门禁仍缺隔离测试账号；本轮为 `CitusDataGrid` 多选模式新增的复选框列会改变 `/invoices`、`/bills` 的页面像素（`/journal-entry` 列表不在视觉基线 11 页内），需在隔离环境用 `--allow invoices,bills` 重拍并人工确认仅新增选择列、布局未漂移。

---

## 7. P1.4 服务端分页与查询投影

### 7.1 API 契约（加法式、不破坏现有调用）

- 列表端点（CoA accounts、invoices、bills、journal entries、customers、vendors）新增可选查询参数：`page`（1 起）、`pageSize`（默认 50，上限 200）、`q`（搜索）、`sort`（白名单字段）。
- **响应体保持现有数组 JSON 不变**，另加响应头 `X-Total-Count`；不带 `page` 时行为 = 现状（全量），保证向后兼容。
- 排序稳定：统一 `(document_date desc, id desc)` / 科目 `(root_type, code, id)`，避免分页漂移。

### 7.2 页面改造

| 页面 | 改造 |
|---|---|
| `ChartOfAccountsPage` | 改服务端分页 + `q` 搜索；`_rows` 不再承载全量；种子按钮门禁改用 `X-Total-Count == 0`；父科目选择改用现有 `AccountPicker`（服务端搜索），不再依赖本地 `_rows` 同级计算 |
| `InvoicesPage` / Bills / JE 列表 | 改服务端分页 + 现有筛选参数透传 |
| Customers / Vendors 列表 | 同上（若当前为全量加载） |

### 7.3 索引（D7 已确认，迁移已落盘；隔离库 EXPLAIN 已实测并据此修正）

迁移文件：`deploy/migrations/2026-12-28-phase1-list-paging-indexes.sql`（`create index if not exists`，可 `drop index if exists` 回滚）。

**既有基线索引（不重复建）**：`accounts(company_id, root_type, code)`、`customers(company_id, display_name)`、`vendors(company_id, display_name)`、`invoices(company_id, status, invoice_date desc)`、`bills(company_id, status, bill_date desc)`、`journal_entries(company_id, source_type, source_id)`。

**隔离库实测（2026-12-28，生产 schema 只读克隆 177 表 + 135 RLS 策略；合成数据 A 公司 5,000 发票 / 5,000 账单 / 10,000 日记账 / 20,000 行，B 公司 3,000 / 3,000 / 6,000 / 12,000）**：

- **修正 1 — 第三列必须是 `created_at` 而非 `id`**：真实查询是
  `invoices order by invoice_date desc, created_at desc limit 200`（`PostgresInvoiceDocumentRepository.cs:300/312`）与
  `bills order by bill_date desc, created_at desc`（`PostgreSqlBillStore.cs:100`）。
  用 `id` 时计划仍需 `Incremental Sort`（LIMIT 200 为 0.85ms）；改为 `created_at` 后为有序 `Index Scan`、无 Sort（发票 0.35ms，账单 LIMIT 200 0.36ms；对应无索引基线 16–22ms / 7.3ms）。
- **剔除 — 日记账 recent 表达式索引无收益**：`PostgresJournalEntryReviewRepository.cs:33-83` 先 `GROUP BY` 再 `ORDER BY coalesce(...) desc, display_number desc LIMIT 50`；即使 `enable_seqscan=off`，计划仍是 `HashAggregate + top-N Sort`，索引完全未被考虑。已从迁移中删除，不预置。
- **RLS 提示（非索引缺陷）**：以 `citus_app` + `app.company_id` 真实会话执行时，租户策略里的 `current_setting(...)` 让优化器对 5,000 行公司只估算约 50 行，当前规模仍选 `Seq Scan + Sort`（发票 ~16ms / 账单 ~22ms）；这与既有索引表现一致。脱离该低估后上述两个索引被选中并消除排序。P1.5 服务端分页落地后需用生产量级数据复测；若届时仍无收益，按 `drop index if exists` 移除。
- `accounts/customers/vendors` 复用既有索引，不再新增。

**最终新增（2 个）**：

| 索引 | 定义 | 服务查询 |
|---|---|---|
| `ix_invoices_company_date_created` | `invoices (company_id, invoice_date desc, created_at desc)` | 发票列表全状态按日期倒序 + LIMIT 200 |
| `ix_bills_company_date_created` | `bills (company_id, bill_date desc, created_at desc)` | 账单列表按日期倒序 + 分页 LIMIT |

**验收**：`EXPLAIN (ANALYZE, BUFFERS)` 确认与真实排序一致并消除 Sort；无收益索引不保留（已执行）。

**2026-12-31 生产克隆复测（回填，详见 `P1-SIGN-OFF.md` §7 与 `P2-SIGN-OFF.md` §7.4）**：在隔离克隆库 `citus_p27_ui`（生产 `0.00.00.EY` 同源数据：accounts 382、journal_entries 8,557、ledger_entries 23,089；invoices/bills/customers/vendors 生产 0 行，按 §7.3 方法合成 5,000/3,000 行）以 `citus_app` + `app.company_id` RLS 会话（30 次 `EXPLAIN (ANALYZE, FORMAT JSON)`）复测：accounts / customers / vendors / invoices / bills 列表 count/page/deep/搜索 p95 全部 ≤46 ms（达标）；两个 D7 索引在 RLS 会话下仍未被选中（`Seq Scan + top-N Sort`，与上述 RLS 估算预判一致），去留待负责人决定；**JE review 列表（`ListRecentPageAsync`）p95 460 ms（page1）、2.86 s（offset 450）、17.33 s（offset 4000）未达 100 ms 目标**——根因为 `ledger_entries` 无 `journal_entry_id` 前导索引，相关子查询按输出行做 23k 行 Seq Scan，且 OFFSET 增大时逐行执行 SubPlan；已登记为 P3 首批修复项（新增覆盖索引或 SQL 改写，需 D7 审批）。

### 7.4 净室声明（P1.5 服务端分页，2026-12-29 补记）

- **参考输入**：仅公开的分页/搜索交互约定（页码 1 起、`pageSize` 上限、`X-Total-Count` 风格的集合总数响应头、ILIKE 转义语义）与 RFC 4180 / 本仓库 §7 规格；不涉及任何参考产品内部实现。
- **声明**：未读取、复制或翻译参考产品源码、内部 schema、UI 文案或测试夹具。`ListPaging`、`PagedList<T>`、`CitusPager`、六个存储的 `ListPageAsync` SQL 与页面改造全部为 Tralanz 独立实现；提交带 `Clean-Room: spec-only` trailer，G8 须为 0 命中。

### 7.5 P1.5 实施记录（2026-12-29）

- **共享分页原语**：`backend/src/SharedKernel/Persistence/ListPaging.cs`（`PagedResult<T>`、`ListPageRequest`、`ListPaging.Resolve` 默认 50 / 上限 200 / 页码 ≥1、`ContainsPattern` 转义 `% _ \`）。`backend/src/Citus.Business.Blazor/Services/PagedList.cs` 读取 `X-Total-Count`，缺失时回退本页行数。
- **存储层（SQL LIMIT/OFFSET + COUNT）**：`IAccountStore`/`PostgreSqlAccountStore`、`IInvoiceDocumentRepository`/`PostgresInvoiceDocumentRepository`、`IBillStore`/`PostgreSqlBillStore`、`IJournalEntryReviewRepository`/`PostgresJournalEntryReviewRepository`、`ICustomerStore`/`PostgreSqlCustomerStore`、`IVendorStore`/`PostgreSqlVendorStore` 各增 `ListPageAsync`；`q` 走参数化 `ILIKE`（转义通配符），`sort` 仅接受白名单 token，其余回退默认稳定排序；科目默认排序用 `CASE root_type` 保持既有 UI 顺序（asset→liability→equity→revenue→cost_of_sales→expense，code，id）。发票/账单排序与 D7 索引 `(date desc, created_at desc)` 对齐并以 `id` 兜底。
- **端点（加法式）**：`/accounts`、`/invoices`、`/ap/bills`、`/journal-entries`、`/customers`、`/vendors` 增加可选 `page/pageSize/q/sort`；不传 `page` 时沿用原全量/原 `take` 逻辑；分页与旧路径都写 `X-Total-Count`，响应体仍为数组 JSON。
- **客户端**：`AccountClient`、`InvoiceClient`、`BillClient`、`JournalEntryReviewClient`、`CustomerClient`、`VendorClient` 各增 `ListPageAsync` / `GetPagedAsync`（旧方法保留）。
- **页面**：新增 `CitusPager`（`a–b of total` + Previous/Next，`PageChanged` 回调）；`CitusDataGrid` 新增 `AllowPaging`（服务端分页页传 `false`，避免双分页器）。
  - `ChartOfAccountsPage`：服务端分页 + `q` 搜索 + 根类型/显示停用筛选透传；种子按钮门禁与空态改用 `X-Total-Count == 0`（独立 `pageSize=1&includeInactive=true` 请求）；父科目选择改用 `AccountPicker`（`AllowedRootTypes` 限同根类型，服务端搜索）；抽屉预览的同级科目取自最多 200 行的服务端切片。
  - `InvoicesPage`、`BillsPage`、`JournalEntryPage`：接入服务端分页、搜索框与 `CitusPager`；加载/筛选/搜索/翻页后重置选择。
  - `CustomersPage`、`VendorsPage`：接入服务端分页、搜索框与 `CitusPager`。
- **验证**：`Tests.UI` **83/83**（新增 `ListPagingTests` 10 项：分页数学 2、`CitusPager` 1、六页服务端分页/搜索/种子门禁 7）；`Citus.Business.Blazor.Tests` **46/46**；解决方案 Release 构建 0 错 1 既有 CS8602 警告；护栏 **G1–G6 + G8 PASS**（G8 扫描 1,659 文件 0 命中）。
- **未实跑 / 待确认**：P1.5 已把 `LIMIT/OFFSET` 落到 SQL，但生产量级 `EXPLAIN` 复测（§7.3 的 RLS 估算提示）仍待在隔离库执行；登录态 Playwright 与视觉门禁仍缺隔离测试账号；受影响的列表页（`/invoices`、`/bills`、`/customers`、`/vendors`、`/chart-of-accounts`）因新增搜索框与分页条属意图内视觉变化，需隔离环境重拍并人工确认。

### 7.6 生产部署记录（0.00.00.EQ，2026-12-29）

- **范围**：把 EP 之后已提交的 P1.3（快速录入）、P1.4（列表批量只读导出）、P1.5（服务端分页与搜索）部署到 192.168.2.97；`0.00.00.EP` → `0.00.00.EQ`。
- **流程**：沿用 release 目录流（`/opt/citus/backups/release-EQ-20261229-193019`、`/opt/citus/releases/20261229-193019`）：备份 publish / env / source / `pg_dump`；同步源码；`pnpm run css:build`（app.css 命中 `citus-pager`）；`dotnet publish --no-restore` 发布 5 组件；暂存产物字符串校验（EQ 版本、六个列表搜索标记、`citus-pager`、`X-Total-Count`、分页 SQL）；D7 两迁移已应用跳过；停服切换；4 健康端点通过；`/`、`/journal-entry/new`、`/invoices`、`/bills`、`/chart-of-accounts` 页面冒烟 200；写入 `CITUS_APP_VERSION=0.00.00.EQ`。
- **首次尝试**：在暂存校验阶段因脚本误将 `citus-pager` 断言到 `Citus.Business.Blazor.dll`（实际在 `Citus.Ui.Shared.dll`）中止，尚未触及产品；修正校验清单后重跑成功。切换前失败不触发回滚；切换后失败会由脚本内置 rollback 恢复 EP。
- **结果**：`DEPLOY_SUCCESS 0.00.00.EQ`，4 服务 active；无新增迁移；`journal_entry_templates` 保持 0 行（生产未注入测试数据）。

---

## 8. P1.5 渲染与首屏优化

| 项 | 现状问题 | 设计 |
|---|---|---|
| ShellState 全局重渲染 | `BusinessShellState.OnChanged` 无分类，任何变更都可能驱动壳层/页面重渲染（`ShellState.OnChanged` 在 Company/ModuleFlags/导航多处触发） | 增加变更类别（`CompanyChanged / ModuleFlagsChanged / NavChanged / ThemeChanged`），订阅方按需响应；保留 `OnChanged` 兜底向后兼容。只改 `State/BusinessShellState.cs` + 订阅点，不动 API |
| 并行取数 | 页面首载串行拉多个独立数据源 | 独立请求 `Task.WhenAll`；下拉/字典项按「公司级 + 版本」做组件内缓存 |
| 行渲染稳定性 | JE/发票行编辑重渲染（无稳定 `@key`） | 行组件加稳定 `@key`（行 id），仅变更行重渲染 |
| 长列表 | 分页后单页 ≤50 行，Radzen 表格仍全渲染 | 先分页，只有实测需要才用 `Virtualize` |
| 登录首屏 | 冷 248ms / 温 152ms，已优于目标 | **冻结**：只允许不回归（阈值 <300/<200），不投入优化 |

**测量**：`tools/ui-perf/` 统一脚本；记录 FCP、TTFB、DOM 节点数、页面可交互时间，输出 `perf.json` 与上一基线对比。

### 8.1 净室声明（P1.6 渲染与首屏，2026-12-29 补记）

- **参考输入**：仅公开的 Blazor Server 渲染/组件生命周期与事件通知模式、通用 UI 缓存（按作用域隔离、带版本失效）与浏览器性能指标（FCP / TTFB / DOM Interactive）常识；不涉及任何参考产品内部实现。
- **声明**：未读取、复制或翻译任何参考产品源码、内部 schema、UI 文案或测试夹具。`ShellChangeKind` 分类事件、`CompanyDictionaryCache`、各页面并行取数与行键维护均为 Tralanz 独立实现；提交带 `Clean-Room: spec-only` trailer，护栏 G8 须为 0 命中。

### 8.2 P1.6 实施记录（2026-12-29）

- **ShellState 分类事件**：`BusinessShellState` 新增 `[Flags] ShellChangeKind`（`CompanyChanged / ModuleFlagsChanged / NavChanged / ThemeChanged`（保留）/ `SessionChanged`）与 `Changed` 事件；**保留 `OnChanged` 兜底兼容**。所有变更方法改为经 `Notify(kind)` 同时触发 `Changed` 与 `OnChanged`；订阅点按需过滤：`BusinessNavMenu`（ModuleFlags/Nav/Session）、`CreateNewButton`（ModuleFlags/Session）、`MainLayout`（Company/Session）、`CompanyProfilePage`（Company）。未改任何 API / 会计路径。
- **公司级 + 版本缓存**：新增 `Services/CompanyDictionaryCache`（DI scoped，随 circuit 隔离），键为 `(companyId, version, key)`；`version` 在公司切换（监听 `CompanyChanged`）或显式 `Invalidate()` 时递增并清空条目；并发调用共享同一加载任务，失败加载不缓存。接入：JE 新建（税务集/币种配置/全部科目）、发票编辑器（商品/科目/UoM/销售税集）、账单新建（供应商/科目/采购税码与税集/付款条件/商品）、`AccountPicker`（启用科目表）；`ChartOfAccountsPage` 在新增/编辑/启用停用/锁定/模板种子成功后 `Invalidate()`，避免缓存陈旧。
- **并行取数**：`JournalEntryCreatePage` 税务集不再先于其余默认值串行等待（与单号/币种/模板/科目同一并行批次）；`InvoiceEditor` 四个字典请求 `Task.WhenAll`，新单的 `PeekNextNumber` 与预填并行；`BillCreatePage` 编辑单的 `GetByIdAsync` 与六个字典请求并行；`JournalEntryPage` 健康探针与分页请求并行。`ChartOfAccountsPage` 的页数据/公司科目总数并行（P1.5 已具备）。
- **行渲染稳定 `@key`**：JE 行、发票行新增并行行键列表（`_lineKeys`，随 `Append/Insert/Remove/Replace` 同步），`<tr @key="...">` 使用稳定行键；发票行键经 `InvoiceLineGrid.RowKeys` 传入；账单单行 `LineDraft` 为原地可变对象，直接 `<tr @key="line">`。编辑单行不再重建其余行的 DOM / 焦点。
- **测量扩展**：`tools/ui-perf/perf-lib.js` `collectTimings` 增补 `domInteractiveMs`；`coa.js` / `je.js` / `paybills.js` 记录 `interactiveMs`（ready selector 出现且 DOM 稳定）、`fcpMs`、`ttfbMs`、`domNodes`；`login.js` 记录 `domInteractiveMs`。`run.js` 仍合并写入同一 `perf.json` 并计算相对上一基线（此处为 EQ 基线）的 `deltas`。
- **隔离环境 A/B 实测**（192.168.2.97，`/opt/citus/e2e-p16`；EQ 基线与 P1.6 同机同库同账号先后运行，数据库 `citus_p16_e2e` 为生产克隆 + 合成账号，端口 5314/5189 与 5313/5188；服务进程预热后测量；验证后已全部清理，生产 4 服务 active、端口关闭、生产库未动）：

  | 场景 | EQ 基线（P1.5） | P1.6 | 变化 | 预算 |
  |---|---|---:|---:|---:|---|
  | 登录 FCP 冷 / 温 | 232 / 156 ms | 240 / 120 ms | +8 / −36 ms | ≤300 / ≤200 |
  | CoA 首载 | 1375 ms | 1337 ms | −38 ms | ≤600（未达，解释见下） |
  | JE 首载 | 1832 ms | 1434 ms | **−398 ms（−21.7%）** | ≤600（未达，解释见下） |
  | PayBills 切换 | 489 ms | 496 ms | +7 ms | ≤500（通过） |
  | 输入往返（hotkeys） | 23.7 ms | 20.9 ms | −2.8 ms | ≤25（通过） |
  | hotkeys 全量演练断言 | 通过 | 通过（Alt+N/Enter/F2/Esc/Ctrl+S/粘贴/Ctrl+Enter 全部 true） | — | 通过 |

  - 证据：`backend/.tmp/phase1-baseline/2026-12-29/perf-p16-ab.json`（gitignored，`previous` 为 EQ、含 `deltas`）。
  - **未达标解释**：隔离 VM 上 CoA/JE 首载耗时主要由 Blazor Server 水合/电路建立（fcp ≈108ms、domInteractive ≈100ms，稳定等待 ≈1.3–1.4s）构成，P1.6 范围（分类事件/并行/缓存/`@key`）无法覆盖；A/B 显示 JE 显著下降、CoA 微降，均未回归。Phase 1 DoD 的 600ms 预算需后续在更接近生产的客户端/网络条件下复测或另立渲染架构项（如预渲染/交互模式调整），不在 P1.6 内扩大范围。
- **验证**：`Tests.UI` **91/91**（新增 `P16RenderingTests` 8 项：ShellState 分类与缓存复用/失效/公司切换/失败不缓存）；`Citus.Business.Blazor.Tests` **46/46**；解决方案 Release 构建 0 错 1 既有 CS8602 警告；护栏 **G1–G6 + G8 PASS**（G8 扫描 1,661 文件 0 命中）。
- **恢复/回滚**：全部为组件与服务层改动，无迁移、无 API 契约变更；可按文件 revert（`BusinessShellState` 分类事件保留 `OnChanged`，回退只需恢复订阅点；缓存/并行/行键可独立回退）。

---

## 9. 验收标准（Phase 1 DoD）与性能指标

**DoD 清单**（全部满足方可进入 Phase 2）：

- [ ] P1.0：h18/h19 转绿，L2 **1007/1007**；L3 断言 0 异常；G1–G6 PASS；改动仅 ControlStore + 测试
- [ ] bUnit 工程入库并进入 L1 清单（新增用例 ≥ 覆盖 §4 的 5 类目标）
- [ ] `tools/ui-perf/` 与 `tools/ui-visual/` 入库，结果可复现；`visual-baseline` 对比通过
- [ ] 单据骨架分类收口完成：待迁 2 页迁完；panel 页有明确「不迁」理由清单
- [ ] 快速录入：全局快捷键层、JE 行网格键盘、分录模板、重复上次、Excel 粘贴（各自有测试/演练证据）
- [ ] 列表批量：Invoices/Bills/JE 三处只读批量导出
- [ ] 服务端分页：CoA / Invoices / Bills / JE 列表均服务端分页；带兜底全量路径不变
- [ ] 性能：CoA <600ms、JE <600ms、页面切换 <500ms、登录 FCP <300/<200、输入往返 ≤25ms（见下表）
- [ ] 生产零变更（未获另行批准不部署）；隔离库清理完毕；无新增 G1–G6 违规（G3 无新增 inline ALTER）
- [ ] 回滚锚点与 `pg_dump`（若 D7 迁移上线）记录完整

| 指标 | P0 实测 | Phase 1 目标 | 测量方法 |
|---|---|---|---|
| 登录 FCP 冷 / 温 | 248 / 152ms | <300 / <200ms（不回归） | `tools/ui-perf/login.js` |
| CoA 首载 | 1259ms | **<600ms** | `tools/ui-perf/coa.js` |
| JE 首载 | 949ms | **<600ms** | `tools/ui-perf/je.js` |
| PayBills 切换 | 866ms | **<500ms** | `tools/ui-perf/paybills.js` |
| 输入往返（LAN） | 25–29ms | ≤25ms | 现有轮询法 |
| 列表分页查询（2k 行/公司） | 未测 | SQL p95 <100ms | 隔离库 `EXPLAIN (ANALYZE, BUFFERS)` |

**签署结果（2026-12-29）**：见 `P1-SIGN-OFF.md` — **有条件通过（PASS WITH EXCEPTIONS）**：功能、测试、护栏、D7 与获批部署已完成；CoA/JE 首载 600ms 未达、登录态视觉复核、生产量级 `EXPLAIN`、P1.1 后全量 L2 登记为例外，需在 Phase 2 首批前收口或书面接受。

---

## 10. 实施任务分解（按顺序）

| 任务 | 内容 | 依赖 | 交付物 | 验证 | 回滚 |
|---|---|---|---|---|---|
| **P1.0-pre** | 提交 Phase 0 工作区改动（文档/护栏/版本/夹具），复核 G6 | — | 1 个 Phase 0 提交 | `git status` 干净；G6 一致 | 不适用 |
| **P1.0** | h18/h19 修复（§3） | P1.0-pre | ControlStore 改动 + 测试 | 隔离库 L2 1007/1007；L3 0 异常 | 单文件 revert |
| **P1.1** | bUnit 工程 + Playwright 脚本入库（§4） | P1.0-pre | `src/Tests/UI/`、`tools/ui-perf/`、`tools/ui-visual/` | 新工程入 L1；脚本跑通并产出 `perf.json` | 删除新目录 |
| **P1.2** | 单据骨架收口（§5.1） | P1.1 | 2 页迁移 + token 收敛 | 视觉 diff 仅意图页；bUnit 冒烟 | 逐页 revert |
| **P1.3** | 快速录入（§5.2/5.3，含 D7 迁移） | P1.1；D7 已确认（迁移已出） | hotkeys JS、JE 行网格、模板表+UI、重复/粘贴 | 单测 + Playwright 演练；隔离库迁移重放 | 迁移 drop；功能开关/逐提交 revert |
| **P1.4** | 列表批量（§6） | P1.1 | Bills/JE 多选导出 | 导出内容断言 + 视觉 | 逐页 revert |
| **P1.5** | 服务端分页（§7） | P1.1；D7 索引（如需） | API 参数 + 4–6 列表页改造 | `X-Total-Count` 一致；EXPLAIN；性能目标 | API 参数缺失时退回全量；索引 drop |
| **P1.6** | 渲染与首屏（§8） | P1.2–P1.5 | ShellState 分类、并行取数、@key | 性能对比不回归 | 逐提交 revert |
| **P1.7** | 阶段签署 `P1-SIGN-OFF.md` | 全部 | 签署单 + 证据摘要（已完成，2026-12-29，有条件通过） | DoD 逐项勾选并登记例外（§4） | — |

---

## 11. 风险、回滚与迁移纪律

| 风险 | 等级 | 对策 |
|---|---|---|
| h19 判定式与分配式再次漂移 | 中 | 单一 SQL 片段常量，两处共用；新增负差异/部分核销/缺失数量用例锁死 |
| h18 顺序调整改变错误消息，影响前端提示 | 低 | 仅 `clearing_stale` 场景消息由 journal 文案变为 clearing 文案（更贴合状态）；无前端依赖该文案；测试锁定 `not eligible for clearing` |
| 服务端分页破坏 CoA 种子门禁 / 父科目候选 | 中 | 门禁用 `X-Total-Count`；父科目改用 `AccountPicker`；逐页对比视觉 |
| 全局快捷键与浏览器/输入法冲突 | 中 | 只拦截显式注册组合；输入框内不拦编辑键；Playwright 按键矩阵验证 |
| D7 迁移被误扩大 | 中 | 迁移只允许「新建表/索引」，评审逐句核对；G3 阻断 inline ALTER；生产部署另行批准 |
| 视觉回归噪声导致误判 | 低 | 同环境同视口同字体；阈值 + 人工确认意图页 |
| UI 改动牵动会计逻辑 | 高 | 严禁改 Posting/引擎/写入契约；P1.0 后任何会计相关 diff 需单独评审 |
| 并发/批量粘贴产生异常录入 | 中 | 粘贴仅填充草稿并高亮未解析行；过账仍由后端校验 |

**迁移纪律**：`deploy/migrations/YYYY-MM-DD-*.sql`；幂等；先 `pg_dump` 再应用（生产部署时）；回退语句写入同文件注释；P1 期间只在隔离库验证。

---

## 12. 附录：关键文件索引

| 类别 | 位置 |
|---|---|
| 缺陷点 | `backend/src/Citus.Accounting.Infrastructure/Persistence/PostgresReceiptGrIrApSettlementControlStore.cs`（L356–462 / L668–767 / L1446–1519） |
| 相关测试 | `backend/tests/Citus.Accounting.IntegrationTests/PostgreSqlReceiptInventoryCostLayerEmissionIntegrationTests.cs`（h18 L889 / h19 L1127） |
| JE UI | `backend/src/Citus.Business.Blazor/Components/Features/JournalEntry/JournalEntryCreatePage.razor`、`wwwroot/js/citus-journal-entry.js` |
| CoA | `backend/src/Citus.Business.Blazor/Components/Features/ChartOfAccounts/ChartOfAccountsPage.razor`、`AccountPicker.razor`、`Services/AccountClient.cs` |
| 发票/列表 | `Components/Features/Invoices/InvoicesPage.razor`、`Services/InvoiceClient.cs`、`Citus.Accounting.Api/Endpoints/InvoiceCreditNoteEndpoints.cs` |
| 壳层与样式 | `State/BusinessShellState.cs`、`Citus.Ui.Shared/Styles/{tokens.css,shell.css}` |
| 测试/性能工具 | `backend/.tmp/phase0-baseline/2026-12-27/l4_login_perf.js`（现有方法样本，待入库到 `tools/ui-perf/`） |
| 视觉基线 | `visual-baseline/`（22 PNG） |
| 前置签署 | `P0-SIGN-OFF.md`、`TRALANZ_PHASE0_DESIGN.md` |
| 权威与主计划 | `TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md`、`TRALANZ_ERP_FUNCTIONAL_PLAN.md` §3.2/§6/§7.2/§8 |

---

*文档结束。确认后按 §10 顺序执行：先提交 Phase 0 交付物，再做 P1.0（h18/h19），随后 P1.1–P1.6。*

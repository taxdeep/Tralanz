# Tralanz ERP 整体升级功能计划书
## ——对标 ERPNext 16/17 的全域功能矩阵与自主架构设计

| 项目 | 内容 |
|---|---|
| 文档编号 | TRALANZ-PLAN-2026-12-26-ERP |
| 产品名 | **Tralanz**（代码内历史前缀 `Citus.*` / `citus_*` 按 `NAMING_WHITELIST_REFACTOR_PLAN.md` 渐进迁移） |
| 基准日期 | 2026-12-26 |
| 文档性质 | 功能规划 / 架构蓝图（**本阶段不修改任何代码、数据库或配置**） |
| 权威关系 | 继承 `TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md` 的不可变原则；本文件是「ERP 全域升级」的实施方案，冲突时以权威文档中会计正确性与公司隔离原则为准 |
| 主要参考 | ERPNext v16.0 / v16.50 / v16.60（已发布）+ v17 develop 方向；Sage 50、QuickBooks Online/Desktop；NetSuite；Odoo |
| 当前版本 | `VERSION = 0.00.00.EO`（生产服务器 192.168.2.97 上一已部署版本为 `0.00.00.EF`） |

---

## 0. 执行摘要

Tralanz 目前是一套**会计正确性优先、核心财务引擎已相当扎实**的 `.NET 10 + PostgreSQL + Blazor Server` 财务系统：GL / AR / AP / FX 重估 / 多账簿 / 销售税 Box 级申报 / 银行对账 / 库存 Phase D / 任务与 UnitySearch 均已落地，并有完整的实测 UI 与性能基线。它的短板不在财务深度，而在**业务域广度**与**企业级扩展/交付形态**：缺少 ERPNext 式的制造、HR、项目、资产、质量、CRM、POS、门户等环绕模块，也缺少 Odoo 式的模块清单/元数据扩展机制与 NetSuite 式的企业级多维分析与合并报表体系。

本次升级的目标不是「把 Tralanz 改造成 ERPNext」，而是：

> **以 Tralanz 现有高精度财务核心为唯一会计真相源，按 ERPNext 16/17 的业务域覆盖度补齐全域功能，吸收 Sage 50 / QuickBooks 的录入效率、NetSuite 的企业财务与多组织架构、Odoo 的模块化扩展能力，最终形成一套自主设计、可验证、可渐进交付的 Tralanz ERP。**

三条核心结论：

1. **功能等价，不追求底层一致**。ERPNext 的 DocType/Frappe 元数据模型、Python/Worker 架构、MariaDB 存储不做照搬；只保证「业务语义等价 + 会计结果正确 + 关键操作路径可达」，并明确四级等价边界（§1.1）。
2. **以「财务核心 + 业务扩展环」最优架构推进**。新增业务域全部通过统一的 Posting Engine / FX Engine / Tax Engine / Numbering Engine 入账，禁止业务模块自算汇率或直写 `journal_entries`。这是 NetSuite「一套账、多业务流」与 Tralanz 现有权威原则的交汇点。
3. **分期交付、存量零破坏**。Phase 0–6 按依赖顺序推进；现网 `0.00.00.EO` 的所有会计规则、UI 操作习惯、P1–P8 UI 优化与 R1–R5 FX 重构成果全部保留，新增能力以模块开关（company module flags）灰度启用。

**本计划书需要你拍板的 6 项决策**见 §8；确认后即可进入详细设计（DDD 领域模型 + 数据库迁移 + 逐模块契约）。

---

## 1. 对标原则与版本基准

### 1.1 等价性定义（四级，明确不做第 4 级）

| 级别 | 含义 | 本次是否要求 | 说明 |
|---|---|---|---|
| L1 业务语义等价 | 同一业务事件在系统内产生相同的会计结果、单据状态与合规口径 | **必须** | 例如 Sales Invoice ↔ `invoices` + `journal_entries`；Depreciation ↔ 折旧凭证 |
| L2 操作体验等价或更优 | 用户能完成同样的关键操作，且路径不更长；录入效率不低于 Sage 50 / QuickBooks | **必须** | 允许 UI 形式不同；键盘优先、批量、快速录入优先 |
| L3 数据结构/概念对齐 | 概念可映射、可导入导出、术语可互译（附录 B 映射表） | **建议** | 服务于数据迁移与生态互通，不要求表名/字段一致 |
| L4 底层行为完全一致 | 与 ERPNext 相同的 DocType 元数据、Python hooks、权限位模型、URL 路由、数据库引擎 | **明确不做** | 「按照之前的讨论，不追求非必要的底层行为完全一致」；照搬会破坏 Tralanz 已验证的会计引擎与 DDD 分层，且无业务收益 |

**等价性判定规则**：若某个 ERPNext 能力与 Tralanz 现有会计不变式冲突（例如 ERPNext 允许在部分场景下由库存模块直接生成与 GL 不一致的凭证），以 Tralanz 的「后端唯一权威 + 不可变已过账分录」为准，采用**语义等价但实现更严格**的方案。

### 1.2 四个参考系统的取长边界

| 参考 | 取什么 | 不取什么 |
|---|---|---|
| **ERPNext 16/17**（主参考） | 全域业务域清单与单据生命周期、Workspaces/模块导航思想、低代码自定义字段与工作流、报表模板与 Insights 看板、数据导入向导、打印格式设计器 | Frappe 元编程模型、MariaDB、Python 运行时、内置 CRM 的 v17 弃用路线、地区性法规（印度 TDS/GST 等） |
| **Sage 50** | 专业会计操作习惯：快速日记账录入（ Repeat/Recurring、记忆分录、分段科目）、批处理、期末结账向导、总账钻取到原始单据、审计追踪 | 桌面客户端形态、本地单机数据库、老旧配色与交互 |
| **QuickBooks** | 录入易用性：Bank Register 与 QuickBooks 风格 Bank Reconcile（已完成）、表单式快速录入、客户/供应商 360 概览、开单-收款-核销一步到位、报表导出 PDF/Excel、日期格式可配置（已完成） | 弱库存/弱制造、多用户并发与权限粒度不足、封闭扩展 |
| **NetSuite** | 企业级业务架构：OneWorld 式多公司/多子公司/多账簿/合并抵销、多维（部门/地点/项目/类别）核算、SuiteScript 式扩展点分层、审批与权限矩阵、SuiteTalk 式 API 治理 | 过度配置化带来的实施复杂度、强耦合的 SuiteScript 运行时 |
| **Odoo** | 模块化与扩展能力：模块 manifest（依赖、安装/升级/卸载、数据种子）、`ir.ui.view` 式视图继承、自定义字段/模型扩展、自动动作与服务端动作、应用商店式可选模块 | 单体 ORM 强耦合、高频重写导致升级痛点、Python 运行时 |

### 1.3 ERPNext 16/17 版本现实（矩阵基准说明）

截至 2026-12-26 的公开事实：

- **ERPNext v16.0.0** 于 2026-01-12 发布，最新补丁线 `v16.64.0`（2026-12-17），支持计划至 2029 年底；这是**可实际核对的唯一稳定大版本**。
- **v16.50（2026-10）→ v16.60（2026-11）→ v16.70（计划 12 月）** 转为月度大版本节奏，把大量原以为属于 v17 的能力直接落在 v16.x 以避免破坏性变更：新导航（App → Dock → Module Sidebar）、内置打印格式设计器、DocType Settings 整合对话框、Insights 驱动仪表盘、客户/供应商 Overview 表单、分步导入向导、增强 Ctrl/Cmd+G 全局搜索、重构 Projects 表单、v16.60 新增 10 套标准打印格式与 Day Book。
- **v17 尚未发布**（`develop` 分支），官方未定发布日期（社区预期 2027 年底随 v15 EOL）；已确认方向包括：Desk v2、Studio 并入 Framework、PostgreSQL 实验性支持、库存账本重构、Pricing Scheme 替代 Pricing Rule、Projects SPA、Studio 构建的客户/供应商门户、**内置 ERPNext CRM 模块计划移除**（转为独立 Frappe CRM 应用）。
- **HR/薪资**自 v15 起已从 ERPNext 仓库拆分为独立 Frappe HR（HRMS）应用；**CRM** 正在拆分。因此本矩阵以「ERPNext + 官方配套应用（HRMS / Frappe CRM / Helpdesk）」作为**完整 ERP 业务能力参照**，并在矩阵中标注归属。

**规划约束**：不把任何 v17 未发布行为写死为依赖；采用「v16.0 + v16.50/16.60 已发布能力为基线，v17 方向为架构预留」的策略。这样 Upstream 变动不会导致 Tralanz 方案返工。

### 1.4 与现有权威文档的关系与纠偏

`TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md` §21.1 定义的官方侧边栏为 Core / Sales & Get Paid / Expense & Bills / Accounting / Settings，并显式禁止顶级 Contacts / Banking。但当前代码 `BusinessShellState.NavigationSections` 实际包含 **Core / Tasks / Sales & Get Paid / Expense & Bills / Warehouse / Banking / Accounting / Settings** 8 组（其中 Banking、Warehouse、Tasks 已上线并有真实业务）。

**本计划书的治理决定**：以**实际业务语义**为准，承认 Banking / Warehouse / Tasks 的既成事实，将权威文档 §21.1 纳入 Phase 0 的文档修订清单；同时保留「禁止顶级 Contacts、Reports 归属 Accounting」两条仍有效的约束。这体现了「不为了文档完美而破坏现有用户操作习惯」。

---

## 2. Tralanz 现状盘点（代码与数据库实证）

### 2.1 技术栈与部署形态

| 层 | 现状 |
|---|---|
| 运行时 | .NET 10 (`net10.0`)，C# DDD 分层 |
| 数据库 | PostgreSQL 16（生产 Debian 13 / Ubuntu 24.04 脚本；`citus_*` 标识符不重命名） |
| 业务前端 | Blazor Server (`InteractiveServer`) + Radzen.Blazor 6.x + Tailwind v4 + oklch Design Tokens + Tabler Icons；`Citus.Business.Blazor` + `Citus.Ui.Shared` |
| 管理前端 | `Citus.SysAdmin.Blazor`（租户/首个公司开通、SysAdmin 控制） |
| 服务 | `Citus.Accounting.Api`、`Citus.SysAdmin.Api`、`Citus.Gateway`、`Citus.ConsoleApp`；4 个 systemd 服务，nginx 反代 |
| 白名单结构 | `Engines/{FX,Numbering,Posting}`、`Modules/{AP,AR,GL,Company,CompanyAccess,Reports}`、`Infrastructure/PostgreSQL`、`SharedKernel` 已建立；旧 `Citus.*` 项目待结构性迁移 |
| 会话/隔离 | 登录态存 sessionStorage（按标签页隔离）；公司级隔离 + RLS 迁移 + 权限注册表/预设 + 公司模块开关 `company_module_flags` |

### 2.2 已实现业务域与页面（按真实路由）

| 域 | 已实现页面 / 能力 |
|---|---|
| 总览 | `/dashboard`、`/sales-overview`、`/expense-overview` |
| 会计核心 | `/journal-entry`、`/journal-entry/new`、`/journal-entry/review/{id}`、`/chart-of-accounts`、`/settings/accounting-periods`、`/settings/year-end-pre-close` |
| 销售应收 | `/customers`、`/customers/{id}`、`/quotes`(new/edit/detail)、`/sales-orders`(new/edit/detail)、`/invoices`(new/edit/detail)、`/sales-receipts`、`/receive-payment`、`/credit-memos`、`/refund-receipts` |
| 采购应付 | `/vendors`、`/vendors/{id}`、`/purchase-orders`(new/edit/detail/convert-to-expense)、`/bills`(new/edit/detail)、`/expenses`(new/detail/overview)、`/pay-bills`、`/vendor-credits` |
| 银行与现金 | `/banking/register`、`/banking/register/{id}/reconcile`、`/banking/reconciliation/{id}/report`、`/reconciliation`（QuickBooks 风格对账）、`/bank-deposits`、`/bank-transfers` |
| 库存/仓储 | `/items`、`/company/warehouses`、`/company/inventory/activate`、`/company/inventory/cogs-postings`、`/company/inventory/drop-ship-clearing`；表：`inventory_items`、`inventory_warehouses`、`inventory_documents`、`inventory_ledger_entries`、`inventory_cost_layers`、`inventory_layer_consumptions`、`item_warehouse_balances`、`boms`、`bom_lines`、`units_of_measure` |
| 税务 | `/settings/tax-rates`、`/settings/tax-return`、`/tax-returns`；表：`sales_tax_codes`、`sales_tax_code_components`、`sales_tax_jurisdictions`、`sales_tax_registrations`、`sales_tax_reporting_boxes`、`sales_tax_return_adjustments`、`document_line_sales_tax_snapshots`、`tax_code_sets` |
| 任务 | `/tasks`、`/tasks/new`、`/tasks/{id}`、`/tasks/reports/margin`；`task_lines`、工时/可计费联动 |
| 报表 | `ReportCatalog` 10 张：P&L、Balance Sheet、Trial Balance、Journal、AR Aging Summary/Detail、Customer Statement、AP Aging Summary/Detail、Vendor Statement；均已支持 PDF/Excel 导出 |
| 设置 | `/settings` 及 currencies / date-format / fiscal-year / money-decimals / numbering / invoice-templates / payment-terms / modules / permissions / audit-logs / profile；`/account/companies` |
| 平台能力 | UnitySearch（全局搜索 + 查询意图缓存 + pgvector/trgm）、`unityAI` 四层架构设计、QuickBooks Journal Import 批次、公司级日期格式、审计日志、MFA、通知派发 |

### 2.3 核心引擎与账簿现状

- **单一过账入口**：`Engines.Posting` + `journal_entries` / `journal_entry_lines` / `ledger_entries`，配合 `ar_open_items` / `ap_open_items` / `settlement_applications` 实现开项核销控制。
- **FX 引擎**：`Engines.FX` + `company_fx_rate_snapshots`（历史快照不可变）、`system_fx_market_rates`、`company_fx_rate_snapshots`、`fx_revaluation_batches`、`company_books` 与 `company_book_governed_change_requests`；已完成 R1 + F3 + R5 的账龄 CTE 加重估专项审计与重构。
- **多账簿治理**：`company_books`、`company_book_governance_signals`、`company_book_remmeasurement_policies`、`company_chart_template_bindings`；支持 IFRS / US GAAP / ASPE 友好策略。
- **编号引擎**：`Engines.Numbering` + `company_numbering_sequences`、`platform_entity_number_sequences`、`company_entity_number_sequences`（实体号与显示号分离）。
- **会计不变式**：已过账分录不可变、void/supersede 血缘、分录编辑生成 adj/supersede 链、已用科目禁止改本位币、汇率与日期在 supersede 链上继承、后端为最终核算唯一权威。这些是本次升级的**硬边界**。

### 2.4 UI/UX 与性能基线（实测，非推测）

来源：`AUDIT_UI_UX_REPORT.md`、`AUDIT_UI_UX_PROBLEM_LIST.md`、`AUDIT_UI_UX_PERF_BASELINE.md`（Playwright 1.66 + Chromium，服务器 192.168.2.97 本机回环）。

| 指标 | 基准 | P6 后 | 目标 |
|---|---|---|---|
| 登录页 FCP（冷 / 温） | 476ms / 276ms | **348ms / 220ms** | <300ms / 已达 |
| Chart of Accounts 整页加载 | 1407ms / 4305 节点 / 476 按钮 | **1259ms / 1655 节点 / 50 行 / 100 icon 按钮** | <800ms（未达，瓶颈在 API 拉全量账户 + 电路初始化）|
| Journal Entry 首载 | 949ms / 1270 节点 | — | <600ms |
| Pay Bills 切换 | 866ms / 1101 节点 | — | <400ms |
| 输入往返（局域网） | 25–29ms | 达标 | ≤25ms |

**已确认的结构性缺口**：两代单据架构并存（`tz-doc-*` 12 页 vs `citus-panel` 的 PayBills/ReceivePayment）、标签/头部/Focus 多套实现、数字对齐靠手写、键盘操作仅 8 个 picker、列表无批量操作、无 bUnit 组件测试与 Playwright 视觉回归、`shell.css` 4928 行。

### 2.5 现状能力缺口总览（相对 ERPNext 全域）

| 缺口类别 | 具体缺口 |
|---|---|
| 业务域缺失 | 制造（BOM 计算/MRP/工单/工序/委外）、HR 与薪资、项目（Project→Task→Timesheet→计费）、固定资产与折旧、质量管理、CRM 线索/商机、POS、客户/供应商门户、帮助台/工单、订阅与自动重复 |
| 单据生命周期深度 | 无 Delivery Note / Packing Slip / Material Request / RFQ / Supplier Quotation / Proforma Invoice / Blanket Order / Stock Entry / Landed Cost Voucher |
| 财务深度 | 无预算与预算控制、合并试算表/合并报表与抵销、部门/地点/项目多维核算、自定义公式财务报表模板、现金预测、固定资产折旧过账、员工报销与预支 |
| 扩展能力 | 无模块 manifest 元数据、无自定义字段/自定义视图继承、无低代码工作流/审批引擎、无插件化扩展点与版本化升级机制、无开放 API/Webhook 目录 |
| 平台体验 | 无分步数据导入向导、无打印格式可视化设计器、无嵌入式 BI 仪表盘、无批量单据操作、无企业级全文检索过滤分面 |

---

## 3. 功能矩阵：Tralanz × ERPNext 16/17（互相覆盖）

### 图例与判定口径

| 标记 | 含义 |
|---|---|
| ✅ **已覆盖** | Tralanz 已实现，业务语义与 ERPNext 对应能力等价或更严格 |
| ◐ **部分覆盖** | 已有基础表/页面/子流程，但缺少关键闭环或深度 |
| 🆕 **规划新增** | 本次升级明确建设（标注实施阶段 P0–P6） |
| ⛔ **非目标** | 明确不做，附理由 |
| ⚠️ **待核验** | 现有实现深度需代码级复核后定级 |
| `ERPNext` 列 | 标注能力归属：`v16`、`v16.50/60`、`v17-develop`、`HRMS`、`Frappe CRM / Helpdesk` |

> **互相覆盖的含义**：§3.1–§3.15 验证「ERPNext 有的，Tralanz 全覆盖或有明确非目标结论」；§3.16 反向验证「Tralanz 有而 ERPNext 弱/无的，继续作为差异化能力保留」。

---

### 3.1 平台与框架层

| 功能域 | ERPNext 16/17 能力 | 归属 | Tralanz 现状 | 目标状态 | Tralanz 实现策略 |
|---|---|---|---|---|---|
| 多公司/多组织 | Company、多子公司、公司级隔离 | v16 | `companies`、`company_memberships`、RLS、公司会话上下文 | ✅ | 保持，Phase 3 扩展集团/母子公司层级 |
| 多账簿/会计准则 | 多账簿与会计维度 | v16 部分 | `company_books` + 治理信号 + IFRS/US GAAP/ASPE 策略 | ✅ **优于** | 保留为差异化优势 |
| 工作区/导航 | v16.50 App→Dock→Module Sidebar；v17 Desk v2 | v16.50 / v17 | 8 组业务侧边栏 + `ModuleKey` 过滤 + 可折叠 | ◐ | P0 统一导航治理，P4 引入用户可定制侧边栏/收藏 |
| 低代码元数据 | DocType、Custom Field、Property Setter、DocType Settings | v16 / v16.50 | `platform_modules` / `platform_entities` 元数据已存在但未产品化 | 🆕 P2 | Odoo 式 `ModuleManifest` + `CustomField` + `ViewExtension`（§5.5） |
| 工作流/审批 | Workflow、多级审批、Notification | v16 | 权限预设/授权已存在，无通用审批流 | 🆕 P2 | 声明式状态机 + 审批策略引擎 |
| 打印格式设计器 | 内置拖放式 Print Format Designer | v16.50 | 固定 Invoice Template + 报表 PDF 导出 | 🆕 P4 | 模板化单据打印格式（HTML/CSS + 变量绑定 + 预览），不做完全自由画布 |
| 全局搜索 | Ctrl/Cmd+G、表格化、按 DocType 过滤；Ctrl+G 增强 | v16.50 | UnitySearch（FTS + trgm + pgvector + 意图缓存） | ✅/◐ | P4 增加 DocType 分面过滤与结果表格式 |
| 数据导入向导 | 分步导入、值映射、跳过错误行、树预览、主数据带地址一次导入 | v16.60 | QuickBooks Journal Import 批次（仅 JE） | 🆕 P2 | 通用分步导入框架（CSV/Excel → 字段映射 → 校验 → 预览 → 幂等导入） |
| 报表导出样式 | Query Report 的 XLSX 样式导出 | v16.60 | 10 张报表 PDF/Excel 导出 | ✅ | 保持，P4 统一样式与模板 |
| 文件上传/预填 | 先上传单据再填表 | v16.60 | 有附件入口 `/documents/{SourceType}/{id}` | 🆕 P4 | 单据 OCR/附件智能预填（AI 层仅建议，人工确认） |
| 后台任务队列 | 带侧栏进度、取消、重试 | v16.50 | 无企业级作业中心 | 🆕 P2 | 持久化作业表 + 进度/重试/幂等 |
| 权限与角色 | Role Permission Manager、字段级 masking | v16 / v16.50 | `permission_registry` / `permission_presets` / 公司级成员权限 | ◐ | P2 增加字段级脱敏与角色模板 |
| SaaS 平台控制 | SysAdmin、订阅、维护模式、MFA | v16 | SysAdmin shell、维护态、TOTP MFA、通知配置 | ✅ | 保持 |

---

### 3.2 会计与财务核心

| 功能域 | ERPNext 16/17 能力 | 归属 | Tralanz 现状 | 目标状态 | Tralanz 实现策略 |
|---|---|---|---|---|---|
| 复式记账 / GL | GL Entry、Journal Entry、Day Book | v16 / v16.60 | `Engines.Posting` + 不可变 `journal_entries` / `ledger_entries` | ✅ **优于** | 保持单一过账入口 |
| 多币种 / FX | 多币种、汇率、重估、汇兑损益 | v16 | `Engines.FX` + 快照 + 重估批次 + 已实现/未实现 | ✅ **优于** | 已完成 R1+F3+R5；保留历史诚实 |
| 科目表 / 模板 | Chart of Accounts、国家 CoA、分组汇总 | v16 | `accounts`（树形/子科目/锁定）、模板绑定 | ✅ | P2 扩充国家 CoA 模板包（CA/US/UK/AU/CN） |
| 银行对账 | Bank Reconciliation、Payment Reconciliation | v16 | QuickBooks 风格 Bank Reconcile + Register + Deposits + Transfers | ✅ **优于** | 保持；v16.60 自定义凭证类型可按需补充 |
| 财务报告模板 | Financial Report Templates（公式驱动、多公司、IFRS） | v16 | 10 张固定报表 | 🆕 P3 | 公式驱动报表引擎 + 自定义报表模板 |
| 合并试算表 | Consolidated Trial Balance（多公司自动换算） | v16 | 无 | 🆕 P3 | 集团合并引擎 + 内部往来抵销 |
| 预算与控费 | Budget vs Actual、部门/成本中心/项目、Alert/Stop/Warn | v16 | 无 | 🆕 P3 | 预算维度 + 过账时控制策略 |
| 会计维度 | Cost Center / 项目 / 无限维度 | v16 | 无 | 🆕 P3 | 维度值表 + 分录行维度 + 维度报表 |
| 期末关账 | Period Closing Voucher、存货差异过账 | v16 | `accounting_periods` + `settings/year-end-pre-close` + 自动结存 | ◐ | P3 补齐 Period Closing Voucher 与关账检查清单 |
| 现金流量表 | Cash Flow（v16.60 累计数） | v16.60 | 未实现（仅 P&L / BS / TB / Journal） | 🆕 P3 | 间接法现金流量表 |
| 应收/应付开项 | AR/AP 账龄、付款核销、信用额度 | v16 | `ar_open_items` / `ap_open_items` / `settlement_applications` + 账龄 CTE | ✅ | 保持 |
| 销售税/增值税 | 税率、税务模板、申报 | v16 | Box 级销售税申报 + 注册/辖区/快照 | ✅ **优于** | 保持，P3 增 GST/HST/PST 多辖区组合 |
| 员工报销/预支 | Expense Claim、Advance | v16(HRMS) | 有 `expenses`（公司费用），无员工报销/预支 | 🆕 P4 | 员工报销单 + 预支核销 |
| 订阅/自动重复 | Subscription、Auto Repeat | v16 | 无 | 🆕 P4 | 周期单据生成器（P3 作业引擎之上） |
| 发票融资/贴现 | Invoice Discounting、Payment Request | v16 | 无 | ⛔ | 非当前目标；涉及外部金融机构，纳入 Phase 6 评估 |
| 现金折扣/付款条款 | Payment Terms、折扣 | v16 | `payment_terms` | ✅ | 保持，P4 补早付折扣计算 |
| 快速录入 | —（Sage 50/QB 参照） | 参照 | 已有单行/多行 JE 编辑器，无记忆分录与模板 | 🆕 P1 | 分录模板、重复上次分录、快捷键、批量粘贴导入（§5.7） |

---

### 3.3 销售与客户（Order-to-Cash）

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| 报价单 Quotation | 报价、修订版本、转 SO | v16 | `/quotes` + 修订号（2026-06-04 迁移） | ✅ | 保持，P4 补近期报价高亮 |
| 销售订单 Sales Order | SO、Backorder、预收、关闭 | v16 | `/sales-orders` + 库存 V1 的 backorder + customer deposit | ✅ | 保持 |
| 销售发票 Invoice | 税额、付款条款、寄送记录、 recurring | v16 | `/invoices` + `invoice_send_history` + 模板 | ✅ | 保持 |
| 交货单 Delivery Note | 发货、装箱单、库存出库 | v16 | 通过库存 `inventory_documents` 出库 + COGS 过账 | ◐ | P3 增加 Delivery Note 单据视图与打印 |
| 形式发票 Proforma Invoice | 预开票 | v16 | 无独立单据 | 🆕 P4 | 基于 Quote 生成，不产生 GL |
| 一揽子订单 Blanket Order | 多币种价格表、分批提货 | v16 | 无 | 🆕 P4 | 销售/采购双向 |
| 套装/促销/价格规则 | Product Bundle、Pricing Rule、Promotional Scheme；v17 Pricing Scheme | v16 / v17 | `inventory_item_prices` 基础价表 | 🆕 P4 | 价格表 + 阶梯价 + 促销规则（不依赖 v17 未定模型） |
| 客户 360 概览 | v16.60 Customer Overview（趋势、未核销付款、未结订单、额度） | v16.60 | `/customers/{id}` 基础详情 | 🆕 P4 | 客户工作台：交易、未核销、账龄、信用、联系人、附件 |
| 客户/供应商项目限定 | Party Specific Item | v16.60 | 无 | 🆕 P4 | 从客户/供应商表单维护允许物料 |
| 销售分析/趋势 | Sales Analytics、Sales Partner/Commission、Territory | v16 | `/sales-overview` | ◐ | P3 补销售分析报表、提成与区域 |
| 客户门户 | v17 Studio 门户；v16 Customer Portal | v16 / v17 | 无 | 🆕 P5 | 只读对账单/发票/付款入口（会话隔离） |
| POS | 云 POS、多门店、班次、退款 | v16 | 无 | ⛔ P5 备选 | 非当前核心；如启零售业务再独立评估 |
| 负/冻结客户 | Blocked Customer | v16 | 无 | 🆕 P4 | 信用与冻结策略 |

---

### 3.4 采购与供应商（Procure-to-Pay）

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| 采购订单 | PO、收货/开票追踪、供应商料号 | v16 | `/purchase-orders` + `purchase_order_lines` | ✅ | 保持 |
| 采购收货单 Purchase Receipt | 收货入库、GR/IR | v16 | `receipts` / `receipt_lines` + GR/IR 桥与结算批次 | ✅ | 保持（Phase D 已建） |
| 采购发票 Bill | 三单匹配、税额、付款 | v16 | `/bills` + `bill_receipt_matching_allocations` | ✅ | 保持 |
| 物料申请 Material Request | 部门请购 → PO | v16 | 无 | 🆕 P3 | 请购单 + 审批转 PO |
| 询价 RFQ / 供应商报价对比 | RFQ → Supplier Quotation → 比较表 | v16 | 无 | 🆕 P4 | 比价单与审批 |
| 到岸成本 Landed Cost | Landed Cost Voucher（含委外收货） | v16 | `receipt_grir_ap_purchase_variance_lines` 基础 | 🆕 P3 | 运费/关税分摊到入库成本与库存估值 |
| 供应商评分卡/采购分析 | Supplier Scorecard、Procurement Tracker、PO Analysis | v16 | `/expense-overview` | ◐ | P3 补供应商绩效分析 |
| 供应商门户 | v17 Studio 门户 | v17 | 无 | 🆕 P5 | 采购订单/对账/发票提交 |
| 采购费用归集 | Purchase Expense Booking、COGS vs Service Expense | v16 | `expenses` + COGS 过账 | ◐ | P3 细化采购费用分摊 |
| 供应商 360 概览 | v16.60 Supplier Overview | v16.60 | `/vendors/{id}` 基础详情 | 🆕 P4 | 与 Customer 360 对称 |

---

### 3.5 库存与仓储

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| 物料主数据 | Item、UOM、Item Group、价格、批次/序列号 | v16 | `inventory_items`、`units_of_measure`、`inventory_item_prices` | ◐ | P3 补批次/序列号与有效期 |
| 仓库与层级 | Warehouse 树、库位 | v16 | `inventory_warehouses` | ✅ | 保持，P3 补层级库位 |
| 库存台账与估值 | Stock Ledger、FIFO/Moving Average/Standard Cost | v16 / v16.60 hotfix | `inventory_ledger_entries`、`inventory_cost_layers`、`inventory_layer_consumptions`、加权平均/FIFO | ◐ | 保持现有成本模型；P3 增标准成本与差异 |
| 库存调整/盘点 | Stock Entry、Stock Reconciliation | v16 | `inventory_documents` + 差异通道（outbound/discrepancy lanes） | ◐ | P3 资产化盘点单与调整单 |
| 库存预留 | Work Order/Subcontracting 预留 | v16 | Backorder + Customer Deposit | ◐ | P3 增加订单/工单物料预留 |
| 批次/序列号追溯 | Serial & Batch Traceability Report（正/反向谱系） | v16 | 无 | 🆕 P3 | 批次谱系表 + 正反向追溯报表 |
| 库存账龄/余额 | Stock Balance、Stock Ageing | v16 | `item_warehouse_balances` | ◐ | P3 补库存账龄与库龄报表 |
| 寄售/委外入库 | Inward Subcontracting（客户提供原料） | v16 | 无 | ⛔ P5 备选 | 仅当制造模块启用后评估 |
| 库存账本重构 | v17 develop 方向 | v17 | 独立 DDD 模块，不动 | ✅ | 不跟随上游重构 |

---

### 3.6 制造与 BOM

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| BOM | 多级多版本 BOM、BOM 成本、副产品/报废、工序成本；v16 百分比 BOM | v16 / v16.60 | `boms` / `bom_lines` 已建表 | ◐ | P4 完成 BOM 计算、版本与成本卷算 |
| MRP 物料需求计划 | 独立 MRP（预测+交期+交付计划）、MPS | v16 | 无 | 🆕 P4 | 净需求计算 + 建议采购/生产单 |
| 生产工单 Work Order | WO、发料、完工入库、半成品 | v16 | 无 | 🆕 P4 | 通过库存引擎发料/入库并生成成本凭证 |
| 工序卡 Job Card | 工序、工时、半成品流转 | v16 | 无 | 🆕 P4 | 轻量工序报工 |
| 委外加工 Subcontracting | 发料、委外收货、Landed Cost | v16 | 无 | ⛔ P5 备选 | 依赖 MRP/WO 稳定后 |
| 车间看板 Plant Floor | 生产看板/报表 | v16 | 无 | 🆕 P5 | 可选 |

---

### 3.7 项目管理与任务

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| 任务与工时 | Task、Timesheet、可计费工时/费用 | v16 | `/tasks`、`task_lines`、可计费联动、毛利报表 | ✅/◐ | 保持；P4 与项目合并 |
| 项目 Project | 项目→任务→工时、预算/成本/计费、模板、树形 | v16 | 无 Project 聚合层 | 🆕 P4 | `projects` + 任务/单据/费用/库存挂接 + 项目维度过账 |
| 项目看板与总览 | v16.50 Kanban；v16.60 Overview/Costing/Budget 标签；v17 SPA | v16.50/60 | 无 | 🆕 P4 | 项目总览 + 看板 + 预算对比（自主 UI，不跟 v17 SPA） |
| 项目预算控制 | 预算告警/阻断 | v16 | 无 | 🆕 P4/P3 | 与预算引擎共用 |

---

### 3.8 固定资产与资产维护

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| 固定资产卡片 | Asset、购置、资本化、资产分类 | v16 重构 | 无 | 🆕 P4 | `fixed_assets` + 资本化从 Bill/Receipt 生成 |
| 折旧与过账 | 折旧计划、折旧凭证、累计折旧 | v16 | 无 | 🆕 P4 | 折旧引擎 → Posting Engine（含减值/处置） |
| 资产调拨/分配 | Asset Movement、Asset Allocation（按部门/成本中心） | v16 | 无 | 🆕 P4 | 与多维核算联动 |
| 资产处置/报废 | Asset Disposal、损益确认 | v16 | 无 | 🆕 P4 | 处置凭证自动生成 |
| 资产维护 | Maintenance Schedule / Visit | v16 | 无 | 🆕 P5 | 与 Helpdesk/服务模块共用 |

---

### 3.9 CRM 与销售漏斗

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| 线索/商机 | Lead → Opportunity → Quotation；Prospect、Campaign、Sales Stage、Territory、Lost Reason | v16（v17 计划移除内置 CRM，转 Frappe CRM） | 无 | 🆕 P4 | **自建轻量 CRM**，保留 Quote 链路；不依赖 ERPNext v17 拆分路线 |
| Kanban 商机看板 | Frappe CRM | 独立应用 | 无 | 🆕 P4 | 复用统一看板组件（与 Tasks/Projects 共享） |
| 客户沟通/活动 | 邮件、通话、跟进记录 | v16 / Frappe CRM | 无 | 🆕 P5 | 活动流 + 附件 + 提醒 |

---

### 3.10 人力资源与薪资（参照 Frappe HR / HRMS）

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| 员工主数据/组织架构 | Employee、Department、Designation、考勤 | HRMS | 无 | 🆕 P5 | 可选模块，与权限/成本中心联动 |
| 请假/考勤/加班 | Leave、Attendance、Leave Adjustment、Overtime、Holiday List | HRMS | 无 | 🆕 P5 | 审批流 + 假期余额 |
| 薪资与社保 | Salary Structure、Payroll、多币种薪资、补发/扣薪 | HRMS | 无 | 🆕 P5 | 工资单 → Posting Engine（薪资费用/应付/代扣） |
| 招聘/绩效 | Job Opening→Interview→Offer、Performance | HRMS | 无 | ⛔ | 非 ERP 财务升级核心目标 |
| 员工报销/预支 | Expense Claim、Advance | HRMS | 无 | 🆕 P4 | 见 §3.2 |

---

### 3.11 质量与合规

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| 质量检验 | QA Plan、Quality Inspection、Quality Template、NCR | v16 | 无 | 🆕 P5 | 挂在收货/生产/发货节点 |
| 财税合规 | 国家 CoA、IFRS 模板、地区合规包 | v16 | CA 销售税、多准则账簿 | ✅/◐ | P3 增 IFRS/ASPE 报表模板包；不复制印度合规等地区专属 app |

---

### 3.12 POS / 电商与门户

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| POS | Cloud POS、POS Profile、Shift、退款 | v16 | 无 | ⛔ P5 备选 | 与当前 B2B 财务定位不一致，按市场需要单独立项 |
| 电商/网站 | Website 已移出 Framework；Web Forms | v16 | 无 | ⛔ | 非目标，建议外部商城通过 API 集成 |
| 客户/供应商门户 | v17 Studio 门户 | v17 | 无 | 🆕 P5 | 轻量只读+单据提交，独立会话与权限 |

---

### 3.13 支持服务与订阅

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| 服务工单/帮助台 | Support / Frappe Helpdesk、SLA、自动分配、知识库 | v16 / 独立应用 | 无 | 🆕 P5 | 轻量服务工单，可与合同/计费联动 |
| 维护访问 | Maintenance Visit | v16 | 无 | 🆕 P5 | 随资产模块 |
| 订阅/自动重复 | Subscription、Auto Repeat | v16 | 无 | 🆕 P4 | 周期开票/付款模板 |

---

### 3.14 报表、BI 与税务申报

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| 标准财务报表 | P&L、BS、TB、GL、Cash Flow、Day Book | v16/16.60 | 10 张（缺 Cash Flow / Day Book） | 🆕 P3 | 补齐并统一导出 |
| AR/AP 与往来报表 | Aging Summary/Detail、Statement of Account、Bill-wise Pending | v16/16.60 | AR/AP Aging、Customer/Vendor Statement | ✅ | 保持，P3 补 Balance Confirmation / 销售采购登记簿 |
| 自定义报表 | Report Builder、Query Report、Financial Report Templates | v16 | 无 | 🆕 P3 | 公式驱动模板 + 可保存查询视图 |
| BI 仪表盘 | Insights（多轴图、热力图、筛选、钻取） | v16.60 / v17 | `/dashboard` + 3 概览页 | 🆕 P3 | 自主 BI 组件：多指标卡/图表/筛选/钻取到单据 |
| 税务申报 | 税务报表与申报表 | v16 | Box 级销售税申报表 + PDF/Excel | ✅ **优于** | 保持 |
| 运行总账/预算报表 | Day Book、Budget vs Actual | v16/16.60 | 无 | 🆕 P3 | 随预算引擎 |

---

### 3.15 集成、扩展与 AI

| 功能域 | ERPNext 16/17 | 归属 | Tralanz 现状 | 目标 | 策略 |
|---|---|---|---|---|---|
| 模块管理 | App/Module 安装卸载、依赖 | v16 | `platform_modules`、`company_module_flags` | ◐ | P2 升级为 manifest 驱动 |
| REST API / Webhook | REST、Webhooks | v16 | 内部 REST API；无开放 API 目录/Webhook | 🆕 P2 | 版本化 OpenAPI + Webhook + API Key/ scopes |
| 开放银行/支付网关 | Payment Gateway Integration | v16 | 网关边界设计已存在 | ◐ | P5 按区域接入（Plaid/本地银行 feed） |
| 数据导出/导入 | Data Import Wizard、XLSX 样式 | v16.50/60 | QuickBooks JE 导入 | 🆕 P2 | 通用导入导出 |
| AI 辅助 | Frappe Flow / AI 助手（v17 方向） | v17 | `unityAI` 四层架构、UnitySearch 闭环、待定建议 | ◐ | P4/P5 扩展：单据预填、对账建议、异常检测；**永远 pending-by-default** |

---

### 3.16 反向覆盖矩阵：Tralanz 优势能力 × ERPNext 对应能力

确保「互相覆盖」——以下是 Tralanz 已具备、ERPNext 无直接等价或明显较弱的能力，本次升级**全部保留并强化**：

| Tralanz 能力 | ERPNext 对应情况 | 本次决定 |
|---|---|---|
| 严格单一 Posting Engine + 已过账分录不可变 + void/supersede 血缘 | ERPNext 允许部分业务模块生成凭证，历史取消逻辑较宽松 | **保留，作为全 ERP 入账宪法** |
| 不可变 FX 快照 + 按账簿重估政策 + 已实现/未实现分离 + 账龄 CTE 重估（R5） | ERPNext 有汇率与重估，但快照治理与多账簿口径较粗 | **保留并作为标准** |
| 多账簿治理（`company_books` + governed change requests + IFRS/US GAAP/ASPE） | ERPNext 无同等强度的账簿级治理 | **保留，P3 升级为集团合并基础** |
| 加拿大销售税 Box 级申报与辖区/组件/快照模型 | ERPNext 需地区合规 app，无通用 Box 映射 | **保留并扩展** |
| QuickBooks 风格 Bank Reconcile（含不显示 adjustment JE、日期/汇率继承） | ERPNext Bank Reconciliation 交互较重 | **保留** |
| 开项级核销引擎（`ar_open_items`/`ap_open_items`/`settlement_applications`） | ERPNext 有 Bill-wise Allocation，语义相近 | **保留** |
| UnitySearch（全文 + trgm + pgvector + 查询意图缓存 + 学习闭环） | ERPNext Ctrl+G 搜索（v16.50 增强） | **保留并增强分面** |
| 公司级日期格式 / 金额小数位 / 编号规则（实体号与显示号分离） | ERPNext 依赖系统 locale 与 naming series | **保留** |
| `unityAI` 四层治理（后端权威、公司隔离、pending-by-default、可追溯） | v17 AI 方向未定 | **保留** |
| SysAdmin 多租户控制、MFA、维护模式、RLS | ERPNext 依赖 Frappe Cloud / 自运维 | **保留** |

---

### 3.17 覆盖度统计与非目标清单

**覆盖度盘点（按 §3.1–§3.15 实际矩阵条目精确统计）**：

| 域 | 矩阵条目 | ✅ 已覆盖 | ◐ 部分覆盖 | 🆕 规划新增 | ⛔ 非目标 |
|---|---:|---:|---:|---:|---:|
| 平台与框架（3.1） | 13 | 5 | 2 | 6 | 0 |
| 会计与财务核心（3.2） | 17 | 7 | 1 | 8 | 1 |
| 销售 / 采购 / 库存（3.3–3.5） | 32 | 8 | 9 | 13 | 2 |
| 制造 / 项目 / 资产 / CRM（3.6–3.9） | 18 | 1 | 1 | 15 | 1 |
| HR / 质量 / POS / 门户 / 支持（3.10–3.13） | 13 | 1 | 0 | 9 | 3 |
| 报表 / BI / 集成 / AI（3.14–3.15） | 11 | 2 | 3 | 6 | 0 |
| **合计** | **104** | **24** | **16** | **57** | **7** |

- **目标覆盖口径**：扣除 7 条明确非目标，本次升级的在范围条目为 **97 条**；当前完全覆盖 24 条（24.7%），已有基础待闭环 16 条（16.5%），需新建 57 条（58.8%）。
- **阶段目标**：P2 末完成平台扩展骨架与财务性能尾项；P3 末完成财务多维/合并/库存闭环（会计与销售/采购/库存域主体覆盖）；P4 末完成资产/项目/CRM/制造主体；P5 末在范围内条目覆盖率达到 **100%**（97/97），每条目以「单据→引擎→凭证→报表」端到端用例验收。
- **Tralanz 反向优势**（§3.16 共 10 项）全部为保留项，不计入新增工作量，且在每次回归中作为不可退化基线。

**明确非目标（⛔）及理由**：

1. **底层 DocType/Frappe 元数据与 Python 运行时复刻** —— 无业务收益，与现有 DDD+引擎架构冲突。
2. **印度 TDS/GST、中国金税等地区专属合规包** —— 需要本地政策与持续维护，按目标市场单独立项；Tralanz 当前深耕北美（CA/US）会计。
3. **POS 零售、电商网站、招聘/绩效模块** —— 与当前 B2B 财务/服务定位不一致，列为 Phase 6 之后的市场驱动备选。
4. **发票融资/贴现** —— 外部金融依赖，非 ERP 核心。
5. **v17 未发布的 API/行为绑定** —— 防止上游变动造成返工。

---

## 4. 目标产品蓝图

### 4.1 产品定位与分层

```
┌──────────────────────────────────────────────────────────────────────┐
│  L5 体验层   Tralanz Desk（统一 Design System / 键盘优先 / 报表导出）      │
│  L4 应用层   业务模块（按 manifest 装配，可开关、可扩展、可继承）           │
│   ┌────────────┬────────────┬────────────┬────────────┬────────────┐ │
│   │ Finance    │ Commerce   │ Operations │ Projects   │ People     │ │
│   │ GL/AR/AP   │ Sales/Buy  │ Inv/Mfg/QA │ Task/Proj  │ HR/Payroll │ │
│   │ Bank/Tax   │ CRM/Portal │ Assets     │ Timesheet  │ Expense    │ │
│   └────────────┴────────────┴────────────┴────────────┴────────────┘ │
│  L3 核心引擎层（唯一会计真相源，所有业务流必须经此入账）                   │
│   Posting │ FX │ Tax │ Numbering │ Inventory Cost │ Period Close     │
│   Dimension/Consolidation │ StateMachine │ Approval │ Reporting      │
│  L2 平台层   Tenant/Company/Book │ Auth/RLS/Permission │ Audit        │
│              Module Manifest │ Metadata/Extension │ Jobs │ Import/API │
│  L1 数据层   PostgreSQL（不可变账本 + 开项 + 明细 + 投影 + 归档）           │
└──────────────────────────────────────────────────────────────────────┘
```

**铁律**：L4 业务模块只表达业务事实与状态流转；任何金额/税务/汇率/分录结果必须由 L3 引擎产出；L2 保证公司隔离与审计；L1 永不直接被 UI 写入会计真相表。

### 4.2 目标模块清单（Odoo 式 manifest 装配）

| 模块 ID | 名称 | 依赖 | 现状 | 阶段 | 默认启用 |
|---|---|---|---|---|---|
| `core.company` | 公司/账簿/日历/货币 | — | ✅ | P0 | 是 |
| `core.platform` | 身份/权限/RLS/模块注册/审计 | — | ✅ | P0 | 是 |
| `eng.posting` | 过账引擎 | core | ✅ | P0 | 是 |
| `eng.fx` | 汇率与重估 | eng.posting | ✅ | P0 | 是 |
| `eng.tax` | 销售税引擎 | eng.posting | ✅ | P0 | 是 |
| `eng.numbering` | 编号引擎 | core | ✅ | P0 | 是 |
| `fin.gl` | 总账/科目/期间/关账 | eng.posting | ✅/◐ | P0/P3 | 是 |
| `fin.ar` / `fin.ap` | 应收/应付开项与核销 | eng.posting, eng.fx | ✅ | P0 | 是 |
| `fin.bank` | 银行对账/存款/转账 | fin.gl | ✅ | P0 | 是 |
| `fin.taxreturn` | 销售税申报 | eng.tax | ✅ | P0 | 是 |
| `fin.budget` | 预算与维度 | fin.gl | 🆕 | P3 | 否（可选） |
| `fin.consolidation` | 集团合并与抵销 | fin.gl, eng.fx | 🆕 | P3 | 否 |
| `fin.reports` | 报表中心 / BI / 自定义模板 | fin.gl | ✅/🆕 | P3 | 是 |
| `fin.assets` | 固定资产与折旧 | fin.gl, eng.posting | 🆕 | P4 | 否 |
| `comm.sales` | 报价/订单/发票/收款/贷项 | fin.ar, eng.tax | ✅ | P0 | 是 |
| `comm.purchase` | PO/收货/Bill/付款/贷项 | fin.ap, eng.tax | ✅ | P0 | 是 |
| `comm.crm` | 线索/商机/活动 | comm.sales | 🆕 | P4 | 否 |
| `ops.inventory` | 物料/仓库/成本层/盘点 | fin.gl, eng.posting | ◐ | P3 | 可选（已激活公司） |
| `ops.manufacturing` | BOM/MRP/工单/工序 | ops.inventory | 🆕 | P4 | 否 |
| `ops.quality` | 质检/不合格品 | ops.inventory | 🆕 | P5 | 否 |
| `ops.projects` | 项目/预算/计费 | fin.gl, `svc.tasks` | 🆕 | P4 | 否 |
| `svc.tasks` | 任务/工时/毛利 | comm.sales | ✅ | P0 | 否（现有 flag） |
| `svc.helpdesk` | 服务工单/SLA | comm.sales | 🆕 | P5 | 否 |
| `people.hr` | 员工/考勤/薪资 | fin.gl, eng.posting | 🆕 | P5 | 否 |
| `ops.subscriptions` | 订阅/周期单据 | comm.sales, `core.jobs` | 🆕 | P4 | 否 |
| `core.jobs` | 异步作业/导入/通知 | core.platform | 🆕 | P2 | 是 |
| `core.extension` | 自定义字段/视图继承/Webhook | core.platform | 🆕 | P2 | 是 |
| `ai.unity` | UnitySearch / unityAI 建议层 | core.platform | ✅/◐ | P4 | 是（建议默认关） |

每个模块声明：`Id / Version / Dependencies / OptionalFlags / SchemaMigrations / SeedData / Permissions / NavContributions / ExtensionPoints / PostingContract`。安装即注册导航、权限、菜单、报表与扩展点，卸载时校验数据依赖。

### 4.3 术语映射表（ERPNext ↔ Tralanz）

| ERPNext | Tralanz | 映射说明 |
|---|---|---|
| Company | `companies` | 多公司隔离边界 |
| Chart of Accounts / Account | `accounts` | 树形 + 锁定 + 本位币约束 |
| Journal Entry / GL Entry | `journal_entries` / `journal_entry_lines` / `ledger_entries` | GL 为唯一真相 |
| Sales Invoice | `invoices` + `invoice_lines` | 销售应收主单据 |
| Purchase Invoice | `bills` + `bill_lines` | 采购应付主单据 |
| Payment Entry (Receive/Pay) | `receive_payments` / `pay_bills` | 与开项核销绑定 |
| Credit Note / Debit Note | `credit_notes` / `vendor_credits` | 应收折让 / 应付折让 |
| Sales Order / Quotation | `sales_orders` / `quotes` | 订单-报价链 |
| Purchase Order / Supplier Quotation | `purchase_orders` / 待建 `supplier_quotations` | P4 补齐 RFQ |
| Delivery Note / Purchase Receipt | `inventory_documents`（出库/入库） | P3 增单据视图 |
| Stock Ledger Entry | `inventory_ledger_entries` | 库存成本真相 |
| Cost Center / Project / Dimension | 待建 `accounting_dimensions` + `dimension_values` | P3 |
| Budget | 待建 `budgets` / `budget_lines` | P3 |
| Asset / Depreciation Schedule | 待建 `fixed_assets` / `depreciation_schedules` | P4 |
| Task / Timesheet | `tasks` / `task_lines` | 现有可计费工时 |
| DocType / Custom Field | `ModuleManifest` + `CustomFieldDefinition` | P2 等价扩展机制 |

### 4.4 继承的会计不变式（不可协商）

1. 后端为唯一核算权威；前端只能试算。
2. 所有已过账分录不可变；更正须经 void/supersede 链并保留血缘。
3. 汇率快照历史诚实、按账簿策略重估，禁止隐藏差额或强制平衡。
4. 公司隔离优先于一切功能。
5. 禁止业务模块自行换算汇率或直写 `ledger_entries`。
6. 已发生交易的科目禁止变更本位币；已关账期间禁止回填。
7. 缓存、AI、外部数据只是加速/建议层，不可推翻核算结果。

---

## 5. 自主设计的技术架构

### 5.1 技术选型与演进决策

| 议题 | 决策 | 理由 |
|---|---|---|
| 是否迁移到 ERPNext/Frappe/Odoo 框架 | **否** | Tralanz 财务核心已通过专项审计与 R1/F3/R5 重构；替换将丢弃核心资产且无法保证会计正确性 |
| 主后端 | **保留 .NET 10 + C# DDD + PostgreSQL 16** | 强类型、事务一致性、与现有引擎一致；Postgres 已支撑 RLS/JSONB/CTE/FTS/pgvector |
| 前端渲染模型 | **保留 Blazor Server + Radzen，补充客户端优化 + 标准化 API** | 实测局域网输入往返 25–29ms；真瓶颈是数据加载与 DOM 密度，不是 SignalR。广域网场景通过 P5 的按需只读 WASM/PWA 或 API 客户端解决，不做盲目全量重写 |
| 模块化方式 | **进程内模块化 + manifest 装配**（非微服务） | 单体模块化（Modular Monolith）在会计强一致场景下最优；避免分布式事务；未来可按模块边界垂直拆分 |
| 异步处理 | **PostgreSQL 持久化作业表 + .NET BackgroundService / Channel** | 不引入 Redis/Kafka 依赖至 P5 以后；保证幂等、可重试、可观测 |
| 报表/BI | **SQL 投影 + 公式引擎 + 前端图表组件** | 复用现有 CTE 报表能力；不引入重型 OLAP 引擎至数据量达到阈值 |
| AI | **沿用 unityAI 四层网关，provider-agnostic** | 建议层与业务真相严格隔离；公司级学习、pending-by-default |

### 5.2 领域分层与依赖方向

```
Citus.Business.Blazor (UI) ──▶ BusinessApi / Endpoints ──▶ Application Services
                                                            │
                            ┌───────────────────────────────┼───────────────────────┐
                            ▼                               ▼                       ▼
                    Engines (纯领域引擎)              Modules (业务应用)        Platform (身份/权限/审计)
                            │                               │
                            └──────────▶ SharedKernel ◀─────┘
                                              │
                                    Infrastructure.PostgreSQL
```

依赖规则：`Engines` 不依赖 `Modules`；`Modules` 只通过引擎接口入账；`UI` 不直连数据库；跨模块调用经显式 Application Contract 或领域事件，禁止循环依赖。**命名白名单迁移**（`NAMING_WHITELIST_REFACTOR_PLAN.md`）在 Phase 0 与结构加固合并执行，避免两次大改动。

### 5.3 核心引擎设计（12 个引擎）

| # | 引擎 | 单一职责 | 关键契约 | 阶段 |
|---|---|---|---|---|
| E1 | **Posting Engine** | 唯一凭证生成与过账入口；借贷平衡、期间校验、不可变写入、幂等键 | `Post(PostingCommand) → PostedJournalId`；接受源单类型/ID、行集合、维度、源单汇率快照 | 已有，P2 加固 |
| E2 | **FX Engine** | 汇率获取/快照/换算/结算损益/期末重估 | `ResolveRate(book, currency, date, source)`、`Snapshot`、`Remeasure(period, book)` | 已有，保持 |
| E3 | **Tax Engine** | 税率/税码集/辖区/Box 映射/快照/申报归集 | `ComputeTax(document, lines, jurisdiction, date) → TaxSnapshot` | 已有，P3 扩展 |
| E4 | **Numbering Engine** | 实体号（不可变）与显示号（可配置）分离、并发安全 | `Next(scope, series, entity) → EntityNumber / DisplayNumber` | 已有，保持 |
| E5 | **Inventory Costing Engine** | 成本层、出库计价、COGS/GRIR、盘点差异 | `Issue(item, warehouse, qty, costPolicy)`、`Receive(...)` | 已有，P3 补标准成本/批次 |
| E6 | **Period Close Engine** | 会计期间开关、关账检查清单、期末自动过账、回填拦截 | `Close(company, book, period)`、`AssertOpen(period, postingDate)` | ◐ → P3 |
| E7 | **Dimension & Consolidation Engine** | 部门/地点/项目/类别维度、集团合并与内部往来抵销 | `PostDimension(line, dims)`、`Consolidate(group, period, reportingCurrency)` | 🆕 P3 |
| E8 | **State Machine Engine** | 声明式单据状态与合法迁移、护栏（已关账/已核销不可改） | `Transition(entity, from, to, guard)` | 🆕 P2 |
| E9 | **Approval Engine** | 多级审批、条件路由、预算告警/阻断（Alert/Warn/Stop） | `Evaluate(policy, document) → Approved/Rejected/Pending` | 🆕 P2/P3 |
| E10 | **Reporting Engine** | 统一查询投影、公式模板、PDF/Excel 导出、钻取 | `Run(reportKey, filters, book) → TabularResult`；`Export(format)` | ◐ → P3 |
| E11 | **Search Engine (UnitySearch)** | 全文/trgm/向量检索、分面、意图缓存、点击学习 | `Search(query, facets, company)` | 已有，P4 增强 |
| E12 | **Extension Engine** | manifest 加载、自定义字段、视图继承、Webhook、插件钩子 | `Register(ModuleManifest)`、`ResolveFieldDefinitions(entity)` | 🆕 P2 |

**引擎调用原则**：业务服务负责「取数 + 状态守卫 + 调用引擎」；引擎负责「计算 + 过账」；两者之间以不可变 Command/Result DTO 通信，便于单元测试给定明确预期会计结果。

### 5.4 数据架构

1. **不可变账本**：`journal_entries` / `journal_entry_lines` / `ledger_entries` append-only；更正通过新记录 + 血缘字段，禁止 UPDATE/DELETE（数据库触发器或应用层双保险）。
2. **多租户隔离**：所有业务表带 `company_id`；RLS + 会话上下文；SysAdmin 跨公司只读受控。
3. **多账簿扩展**：现有 `company_books` 之上引入 `journal_line_dimensions`（维度值）与 `consolidation_eliminations`（抵销分录）；维度不进入核心平衡校验，只用于汇总与分析，确保核心账恒平。
4. **单据层 / 过账层 / 核销层 / 投影层**分离：
   - 单据层（source documents）：业务状态、可编辑（受守卫）
   - 过账层（journal/ledger）：不可变会计真相
   - 核销层（open items / settlement）：债权/债务清偿
   - 投影层（report projections / search_documents）：可重建的读模型，允许异步更新
5. **幂等与并发**：所有写接口 `Idempotency-Key`；过账使用 `SELECT ... FOR UPDATE` 锁期间/账户或序列号；事务内完成「单据状态 + 凭证 + 开项 + 审计日志」。
6. **归档与分区**：按 `company_id` + 会计年度分区大型只读表（ledger / search / audit / jobs），热数据近 3 年在线，冷数据可导出归档；不删除历史凭证。
7. **迁移纪律**：所有 schema 变更走 `deploy/migrations/YYYY-MM-DD-*.sql` + `schema_migrations` 跟踪，先备份 `pg_dump` 再升级（沿用现网部署经验：以 stdin 重定向方式供 postgres 读取迁移文件）。

### 5.5 扩展架构（Odoo 式能力，.NET 原生实现）

| 扩展点 | 机制 | 边界 |
|---|---|---|
| 模块声明 | `ModuleManifest`（依赖、权限、导航、报表、迁移、最小版本） | 安装/升级按顺序执行；卸载前检查业务数据 |
| 自定义字段 | `custom_field_definitions` + 实体扩展 JSONB 列 + 类型/校验/必填 | 不修改核心表结构；不允许覆盖会计金额/汇率/科目字段 |
| 视图继承 | `view_extensions`（目标页面 + 插入位 + 字段集/动作按钮） | 声明式扩展，UI 渲染前合并；禁止绕过权限 |
| 业务钩子 | 引擎暴露 `PrePost` / `PostPosted` / `OnStateChanged` 领域事件 | 钩子不可改写已生成凭证；只能追加校验或产生新建议 |
| 工作流/审批 | 声明式策略（条件 → 审批人 → 动作 → 告警阈值） | 审批通过后才允许调用 Posting Engine |
| 开放 API | 版本化 REST (`/api/v1/*`) + OpenAPI + API Key scopes + Webhook | 外部系统只能通过 API 提交，走同样的引擎与权限 |
| 报告扩展 | 公式模板 + 自定义列/筛选保存视图 | 公式不可访问未授权公司数据 |

### 5.6 性能架构

**现状瓶颈诊断（实测）**：CoA 1259ms（API 拉全量 243 账户 + 电路初始化）、JE 949ms、PayBills 866ms、登录 FCP 348ms；输入往返 27ms 已达标。

| 优化项 | 手段 | 目标 | 阶段 |
|---|---|---|---|
| 服务端分页/过滤 | CoA、发票、账单、JE 列表、客户/供应商全部改为服务端分页 + 查询投影 DTO（不返回整表） | CoA < 600ms | P1/P2 |
| 查询投影与索引 | 列表专用投影表/物化视图 + 复合索引 `(company_id, posting_date, status)` | 列表查询 < 100ms | P2 |
| Blazor 渲染优化 | `ShouldRender` / `@key` 稳定化 / 拆分组件与级联参数隔离 / `Virtualize` 长列表 / 避免全局 `ShellState.OnChanged` 触发整页重渲染 | 切换 < 400ms | P1 |
| 首屏关键路径 | Radzen CSS 非阻塞（已完成）；继续拆分按需样式、defer 非关键 JS、静态预渲染登录页 | FCP < 300ms | P1 |
| 并行取数 | `Task.WhenAll` 合并独立下拉/汇总请求；组件级缓存（公司级 + 版本失效） | 首载 −30% | P1/P2 |
| 写路径 | 批量过账、幂等键、异步作业（税表计算/重估/导入/合并/邮件） | 批量 100 单 < 3s | P2/P3 |
| 报表 | SQL CTE 预聚合 + 结果分页 + 异步导出任务（大 PDF/Excel 不阻塞电路） | 常规报表 < 1s | P3 |
| 广域网体验 | 标准化 API + 客户端交互优化；P5 评估只读 PWA/WASM | 交互感知 < 150ms | P5 |

### 5.7 UI / UX 架构（专业会计桌面体验）

**设计原则**：高信息密度、紧凑（30–32px 控件）、键盘优先、稳定可预测，不营销站化、不移动化。

1. **统一 Design System 收敛（延续 UI P1–P8）**：
   - 将 `tz-doc-*` 与 `citus-panel` 两代架构合并为唯一 `tz-doc` 单据骨架；PayBills/ReceivePayment 纳入。
   - `--citus-input-height` 等尺寸 token 全部进入 `tokens.css`，引入 `--citus-density: compact|standard` 变体替代局部覆盖。
   - 统一 `CitusFormField` / `CitusPageHeader` / `CitusDataGrid` / `MoneyInput` / `CurrencyPicker` / `AccountPicker` / `PartyPicker`；金额列强制 `tabular-nums + text-right`；清理全局元素选择器穿透。
   - 建立 bUnit 组件渲染测试 + Playwright 视觉回归基线，防止再次漂移。
2. **快速录入（Sage 50 / QuickBooks 精华）**：
   - 全站快捷键：`Ctrl+S` 保存、`Ctrl+Enter` 过账、`Alt+N` 新增行、`F2` 搜索、`Ctrl+K` UnitySearch、`Esc` 取消；表单字段 `Tab` 顺序与 `Enter` 跳行可预测。
   - JE：分录模板、记忆上次分录、重复分录、Excel 批量粘贴多行、自动补平提示（**不自动强制平衡**，只展示差额并阻止过账）。
   - 列表页：多选批量操作（批量审核/过账/打印/导出/删除草稿）、列宽与排序记忆。
   - 单据页：左侧单据、右侧「客户/供应商 360 侧栏」（余额、未核销、账龄、最近交易），减少跳转。
3. **导航重构（ERPNext v16.50 启发，兼容现有习惯）**：
   - 保留业务分组，增加「用户可折叠/排序/收藏」与「最近访问」，模块开关驱动显隐。
   - 修订权威文档 §21.1 与实际导航的不一致（承认 Banking / Warehouse / Tasks）。
4. **报表与打印**：统一 `ReportViewer`（筛选栏 + 保存视图 + 钻取 + PDF/Excel 导出 + 打印预览）；P4 提供模板化打印格式（单据 Logo/地址/条款/多语言）。
5. **多屏适配**：桌面优先，1280px+ 完整布局；窄屏折叠侧栏与表单堆叠，不做移动端优先设计。

### 5.8 安全、权限与审计

- **认证/授权**：现有 MFA、会话隔离、公司成员权限、`permission_registry` 保留；P2 补字段级脱敏、角色模板、审批权限分离（制单 ≠ 审核 ≠ 过账）。
- **职责分离**：过账、冲销、期间关闭、汇率快照修改、科目本位币变更均需独立权限位；敏感操作二次确认 + 审计记录。
- **审计日志**：所有实体状态变更、登录、权限变更、过账、导入、API 调用记录 `company_id / user_id / 前后值 / 原因 / 关联单据 / 时间戳`；日志不可变。
- **数据合规**：公司隔离 + RLS；AI 与缓存不得跨公司学习（沿用 `AI_PRODUCT_ARCHITECTURE.md`）。

---

## 6. 升级路线图（Phase 0–6）

> 与既有工作的衔接：FX/Journal 专项的 R1 + F3 + R5 已完成；UI 审计的 P1–P8 已完成。本路线图从「ERP 全域扩展」角度编排，不重做已完成项，仅把未完成的性能尾项纳入 P1/P2。

| 阶段 | 主题 | 范围 | 关键交付 | 依赖 | 验收 |
|---|---|---|---|---|---|
| **P0 治理与基线** | 架构治理、命名收口 | 修订权威文档 §21.1；`VERSION` 基线锁定；模块 manifest 规范定稿；白名单项目结构迁移评估；全量回归基线 | 架构治理清单、模块规范、回归用例集 | — | 现有 10 报表 + 核心业务零回归；编译/部署通过 |
| **P1 录入效率与性能** | Sage 50 / QB 体验 + UI 收敛 | 两代单据骨架合并；快捷键/分录模板/批量粘贴/批量操作；服务端分页；渲染与首屏优化；bUnit + 视觉回归 | 统一 Design System v2；CoA <600ms；FCP <300ms | P0 | UI P1–P8 验收项全绿；会计逻辑零改动 |
| **P2 平台扩展骨架** | Odoo 式模块化 + 企业作业 | `ModuleManifest`、`CustomField`、`ViewExtension`、声明式状态机、审批引擎、异步作业中心、通用分步导入、版本化 OpenAPI + Webhook、字段级权限 | 扩展框架 + 作业中心 + 导入向导 | P1 | 新模块可在不改核心代码的情况下注册导航/权限/字段；导入幂等 |
| **P3 企业财务与运营底座** | NetSuite 式多维 + ERPNext 库存闭环 | 预算与维度、合并试算表/合并报表、公式财务报表模板、Cash Flow、Day Book、Period Closing Voucher、Insights 仪表盘、库存批次/序列号/盘点/标准成本/到岸成本/追溯、Delivery Note、Material Request | 集团财务 + 完整库存 | P2 | 合并抵消后借贷恒平；预算 Alert/Stop 生效；账龄/重估回归全绿 |
| **P4 业务域横向扩展** | ERPNext 全域主体 | 固定资产与折旧、项目 Project（看板/预算/计费）、CRM 线索商机、BOM/MRP/工单/工序、员工报销与预支、订阅/自动重复、RFQ/供应商报价、客户/供应商 360、价格规则与促销、打印格式模板 | 制造/项目/资产/CRM 可用 | P3 | 每个域端到端「单据→引擎→凭证→报表」验证；模块可独立开关 |
| **P5 生态与人资** | 门户/服务/HR | 客户/供应商门户、员工/考勤/薪资、质检、服务工单/SLA、资产维护、开放银行/支付网关（按区域）、AI 单据预填与对账建议（pending-by-default）、广域网体验评估 | 完整企业 ERP | P4 | 跨模块权限与隔离验证；AI 建议零自动过账 |
| **P6 持续演进** | 可选域与规模优化 | POS/零售、委外、电商集成、发票融资评估、数据仓库/分区归档、多语言多时区、行业模板包 | 按市场需求裁剪 | P5 | 压力测试与年结演练 |

**每阶段统一交付纪律**：设计说明 → 迁移脚本（先备份）→ 实现 → 会计用例测试 → UI 视觉一致性检查 → 性能对比 → 版本递增 → 部署与回滚预案。

---

## 7. 验收标准、测试策略与风险

### 7.1 功能与会计验收

| 类别 | 验收方式 |
|---|---|
| 功能矩阵覆盖 | 以 §3 每条「🆕/◐」为目标建验收项，逐条有页面/API/测试用例编号；§3.16 反向能力零退化 |
| 会计正确性 | 给定明确预期结果的用例：借贷平衡、原币/本位币一致、部分付款与跨期结算、已实现/未实现汇兑、期末重估、冲销/作废、舍入尾差、历史汇率追溯、总账↔报表一致、合并抵销恒平、并发与幂等 |
| 不变式 | 已过账分录不可 UPDATE/DELETE；关账期间拒过账；已用科目拒改本位币；业务模块无直写 `ledger_entries` |
| 模块隔离 | 关闭任一可选模块后，核心财务、报表、权限与已过账数据不受影响 |

### 7.2 性能与 UI 验收指标

| 指标 | 当前 | Phase 1 | Phase 3 | Phase 5 |
|---|---|---|---|---|
| 登录 FCP（冷/温） | 348 / 220ms | <300 / <200ms | 保持 | 保持 |
| CoA 首载（服务端分页） | 1259ms | <600ms | <500ms | 保持 |
| JE 首载 | 949ms | <600ms | <500ms | 保持 |
| 页面切换 | 866–949ms | <500ms | <400ms | 保持 |
| 输入往返（LAN） | 25–29ms | ≤25ms | ≤25ms | ≤25ms |
| 常规报表生成 | — | <1.5s | <1s | <1s |
| 批量 100 单过账 | — | — | <3s | <2s |
| UI 一致性 | 无视觉回归 | bUnit + 视觉基线建立 | 零新增偏差 | 零偏差 |

### 7.3 迁移与历史兼容

- **不修改既有会计语义**：`journal_entries`、`ledger_entries`、`ar_open_items`、`ap_open_items`、`company_fx_rate_snapshots`、`settlement_applications` 的既有行永不重写；新能力通过**新增表 + 迁移回填**实现。
- **渐进启用**：所有新模块 `default=false`，按公司开启；历史数据无需一次性补齐（例如启用资产模块时只录入启用日之后的资产卡片，期初通过手工凭证承接）。
- **导入通道**：提供 ERPNext / QuickBooks / Sage 50 的 CSV/Excel 映射模板（先校验、后预览、再幂等导入，绝不绕过 Posting Engine）。
- **备份与回滚**：每次升级前 `pg_dump` 备份 + `VERSION` 记录；迁移脚本可前滚可回退；保留旧 publish 目录用于快速回滚。

### 7.4 主要风险与对策

| 风险 | 等级 | 对策 |
|---|---|---|
| 全域扩张导致核心会计引擎被业务模块绕过 | 高 | Posting Engine 唯一入口 + 编译期依赖方向约束 + 代码审查清单 + 数据库级保护 |
| ERPNext v17 未发布、能力继续变动 | 中 | 以 v16.50/16.60 为冻结基线，v17 仅作架构预留；不绑定上游 API |
| Blazor Server 广域网输入延迟 | 中 | 先削减数据加载与 DOM；P5 评估只读 PWA / API 客户端，不提前重写 |
| 大表增长影响关账与报表 | 中 | 按公司+年度分区、投影表、异步导出、冷数据归档 |
| 模块扩展带来自定义字段失控 | 中 | 扩展字段白名单类型、禁止覆盖会计关键字段、字段数量配额与审计 |
| 并行推进 UI 收敛与功能扩张造成回归 | 中 | 每阶段独立视觉基线 + 回归套件 + 版本号递增与灰度部署 |
| 多账簿/合并抵销口径争议 | 高 | P3 开始前单独输出《合并与Dimension会计政策规范》并经财务确认 |

---

## 8. 决策清单（已决议：最稳妥口径，2026-12-27）

用户已确认「6 项决策按最稳妥的来」。完整决议与理由见 `TRALANZ_PHASE0_DESIGN.md` §1；摘要如下：

| # | 决策点 | 已决议（最稳妥） | 相对原推荐 |
|---|---|---|---|
| D1 | 业务域扩张优先级 | **P3 企业财务+库存闭环 → P4 资产/项目/CRM/制造 → P5 HR/门户/服务**；增加阶段门禁：全量回归 + 会计不变式验收通过后方可进入下一阶段，禁止跨阶段并行 | 采纳 + 阶段门禁 |
| D2 | 制造模块深度 | **P4 仅 BOM 与生产工单**（发料/完工经现有 Inventory + Posting Engine）；**MRP、工序卡、委外、车间看板后移至 P5+** 且按需启用 | 收窄（MRP 后移） |
| D3 | HR / 薪资 | **P5 仅员工主数据、考勤/请假与员工报销**；**薪资计算与工资过账列为 P5 末独立评审项，本轮默认不做**，建议外部薪资系统经 API 导入汇总凭证 | 收窄（薪资延后评审） |
| D4 | POS / 电商 | **明确非目标**（本轮不实施）；仅保留 P6 之后市场驱动评估与外部商城 API 集成边界 | 采纳 |
| D5 | 前端演进路线 | **保留 Blazor Server + Radzen，做客户端优化 + 标准化 REST API；不做全量重写；P5 仅评估只读 PWA** | 采纳 |
| D6 | 扩展机制深度 | **两步收敛**：P2 先 manifest + 自定义字段 + Webhook + 作业中心；视图继承与声明式工作流延至 P2.5/P3；**不做 Studio 式无代码应用构建器**；扩展禁写会计真相字段 | 收窄（分步） |

**共同护栏**：所有新增模块默认关闭、按公司灰度；所有业务单据必须经 `Engines.Posting` 入账；每阶段先 `pg_dump` 再部署并保留回滚锚点。

> 当前进入 **Phase 0（治理、规范与全量回归基线）**，详见 `TRALANZ_PHASE0_DESIGN.md`。Phase 0 完成并签署后，方可进入 Phase 1。

---

## 附录 A：ERPNext 16/17 参考来源与版本说明

| 来源 | 说明 |
|---|---|
| Frappe 官方《ERPNext Version 16 - Features & Updates》 | v16.0 发布与核心新特性：Financial Report Templates、Purchase Expense Booking、Automatic Closing Stock Posting、Consolidated Trial Balance、独立 MRP、Inward Subcontracting、Serial & Batch Traceability、Stock Reservation for Work Order、Landed Cost for Subcontracting |
| Frappe Blog《Announcing Framework, ERPNext and Frappe HR v16.50》(2026-10-18) | 新导航（App→Dock→Module Sidebar）、内置打印格式设计器、DocType Settings、增强全局搜索、分步导入、后台任务队列、月度发布节奏、明确「No v17 yet」 |
| Frappe Blog《Announcing Framework, ERPNext, and Frappe HR v16.60》(2026-11-18) | Insights 仪表盘、Studio 并入 Framework、Projects 表单重构、客户/供应商 Overview、先上传文件再填表、Day Book、10 套标准打印格式、自定义凭证类型 |
| ERPNext v16 用户手册与 `develop` 分支公开信息 | 销售/采购/库存/制造/资产/质量/POS/项目/支持/订阅/CRM 常规能力；v17 方向（Desk v2、Studio、PostgreSQL 实验支持、库存账本重构、Pricing Scheme、内置 CRM 计划移除） |
| Frappe HR (HRMS) v16 | Employee、Leave、Attendance、Overtime、Payroll、Recruitment、Performance（独立 app） |
| Frappe CRM / Helpdesk | v17 推荐替代内置 CRM；Helpdesk 独立工单产品 |

> 版本提示：`develop` 分支能力属于**未发布预告**，本计划书仅将其作为架构兼容预留，不作为功能验收依据。

---

## 附录 B：关键代码与数据索引（便于后续详细设计定位）

| 类别 | 位置 |
|---|---|
| 产品权威 | `TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md`（§1.4 技术栈、§10–12 FX/Journal/多币种、§13 业务边界、§19 设置、§21 导航、§22 UnitySearch、§23 报表、§24 unityAI、§29 性能） |
| 核心引擎 | `backend/src/Engines/{Posting,FX,Numbering}` |
| 业务模块 | `backend/src/Modules/{GL,AR,AP,Company,CompanyAccess,Reports}` |
| UI | `backend/src/Citus.Business.Blazor/Components`、`State/BusinessShellState.cs`、`backend/src/Citus.Ui.Shared/{Atoms,Patterns,Styles}` |
| 报表目录 | `backend/src/Citus.Business.Blazor/Components/Features/Reports/ReportCatalog.cs` |
| 数据库草案/迁移 | `TRALANZ_POSTGRESQL_MIGRATION_DRAFT.sql`、`deploy/migrations/*.sql` |
| 既有专项设计 | `POSTING_ENGINE_MULTICURRENCY_DESIGN.md`、`MULTI_COMPANY_AUTH_AND_CONTROL_SPEC.md`、`SALES_TAX_MODULE_DESIGN.md`、`INVENTORY_MODULE_V1_PRODUCT_PLAN.md`、`INVENTORY_PHASE_D_DESIGN.md`、`BANKING_RECONCILE_PLAN.md`、`AI_PRODUCT_ARCHITECTURE.md`、`NAMING_WHITELIST_REFACTOR_PLAN.md` |
| UI/性能基线 | `AUDIT_UI_UX_REPORT.md`、`AUDIT_UI_UX_PROBLEM_LIST.md`、`AUDIT_UI_UX_PERF_BASELINE.md`（含 §7 P6 实测结果），以及 `visual-baseline` ~ `visual-p58` 视觉基线截图目录 |
| 部署 | `deploy/ubuntu24/install.sh`、`upgrade.sh`、`deploy_debian13.sh`、`VERSION` |

---

*文档结束。待 §8 决策确认后，进入 Phase 0/1 的详细设计与实施。*

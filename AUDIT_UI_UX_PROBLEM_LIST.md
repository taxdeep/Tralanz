# Citus 前端 UI/UX 架构审计 — 问题清单（审计-2 取证结果）

> 审计阶段，未修改代码。所有数据来自实际代码扫描（W:/Coding/Tralanz/backend/src）。

## A. 技术栈与架构基线

| 项 | 结论 |
|---|---|
| 框架 | Blazor Server (`AddInteractiveServerComponents`)，net10.0 |
| UI 库 | Radzen.Blazor 6.x（AntDesign 已迁移移除，见 UI_LIBRARY_MIGRATION_PLAN.md Phase 0-9 全 ✅） |
| CSS | Tailwind v4 + 自定义 Design Tokens（oklch）+ `shell.css`（4928 行）+ `tokens.css`（174 行） |
| 前端构建 | pnpm + tailwindcss CLI（两个 Blazor 项目各自 build） |
| 状态 | Blazor Server 组件状态 + `ShellState` + HTTP 客户端调后端 API |
| 通信 | HTTP（HttpClient）→ 后端 REST API；无 Rust IPC（用户提及的 Rust IPC 不适用，需澄清） |
| 共享 UI | `Citus.Ui.Shared`（Atoms / Patterns / Journal / Reports / Theme / Styles） |

## B. 核心设计系统现状（相对完整）

- ✅ Design Tokens：`tokens.css` 已定义 oklch 色彩（light+dark）、空间尺度 0-16、圆角 sm/md/lg/xl、阴影 1-3、字体 Inter/tabular
- ✅ 原子组件：CitusButton(98)、CitusAlert(80)、CitusBadge(37)、CitusInput(26)、CitusSkeleton(39)、CitusLoadingBar(17)、CitusDrawer(9)
- ✅ Pattern 组件：CitusFormSection(66)、CitusPageHeader(76)、CitusStatCard、CitusFormGrid(11)、CitusFormField(13)、CitusDataGrid(8)
- ✅ 主题：ThemeService + ThemeCookieReader + ThemeToggle，light/dark 切换
- ✅ 迁移完成：AntDesign → Radzen 已全部完成（Phase 0-9 ✅）

## C. 关键不一致问题（带文件证据）

### C1. 【高】两代表单架构并存（用户点名核心问题）
- **第二代**：`tz-doc-editor-page` 单据编辑器，**12 个页面**（BillCreate、ExpenseCreate、VendorCreditCreate、InvoiceEditor、JournalEntryCreate、PurchaseOrderCreate、CreditMemoCreate、QuoteCreate、RefundReceiptCreate、SalesOrderCreate、SalesReceiptCreate、TaskCreate）
- **第一代**：`citus-panel` + Tailwind grid + 原生 `<table>`，**PayBillsPage(315行)、ReceivePaymentPage** 等支付页**未迁移到 tz-doc**
- 证据：PayBillsPage.razor:28-147 用 `grid grid-cols-1 lg:grid-cols-12 gap-6` + `citus-panel` + `<table class="citus-data-table">`；JournalEntryCreatePage.razor:16-122 用 `tz-doc-editor-page` + `tz-doc-surface` + `tz-doc-field-row`

### C2. 【高】Currency 字段对齐/尺寸问题（用户点名）
- JE 用 `CurrencyPicker`（自定义 typeahead，仅 1 处使用），PayBills 用 `RadzenDropDown`（13 处）
- `CurrencyPicker` 内部 `citus-tax-picker__input`（shell.css:3323）**无显式 height**，依赖全局防御性元素选择器
- 全局 `--citus-input-height`：`:root` = 2rem（shell.css:1868），`.tz-doc-editor-page` 局部覆盖 = **1.875rem**（shell.css:4635）
- 所以：tz-doc 页内输入 30px，非 tz-doc 表单页 32px → **同系统两套输入高度**
- Radzen DatePicker/Numeric 显式用 token（shell.css:1958），CurrencyPicker 依赖元素选择器 → **同一行不同高度计算路径，视觉错位风险**

### C3. 【高】表单标签 3 套并存
- `tz-doc-field__label`（15 文件：Bill/Invoice/JournalEntry/各 Sales 单据）
- `text-sm font-medium block mb-1`（9 文件：PayBills/ReceivePayment/设置页）
- `CitusFormField` 组件（13 文件）
- 同一"表单字段标签"3 种写法 → 字体/间距/对齐不一致

### C4. 【高】页面头部 ≥3 种模式
- `CitusPageHeader`（76 文件，标准）
- 原生 `<h1>`（6 文件）：3 个 auth（可接受）+ **CustomerProfilePage/VendorProfilePage**（业务页，应统一）
- `citus-customer-header`（2 文件：Customer/Vendor Profile，第三种模式）
- `citus-panel__header`（8 文件）

### C5. 【高】Focus 状态 ≥3 种实现
- `.citus-button:focus-visible` → `outline: 2px solid`（shell.css:446）
- `.citus-form-field__input:focus` → `outline:none + box-shadow ring`（shell.css:1747）
- `.citus-input__field:focus` → `outline:0 !important`（shell.css:2647）
- 部分控件无 focus-visible → 键盘可达性不一致

### C6. 【中】全局元素级选择器穿透（架构级风险）
- `input:not(...), select, textarea { min-height }`（shell.css:~1892）直接改所有原生控件，包括 Radzen 内部
- 注释自述为"defensive"，但会与组件内联样式、Radzen DOM 冲突
- `.rz-*` 桥接仅 43 处，Radzen 控件仍大量直用：DatePicker(32)、Numeric(19)、DropDown(13)、DataGrid(11)、Button(2)

### C7. 【中】金额等宽对齐无统一机制
- `font-variant-numeric: tabular-nums` 仅 shell.css 12 处局部应用
- `text-right` 手写于 **64 个文件**
- 无统一的 `CitusMoney`/金额显示组件，全靠逐处手写 → 易漏、易不一致

### C8. 【中】共享业务组件缺失/未提升
- `CurrencyPicker` 仅 1 处使用（JE），未如 CustomerPicker(12)、VendorPicker(7) 提升为共享组件
- `citus-panel` 是 **CSS 类**（无 Razor 组件），16 文件使用，无法统一 API/属性
- `CitusDataGrid`(8) 与 `RadzenDataGrid`(11) 并存，`citus-data-table`(71) 原生表并存

### C9. 【中】硬编码尺寸/内联样式
- 内联 `style=` 密度：TaxRatesPage(16)、SalesOrderDetailPage(12)、ChartOfAccountsPage(10)、QuoteCreatePage(9)、InvoiceLineGrid(9) 等
- 2 个页面内联 `<style>` 块（SalesOverviewPage、ExpenseOverviewPage）
- `tabular-nums` 分散、部分硬编码 width（如 `style="width: 8rem"` 在 PayBills:105-107）

### C10. 【低】金额格式化 3 种方法
- `FormatAmount`（24 文件）、`MoneyFormat.`（10 文件）、`ToString("N")`（57 文件）

## D. Design System 完整性评估

| 维度 | 完整性 | 缺口 |
|---|---|---|
| 色彩 token | ✅ 完整（oklch，light+dark） | — |
| 间距/圆角/阴影/字体 | ✅ 完整 | — |
| 尺寸 token | ⚠️ 部分 | `--citus-input-height` 在 shell.css 内部（:root 2rem / tz-doc 1.875rem），**未进 tokens.css**，且两档值并存 |
| 原子组件 | ✅ 基本完整 | — |
| Pattern 组件 | ✅ 基本完整 | CitusPanel 缺（纯 CSS 类） |
| 业务组件 | ⚠️ 部分 | CurrencyPicker 未共享、金额组件缺失 |
| 状态组件 | ✅ 完整（Empty/Skeleton/LoadingBar/Badge） | Focus 状态不统一 |
| 交互规范 | ⚠️ 不一致 | Focus/Keyboard 可达性、金额对齐 |

## E. 结论（审计-2）

- Design System **基础存在且质量较高**（tokens/atoms/patterns 已成型，AntDesign 已迁移）
- 核心缺口是**两代单据架构并存**（tz-doc vs citus-panel）+ **业务组件未完全共享** + **局部尺寸 token 覆盖**
- 用户点名的 JE Currency 对齐 & PayBills vs JE 差异，根因 = C1+C2+C3

## F. ERP 使用体验（审计-4 取证）

### F1. 【高】键盘操作薄弱（ERP 高频录入缺口）
- 仅 **8 个组件**有键盘处理（KeyboardEventArgs），全部是 **picker**（Account/Currency/Customer/Name/Task/TaxCode/User/VendorPicker）
- **0 个业务表单页**有键盘快捷键（如 JE 多行录入 Enter→下一行、金额字段 Tab 跳转、Cmd+Enter 保存）
- **0 处** tabindex/autofocus 用于显式焦点管理
- 会计人员连续录入场景（JE 多行、发票行）效率受限

### F2. 【中】批量操作覆盖不足
- 多选/批量仅 **1 个组件**（TasksPage 的多选）
- 发票/账单/JE 列表页无批量选择、无批量导出入口（仅单页 export，21 文件）
- ERP 常规的"批量过账/批量导出/批量状态"缺失

### F3. 【中】响应式适配不一致
- **0 个文件**用 Tailwind 断点类（lg:/md:/sm:）
- **14 处 @media** 全部在 shell.css，**逐页手写**（customer-summary、recon-start 各自定义），无统一网格断点系统
- **`tz-doc` 单据编辑器无任何 @media**——单据页在小屏/宽屏不自适应

### F4. 【低】信息密度
- 已较好（ERP 方向）：citus-data-table--compact、--citus-input-height 紧凑档
- 但 PayBills/ReceivePayment 用第一代 citus-panel + 大 gap，与 tz-doc 紧凑档密度不同

## G. 架构长期维护性（审计-4 取证）

### G1. 【高】无组件级/视觉回归测试防线
- 前端测试项目 `Citus.Business.Blazor.Tests` 存在（8 文件/36 测试），但**无 bUnit 组件渲染测试**（AccountPickerSelectionTests 是逻辑测试，非 Razor 渲染验证）
- **无视觉回归测试**（无 Playwright/Puppeteer/snapshot）
- **已复核确认**（2026-12-14）：
  - 全仓 `bunit|Bunit` → 0 匹配
  - `backend/frontend` 内 `playwright|puppeteer` → 0 匹配
  - 无 `Microsoft.Playwright` / `Selenium` 包引用
  - `Citus.Business.Blazor.Tests.csproj` 依赖仅：`Microsoft.AspNetCore.Mvc.Testing`、`xunit`、`coverlet.collector`、`Microsoft.NET.Test.Sdk`、`xunit.runner.visualstudio` —— **无任何 UI 渲染/快照框架**
- 意味着"UI 不一致"目前**无自动防线**，只能靠人工审查

### G2. 【中】样式集中管理不彻底
- `shell.css` **4928 行**单文件，`--citus-input-height` 定义在 shell.css 内部而非 tokens.css
- 全局元素选择器 `input:not(...), select, textarea { min-height }` 穿透到 Radzen 内部（shell.css:~1892）
- `.rz-*` 桥接 43 处（Radzen 控件仍需逐组件桥接）

### G3. 【中】业务组件复用机制不均衡
- `CurrencyPicker` 仅 1 处（JE），未如 CustomerPicker(12)/VendorPicker(7) 提升
- `citus-panel` 是纯 CSS 类（无 Razor 组件）
- 自定义 picker 8 个（Account/Currency/Customer/Name/Task/TaxCode/User/Vendor）各自独立实现，无共享基类

### G4. 【低】新模块继承规范
- 已有权威文档：UI_NAVIGATION_AND_DESIGN_SYSTEM_SPEC.md + UI_LIBRARY_MIGRATION_PLAN.md + CITUS_PRODUCT_ENGINEERING_AUTHORITY.md（权限层级明确）
- 但**无自动门禁**强制执行（如 CI 检查 `grep "AntDesign"`、组件规范 lint）

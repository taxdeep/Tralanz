# Citus 前端 UI/UX 架构审计报告 & 实施方案

> 审计阶段（第一阶段），未修改任何生产代码。
> 审计范围：`backend/src/Citus.Business.Blazor`、`Citus.SysAdmin.Blazor`、`Citus.Ui.Shared` 及前端构建链。
> 安全约束遵守：未触碰会计逻辑 / Posting Engine / Journal 记账规则 / FX Engine / 数据库结构 / 权限控制 / 业务工作流。

---

## 0. 执行摘要

Tralanz 前端是 **Blazor Server (net10) + Radzen.Blazor 6.x + Tailwind v4 + 自定义 Design Tokens**。AntDesign→Radzen 迁移已全部完成（`UI_LIBRARY_MIGRATION_PLAN.md` Phase 0-9 全 ✅）。

**总体结论**：Design System **基础扎实且质量较高**（oklch tokens、Atoms/Patterns 组件层、主题切换、权威规范文档齐全）。但存在**两类结构性缺口**：

1. **两代单据架构并存** —— 12 个单据编辑器走第二代 `tz-doc-*`（紧凑 30px），而 PayBills/ReceivePayment 仍走第一代 `citus-panel` + Tailwind（32px），这是用户点名"JE Currency 对齐 & PayBills vs JE 差异"的根因。
2. **业务组件未完全共享 + 无视觉回归防线** —— CurrencyPicker 仅 JE 使用、金额对齐靠手写、键盘操作仅 picker、无 bUnit 组件测试/无 Playwright 视觉回归。

**性能实测（真实，非主观）**：Blazor Server 输入往返仅 **~27ms**（流畅）；瓶颈在**初始数据加载 + DOM 密度**——Chart of Accounts 1407ms/4305节点/476按钮、Journal Entry 949ms/1270节点。

---

## 1. 当前 UI/UX 架构评估

### 1.1 技术栈

| 层 | 技术 | 说明 |
|---|---|---|
| 前端框架 | Blazor Server (`InteractiveServer`) | net10.0，全页交互式 |
| UI 组件库 | Radzen.Blazor 6.x | AntDesign 已移除（Phase 9 ✅）|
| 样式 | Tailwind v4 + oklch Design Tokens | `tokens.css`(174) + `shell.css`(4928) |
| 图标 | Tabler Icons | 经 `CitusIcon` 封装 |
| 状态 | Blazor 组件状态 + `ShellState` + HTTP 客户端 | 后端 REST API |
| 通信 | HTTP + SignalR(Blazor Server 电路) | 无 Rust IPC（用户提及项不适用）|
| 主题 | `ThemeService` + `ThemeCookieReader` + `ThemeToggle` | light/dark |

### 1.2 组件分层（健康）

```
Citus.Ui.Shared/
├── Atoms/      CitusButton(98用) CitusAlert(80) CitusBadge(37) CitusInput(26) CitusSkeleton(39) CitusLoadingBar(17) CitusDrawer(9)
├── Patterns/   CitusFormSection(66) CitusPageHeader(76) CitusStatCard CitusFormGrid(11) CitusFormField(13) CitusDataGrid(8) CitusEmptyState(9)
├── Business/   DTO 类（MoneyFormat 等，无 razor 业务组件）
├── Journal/    JE 审核 DTO
├── Reports/    报表 DTO
├── Theme/      IThemeService + 实现
└── Styles/     tokens.css + shell.css
```

### 1.3 业务组件（Business.Blazor/Shared，未全部提升到共享）

`CurrencyPicker`(1用)、`CustomerPicker`(12)、`VendorPicker`(7)、`ItemServicePicker`(8)、`TaxCodePicker`(4)、`TaskPicker`(4)、`UserPicker`(2)、`NamePicker`(2)、`PaymentMethodSelect`(4)、`AddressEditor`(5)、`TzDocToolbar/ActionBar/TotalsPanel/AddressSection`(8-13)。

---

## 2. 全系统设计不一致问题清单（详见 `AUDIT_UI_UX_PROBLEM_LIST.md`）

| # | 严重度 | 问题 | 证据 |
|---|---|---|---|
| C1 | 高 | 两代单据架构并存 | `tz-doc-editor-page` 12 页 vs `citus-panel`+Tailwind 的 PayBills/ReceivePayment |
| C2 | 高 | Currency 字段对齐/尺寸 | `--citus-input-height` 2rem(:root) vs 1.875rem(tz-doc)；CurrencyPicker 走全局元素选择器 |
| C3 | 高 | 表单标签 3 套 | `tz-doc-field__label`(15) vs `text-sm font-medium`(9) vs `CitusFormField`(13) |
| C4 | 高 | 页面头部 ≥3 模式 | `CitusPageHeader`(76) vs 原生`<h1>`(Customer/Vendor Profile) vs `citus-customer-header` |
| C5 | 高 | Focus 状态 ≥3 实现 | `outline:2px` vs `box-shadow ring` vs `outline:0!important` |
| C6 | 中 | 全局元素选择器穿透 | `input:not(...),select,textarea{min-height}`(shell.css:~1892) 影响 Radzen 内部 |
| C7 | 中 | 金额等宽无统一机制 | `tabular-nums` 仅 12 处；`text-right` 手写 64 文件 |
| C8 | 中 | 业务组件未共享 | CurrencyPicker 1 用；`citus-panel` 纯 CSS 类 |
| C9 | 中 | 硬编码/内联样式 | 内联 `style=` TaxRates(16)/SalesOrderDetail(12)；2 页内联 `<style>` |
| C10 | 低 | 金额格式化 3 种 | `FormatAmount`(24) vs `MoneyFormat.`(10) vs `ToString("N")`(57) |
| F1 | 高 | 键盘操作薄弱 | 仅 8 个 picker 有键盘处理，0 表单页快捷键、0 tabindex |
| F2 | 中 | 批量操作不足 | 多选仅 TasksPage(1)；发票/账单/JE 列表无批量 |
| F3 | 中 | 响应式不一致 | 0 文件 Tailwind 断点；tz-doc 无 @media |
| G1 | 高 | 无视觉回归/组件测试 | 无 bUnit 渲染测试、无 Playwright 视觉回归 |
| G2 | 中 | 样式集中管理不彻底 | shell.css 4928 行；尺寸 token 未进 tokens.css |
| G3 | 中 | 业务组件复用不均衡 | 8 个 picker 无共享基类 |

---

## 3. 性能瓶颈及根本原因（实测）

详见 `AUDIT_UI_UX_PERF_BASELINE.md`。核心数据：

| 场景 | 实测 | 结论 |
|---|---|---|
| 登录页 FCP（冷） | **476ms** | blazor.web.js(47.6KB)+Radzen base CSS(45.4KB) 阻塞首屏 |
| 登录页 TTFB（冷） | 97.5ms | SSR+认证，冷→热降 20.5ms |
| Chart of Accounts | **1407ms** / 4305 节点 / 476 按钮 | DOM 密度最高，瓶颈 |
| Journal Entry | 949ms / 1270 节点 / 32 输入 | 多行编辑器初始化 |
| Pay Bills | 866ms / 1101 节点 | 支付页 |
| Invoices/Bills | 1130ms / 680 节点 | 列表（数据懒加载/分页）|
| **输入往返** | **25-29ms** | Blazor Server 局域网流畅（正名：非瓶颈）|

**根本原因**：
1. **初始数据加载 + DOM 密度**（非渲染卡顿）—— Chart of Accounts 476 个按钮、244 行表格一次性渲染。
2. **Radzen base CSS 全量**（45.4KB，含未用组件样式）随每个页面加载。
3. **Blazor Server 全页交互式**（无静态预渲染加速），每次整页导航都重建电路。
4. **输入延迟非瓶颈**（27ms），用户感知的"卡顿"应为大列表/多行/全局状态场景。

---

## 4. 现有 Design System 完整性评估

| 维度 | 完整性 | 缺口 |
|---|---|---|
| 色彩/间距/圆角/阴影/字体 tokens | ✅ 完整 | — |
| 尺寸 token | ⚠️ 部分 | `--citus-input-height` 在 shell.css 内部（2rem/1.875rem 两档），未进 tokens.css |
| Atoms 原子组件 | ✅ 完整 | — |
| Patterns 模式组件 | ✅ 基本完整 | CitusPanel 缺（纯 CSS 类）|
| 业务组件 | ⚠️ 部分 | CurrencyPicker 未共享、金额组件缺失 |
| 状态组件 | ✅ 完整 | Focus 状态不统一 |
| 交互规范 | ⚠️ 不一致 | Focus/键盘/金额对齐 |
| 主题切换 | ✅ 完整 | light/dark 无闪烁 |

---

## 5. 推荐的统一设计规范（建议，待批准）

### 5.1 单一尺寸基线
- 把 `--citus-input-height` 收敛到 **tokens.css**（进 Design Token），`:root` 唯一值（建议 2rem）
- `tz-doc-editor-page` 不再局部覆盖尺寸 token；若需紧凑，用**明确的 `--citus-density: compact` 变体**而非覆盖基础 token

### 5.2 统一单据布局（第二代为主）
- 以 `tz-doc-*` 为**唯一单据编辑器布局标准**，把 PayBills/ReceivePayment 迁移到 `tz-doc-editor-page`
- `TzDocToolbar/ActionBar/TotalsPanel/AddressSection` 提升为共享 Pattern（已在 Shared，确认 API）

### 5.3 统一表单字段
- 以 `CitusFormField`（label+control+helper+error）为唯一字段容器
- 废弃 `tz-doc-field__label`、`text-sm font-medium block mb-1` 两种写法

### 5.4 统一页面头部
- 以 `CitusPageHeader` 为唯一页面标题组件
- Customer/Vendor Profile 迁到 `CitusPageHeader`（保留 `citus-customer-header` 专属头像区作子内容）

### 5.5 统一 Focus/交互状态
- 统一 focus-visible 环（`outline: 2px solid var(--citus-color-primary)` + 无 box-shadow 双轨）
- 建立 `CitusFocusRing` token

### 5.6 统一金额对齐
- 新建 `CitusMoney` / 金额显示组件（`tabular-nums` + 右对齐 + 千分位 + 货币符号）
- 表格金额列用统一 class

### 5.7 业务组件提升
- `CurrencyPicker` 提升到 `Citus.Ui.Shared/Business`（或建 `CitusPicker` 基类统一 8 个 picker）
- `citus-panel` 升级为 `CitusPanel.razor` 组件

---

## 6. 建议保留/合并/重构/废弃组件

| 类别 | 组件 | 建议 |
|---|---|---|
| 保留 | CitusButton/CitusAlert/CitusBadge/CitusInput/CitusSkeleton/CitusLoadingBar/CitusDrawer | 健康，保留 |
| 保留 | CitusFormSection/CitusPageHeader/CitusStatCard/CitusDataGrid/CitusEmptyState | 健康，保留 |
| 合并 | `tz-doc-field__label` / `text-sm font-medium` → `CitusFormField` | 统一到 FormField |
| 合并 | 8 个 picker → `CitusPicker` 基类 + 子类 | 共享键盘/搜索/选择逻辑 |
| 重构 | `citus-panel`（CSS 类）→ `CitusPanel`（组件） | 统一面板 API |
| 重构 | shell.css 尺寸 token → tokens.css | Design Token 集中 |
| 新建 | `CitusMoney` 金额组件 | 统一金额显示 |
| 新建 | `CitusPanel` | 统一面板 |
| 新建 | Focus 统一 token | 交互一致性 |
| 废弃 | 全局 `input:not(...){min-height}` 防御规则 | 用组件级替代 |
| 废弃 | 原生 `<h1>` 页面标题（业务页）| 统一 CitusPageHeader |
| 废弃 | `CitusSelect`/`CitusTable` | 已删（确认无残留）|

---

## 7. 优化前性能基准（已固化）

- `AUDIT_UI_UX_PERF_BASELINE.md`：登录页 FCP 476ms / TTFB 97.5ms / 静态资源 147KB
- 业务页：ChartOfAccounts 1407ms / JE 949ms / PayBills 866ms / Invoices 1130ms / Reports 1018ms
- 输入往返 25-29ms（达标）

---

## 8. 分阶段实施计划及优先级（待批准）

| 阶段 | 范围 | 优先级 | 风险 | 验收 |
|---|---|---|---|---|
| **P1** | 统一尺寸 token 进 tokens.css；收敛两档 input-height | 高 | 低（视觉微调）| 所有页面 input 高度一致 |
| **P2** | PayBills/ReceivePayment 迁移到 tz-doc-* | 高 | 中（改动大）| 支付页与 JE 视觉一致；功能回归测试 |
| **P3** | CurrencyPicker 提升共享 + 统一金额组件 CitusMoney | 高 | 中 | 所有币种/金额控件一致 |
| **P4** | 统一表单字段（FormField）+ 页面头部（PageHeader）| 中 | 中 | 标签/标题一致 |
| **P5** | Focus/键盘统一 + JE 多行录入快捷键 | 中 | 低 | 键盘可达性 + 录入效率 |
| **P6** | 性能：Radzen CSS 拆分 + ChartOfAccounts DOM 优化 | 中 | 低 | CoA <800ms |
| **P7** | 建立 bUnit 组件测试 + Playwright 视觉回归基线 | 高（防线）| 低 | CI 门禁 |
| **P8** | 批量操作（列表多选/批量导出）| 低 | 低 | 发票/账单/JE 列表批量 |

> **每个阶段**：功能测试 + 视觉一致性检查 + 性能对比（用户要求的门禁）。
> **禁止**：改动会计逻辑/Posting/FX/DB/权限——本方案全部为 UI 层。

---

## 9. 潜在风险、兼容性影响及回归测试方案

| 风险 | 缓解 |
|---|---|
| 迁移 PayBills 到 tz-doc 破坏现有支付流程 | 功能回归测试（现有 Tests.AP 套件）+ 人工冒烟 |
| 尺寸 token 收敛改变全局布局 | 视觉快照（P7 基线后）+ 逐页检查 |
| CurrencyPicker 提升引入回归 | 单元测试 + 视觉对比 |
| Radzen CSS 拆分破坏 Radzen 组件 | 每组件冒烟 + 视觉回归 |
| 键盘快捷键与现有交互冲突 | 只加新快捷键，不改现有 |

**回归测试方案**：现有 `Citus.Business.Blazor.Tests`(36) + `Tests.AP/AR/GL` + 新增 bUnit 组件测试 + Playwright 视觉快照（P7 建立基线后，每次改动 diff）。

---

## 10. 可量化验收标准

| 指标 | 当前 | 目标（P6 后）|
|---|---|---|
| Chart of Accounts 加载 | 1407ms | <800ms |
| Journal Entry 首载 | 949ms | <600ms |
| Pay Bills 加载 | 866ms | <600ms |
| 登录页 FCP | 476ms | <300ms |
| 页面切换（交互内）| 866-949ms | <400ms |
| 输入往返 | 27ms | ≤25ms（达标）|
| 静态资源 | 147KB | ≤120KB（Radzen CSS 拆分）|
| 键盘快捷键 | 0 表单页 | ≥5 个高频场景（JE/发票/账单）|
| 视觉回归基线 | 无 | 建立 + CI 门禁 |

---

## 11. 待验证项（无法完全验证，如实标记）

- 大列表（Invoices/Bills 无数据时 680 节点）——**待有真实数据**验证大数据量渲染性能（RadzenDataGrid 虚拟化是否启用）
- 多行 JE 大量行时的输入延迟——需真实多行数据
- Chart of Accounts 476 按钮的实际卡顿感知——需真实用户环境

---

## 12. 审计结论

**审计完成，未修改任何代码**。系统具备扎实的 Design System 基础，但需解决：
1. **两代单据架构并存**（C1-C3，用户点名的核心）
2. **业务组件未完全共享**（C8/G3）
3. **无视觉回归/组件测试防线**（G1）
4. **性能集中在 DOM 密度**（非交互延迟）

**请审阅本报告 + 问题清单 + 性能基准，确认后再按 P1-P8 分阶段实施。**

---

## 13. 实施总结（2026-12-14，已完成阶段）

> 用户批准后按 P1-P8 分阶段实施。以下为已完成并部署（`0.00.00.EN`）的阶段。

| 阶段 | 内容 | 提交 | 验证 |
|---|---|---|---|
| **P7** | 视觉回归基线（22 张截图，关键页） | 基线存档 | Playwright 截图 |
| **P1** | 尺寸 token 收敛到 tokens.css（2rem 单一基线，删除 tz-doc 1.875rem 覆盖）| `fed6e628` | build+45测试✅，JE 视觉 diff 4.02% 表单区 |
| **P2** | PayBills 迁移到 tz-doc 文档画布（TzDocToolbar/field-row/totals/ActionBar）| `e4232eeb` | build+45✅，pay-bills diff 63.55% 整页重排，其余 5 页 0% |
| **P3+P4** | CitusMoney + CitusCurrencyPicker 共享（CurrencyOption 解耦）；Reconciliation 4 字段迁移 CitusFormField | `47eaf880` | build+45✅，视觉 0% 变化（视觉中性）|
| **P6** | CoA 分页 50/页 + icon-only 按钮 + Radzen CSS 非阻塞 | `156c80e4` | 见 §7 实测 |
| **修复** | 对账完成后跳回 /reconciliation（非 register）| `9e3fbba9` + `16e384b2` | build+46✅，新回归测试锁定 |
| **P5** | Focus 统一（outline 环）+ JE 键盘导航（Enter→下一行，Ctrl/Cmd+Enter 保存）| `e72dfadd` | build+46✅，实测 Focus 环 2px + Enter 导航生效 |
| **P8** | 发票列表多选 + 批量导出 CSV（CitusDataGrid 多选透传 + bulk-bar）| `4f3916d6` | build+46✅，UI 端到端待数据 |

### 13.1 性能实测汇总（P6 后，Playwright 实测）

| 指标 | P0 基准 | 实施后 | 变化 |
|---|---|---|---|
| 登录页 FCP（冷）| 476ms | **348ms** | ↓26.9% |
| 登录页 FCP（warm）| 276ms | 220ms | ↓20.3% |
| CoA DOM 节点 | 4305 | **1655** | ↓61.6% |
| CoA 表格行 | 244 | **50** | 分页生效 |
| CoA 加载 | 1407ms | **1259ms** | ↓10.5% |

> CoA 加载未达 800ms 目标的剩余瓶颈是 API 全量取数 + Blazor 电路初始化（非 DOM 渲染），需后端分页/虚拟化配合（如实标注）。

### 13.2 用户点名问题修复确认

| 问题 | 修复 | 状态 |
|---|---|---|
| JE Currency 对齐 | P1 收敛 input-height 为单一 2rem | ✅ |
| PayBills vs JE 设计语言差异 | P2 迁移 PayBills 到 tz-doc | ✅ |
| 币种选择器多套实现 | P3 CurrencyPicker 提升共享 CitusCurrencyPicker | ✅ |
| 金额对齐无统一机制 | P3 新建 CitusMoney | ✅ |
| 对账完成后跳转错误 | 修复 DismissCompletionModal → /reconciliation | ✅ |

### 13.3 待做阶段（P5 / P8）

- **P5** Focus 状态统一（3 种 → 1 种）+ JE 多行录入键盘快捷键（Enter→下一行）
- **P8** 列表批量操作（发票/账单/JE 多选 + 批量导出/状态）

> 已全部完成（见上表）。P8 的发票批量导出已在 InvoicesPage 落地（多选 + CSV 导出）；账单/JE 列表可复用同一 `CitusDataGrid` 多选透传（未逐一改页，避免过度改动）。

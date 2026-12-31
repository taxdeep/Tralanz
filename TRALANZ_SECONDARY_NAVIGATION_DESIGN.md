# Tralanz 二级导航（Secondary Navigation）设计方案

| 项目 | 内容 |
|---|---|
| 状态 | **已确认并实施**（2026-12-31 按 §6 建议确认；Q5 参考图片未提供）。实施偏差见 §8 |
| 日期 | 2026-12-31 |
| 范围 | Business 应用（`Citus.Business.Blazor`）的侧栏一级目录、二级导航、Create new 菜单与导航相关失效链接 |
| 不在范围 | 页面内部布局、表单 / 表格样式、配色与字体、SysAdmin 应用、移动端、个人收藏 / 书签 |
| 需同步修订 | `TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md` §21.1、`UI_NAVIGATION_AND_DESIGN_SYSTEM_SPEC.md` §3、`ModuleManifestVocabulary.NavSections` |

## 净室声明

- 参考输入（均为公开文档与可观察行为，访问日期 2026-12-31）：
  - QuickBooks Online 帮助中心与官方博客：
    - <https://quickbooks.intuit.com/learn-support/en-ca/help-article/invoicing/understand-navigation-menu-quickbooks-online/L8cX8o5Ep_CA_en_CA>
    - <https://quickbooks.intuit.com/ca/resources/accountants/business-and-accountant-view-consolidation>
    - <https://quickbooks.intuit.com/ca/resources/accountants/quickbooks-launches-new-customizable-left-navigation-menu>
    - <https://quickbooks.intuit.com/blog/whats-new/quickbooks-launches-new-navigation-to-make-you-more-efficient/>
    - <https://quickbooks.intuit.com/community/other-questions-9/revert-to-old-side-menu-92605>
  - ERPNext / Frappe 公开用户手册与论坛：
    - <https://docs.frappe.io/erpnext/workspace>
    - <https://docs.frappe.io/framework/user/en/desk/navigation/workspace>
    - <https://docs.frappe.io/framework/user/en/desk/navigation/sidebar>
    - <https://discuss.frappe.io/t/erpnext-16-beta-version-navigation-between-modules-feels-confusing/156969>
- 输入类型：仅公开文档与可观察行为。
- 声明：未使用参考实现源码、内部 schema、素材或测试夹具；导航分组、命名与组件为 Tralanz 独立设计。界面文案使用 Tralanz 自有措辞（见 §4.4 中对既有标签的改名）。

---

## 1. 现状审查

### 1.1 现有结构（`BusinessShellState.NavigationSections`）

侧栏是 8 个分组、共 45 个条目的平铺长列表，所有分组默认展开，每个分组可单独折叠（折叠状态刷新后丢失）。没有二级导航组件；进入某个页面后，页面内看不到同模块的其他功能。

```
Core            Dashboard · Invoices · Bills
Tasks*          Tasks · Margin Report                         (*仅启用 task 模块时显示)
Sales & Get Paid  Overview · Customers · Quotes · Sales Orders · Sales Receipts ·
                Receive Payment · Credit Memos · Refund Receipts
Expense & Bills Overview · Vendors · Purchase Orders · Bills · Expenses · Pay Bills · Vendor Credits
Warehouse       Products & Services · Warehouses · Sales Issue COGS · Drop-ship Clearing
Banking         Bank Register · Reconciliation · Account Transfers · Bank Deposits
Accounting      Chart of Accounts · Journal Entry · Reports
Settings        Company Settings · Modules · Accounting Periods · Year-end Pre-close ·
                Member Permissions · Custom Fields · Background Jobs · API Keys ·
                Webhooks · Imports · Audit Logs · Tax Returns
```

另外还有三个入口：
- 顶栏用户菜单：Profile、My Companies、Session。
- Create new 菜单：3 列共 27 项，其中 10 项是不可点击的 "Coming soon"。
- `/settings` 落地页：9 张设置卡片，包括 Profile、Currencies、Money Decimals、Date Format、Fiscal Year、Payment Terms、Sales Tax、Numbering、Invoice Templates。

路由清单：共 110 个 `@page` 路由，详见附录 A。

### 1.2 存在的问题

| # | 问题 | 证据 | 影响 |
|---|---|---|---|
| P1 | **侧栏过长、层级扁平** | 8 个分组 + 45 项全部展开，常规屏幕需要滚动才能看到 Banking / Accounting / Settings | 查找慢；高频功能被埋在列表中段 |
| P2 | **重复入口** | Bills 同时出现在 Core 和 Expense & Bills；两个 "Overview" 同名；Invoices 只在 Core，Sales 分组里反而没有 | 用户不确定哪个是"正确"位置；激活高亮出现在两处 |
| P3 | **分类不合理** | Settings 混入了周期性会计工作（Accounting Periods、Year-end Pre-close、Tax Returns）和数据操作（Imports）；Warehouse 里的 Sales Issue COGS / Drop-ship Clearing 是会计核对视图，名称也不直观；Reports 放在 Accounting 下，深度与其使用频率不符 | 会计月结 / 年结 / 报税要跨 Settings、Accounting、Banking 三处找 |
| P4 | **无二级导航，页面缺少上下文** | 进入 `/bills/{id}` 等详情页后，看不到同模块的兄弟功能；回到列表只能靠侧栏或浏览器后退 | 每次切换都要回侧栏重新定位 |
| P5 | **同类 UI 各自实现** | 客户 / 供应商档案页各自手写了 tab 条（`citus-customer-tabs`），没有共享的导航组件 | 新模块只能继续复制；样式与可访问性不一致 |
| P6 | **失效链接** | Dashboard 有 6 个链接指向不存在的路由：`manual-journals/new`、`journal-entries`、`journal-entries/{id}`、`reports/ar-aging`、`reports/ap-aging`、`reports/income-statement` | 点击后 404 或报表不存在，直接打断高频操作 |
| P7 | **Create new 菜单噪音** | 27 项中有 10 项是灰色 "Coming soon"；"Add Customer" / "Add Product/Service" 链到列表页；已上线的 Bank Deposit、Account Transfer 没有新建入口 | 降低创建效率；菜单与侧栏分组不一致 |
| P8 | **同一功能多路由** | 报税页同时挂在 `/tax-return` 与 `/settings/tax-return`，列表在 `/tax-returns`；对账有 `/reconciliation` 与 `/banking/register/{id}/reconcile` 两个入口 | 高亮规则无法覆盖，用户会在"同一页面"看到不同的侧栏状态 |
| P9 | **权威文档之间冲突** | `UI_NAVIGATION_AND_DESIGN_SYSTEM_SPEC.md` §3 仍是旧的 5 分组，并明确禁止顶级 Banking；`TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md` §21.1（2026-12-27 修订）已承认 8 分组，包括 Banking | 开发者无法判断应遵循哪一份 |
| P10 | **导航不随权限过滤** | `NavMenuItem` 只有 `ModuleKey`，所有角色看到相同菜单，无权限的页面点进去后才被 API 拒绝 | 不影响安全（后端已拦截），但无关条目增加干扰（见 §6 待定问题 Q3） |
| P11 | **既有标签沿用参考产品措辞** | "Sales & Get Paid"、"Expense & Bills" 与某参考产品菜单文案高度一致 | 与净室原则 §3 "文案独立" 不符 |

---

## 2. 参考研究结论（只取原则，不照搬）

| 参考 | 值得借鉴 | 需要避开 |
|---|---|---|
| QBO（公开帮助文档） | 按业务任务分组（收钱 / 付钱 / 记账），客户归入销售、供应商归入采购；全局唯一的新建入口；"侧栏 → 悬停浮层 → 模块内标签页" 三段式，常用页面一次点击可达；会计人员与业主使用同一套菜单 | 频繁改版破坏肌肉记忆；仅图标的大入口难以识别；可固定的槽位过少 |
| ERPNext（公开用户手册） | 一个模块对应一个工作区，便于扩展；模块入口统一（主数据 / 业务单据 / 报表 / 设置）；导航随角色权限过滤；"出厂 → 站点 → 个人" 的分层配置 | 工作区落地页变成"链接堆放处"；点击链接后侧栏切换模块，丢失上下文；完成同一操作需要更多点击 |

据此确定的设计原则：

1. **一级按会计工作流分组，不按单据类型**：日常收付 → 银行 → 记账 → 报表 → 产品库存 → 设置。
2. **每个功能只有一个导航位置**；Create new 是唯一的"新建"入口。
3. **任何二级页面一次点击可达**：侧栏悬停 / 键盘聚焦弹出浮层，直接跳到二级页面。
4. **进入模块后始终有上下文**：内容区顶部的二级导航条显示同模块全部功能，详情页 / 新建页也高亮所属条目。
5. **单一配置源 + 共享组件**：侧栏、浮层、二级导航条、高亮规则都由同一份目录配置驱动。
6. **不做模块落地页**：已有的 Overview 页作为该模块的第一个二级条目，不新增"链接卡片"式工作区，避免链接堆放。
7. **侧栏保留文字标签**：不做仅图标的侧栏（折叠态除外，折叠态浮层显示模块名）。

---

## 3. 优化前后目录对照

### 3.1 一级目录

| 优化前（8 组，45 行） | 优化后（9 个一级入口，侧栏 9 行） |
|---|---|
| Core | **Dashboard**（单页，无二级） |
| Sales & Get Paid | **Sales**（销售与收款） |
| Expense & Bills | **Purchases**（采购与付款） |
| Banking | **Banking**（银行） |
| Accounting | **Accounting**（会计与期末） |
| —（Reports 位于 Accounting 下） | **Reports**（单页，无二级） |
| Warehouse | **Products & Inventory**（产品与库存） |
| Tasks*（可选模块） | **Tasks***（可选模块，未启用时整组隐藏，行为不变） |
| Settings | **Settings**（固定在侧栏底部） |

排序依据：会计人员的使用频率，依次为日常收付、银行、记账与期末、报表、主数据、设置。

### 3.2 二级目录（完整对照）

下表中"路由"列全部为**现有路由，不新增、不删除、不改名**；"来源"列标明该条目在优化前的位置。

**Dashboard** — `/dashboard`（来源：Core）

**Sales**

| 二级条目 | 路由 | 同时高亮的路由 | 来源 |
|---|---|---|---|
| Overview | `/sales-overview` | | Sales & Get Paid |
| Customers | `/customers` | `/customers/{id}` | Sales & Get Paid |
| Quotes | `/quotes` | `/quotes/*` | Sales & Get Paid |
| Sales Orders | `/sales-orders` | `/sales-orders/*` | Sales & Get Paid |
| Invoices | `/invoices` | `/invoices/*`、`/documents/invoice/*` | **Core**（移入） |
| Receive Payment | `/receive-payment` | `/documents/receive_payment/*`、`/documents/credit_application/*` | Sales & Get Paid |
| Sales Receipts | `/sales-receipts` | `/sales-receipts/*` | Sales & Get Paid |
| Credit Memos | `/credit-memos` | `/credit-memos/*`、`/documents/credit_note/*` | Sales & Get Paid |
| Refund Receipts | `/refund-receipts` | `/refund-receipts/*` | Sales & Get Paid |

**Purchases**

| 二级条目 | 路由 | 同时高亮的路由 | 来源 |
|---|---|---|---|
| Overview | `/expense-overview` | | Expense & Bills |
| Vendors | `/vendors` | `/vendors/{id}` | Expense & Bills |
| Purchase Orders | `/purchase-orders` | `/purchase-orders/*`（含 convert-to-expense） | Expense & Bills |
| Bills | `/bills` | `/bills/*`、`/documents/bill/*` | Expense & Bills（**删除 Core 中的重复项**） |
| Pay Bills | `/pay-bills` | `/documents/pay_bill/*`、`/documents/vendor_credit_application/*` | Expense & Bills |
| Expenses | `/expenses` | `/expenses/*` | Expense & Bills |
| Vendor Credits | `/vendor-credits` | `/vendor-credits/*`、`/documents/vendor_credit/*` | Expense & Bills |

**Banking**

| 二级条目 | 路由 | 同时高亮的路由 | 来源 |
|---|---|---|---|
| Bank Register | `/banking/register` | `/banking/register/{id}` | Banking |
| Bank Deposits | `/bank-deposits` | `/bank-deposits/*` | Banking |
| Account Transfers | `/bank-transfers` | `/bank-transfers/*` | Banking |
| Reconciliation | `/reconciliation` | `/banking/register/*/reconcile`、`/banking/reconciliation/*` | Banking |

**Accounting**

| 二级条目 | 路由 | 同时高亮的路由 | 来源 |
|---|---|---|---|
| Chart of Accounts | `/chart-of-accounts` | | Accounting |
| Journal Entries | `/journal-entry` | `/journal-entry/*`、`/documents/manual_journal/*` | Accounting |
| Tax Returns | `/tax-returns` | `/tax-returns/*`、`/tax-return`、`/settings/tax-return` | **Settings**（移入） |
| Accounting Periods | `/settings/accounting-periods` | | **Settings**（移入） |
| Year-end Close | `/settings/year-end-pre-close` | | **Settings**（移入） |

Accounting 内用分隔把条目分成三组：记账（Chart of Accounts、Journal Entries）、报税（Tax Returns）、期末（Accounting Periods、Year-end Close）。月结 / 年结的全部操作集中在一个模块。

**Reports** — `/reports`，同时高亮 `/reports/*`（来源：Accounting 下的子项，提升为一级）

**Products & Inventory**

| 二级条目 | 路由 | 同时高亮的路由 | 来源 |
|---|---|---|---|
| Products & Services | `/items` | | Warehouse |
| Warehouses | `/company/warehouses` | `/company/inventory/activate` | Warehouse |
| COGS Postings | `/company/inventory/cogs-postings` | | Warehouse（原名 Sales Issue COGS） |
| Drop-ship Clearing | `/company/inventory/drop-ship-clearing` | | Warehouse |

**Tasks**（可选模块，`ModuleKey = task`）：Tasks（`/tasks`，含 `/tasks/new`、`/tasks/{id}`）、Margin Report（`/tasks/reports/margin`）。不变。

**Settings**（固定在侧栏底部）

| 二级条目 | 路由 | 同时高亮的路由 | 来源 |
|---|---|---|---|
| Company | `/settings` | `/settings/profile`、`currencies`、`money-decimals`、`date-format`、`fiscal-year`、`payment-terms`、`tax-rates`、`numbering`、`invoice-templates/*` | Company Settings（含 9 张卡片，卡片保留） |
| Users & Permissions | `/settings/permissions` | | Member Permissions |
| Modules | `/settings/modules` | | Settings |
| Custom Fields | `/settings/custom-fields` | | Settings |
| Imports | `/settings/imports` | `/settings/imports/new` | Settings |
| API Keys | `/settings/api-keys` | | Settings |
| Webhooks | `/settings/webhooks` | | Settings |
| Background Jobs | `/settings/jobs` | | Settings |
| Audit Logs | `/settings/audit-logs` | | Settings |

**不属于任何模块的页面**：不显示二级导航条，侧栏无高亮。包括：
- 登录相关：`/`、`/login`、`/forgot-password`、`/reset-password`。
- 系统页：`/error`、`/not-found`、`/preview`（仅 DEBUG）。
- 个人：`/account/profile`、`/account/companies`、`/session`，仍在顶栏用户菜单中。

### 3.3 数量变化

| 指标 | 优化前 | 优化后 |
|---|---|---|
| 侧栏常驻行数 | 8 个分组标题 + 45 项 | 9 项 |
| 重复入口 | 1 个（Bills） | 0 |
| 任一二级页面的点击次数 | 1（但需要滚动查找） | 1（悬停浮层）或 2（进入模块后用二级导航条） |
| 有导航归属的业务路由 | 部分（详情 / 新建页常常无高亮） | 全部（由附录 A 的覆盖测试保证） |
| Create new 中不可点击的项 | 10 | 0 |
| Dashboard 失效链接 | 6 | 0 |

---

## 4. 交互与组件设计

### 4.1 布局

```
┌──────────── 顶栏（不变：品牌 / 搜索 / 公司 / 用户菜单）────────────┐
├────────────┬─────────────────────────────────────────────────────┤
│ + Create   │ Sales                                               │  ← 二级导航条
│            │ Overview  Customers  Quotes  Sales Orders  Invoices │
│ Dashboard  │ ─────────────────────── ━━━━━━━━ ───────── More ▾   │
│ Sales    ▸ ├─────────────────────────────────────────────────────┤
│ Purchases▸ │ 页面头部（CitusPageHeader，不变）                    │
│ Banking  ▸ │ 页面内容（不变）                                     │
│ Accounting▸│                                                     │
│ Reports    │                                                     │
│ Products ▸ │                                                     │
│ Tasks    ▸ │                                                     │
│            │                                                     │
│ Settings ▸ │                                                     │
│ «Collapse  │                                                     │
└────────────┴─────────────────────────────────────────────────────┘
```

### 4.2 侧栏（一级）

- 每行包括图标、文字、右侧 `▸` 指示符（有二级时显示），沿用现有 `.citus-nav-menu__link` 的尺寸、圆角、颜色和激活样式。
- **高亮**：当前路由所属模块的一行高亮，按 §5.2 的规则解析。
- **点击**：进入该模块的第一个二级条目（例如 Sales → Overview，Banking → Bank Register）。
- **悬停浮层**：鼠标停留约 150ms 后，在侧栏右侧弹出浮层。浮层顶部是模块名，下面列出该模块全部二级条目，含组内分隔。点击条目直接跳转；移出后关闭。浮层只服务鼠标操作（见 §8）。
- **折叠态**：侧栏只显示图标，悬停浮层依旧可用，浮层标题显示模块名，用来解决仅图标难以识别的问题。
- 移除现有的分组折叠按钮。只有 9 行，折叠已没有必要。

### 4.3 二级导航条（内容区顶部）

- 位置：内容区最上方，位于维护横幅、公司访问横幅之后，页面头部之前；由 `MainLayout` 统一渲染，**各页面无需改动**。
- 样式：复用现有下划线 tab 视觉（与 `citus-customer-tabs` 一致：`--citus-text-sm`、500 字重、2px 主色下划线、底部 1px 分隔线）。模块名作为 `<nav>` 的无障碍名称（见 §8）。
- 详情页、新建页、编辑页也显示，并高亮所属条目。例如 `/bills/{id}/edit` 高亮 Purchases → Bills。
- 宽度不足时，条目行横向滚动（见 §8）。
- 组内分隔（如 Accounting 的三组）显示为细竖线。
- 可访问性：`<nav aria-label="{模块名}">`，激活项带 `aria-current="page"`，全部为真实链接（支持中键 / 新标签打开；新标签需重新登录的问题见 2026-12-11 记录，不在本次范围）。
- 只有一个条目的模块（Dashboard、Reports）不显示二级导航条。
- 页面内部的第三级 tab（如客户档案的 Transactions / Quotes & Orders）保持现状，不受影响。

### 4.4 文案调整（仅标签，不改路由）

| 原标签 | 新标签 | 理由 |
|---|---|---|
| Sales & Get Paid | Sales | 简洁；去除参考产品措辞（P11） |
| Expense & Bills | Purchases | 同上；与客户 / 销售对称 |
| Warehouse | Products & Inventory | 该组首项是产品与服务主数据，不只是仓库 |
| Journal Entry | Journal Entries | 目标页是列表 |
| Sales Issue COGS | COGS Postings | 说明内容，而不是内部流程名 |
| Year-end Pre-close | Year-end Close | 页面标题保持不变；仅导航标签缩短 |
| Member Permissions | Users & Permissions | 与内容一致 |
| Company Settings | Company | 已在 Settings 模块内，无需重复 |

### 4.5 Create new 菜单

- 列与侧栏一级对齐，分为 **Sales | Purchases | Banking & Accounting | Other** 四列。
- 删除 10 个 "Coming soon" 占位项（Customer Deposit、AR Return、AR Refund、AR Write-Off、Vendor Prepayment、Return to Vendor、Vendor Return、Vendor Refund、Warehouse Transfer、Add Warehouse）。功能上线时再加回。
- 新增已有页面的入口：Bank Deposit（`/bank-deposits/new`）、Account Transfer（`/bank-transfers/new`）。
- 保留 module 过滤（Task）。

### 4.6 Dashboard 失效链接修复

| 现链接 | 改为 |
|---|---|
| `manual-journals/new` | `journal-entry/new` |
| `journal-entries` | `journal-entry` |
| `journal-entries/{id}` | `journal-entry/review/{id}` |
| `reports/ar-aging` | `reports/ar-aging-summary` |
| `reports/ap-aging` | `reports/ap-aging-summary` |
| `reports/income-statement` | `reports/profit-and-loss` |

---

## 5. 技术方案

### 5.1 单一配置源

在 `Citus.Ui.Shared/Navigation` 扩展现有模型，**不引入新的依赖**：

```csharp
public sealed record class NavModule          // 一级
{
    public required string Key { get; init; }   // 稳定键：sales / purchases / banking ...
    public required string Title { get; init; }
    public IconName Icon { get; init; }
    public string? ModuleKey { get; init; }      // 可选模块开关（如 task），沿用现有语义
    public IReadOnlyList<NavMenuItem> Items { get; init; } = [];
}

public sealed record class NavMenuItem         // 二级（现有类型，新增两个可选字段）
{
    public string Title / Href / IconName Icon / string? ModuleKey   // 现有字段不变
    public IReadOnlyList<string> AlsoMatches { get; init; } = [];     // 额外高亮的路由前缀，支持单段通配 *
    public string? Group { get; init; }                               // 组内分隔标记
}
```

- Business 的目录定义从 `BusinessShellState.NavigationSections` 抽出到 `BusinessNavigationCatalog`（一个静态文件），作为侧栏、浮层、二级导航条、Create new 分组的唯一来源。`ShellState` 继续对外暴露它，`ModuleFlags` 过滤逻辑不变。
- `NavSection` 在迁移完成后删除；`SysAdminNavMenu` 使用的部分保持不变（SysAdmin 不在本次范围）。

### 5.2 路由解析器

`NavigationResolver.Resolve(relativePath) → (NavModule?, NavMenuItem?)`

- 规则：对每个条目的 `Href` 与 `AlsoMatches` 做按段前缀匹配，取**最长匹配**。这样 `/settings/tax-return` 会命中 Accounting → Tax Returns，而不是 Settings → Company。
- 忽略查询串与大小写。
- 是纯函数，侧栏高亮与二级导航条共用；同时取代现在 `BusinessNavMenu.MatchFor` 的 Exact / Prefix 特判。

### 5.3 组件

| 组件 | 位置 | 职责 |
|---|---|---|
| `CitusSecondaryNav` | `Citus.Ui.Shared`（可复用，后续 SysAdmin 也能用） | 输入：标题、条目列表、激活键。渲染 tab 条、组分隔、溢出 More 菜单、ARIA。不依赖 Business 状态 |
| `CitusNavFlyout` | `Citus.Ui.Shared` | 输入：标题、条目列表。负责悬停延迟、键盘、Esc、焦点管理 |
| `BusinessNavMenu` | Business（改写） | 渲染 9 个一级入口 + 浮层；按解析器结果高亮 |
| `BusinessSecondaryNav` | Business（新增，薄包装） | 订阅路由变化，调用解析器，把结果传给 `CitusSecondaryNav`；在 `MainLayout` 中挂载一次 |

样式全部写进 `Citus.Ui.Shared/Styles/shell.css`，只使用现有 `--citus-*` token，不新增颜色、字号或间距值。

### 5.4 模块清单（Manifest）联动

- `ModuleManifestVocabulary.NavSections` 改为校验一级**稳定键**（`dashboard, sales, purchases, banking, accounting, reports, inventory, tasks, settings`），不再校验显示标题。今后改标签不需要改清单。
- 现有 5 个清单的 `NavSection` / `Section` 改为对应的键（例如 `"Settings"` 改为 `"settings"`，`"Tasks"` 改为 `"tasks"`）。
- 校验器规则 M008 / M019 语义不变；同步更新 `Tests.Platform` 中相关断言。

### 5.5 保持不变的内容（对应要求 5、7）

- **路由**：110 个路由一个不改，旧书签和搜索投影（`search_documents` 的 URL）继续可用。
- **权限**：后端授权不变；module 开关过滤不变。
- **业务逻辑**：页面组件内部不改动。只有 `DashboardPage` 修 6 个链接，`CreateNewButton` 调整条目。
- **视觉**：沿用现有字体、颜色、间距和激活样式；新增的二级导航条复用现有 tab 视觉。

---

## 6. 待确认问题

| # | 问题 | 建议 |
|---|---|---|
| Q1 | 是否采用"侧栏一级 + 悬停浮层 + 内容区二级导航条"的组合？备选是"侧栏内手风琴展开当前模块，不加二级导航条" | **采用组合**：手风琴方案没有解决详情页缺少上下文的问题（P4），而且跨模块仍需 2 次点击 |
| Q2 | Tax Returns 放在 Accounting 下，还是单独做一级 "Taxes"？ | **放在 Accounting 下**：目前只有报税列表 / 详情两页；等销项税重设计（`SALES_TAX_REDESIGN.md`）落地、页面增多后再拆分 |
| Q3 | 导航是否按用户权限隐藏无权条目？ | **本次不做**：Shell 目前没有前端可用的权限令牌集合，需要新增接口，超出范围。配置模型预留可选字段，作为下一步 |
| Q4 | Settings 是否保留在侧栏底部，还是改成顶栏齿轮？ | **保留在侧栏底部**：改动小，入口位置与现状一致 |
| Q5 | 您提到的参考图片在本次对话中没有收到 | 请补发；如果图片中的布局与 §4.1 不同，以图片为准调整后再开发 |

---

## 7. 实施计划（确认后执行）

| 步骤 | 内容 | 验证 |
|---|---|---|
| 1 | `NavModule` / `NavMenuItem` 扩展、`BusinessNavigationCatalog`、`NavigationResolver` | 单元测试：用反射枚举全部 `@page` 路由，逐一断言解析结果等于附录 A 的期望模块 / 条目，或属于"无模块"白名单。新增页面若未归类，测试失败 |
| 2 | `CitusSecondaryNav` + `BusinessSecondaryNav`，在 `MainLayout` 中挂载 | bUnit：激活项、`aria-current`、溢出 More、module 开关隐藏、无模块页不渲染 |
| 3 | 侧栏改为一级 + `CitusNavFlyout` | bUnit：高亮、浮层键盘操作；人工检查折叠态 |
| 4 | Create new 分组调整；Dashboard 6 个链接修复 | bUnit / 链接断言：所有 href 都能被路由表解析 |
| 5 | Manifest 词表改为键；更新 5 个清单与 `Tests.Platform` | `Tests.Platform` 全绿 |
| 6 | 修订 `TRALANZ_PRODUCT_ENGINEERING_AUTHORITY.md` §21.1 与 `UI_NAVIGATION_AND_DESIGN_SYSTEM_SPEC.md` §3，消除冲突（P9） | 文档审阅 |
| 7 | 全量构建、测试、`bash tools/check-architecture-guardrails.sh`；本地启动后逐模块走查 | 构建 0 错误；测试全绿；G1–G8 PASS；UI 视觉基线会因新增二级导航条而变化，需要重拍基线 |

---

## 附录 A：路由归属总表（实现时作为测试数据）

| 模块 | 路由 |
|---|---|
| dashboard | `/dashboard` |
| sales | `/sales-overview`、`/customers`、`/customers/{id}`、`/quotes`、`/quotes/new`、`/quotes/{id}`、`/quotes/{id}/edit`、`/sales-orders`、`/sales-orders/new`、`/sales-orders/{id}`、`/sales-orders/{id}/edit`、`/invoices`、`/invoices/new`、`/invoices/{id}`、`/invoices/{id}/edit`、`/receive-payment`、`/sales-receipts`、`/sales-receipts/new`、`/sales-receipts/{id}`、`/credit-memos`、`/credit-memos/new`、`/credit-memos/{id}`、`/refund-receipts`、`/refund-receipts/new`、`/refund-receipts/{id}` |
| purchases | `/expense-overview`、`/vendors`、`/vendors/{id}`、`/purchase-orders`、`/purchase-orders/new`、`/purchase-orders/{id}`、`/purchase-orders/{id}/edit`、`/purchase-orders/{id}/convert-to-expense`、`/bills`、`/bills/new`、`/bills/{id}`、`/bills/{id}/edit`、`/pay-bills`、`/expenses`、`/expenses/new`、`/expenses/{id}`、`/vendor-credits`、`/vendor-credits/new`、`/vendor-credits/{id}` |
| banking | `/banking/register`、`/banking/register/{id}`、`/banking/register/{id}/reconcile`、`/reconciliation`、`/banking/reconciliation/draft/{id}`、`/banking/reconciliation/{id}/report`、`/bank-deposits`、`/bank-deposits/new`、`/bank-deposits/{id}`、`/bank-transfers`、`/bank-transfers/new`、`/bank-transfers/{id}` |
| accounting | `/chart-of-accounts`、`/journal-entry`、`/journal-entry/new`、`/journal-entry/review/{id}`、`/tax-returns`、`/tax-returns/{id}`、`/tax-return`、`/settings/tax-return`、`/settings/accounting-periods`、`/settings/year-end-pre-close` |
| reports | `/reports`、`/reports/{key}` |
| inventory | `/items`、`/company/warehouses`、`/company/inventory/activate`、`/company/inventory/cogs-postings`、`/company/inventory/drop-ship-clearing` |
| tasks | `/tasks`、`/tasks/new`、`/tasks/{id}`、`/tasks/reports/margin` |
| settings | `/settings`、`/settings/profile`、`/settings/currencies`、`/settings/money-decimals`、`/settings/date-format`、`/settings/fiscal-year`、`/settings/payment-terms`、`/settings/tax-rates`、`/settings/numbering`、`/settings/invoice-templates`、`/settings/invoice-templates/new`、`/settings/invoice-templates/{id}`、`/settings/permissions`、`/settings/modules`、`/settings/custom-fields`、`/settings/imports`、`/settings/imports/new`、`/settings/api-keys`、`/settings/webhooks`、`/settings/jobs`、`/settings/audit-logs` |
| 按 SourceType 归属 | `/documents/{type}/{id}`：invoice → Invoices；credit_note → Credit Memos；receive_payment、credit_application → Receive Payment；bill → Bills；vendor_credit → Vendor Credits；pay_bill、vendor_credit_application → Pay Bills；manual_journal → Journal Entries |
| 无模块 | `/`、`/login`、`/forgot-password`、`/reset-password`、`/error`、`/not-found`、`/preview`、`/session`、`/account/profile`、`/account/companies` |

---

## 8. 实施记录与偏差（2026-12-31）

| 项 | 设计稿 | 实际实施 | 原因 |
|---|---|---|---|
| 二级导航条溢出 | 收进 "More ▾" | 条目行横向滚动 | `CitusMoreMenu` 的菜单项是按钮加回调，不是链接；"More" 需要 JS 测量宽度。最宽的模块只有 9 项，常见屏幕放得下 |
| 浮层键盘操作 | `→` / `Enter` 打开，`Esc` 关闭 | 纯 CSS 悬停；链接不进入 Tab 顺序，并带 `aria-hidden` | 键盘用户已经能通过模块行和二级导航条到达同样的链接；若每个模块的浮层都进入 Tab 顺序，键盘遍历会多出约 50 个停顿 |
| 页面标题上方的模块名（Eyebrow） | 未提及 | 39 个页面的 "Sales & Get Paid" / "Expense & Bills" / "Warehouse" 改为 Sales / Purchases / Products & Inventory | 避免二级导航条与页面标题上方的模块名不一致 |
| `NavSection` 类型 | 迁移后删除 | 保留 | SysAdmin 侧栏仍在使用（不在本次范围） |
| 二级导航条左侧的模块名 | 显示模块名小标题 | 不显示；模块名只作为 `<nav>` 的 `aria-label` | 预览中它与页面标题上方的模块名（Eyebrow）上下重复；侧栏高亮行已能说明当前模块 |
| 权威文档 §21.2 | — | 删除"禁止将 Reports 移出 Accounting"，改为历史说明；新增"一页一个入口"和"新页面必须归类"两条规则 | 与本方案中 Reports 作为一级入口一致 |


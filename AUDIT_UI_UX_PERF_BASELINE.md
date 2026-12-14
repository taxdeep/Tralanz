# Citus 前端性能基准（审计-3 实测数据）

> 采集方式：服务器 (192.168.2.97) 上 Playwright 1.66 + Chromium headless，访问 http://127.0.0.1:3000/
> 采集时间：2026-12-13
> 环境：Kestrel 本地回环，无网络延迟干扰（纯应用侧开销）

## 1. 登录页（Sign in | Tralanz Books）

| 指标 | 冷启动 (cold) | 重复访问 (warm) | 导航 (navigate) |
|---|---|---|---|
| wallLoad（墙钟） | **891 ms** | 709 ms | 662 ms |
| TTFB | **97.5 ms** | 20.5 ms | 16.8 ms |
| FCP | **476 ms** | 276 ms | 244 ms |
| DOMContentLoaded | 515.8 ms | 281.9 ms | 250.4 ms |
| load 事件 | 876.1 ms | 699 ms | 653.5 ms |
| 达到稳定（networkidle） | 1393 ms | 1209 ms | 1163 ms |
| DOM 节点数 | 343 | 343 | 343 |
| 表单控件数 | 3 | 3 | 3 |
| 请求数 | 15 | 15 | 15 |
| Blazor WebSocket | ✅ 建立成功（errors=0） | ✅ | ✅ |

**解读**
- 冷启动 TTFB 97.5ms（Blazor Server 首屏 SSR 渲染 + 认证检查）
- 冷 → 热 TTFB 从 97.5ms 降到 20.5ms（服务端 JIT/连接池预热）
- FCP 476ms 冷启动：**偏慢**，主要是 blazor.web.js（47.6KB）+ Radzen base CSS（45.4KB）阻塞首屏
- load→networkidle 还有 ~500ms 尾巴（Blazor 交互初始化）

## 2. 静态资源真实大小（gzip/br 后，服务器实测）

| 资源 | 大小 | 说明 |
|---|---|---|
| root HTML（SSR 首屏） | 22.3 KB | 含内联样式 |
| `_content/Radzen.Blazor/css/default-base.css` | **45.4 KB** | Radzen 基础 CSS（含未用组件样式） |
| `_framework/blazor.web.js` | **47.6 KB** | Blazor 运行时 |
| `_content/Radzen.Blazor/Radzen.Blazor.js` | 14.5 KB | Radzen JS |
| `app.<hash>.css`（Citus 主样式，Tailwind+shell.css 合并） | 13.7 KB | 压缩后很健康 |
| `Citus.Business.Blazor.<hash>.styles.css` | 0.9 KB | 组件 scoped CSS |
| citus-numeric-input.js | 1.1 KB | |
| business-auth.js / citus-downloads.js / citus-user-menu.js | 0.4/0.75/0.72 KB | |
| **合计** | **≈ 147 KB** | **静态资源总量健康** |

> 注：早期一次采集出现 4.2MB 是 Playwright `page.route` 拦截重复计数造成的假数据，已用 curl 直测校正。真实静态总量 ≈147KB。

## 3. 关键结论（性能）

### 已量化的真实问题
- **P1【中】FCP 476ms 冷启动偏慢**：blazor.web.js(47.6KB) + Radzen base CSS(45.4KB) 在 head 中同步阻塞。两者合计 93KB 是首屏关键路径的最大块。
- **P2【中】Radzen base CSS 45.4KB 全量加载**：`default-base.css` 包含 Radzen 全部组件的基线样式，但登录页只用了 TextBox/Button。业务页虽用得多，但仍是全量。
- **P3【低】load→networkidle 尾巴 ~500ms**：Blazor 交互初始化（WebSocket negotiate + initializers）。

### 需业务页才能验证的（待账号）
- 表格大数据量渲染（RadzenDataGrid 虚拟化是否启用）
- 页面切换时是否整页重载（Blazor Server 应为交互内路由，但需实测确认）
- 重复 API 请求 / 串行请求
- 组件重渲染频率
- 输入时延迟（Blazor Server 每次输入 = 一次 SignalR 往返，是架构固有延迟）

## 4. 架构层面的性能固有特性（代码已确认，非推测）

**Blazor Server 模型**：每次 UI 交互（点击、输入、下拉）都经 SignalR 往返服务器。这意味着：
- 局域网内 ~10-20ms/交互，可接受
- 广域网（远程办公）50-200ms/交互，**输入卡顿感明显**
- 这是架构选择，不是 bug。优化方向是"减少交互往返"而非"优化渲染"

**待验证**：`@rendermode="InteractiveServer"` 是全页级（App.razor:14,18 已确认），所有页面都是交互式，无静态预渲染加速。

## 5. 业务页真实加载时间（2026-12-14 实测，已登录，Playwright）

> 测时方法：轮询 DOM 节点数连续 5 次(≈500ms)不变视为稳定。**非固定 sleep**。
> 登录账号：perf-audit@citus.local（临时注入，采完删除）

### 5.1 整页导航（page.goto，Blazor Server 全页加载+电路重建）

| 页面 | 整页加载 | 达到稳定 | DOM 节点 | 表格行 | 按钮 |
|---|---|---|---|---|---|
| /chart-of-accounts | **1407 ms** | 1293 ms | 4305 | 244 | 476 |
| /invoices | 1130 ms | 974 ms | 680 | 0 | 21 |
| /bills | 1122 ms | 992 ms | 679 | 0 | 21 |
| /reconciliation | 1101 ms | 973 ms | 730 | 0 | 21 |
| /reports | 1018 ms | 893 ms | 741 | 10 | 31 |

### 5.2 Blazor 内路由切换（点击 navlink，无整页重载）

| 页面 | 切换延迟 | 稳定 | DOM 节点 |
|---|---|---|---|
| /journal-entry/new | **949 ms** | 638 ms | 1270 |
| /pay-bills | 866 ms | 555 ms | 1101 |

### 5.3 输入往返延迟（Journal Entry 字段键入，MutationObserver 实测）

| 输入 # | 往返延迟 |
|---|---|
| #1（含 focus 初始化）| 105 ms |
| #2-#6（稳态）| **25-29 ms** |

> **正名**：局域网内 Blazor Server 输入往返仅 **~27ms/字符**，非常流畅。用户感知的"卡顿"不是单字段输入，而是**大列表/多行表格/全局状态**场景。

### 5.4 结论

- **真实瓶颈排序**：
  1. Chart of Accounts 1407ms / 4305 节点 / 244 行 / **476 按钮** —— 高 DOM 密度
  2. Journal Entry 949ms / 1270 节点 / 32 输入 —— 多行编辑器
  3. Invoices/Bills 1130ms 但 nodes 仅 680（**列表数据可能懒加载/分页**）
- **之前 3.6s 是脚本固定 sleep 假象**，已用轮询法校正。
- Blazor 交互本身高效（27ms 输入往返），瓶颈在**初始数据加载 + DOM 密度**。

## 6. 可量化优化目标（建议）

| 指标 | 当前 | 目标 | 手段 |
|---|---|---|---|
| 登录页 FCP | 476ms | <300ms | Radzen CSS 按需/拆分；blazor.js defer |
| 登录页 TTFB | 97.5ms | <60ms | 服务端预热、减少认证中间件同步查询 |
| Chart of Accounts | 1407ms | <800ms | 减少 DOM 密度（虚拟化/按需渲染 476 按钮）|
| Journal Entry 首载 | 949ms | <600ms | 多行编辑器初始化优化 |
| 页面切换 | 866-949ms | <400ms | Blazor 内路由 + 组件懒加载 |
| 输入往返 | 27ms | ≤25ms | 已达标（局域网）|

## 7. P6 性能优化实测结果（2026-12-14 部署后）

> P6 改动：CoA 分页（50 行/页）+ 行按钮 icon-only + Radzen CSS 非阻塞加载。

| 指标 | P0 基准 | P6 后 | 变化 | 目标 | 达标 |
|---|---|---|---|---|---|
| 登录页 FCP（冷）| 476ms | **348ms** | ↓26.9% | <300ms | 接近 |
| 登录页 FCP（warm）| 276ms | **220ms** | ↓20.3% | — | ✅ |
| CoA 加载（整页 goto）| 1407ms | **1259ms**（stable 1153ms）| ↓10.5% | <800ms | ❌ 未达 |
| CoA DOM 节点数 | 4305 | **1655** | ↓61.6% | — | ✅ |
| CoA 表格行（首屏）| 244 | **50** | 分页生效 | — | ✅ |
| CoA icon-only 按钮 | 0 | **100** | 每行 2 个 | — | ✅ |
| Invoices 加载 | 1130ms | 1178ms | 持平（噪声）| — | — |

> 实测方法：Playwright（服务器本机 127.0.0.1:3000，无网络抖动），轮询 DOM 稳定判定。
> CoA 节点/行/icon 按钮数由 `/tmp/coa_measure.js` 直接 evaluate 得到：
> `{"nodes":1655,"trs":50,"iconBtns":100,"pager":"1–50 of 243"}`。
> 加载时间为多轮 goto 的墙钟值，轮间波动约 ±60ms（1180–1259ms），非代码差异。

**结论**：
- **CoA DOM 密度已实质优化**（节点 -61.6%，分页 50 行/页 + icon 按钮），这是本次改动的主成效。
- **CoA 加载 1259ms（stable 1153ms）未达 800ms 目标**：剩余瓶颈是 **API 数据获取（拉全量账户）+ Blazor Server 电路初始化**，非纯 DOM 渲染。分页减了 DOM 但 API 仍拉全量——如需进一步降，需后端分页/虚拟化，超出本次 UI 层 P6 范围（如实标注）。
- **登录页 FCP 348ms 接近 300ms 目标**（Radzen CSS 非阻塞生效），warm 220ms 达标。

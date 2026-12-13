# RimWorld MCP

将 RimWorld 游戏状态与操作通过 MCP（Model Context Protocol）暴露给 LLM 客户端。本仓库（1.7 线）只包含 MCP 游戏 Mod，Agent Runtime 与 Web UI 属于主线，不在此维护。

## 项目结构

```text
RimWorldMCP/（仓库根即 mod 项目，net10.0）
├── Mcp/                       ← MCP 服务层（官方 ModelContextProtocol SDK 2.2 + HttpListener 宿主）
├── Tools/                     ← 100+ 游戏 Tool
├── McpServiceManager.cs       ← 服务生命周期；McpCommandQueue.cs ← 主线程调度
├── Harmony/                   ← 事件拦截（NotificationBus）与启动/退出钩子
├── MapRendering/              ← 网格渲染与符号映射
├── resource/ design/ scripts/ ← MOD 元数据 / 设计文档 / 生成脚本
└── external/                  ← 子模块（反编译源码等）

LLM 客户端（Claude Desktop / Claude Code / 其他 MCP Host）
  ──HTTP/SSE──→ RimWorldMCP :9877 ──→ RimWorld 游戏 API（Find.*、DefDatabase 等）
```

## RimWorld 1.7 适配要点

- 游戏 1.7 迁移到自研引擎（RocketWerkz Brutal / Waylith）+ .NET 10（waylithclr），mod 目标框架为 `net10.0`。
- 游戏引用：`Assembly-CSharp.dll` 与 `UnityStubs.dll`（UnityEngine 兼容层）均在游戏安装根目录；Harmony 用创意工坊 1.7 版（Harmony 3，net10.0）。
- 发布依赖只需随包携带第三方 DLL（ModelContextProtocol + Microsoft.Extensions.\*）；BCL 由游戏自带运行时提供。
- 反编译参考源码在 `external/RimWorldDecompiled`（子模块，1.7 分支）。

## 架构

```text
LLM Client (MCP Host)
  └── SSE / Streamable HTTP :9877
        └── RimWorldMCP（游戏 mod 内嵌）
              ├── McpServiceHost（HttpListener + ModelContextProtocol SDK，JSON-RPC dispatch）
              ├── ToolRegistry（100+ 游戏 Tool）
              ├── McpCommandQueue（写操作调度到主线程）
              └── Harmony Hooks（事件拦截 → SSE 推送）
```

MCP 服务在主菜单 UI 就绪时启动监听，跨存档持续运行；只读 Tool 在 HTTP 线程直接执行，写操作 Tool 通过 `McpCommandQueue` 调度到主线程。

| 端口 | 服务 | 协议 | 所属 |
|------|------|------|------|
| `:9877` | MCP Server（游戏 Tool） | SSE / HTTP | RimWorldMCP |

- **McpServiceManager 入口**：在 `UIRoot_Entry.Init`（主菜单 UI 就绪）时通过 Harmony Postfix 启动，创建 Transport + McpServer 并监听端口，跨存档持续运行。sessionId 随存档持久化（`GameComponent_McpServer` 的 Scribe 数据）。
- **线程安全**：只读 Tool 在 HttpListener 线程直接执行；写操作 Tool 通过 `McpCommandQueue` 调度到主线程。
- **NuGet**: `ModelContextProtocol` 2.2.0（唯一外部依赖包）
- **输出**: `publish/1.7/Assemblies/RimWorldMCP.dll`

## 构建

```bash
cd F:\RiderProjects\RimWorldMCP
dotnet build RimWorldAI.sln
```

1 个项目（net10.0，需 .NET 10 SDK）。输出到 `publish/RimWorldMCP/1.7/Assemblies/RimWorldMCP.dll`。

### IntVec3 坐标系统

RimWorld 的 `IntVec3(x, y, z)` 字段含义（源码 `IntVec3.cs`, `CellRect.cs`, `Rot4.cs`）：

| 字段 | 方向 | 游戏语义 |
|------|------|---------|
| `x` | 东(+1) / 西(-1) | 屏幕右侧/左侧 |
| `y` | 海拔高度 | 地面=0，多层建筑用 |
| `z` | 北(+1) / 南(-1) | 屏幕上方/下方 |

```text
        ↑ 北 (+z)
        │
 西 ←──┼──→ 东 (+x)
 (-x)  │
        ↓ 南 (-z)
```

- **`(0, 0)` = 左下角（西南角）**（源码 `CellRect.BL = (minX, 0, minZ)`）
- **`(mapW-1, mapH-1)` = 右上角（东北角）**
- **z 越大越靠屏幕上方**（`SplitVertical`：小 z = `"bottom"`，大 z = `"up"`）

2D 地图的有效网格范围是 `x: [0, map.Size.x-1], z: [0, map.Size.z-1]`。

**字符网格输出**：行序按 z 倒序——高 z（北）在第一行，低 z（南）在最后一行。行首标注 z 世界坐标。

**Tool 参数映射规则**：MCP 用户的 `pos_x`/`pos_y`（2D 网格坐标）必须映射为 `new IntVec3(posX, 0, posY)`。
- `pos_y`（用户 Y 坐标）→ `IntVec3.z`（网格垂直轴）
- 海拔（`IntVec3.y`）始终为 0

**禁止**写成 `new IntVec3(posX, posY, 0)`——这会把用户 Y 坐标塞进海拔字段，所有建筑落到 z=0 行。

### 词表符号系统（SymbolDictionary）

网格地图中每个 Def（建筑/物品/植物/地形）用**单个 Unicode 字符**表示。字符映射由词表文件 `Symbols.json`（构建时复制到 `1.7/Assemblies/`，与 DLL 同目录）驱动，格式：

```json
{
  "version": 1,
  "symbols": { "Wall": {"char":"#","group":"Building"}, ... },
  "fallback_pool": ["α","β",...]
}
```

- `symbols` — 已分配 def→{char,group} 映射
- `fallback_pool` — 未使用字符兜底池，供运行时新增 def（mod 更新）取用

**工作流**：
1. `scripts/generate_symbols.py --pool-size 4000` — 从 RimWorld XML 生成 symbols + fallback_pool，PRESET_MAP 中 ~135 个核心 Def 使用手工指定语义字符
2. AI 手动编辑 PRESET_MAP 字典或 `Symbols.json` 直接修改字符映射
3. `scripts/check_symbols.py` — 校验：一对一映射、fallback_pool 无重复、无私有区字符

**PRESET_MAP**（`generate_symbols.py` 内嵌）：~135 个核心 def→char 映射，涵盖全部 5 类（Terrain/Building/Item/Plant/Pawn）。生成时自检无冲突，优先分配。

**字符池**（`build_pool()`）：按语义分区组织的 Unicode 区块：

| 分区 | 范围 | 语义 |
|------|------|------|
| 结构 | U+2500-257F | 建筑结构 |
| 防御 | U+2580-259F | 防御与大型建筑 |
| 家具 | U+25A0-25FF | 家具与资源 |
| 科技 | U+2200-22FF | 科技与机械 |
| 电力 | U+2600-26FF | 电力与特殊设施 |
| 艺术 | U+2700-27BF | 艺术与医疗 |
| 作物 | U+03B1-03C9 | 作物植物（希腊字母） |
| 流向 | U+2190-21FF | 流向类设施 |

**排除字符**：私有区(U+E000-U+F8FF)、代理区、控制字符、`"` `'`（JSON 解析冲突）。**语法字符**（RESERVED）：`[ ] { } , 0-9`——多层格式分隔符和数字不分配给 Def。

**运行时**：`SymbolDictionary.Initialize()` 每次启动直接读词表重建，无缓存。词表缺失/损坏直接抛异常。C# 不含硬编码符号池。

**ForTileGrid 渲染层** — 多层模型（6 层，row-major `GridData.Rows[z][x]`，每格 `CellData.Layers[0..5]`）：

| 层 | 分类 | 索引 | 说明 |
|----|------|------|------|
| 地形 | Base | [0] | 地面数据，不直接显示 |
| 植物 | Base | [1] | 地面显示（Plant ?? Terrain） |
| 建筑 | Upper | [2] | 所有 ThingCategory.Building（含 Mineable），同格多个 Buildings → ExtraBuildings 溢出 |
| 物品 | Upper | [3] | 按 def 聚合，取 stackCount 最大的 |
| 生物 | Upper | [4] | 第一个 Pawn |
| 蓝图 | Upper | [5] | 固定符号 `∎` |

**输出语法**：

| 场景 | 格式 | 示例 |
|------|------|------|
| 地面层 | `符号 RLE` | `;20`（20格沙地） |
| 单层上层 | `符号{材质} RLE` | `▉{◱}3`（3格板岩墙） |
| 单层物品 | `符号{材质,数量}` | `≙{,75}`（75大理石块，无材质符留空） |
| 2+ 上层重叠 | `[上层1 上层2...]` | `[▉{◱}─]`（墙+电线） |

**展开规则**：单上层直接输出内联符号+标注，不触发 `[...]`；仅当一格有 2 层及以上非 base 层时才展开分组。

**数据模型与管线**（双管线，按数据类型分流）：
- 多层管线（`get_tile_grid`）：`GridRenderer.RenderGrid(...,Func<...,CellData>)` → `GridData.Rows`（`CellData[][]`）；`CellSerializer`（`MapRendering/CellSerializer.cs`）负责序列化（`LayerCount=6, BaseLayerCount=2`）。
- 单值管线（`terrain/fertility/temperature/pollution_grid`）：`GridRenderer.RenderGrid(...,Func<...,char>)` → `char[][]`，直接单字符输出，不经过 CellData。

序列化关注点（base 层合并 / `[...]` 触发）封装在 `CellSerializer`，不污染数据模型 `GridData`。

### 端口清理机制

`McpServiceManager` 全局单例管理唯一传输层实例。主菜单 `UIRoot_Entry.Init` 时启动，跨存档持续运行。`McpServiceManager.Start()` 幂等（`IsRunning` 检查）。端口变更需重启 RimWorld 生效。

退出时必须释放 `HttpListener` 端口，避免进程异常退出后留下僵尸 `LISTEN`（PID 已死、端口仍占用）：

- `Root.Shutdown` Harmony Prefix → `McpServiceManager.Stop()`
- `Application.quitting` / `AppDomain.ProcessExit` / `DomainUnload` 兜底钩子
- `McpServiceHost.Cleanup()` 使用 `HttpListener.Abort()` + `Close()`，session dispose 限时 500ms，避免退出卡死

### 进程生命周期

MCP 服务生命周期由 `McpServiceManager` 全局单例管理：主菜单 UI 就绪启动，退出时释放端口。

### Mod 设置

`RimWorldMCPMod`（继承 `Verse.Mod`）提供游戏内设置界面（Options → Mod 设置 → RimWorld MCP），设置项通过 `McpModSettings` 持久化：

| 配置项 | 默认值 | 说明 |
|--------|--------|------|
| 日志级别 | Info | Debug / Info / Warn / Error 过滤 |
| MCP 监听地址 | 0.0.0.0 | 可设为 localhost / 内网 IP |
| MCP 端口 | 9877 | HTTP 监听端口 |
| 自动移动视角 | 开启 | AI 调用坐标工具时自动平移到目标位置 |
| 自动跟踪殖民者 | 开启 | 运行时自动平移到殖民者聚集位置 |
| AI观察覆盖层 | 开启 | AI 查询时在地图上短暂显示彩色标记 |
| 分块宽度 | 32 | Chunk 网格查询的单元格宽度（16/24/32/48/64） |
| 分块高度 | 32 | 与宽度同步，保持一致 |
| 压缩方法 | RLE | Chunk 数据压缩 — 未压缩 / RLE / 行引用+RLE |
| 网格查询模式 | Chunk | Chunk: 按分块查询(压缩输出) / 坐标: 按坐标范围查询(逐行输出) |

## 事件系统

3 个核心 Harmony Patch 拦截游戏事件 → `NotificationBus` → SSE 推送给客户端。

| Patch | 位置 | 说明 |
|-------|------|------|
| `Hook_Combat.cs` | Harmony/ | `BattleLog.Add` + `Pawn.PostApplyDamage` 双拦截 → 详细战斗事件 + 伤害数字桥接 → `game/combat` 频道 |
| `Hook_Notification.cs` | Harmony/ | `LetterStack.ReceiveLetter` + `Messages.Message` + `Alert` 拦截；**兼 MCP 启动入口**（`UIRoot_Entry.Init` Postfix） |
| `Hook_LogFlush.cs` | Harmony/ | 每帧 `McpLog.Flush()` |
| `Hook_MainMenuDispatch.cs` | Harmony/ | 游戏不在游玩场景（主菜单）时，每帧消费主线程命令队列 `McpCommandQueue.ProcessPending(mainMenuConsumer: true)`。游玩场景由 `GameComponent_McpServer` 消费，但它是存档级对象，主菜单下不存在；没有这个 Hook，标了 `IAvailableInMainMenu` 的工具在主菜单下派发的命令无人执行。主菜单消费者只执行入队时放行过的命令（`McpCommand.AllowedInMainMenu`），游玩期间入队、残留到场景切换后的普通命令当场以异常结算，不在主菜单环境执行、也不留到下一次游玩迟到执行 |
| `Hook_UiCapture.cs` | Harmony/ | UI 控件帧捕获与返回值覆盖：收口点挂 UnityStubs GUI（ButtonImpl/Toggle/Slider/TextFieldImpl/BeginScrollViewImpl/Label/EndScrollView）+ Widgets 层（ButtonTextWorker 按钮文字 / ButtonInvisible 时序配对 / HorizontalSlider 与 Checkbox 原版自绘控件 / CheckboxLabeled 带标签勾选框——它不经过 Checkbox，按钮是 ButtonInvisibleDraggable / ButtonInvisibleDraggable 可拖拽控件的共同底座——它不调用 GUI.Button 而是直接读鼠标状态，挂在 GUI.Button 链上的收口点对它不可见，须单独登记 / ToggleInvisibleDraggable 勾选框的设定点 / Listing_Standard.SliderLabeled 滑动条标签 / TooltipHandler.TipRegion 悬停说明）+ `GUI.ProcessPendingWindows` 帧完成信号（窗口体延迟绘制，在其后缀里结算；各收口点只在重绘遍登记，捕获与核对也只认重绘遍——界面代码在布局等非重绘遍里同样会执行，在那里结算会得到半截快照）+ `Root.OnGUI` 前缀与后缀（前缀在遍开始时记下本遍是不是重绘遍——界面代码在遍中途调用 Event.current.Use() 会改掉事件类型，结算时不能再读；后缀是屏幕部分画完的信号，与帧完成信号配合识别窗口绘制中断）+ `PrefsData.Apply` postfix 强制 runInBackground（防读档重置），服务于 ui_snapshot / ui_click / ui_set_value。空闲帧各收口点只做一次布尔判断。20 处登记逐处隔离异常：找不到目标方法或 Harmony 绑定失败只记原因、不影响其余补丁，登记结束时把失败清单汇总成一条错误日志，并把界面遍开始的信号、帧完成信号、勾选框设定点这三处关键补丁的登记结果回报给引擎 |

### 事件分级

| 级别 | SSE 推送 | 工具结果注入 | 暂停 | Letter | Message | Alert |
|------|---------|-------------|------|--------|---------|-------|
| **L3 Critical** | ✅ | ✅ DangerSummary | ✅ | 大威胁、小威胁、死亡、负面、Boss | 大威胁、小威胁、角色死亡、健康事件、负面、游戏减速 | AlertStart (全部) |
| **L2 Warning** | ✅ | ✅ 计数 | ❌ | 仪式失败 | 警告 | - |
| **L1 Info** | ✅ | ✅ 计数 | ❌ | 正面、事件、来人、成长、任务、仪式成功 | 正面、事件、完成、状态解除 | - |
| **L0 Silent** | ✅ | ✅ | ❌ | 选择角色、游戏结束、捆绑 | 拒绝、SilentInput | - |

> 所有级别均通过 SSE 推送给客户端。

### 战斗日志

**双 Hook 架构**：`Hook_Combat` 同时拦截 `BattleLog.Add` 和 `Pawn.PostApplyDamage`，通过 `ConcurrentQueue` 桥接伤害数字。战斗事件推送到独立 SSE 频道 `game/combat`。

**`BattleLogCollector`**：反射提取私有字段（`initiatorPawn`/`initiator`/`recipientPawn`/`weaponDef`/`toolLabel` 等），`Collect(sinceTick, untilTick)` 提取区间战斗记录，`PushAll` 批量 SSE 推送，`BuildTextReport` 生成人类可读文本（含伤害数字标注 `[12伤害]`）。

**`advance_tick` 返回战斗日志**：推进开始时记录起始 tick，结束时通过 `BattleLogCollector.Collect(since, until)` 提取期间全部战斗记录并追加到返回结果。

**SSE 频道常量**（`McpChannels.cs`）：`game/tick` / `game/notification` / `game/deterioration` / `game/trapped` / `game/combat`

## 任务队列

### 游戏原生机制

RimWorld 玩家 Shift+右键 = `Pawn_JobTracker.TryTakeOrderedJob(Job, JobTag?, requestQueueing)`。`requestQueueing=true` 等价于按住 Shift。

方法内部三种分支：

| 条件 | 行为 | API |
|------|------|-----|
| 空闲 或 可中断 + 非 Shift | 清空队列 → `EnqueueFirst`（**替换**） | `ClearQueuedJobs` + `jobQueue.EnqueueFirst` |
| **Shift 按下** 或 **`requestQueueing=true`** + 忙碌 | `EnqueueLast`（**追加排队**） | `jobQueue.EnqueueLast` |
| 可中断 + 无 Shift | 清空队列 → `EnqueueLast`（**替换**） | `ClearQueuedJobs` + `jobQueue.EnqueueLast` |

排队任务的消费：当前 Job 完成后，`ThinkNode_QueuedJob` 从 `jobQueue` 中 `Dequeue()` 取出下一个。

### Tool 开发规范

所有 Job 创建工具统一使用 `JobQueueHelper.TryTake(pawn, job, QueueMode.Front)`，MCP 指令始终排到队首优先执行。

```csharp
// ✅ 唯一正确用法 — JobQueueHelper 封装
JobQueueHelper.TryTake(pawn, job, QueueMode.Front);
```

**禁止**直接调用 `pawn.jobs.TryTakeOrderedJob`。

给殖民者下指令的工具，在查出执行者之后、产生任何副作用之前，先用 `JobQueueHelper.IncapableReason(pawn)` 拒绝倒地或濒死休眠的执行者。游戏的右键菜单对这两种状态一律拒绝，而 `TryTakeOrderedJob` 与征召开关都不检查，不拒绝的话工具会回报「已发送」，指令实际不生效。

## 建筑师菜单（Architect）与 Designator 复用

### 菜单结构

游戏建筑师菜单由 `DesignationCategoryDef` 驱动。结构~杂项 8 个分类通过 `ResolveDesignators()` 自动扫描 Def 数据库，匹配 `designationCategory` 的 def 自动生成 `Designator_Build(def)` 实例。

### Designator 继承树

```text
Designator (抽象) — CanDesignateCell / DesignateSingleCell
├── Designator_Place (抽象) — PlacingDef / 旋转 / 幽灵预览
│   ├── Designator_Build — 单个物品/地形建造器（模板生成）
│   └── Designator_Dropdown — 分组下拉（如墙体材料、地板颜色）
├── Designator_Cells (抽象) — 单元格区域操作
│   ├── Designator_Mine / MineVein
│   ├── Designator_SmoothSurface / SmoothFloor / SmoothWalls
│   └── Designator_RemoveFloor / FillIn
├── Designator_Plants (抽象) → PlantsCut / PlantsHarvest / PlantsHarvestWood
├── Designator_Cancel / Forbid / Unforbid / Claim
├── Designator_Deconstruct / Uninstall / Haul / Strip
├── Designator_Hunt / Tame / Slaughter
└── Designator_PaintBuilding / PaintFloor
```

### Tool 开发中复用 Designator

**核心原则**：优先实例化游戏 Designator，调用其 `CanDesignateCell` / `DesignateSingleCell`，零自写验证逻辑。

```csharp
var des = new Designator_Mine();
foreach (var cell in area)
{
    if (des.CanDesignateCell(cell).Accepted)
        des.DesignateSingleCell(cell);
}
```

`CanDesignateCell` 内部已串联游戏全部检查：迷雾、地形、空间占用、PlaceWorker、交互格冲突。不需要自己写任何验证。

已有工具与 Designator 对应关系（节选）：

| MCP Tool | 复用 Designator |
|----------|----------------|
| `designate_build` | `Designator_Build(def)` |
| `designate_mine` | `Designator_Mine` |
| `cancel_build` | `Designator_Cancel` |
| `designate_deconstruct` | `Designator_Deconstruct` |
| `uninstall_building` | `Designator_Uninstall` |
| `designate_remove_floor` | `Designator_RemoveFloor` |

未覆盖的设计器（`Designator_SmoothSurface`、`Designator_MineVein` 等）可按需新增，一行实例化。

## 截图（原生画面与坐标网格）

`take_screenshot` 截取游戏原生画面：不开启截图模式，窗口、选中框、Gizmo、区域覆盖层照常入图。截帧经游戏原生机（`ScreenshotTaker.TakeNonSteamShot`）在帧末生成 PNG，随后搬移到本机临时目录 `%TEMP%\RimWorldMCP\`。截帧要等引擎渲染下一帧，而引擎在窗口不呈现画面时（显示器关闭、会话被锁定、窗口最小化）不渲染，所以每次请求截帧后都紧接着请求一次重绘：经反射取到引擎窗口对象（`Tools/EngineWindow.cs`）并调用它的 `RequestRedraw`。窗口正常显示时这个请求不产生任何效果。工具有两种用法：

- 不传坐标：截取当前视野，镜头不动；镜头正在平移时，等平移动画结束后再截。等待按真实时间计，最多 2 秒，超时则不画网格并在结果里说明。
- 传 `pos_x/end_x`（可选 `pos_y/end_y`）：镜头移到该范围取景（四周各留 4 格），截完复原。缩放值与可见范围的关系由引擎决定，取景时用两个采样点反求缩放值。取景期间让进行中的平移动画在下一帧收尾，用的是游戏自带的 `CameraPanner.JumpOnNextUpdate`，这样它的完成回调仍会触发；直接清掉动画状态会让引力飞船的起降过场卡住。同时清零惯性速度，并通过 `CameraHelper.CameraHold` 暂停自动跟踪，保证截帧那一刻相机静止。

两种用法都先等镜头震动结束再取景。画面带震动偏移时（游玩中且未暂停；引力飞船的过场期间即使暂停也照样震动），震动幅度大于零就等，按真实时间计最多 1 秒，等不到再截，并在结果里以「注意：」说明。暂停时偏移恒为零，不用等。

结果内联返回原分辨率 JPEG（`image` 内容块），文本块返回 JPEG 文件的绝对路径与可见范围。文件名形如 `mcp_年月日_时分秒_毫秒.jpg`，精确到毫秒，同一秒内的两次截图不会互相覆盖。磁盘上的 JPEG 与内联图是同一份字节，均按原分辨率标注并编码；游戏写出的 PNG 只作搬移中转，成品落盘后即删除。

**坐标网格**（`grid=false` 关闭）：直接在原图上画线，字号、线宽与留白按分辨率相对 1568px 基准等比放大，线位取自引擎自己的投影换算（`Find.Camera.WorldToScreenPoint` 采样，封装在 `ViewMapping`），因此线精确压在真实的地图坐标边界上。chunk 边界画粗线并标注坐标与 chunk 编号，chunk 四等分线画细线，放大到足够清晰时每格画细线；线和标签避开窗口栈中各窗口的矩形。可选 `file_name` 参数（净化非法字符后拼入文件名）；临时目录内 `mcp_*.jpg`（连同旧版本留下的 `mcp_*.png`）超过 48 小时自动清理，不按文件名格式再筛。游戏自己的截图目录里，某次截图中途失败留下的截图会在下一次截图生成结果后被清理，流程失败 30 秒后也会在后台清理一次；只认本工具现在的文件名格式（`mcp_年月日_时分秒_毫秒.png`，可带 `file_name` 后缀），只删停留超过 10 秒的文件，避免误删另一个正在进行的截图。旧版本工具留下的截图和玩家自己的截图不受影响。

**如实报告**：参数存在但类型或取值不合法时直接报错，不当作没传——坐标不是整数、`file_name` 不是字符串、`grid` 不是布尔值、范围首尾颠倒都算。读不到相机的运动状态时，按范围取景的截图失败并说明原因，截当前视野时不画网格。相机停不下来、等待镜头震动结束超时、取景未在限定帧数内到位、缩放已到上下限仍覆盖不了请求范围、镜头未能复原到截图前的位置，这几种情况都在结果文本里以「注意：」开头写明。等截图文件超时、而引擎窗口当时不呈现画面时，报错里说明「游戏窗口当前不渲染画面（显示器关闭、会话被锁定或窗口最小化）」。

## 部署

```bash
# 构建
dotnet build

# 输出到 publish/1.7/Assemblies/
# 将整个 publish/RimWorldMCP/ 放入 RimWorld Mods/RimWorldMCP
# 或创建目录链接:
mklink /D F:\SteamLibrary\steamapps\common\RimWorld\Mods\RimWorldMCP F:\RiderProjects\RimWorldMCP\publish\RimWorldMCP
```

游戏启动后，MCP 服务自动运行在 `http://localhost:9877`。

**构建与部署解耦**：`dotnet build` 只写 `publish/.stage/`，随后 `python scripts/deploy_mod.py` 部署到正式目录——游戏运行中也能执行（被锁 DLL 改名挪走换新，进程不受影响，旧文件以 `.locked-<时间戳>` 留名、24 小时后自动清理）。**重启游戏才会加载新版本**。

## 借助本 Mod 完成 mod 的迭代开发与游戏测试

本 Mod 把游戏的状态与操作暴露为 MCP 工具，客户端（Claude Code、Claude Desktop 或其他 MCP Host）可以自己完成 mod 的迭代开发与游戏内实机测试的整套循环，不需要人工操作游戏窗口。完整流程见领域向导 `guides/skills/self-iteration.md`（以 MCP 资源 `guide://skills/self-iteration` 暴露）。闭环依次是：

1. 构建与部署：在仓库里执行构建与 `python scripts/deploy_mod.py`；这两步是外部命令，不经过 MCP。
2. 重启游戏：调用 `restart_process` 让新构建生效，约 40 秒后回到主菜单，MCP 连接重连后继续。
3. 读档：`list_saves` 定位测试存档，`load_game` 读入；加载完成后游戏保持暂停。
4. 驱动游戏（可任选或多选）：界面操作（`ui_snapshot`、`ui_click`、`ui_set_value`）、表达式求值（`eval`，探查私有成员与制造测试条件的首选）、工具调用（`move_pawn`、`designate_build`、`equip_pawn` 等）。
5. 推进验证：`advance_tick` 推进游戏时间，返回中带期间事件与战斗日志。
6. 核对结果：`take_screenshot` 截图核对实际表现，配合 `ui_snapshot` 回读界面状态。
7. 判定：对照验收标准；不通过回到第 1 步，通过则结束。
8. 收尾：用 `generate_workshop_description.py` 与 `publish_workshop.py --push` 更新工坊简介，用 `steamcmd +login <用户名> +workshop_build_item scripts/workshop_mcp.vdf +quit` 更新 mod 内容（上传前先关闭游戏）。

几个约定：写操作都经命令队列调度到游戏主线程执行；同一时刻只让一个客户端使用游戏；改动 Harmony 补丁或界面收口点之后，部署前先跑 `hook-patch-dryrun.ps1` 的两种模式；工坊描述与 mod 内容分别用两个不含对方键的 VDF 更新，互不覆盖。

## 工具测试与调试

测试 MCP 工具的前提是游戏已启动且 mod 已启用，调用走 MCP host（Claude Code / MCPJungle 网关直连 `localhost:19877`）。

- 网格类工具（terrain_grid / get_tile_grid / list_chunks）的参数取决于 Mod 设置的「网格查询模式」：Chunk 模式传 `chunk_id`，坐标模式传 `pos_x/pos_y/end_x/end_y`。
- 协议层调试或 schema 合规检查用官方 Inspector 的 CLI 模式：
  `npx @modelcontextprotocol/inspector --cli http://localhost:19877/mcp --transport http --method tools/list`
- 本机全局安装的 `mcp-inspector` 直接对游戏发起调用，输出为 JSON：
  `mcp-inspector --cli http://localhost:19877/mcp --method tools/call --tool-name <工具名> --tool-arg <参数>=<值>`
  网关注册表里的工具描述是注册时的快照，判断游戏实际加载的版本要以这里的实时清单为准。

## Tool 清单（含 I18N 中文名）

中文名称参见 `resource/Languages/ChineseSimplified/Keyed/RimWorldMCP_Tools.xml`。以下为主要分类概览（完整清单见 `ToolRegistry` 反射注册的全部 `ITool` 实现）。

### 通用查询
`get_game_context`（全局状态快照，含游戏/地图加载状态与地图敌人汇总）、`get_session_id`/`set_session_id`、`get_resources`、`check_colony`、`get_work_todos`、`toggle_pause`、`advance_tick`、`get_mcp_latency`、`get_game_speed`、`get_notifications`（未关闭的信件与活跃警报）、`dismiss_notification`（按 letter_id 或类型批量关闭信件）、`restart_game`（开发者快速测试重开新局，新局就绪后保持暂停，不可逆，需 i_know_danger 确认）、`eval`（游戏进程内求值 C# 表达式，DynamicExpresso 反射探查，可用 Find/Current/Prefs/Defs 静态入口访问任意游戏 API；类型按简单名称引用，常用 .NET 类型已注册；`Defs.GetMember`/`Defs.SetMember`/`Defs.Invoke` 可读写并调用非公开成员，target 传 `System.Type` 时操作静态成员；探查新接口首选）、`list_saves`（分页列出本机可加载的存档）、`load_game`（加载指定存档并等到加载完成，读档后保持暂停；走游戏自己的读档入口，主菜单下可用，在存档中调用需要 `i_know_danger` 确认）、`restart_process`（重启整个游戏进程并回到主菜单，用于让重新部署的 DLL 生效；走游戏自带的 `RestartManager`，主菜单下可用；在存档中调用需 `i_know_danger` 确认，重启后 MCP 连接断开需重连）

### 网格查询
`get_tile_detail`、`get_tile_grid`、`fertility_grid`、`terrain_grid`、`temperature_grid`、`pollution_grid`、`list_chunks`（列出矩形范围覆盖的 chunk 编号）

### 制造
`list_recipes`、`create_production_bill`、`get_bills`、`manage_bill`、`list_craftable_gear`（分页列出当前可制造的武器与衣物配方，含材料与属性对比）

### 建造
`designate_build`（单格+旋转）、`designate_build_area`（范围批量，shape 复用官方 DrawStyle 六种形状）、`designate_room`、`uninstall_building`、`install_minified_thing`

### 标记
`designate_mine`、`designate_plants_cut`、`designate_harvest`、`designate_deconstruct`、`designate_clear_plants`（以上五个均支持官方 shape 参数）、`designate_remove_floor`（拆除可拆卸地板）

### 形状（官方 DrawStyle 复用）

区域类工具的 `shape` 参数全部走游戏官方 `DrawStyleDef.DrawStyleWorker.Update(start, end, buffer)`（`Helpers/ShapeCellsHelper.cs`），与玩家拖拽绘制同口径，六种：`FilledRectangle`、`EmptyRectangle`、`FilledOval`、`EmptyOval`、`Line`、`AngledLine`。**禁止**手写形状格子算法。

### 向导（Guides）

`guides/` 目录（随 mod 发布到 `1.7/Assemblies/Guides/`）承载领域知识与提示词模板：`guides/skills/*.md`（24 个领域向导：建造/战斗/医疗/贸易、自我迭代等）与 `guides/prompt.md`（系统提示词模板）。运行期由 `ToolRegistry.LoadGuideResources()` 扫描并以 MCP 标准资源暴露（`resources/list` / `resources/read`，URI 形如 `guide://skills/base-building`），任何 MCP 客户端可直接发现与读取。

### 存储/种植
`create_stockpile`、`create_growing_zone`、`set_grower_plant`、`manage_stockpile_filter`、`query_stockpile_filter`（以树形查看储藏区筛选规则）、`check_stockpile_for`（查某物品符合哪些储藏区）、`delete_zone`、`expand_zone`

### 装备管理
`find_equipment`、`get_recommended_apparel`、`get_recommended_weapon`

### 截图
`take_screenshot`（原生画面，内联返回图像，可选叠加与地图坐标边界对齐的网格）

### 研究
`list_research_projects`、`get_research_progress`、`set_research_project`、`stop_research`、`get_research_speed`

### 殖民者需求
`get_colonists`、`get_colonist_needs`、`get_work_priorities`、`set_work_priority`

### 医疗
`get_colonist_health`、`schedule_operation`、`tend_now`、`force_bed_rest`、`force_surgery`、`get_available_surgeries`

### 战斗
`equip_pawn`、`draft_pawn`、`get_defense_status`、`hold_combat_position`、`force_attack`、`find_enemies`、`shooting_position_grid`、`defend_position`

### 右键菜单操作
`pick_up_item`、`drop_equipment`、`strip_pawn`、`arrest_pawn`、`rescue_pawn`、`capture_pawn`、`ingest_item`、`force_dress`、`haul_item`、`drop_carried`

### 贸易
`list_faction_traders`、`trade_execute`

### 搜索
`search_map`、`find_pawn`、`get_thing_def`、`get_thing_stats`（物品完整属性面板，等同游戏内信息卡）、`search_thing_def`、`find_mineable`（全图可挖掘矿脉汇总，可按 defName 分页查看坐标）、`list_doors`（列出范围内的门，含 ID、位置、开闭与保持开启状态）

### 建筑布局
`get_structure_layout`、`list_construction`（未完成建造清单：蓝图/安装蓝图/框架，含按材料汇总的材料缺口与阻塞物）

### 移动
`move_pawn`、`move_camera`、`observe_area`（在地图上临时显示彩色覆盖层标记，自动过期）

### 弹框
`get_open_dialogs`、`select_dialog_option`

### UI 检查与操作（DevTools 式）
`ui_snapshot`（按需捕获一帧，输出对齐 `browser_snapshot` 的无障碍树：每行「`[cN@M]` 角色 文字 [状态]」，缩进表达层级——窗口里的控件比窗口标题深一级，嵌套在另一个滚动区里的滚动区再深一级（滚动区里的普通控件不额外缩进）；角色 B/T/S/F/V/L，L 为文本内容；图标按钮的悬停说明以「提示:」行给出完整原文。默认不输出坐标（`include_rects=true` 才带，点击与设值靠 ref），滚动区只给「无滚动/位于顶部/中部/位于底部」状态词；`window_index` 只看指定窗口，可与 `include_screen` 同用（该窗口再加屏幕区域），参数存在但类型不对时直接报错。空文字控件的文字按可靠性分三级取得：调用点直取（`Widgets.ButtonTextWorker` 的 label、`Listing_Standard.SliderLabeled` 的 label）→ 绘制时序配对（`Widgets.ButtonInvisible` 型按钮，先标签后按钮取前一项同矩形标签，先按钮后标签取紧邻的下一项）→ 几何兜底（仅按钮与勾选框，取中心点落在控件内的标签；滚动区与时序型按钮不参与）。悬停说明来自 `TooltipHandler.TipRegion` 前缀（先于原方法执行，不依赖鼠标位置），快照期按矩形挂到控件；用取值委托给出的说明（`text` 为 null 或空白）在捕获时求值，同一次捕获里取值失败只报告一次、不再重复调用该委托，下一次捕获会重新尝试。成稿的那一遍里若有界面代码调用 Event.current.Use()，排在它后面的控件没有录入，快照标题之后以「注意：」行写明可能缺了一部分。超内联上限（28000 字符）时完整快照写入 `%TEMP%\RimWorldMCP\ui_snapshot_c<captureId>.txt`（每个快照独立文件，同时刷新 `ui_snapshot_latest.txt`；带编号的历史快照超过 48 小时自动清理，`ui_snapshot_latest.txt` 不清理）并返回路径与逐窗口统计）、`ui_click`（Harmony 覆盖控件返回值触发按钮，`ref` 来自快照原样复制）、`ui_set_value`（勾选框/滑动条/文本框/滚动位置设值，`refs` 支持同值批量）。两个操作工具结束后回读**仅受影响窗口**（目标所在的窗口与操作后新打开的窗口）的最新状态，常驻后台窗口不重复输出；回读不输出悬停说明行，只把新出现的说明列成一行。操作工具的控件引用（参数 `ref`，`ui_set_value` 另有 `refs` 批量）写作 `c序号@代次`，从快照原样复制：代次只在界面结构变化时递增，旧代次的 ref 立即报「已过期，请重新调用 ui_snapshot」，不按最新快照去猜；通过代次检查后引擎先录一遍界面核对目标身份（同窗口实例、角色、矩形、文字，同窗口同角色同矩形的一组控件还要求同组序次一致——按行 BeginGroup 布局的窗口里多行控件矩形相同，核对与触发都数到同组第 N 个才命中），核对不过同样报已过期且不触发。设值是设定语义：控件已是目标值时不触发，结果注明「原本就是目标值，未做改动」。组成：`Mcp/UiCaptureEngine.cs`（会话状态机）、`UiCaptureFrame.cs`（单遍录制现场）、`UiOverrideMatcher.cs`（核对与触发匹配）、`UiSnapshotFormatter.cs`（快照文本的纯函数）、`UiCaptureModel.cs`（数据类型）、`Tools/UiInteraction.cs`（两个操作工具共用的流程），设计见 `design/ui-inspection-tools.md`。零输入注入依赖，游戏后台运行可用（runInBackground 由 Hook 防读档重置）；存档中操作前置约束为暂停（未暂停自动暂停兜底），主菜单下没有时钟、不做暂停。屏幕区域控件（主菜单按钮、主标签栏、警报条）在主菜单下可以被点击，存档中仅枚举、不可操作。操作前的自动暂停在读回实际状态之后才写回执：读档或开局后约 0.5 秒的淡入期间游戏会静默拒绝暂停，这时结果与日志写明「自动暂停未生效」；引擎忙、超时、帧结算异常三种早退结果保留已生效的目标与自动暂停说明。收口点登记不全时（界面遍开始与帧完成两个必需信号除外），快照标题之后以「注意：」行披露缺失的目标方法与已登记数量。

### 右键菜单
`get_right_click_menu`、`select_right_click`

### 命令工具
`cancel_task`、`cancel_build`、`designate_hunt`、`designate_slaughter`、`designate_tame`、`forbid_item`、`allow_item`、`claim_item`、`allow_all_items`

### 区域管理
`set_bed_owner_type`、`set_prisoner_policy`、`set_temp_control`、`list_devices`、`get_device_info`、`execute_device_action`、`manage_transporter_load`、`toggle_door`（切换门的保持开启状态）

### 囚犯与信仰
`convert_ideo`（抽奖式意识形态转换，按社交与魅力值决定成功率）

### 任务
`list_quests`（分页列出任务，可按状态过滤）、`accept_quest`（接受指定任务）

### 基地模板
`list_base_templates`、`apply_base_template`

### 反馈
`submit_feedback`

### 腐坏追踪
`check_deterioration`、`get_deteriorating_items`

### 地图
`regenerate_map`

### 可达性检测

以下工具默认检查殖民者是否可达目标区域/位置，不可达到返回错误。传 `ignore_unreachable=true` 可跳过：

`designate_build`, `designate_room`, `designate_plants_cut`, `designate_harvest`, `designate_deconstruct`, `designate_clear_plants`, `create_stockpile`, `create_growing_zone`, `uninstall_building`, `install_minified_thing`

### MCP 延迟探查

`get_mcp_latency` 工具测量客户端 ↔ 游戏双向延迟，三个指标：

| 指标 | 计时方式 | 意义 |
|------|---------|------|
| 主线程调度延迟 | DispatchAsync 入队 → ProcessPending 执行 (Stopwatch) | 游戏帧率、主线程繁忙度 |
| 命令队列积压 | ConcurrentQueue.Count 执行前后 | 任务消化速度 |
| HTTP → Tool 总耗时 | 方法入口到出口 (DateTime.UtcNow) | 含网络 RTT 的全链路 |

客户端跨网协商：`网络 RTT ≈ 总耗时 - 主线程调度延迟`。超过 50ms 说明游戏侧繁忙，应降频请求。

## Claude Desktop 配置

```json
{
  "mcpServers": {
    "rimworld": {
      "type": "sse",
      "url": "http://localhost:9877/sse"
    }
  }
}
```

或使用 Streamable HTTP：

```json
{
  "mcpServers": {
    "rimworld": {
      "type": "http",
      "url": "http://localhost:9877/mcp"
    }
  }
}
```

## 开发

> **通用规范**（异常处理、日志安全、设计文档、提交规范）见下方「开发规范」章节。

- net10.0，仅 `ModelContextProtocol` 一个 NuGet 依赖包
- 后台线程日志必须通过 `McpLog`（线程安全 `ConcurrentQueue` → 主线程 `Flush`）
- Tool 返回值：`ToolResult` → `McpServiceHost` 包装为标准 MCP content 响应
- 写操作必须通过 `McpCommandQueue` 调度到主线程
- `dotnet build` → `publish/RimWorldMCP/1.7/Assemblies/RimWorldMCP.dll`
- **坐标陷阱**：`IntVec3(x,y,z)` 中 `y` 是海拔，`z` 是网格垂直轴。MCP 用户的 `pos_y` 必须映射到 `IntVec3.z`，写 `new IntVec3(x, posY, 0)` 是 bug
- **相机缩放不是可见半高**：运行中的 1.7 里 `CameraDriver.RootSize` 只是缩放参数，反编译源码中 `orthographicSize = RootSize` 的写法已与游戏不符（源码子模块可能落后于游戏版本）。把地图坐标换算成像素一律采样 `Find.Camera.WorldToScreenPoint`；需要按可见范围反求缩放值时没有现成接口，只能设一个值、下一帧采样、再修正
- **HttpListener 陷阱**：`StartAsync` 中 `HttpListener.Start()` 可能抛 `HttpListenerException`（端口占用/权限不足），需提供中文诊断；`_transport` 要在 `StartAsync` 成功后才赋值；RimWorld 返回主菜单会导致 Game 对象被 Dispose 但 GameComponent 不通知，需静态字段跨实例清理

### I18N / 简体中文翻译

工具名称的简体中文翻译位于 `resource/Languages/ChineseSimplified/Keyed/RimWorldMCP_Tools.xml`，遵循 RimWorld Keyed 翻译格式：
- Key 格式：`RimWorldMCP_Tool_<tool_name>` → 中文名称
- 新增工具必须同步添加翻译条目
- 分页工具在中文名称后标注（分页）
- 工具名称应语义自包含：LLM 看到名称即知工具用途

### Tool 开发规范

**1. 新增 Tool 先查游戏源码**

开发任何新 Tool 时，第一步是到 `external/RimWorldDecompiled`（1.7 分支）反编译源码中追踪完整链路：用户在游戏界面点击 → Designator/Command → JobGiver/JobDriver → 游戏执行。理解原版如何处理输入验证、资源检查、失败路径，然后尽量复用游戏原有逻辑（Designator、Job、Bill 等），不要凭空造轮子。

**2. 坐标参数统一左下→右上**

所有 MCP Tool 的区域坐标参数使用 `pos_x/pos_y`（左下角）→ `end_x/end_y`（右上角）模式，禁止使用中心点+半径/宽高向外扩展的 API 设计。参考 `designate_mine` 的实现。

**3. 所有 Tool 必须实现 GetTargetRange**

所有 Tool 必须 override `GetTargetRange(JsonElement? args)` 返回摄像头目标矩形，使 AI 调用工具时画面自动移动到操作目标。详见 `design/camera-system.md`。

**4. 用 thingIDNumber 精确定位 Pawn/物品**

所有涉及殖民者（Pawn）或物品（Thing）的操作，参数统一使用 `thingIDNumber`（int）而非名称字符串匹配。

**5. 关注 LLM 缓存命中率**

- **List 工具必须分页**：数据量可能超过 20 条的工具，提供 `page`/`page_size` 参数，默认每页 10。`ui_snapshot` 是例外：它必须一次给出整帧的控件清单，控件引用只在同一份快照内有效，所以不分页；界面超大超出内联上限时完整快照落盘并返回路径
- **精简输出格式**：用表格而非段落，只输出 AI 决策必需的信息
- **查询类工具设计为「按需获取」**：摘要列表 + 按 ID 查询详情

**6. 只读工具必须实现 IReadOnlyTool**

只读标注以工具自己声明的 `IReadOnlyTool` 为准，不按名称前缀推断——名称像查询的工具也可能改动状态（如 `eval`）。判定标准是对游戏状态没有改动：写入缓存、冷却时间等 Mod 自身的内部状态，以及经 SSE 推送通知，都算只读；替换玩家当前选择、改动殖民者或任务、写游戏的静态字段，都不算只读。名字是动作、实现恰好无副作用的工具（如 `apply_base_template`）不标只读。只读工具在 tools/list 里显式输出 `readOnlyHint=true` 与 `destructiveHint=false`（协议默认 `destructiveHint` 为 true，不显式置 false 会被严格客户端当成破坏性操作）；非只读工具不输出标注，各 hint 走协议默认值。

**7. 主菜单下可用的工具必须实现 IAvailableInMainMenu**

游戏停在主菜单时没有存档，`McpCommandQueue.DispatchAsync` 默认直接失败，让依赖存档的工具立即报「游戏未启动」，而不是空等到超时。工具若确实能在没有存档时工作，实现 `IAvailableInMainMenu`：`ToolRegistry` 会在执行它时打开一个放行作用域，它内部发起的调度在主菜单下照常入队，由 `Hook_MainMenuDispatch` 消费。

判定标准是「不读存档里的对象」，不是「不写地图」。只应标给三类：操作界面（`ui_snapshot`、`ui_click`、`ui_set_value`，主菜单的界面同样在绘制）、本身就是为了加载存档的工具（`load_game`）。`INoMapRequired` 只免除地图检查，不免除这项调度检查，两者常同时标但不互相替代。依赖存档的工具（包括 `restart_game`、`eval`）不要标：它们在主菜单下读到的只会是空对象。

**8. 交给模型的文本不带富文本标记**

带品质的物品名称和信件、日志的文字自带富文本标记，原样输出会让模型读到一堆标记。`ToolRegistry` 在把结果文本交给客户端的唯一出口处统一去掉这些标记（`Helpers/PlainTextHelper.cs`），只处理文本内容块，图像不经过这一步，所以工具里直接输出游戏文本即可，不必各自处理。去掉的只有引擎当成格式解析的标签（`color`、`b`、`i`、`size`）和信件、日志里的名字标签，其余尖括号原样保留。不要调用游戏的 `ColoredText.StripTags`：它会把任意一对尖括号连同中间的文字一起删掉，例如「血量 < 50% 且温度 > 0」会被删成「血量 0」。只有输出本身就是代码、标记文本或任意原值的工具才声明 `IRawTextTool` 豁免，目前只有 `eval`。

## 开发规范

### 异常处理

**禁止空 catch**。每个 catch 必须记录异常类型、Message 和完整 InnerException 链。`OperationCanceledException` 允许空 catch。

### 日志

- **不含敏感信息**：token、密码、密钥不写入日志
- **调试**：禁止未经标识的临时日志；正式日志不得输出 token、密钥或 prompt 原文

### 设计文档

见 `design/` 目录。

| 文档 | 内容 |
|------|------|
| `design/camera-system.md` | 摄像头自动移动 |
| `design/device-ui-gizmo-tools.md` | 设备 UI/Gizmo 信息查询与通用操作工具 |
| `design/tool-system.md` | Tool 系统 |
| `design/event-system.md` | 事件系统 |
| `design/chunk-compression.md` | Chunk 压缩 |
| `design/ui-inspection-tools.md` | 游戏内 UI 检查与操作工具（DevTools 式） |
| `design/mcp-server-integration.md` | MCP Server 集成 |
| `design/workshop-description-update.md` | 创意工坊简介的生成与推送 |
| `design/token-budget-system.md` | Token 预算（历史设计，记录端实现在主线 Agent） |
| `docs/plans/acp-agent-refactor.md` | ACP 迁移与 Agent 架构重构（历史设计，Agent 已移至主线） |
| `docs/plans/acp-session-config-and-chat-ui.md` | ACP 配置级联与游戏内聊天 UI 优化计划（历史设计，Agent 已移至主线） |
| `docs/plans/e2e-test-loop.md` | 自动化测试闭环方案（尚待实施） |

### 提交

- commit 信息简体中文，Conventional Commits 格式
- 提交前检查 diff：敏感信息 + `[CCGUI_DEBUG]` 残留
- 未经允许不提交

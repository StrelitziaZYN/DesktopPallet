# 无头渲染与取帧（D1-04 / D1-05）

> 实现：`src/DesktopPallet.Render/`（`HeadlessRenderer`、`HeadlessLayout`、`RenderDocument`、`RenderRasterizer`、`PngWriter`、`PngReader`、`SnapshotComparer`）与 `src/DesktopPallet.Cli/RenderCommand.cs`、`TestCommand.cs`。  
> 目标：在不创建宿主窗口、不接触真实桌面的前提下，从 `manifest.json` 得到可序列化、可断言、可复现的 **DisplayList**，并离屏光栅为 **PNG**，为 `dp test` 快照回归（D1-06，见 [SNAPSHOT_TESTING.md](SNAPSHOT_TESTING.md)）提供统一底座。

## 1. 用法

```bash
# 默认：渲染文档 JSON 写到 stdout（摘要写 stderr）
dp render publish/widget-v3/notes > notes.json

# 写入文件（同输入逐字节一致）
dp render publish/widget-v3/notes --out preview/notes.json

# 离屏光栅 PNG（--out 后缀为 .png；同输入两次哈希相同）
dp render publish/widget-v3/system-resource --fixture preview/fixtures/desktop.json --out preview/system-resource.png

# 固定时钟（ISO 8601，缺省 2026-01-02T12:00:00+08:00）
dp render publish/widget-v3/shiji --now 2026-02-03T09:00:00+08:00 --out preview/shiji.png

# 统一 JSON 信封（data = 渲染文档主体）
dp render publish/widget-v3/notes --json

# 离线夹具（不读真实系统数据）
dp render publish/widget-v3/system-resource --fixture preview/fixtures/desktop.json --out sr.json

# 视口覆盖
dp render publish/widget-v3/folder-tray --size 4x3 --theme dark --scale 1.5

# 指定实例配置（JSON 字符串或文件路径）
dp render publish/widget-v3/folder-tray --instance-config '{"folderPath":"C:\\Users\\Public\\Desktop"}'
dp render publish/widget-v3/folder-tray --instance-config preview/instances/folder.json
```

### 参数

| 参数 | 说明 |
| ---- | ---- |
| `<manifest.json \| 组件目录 \| .zip>` | 位置参数，必填；先经与 `dp lint` 相同的 `WidgetSpecLinter` 校验（失败按 DP 错误码返回，退出码 1） |
| `--size CxR` | 视口列/行（列 1..12，行 1..16）；缺省取 `manifest.columns / rows` |
| `--theme light\|dark` | 主题（缺省 `light`），同时作为 provider 的 `ProviderContext.Theme` |
| `--scale S` | 缩放系数（0.5..4.0，缺省 1.0）：同时作为 `DpiScale` 上下文与几何缩放 |
| `--fixture <file>` | 离线夹具 JSON；`fixtureMode = "fixture"` |
| `--live` | 不设夹具、读取真实系统数据；`fixtureMode = "live"`（不保证复现，不能与 `--fixture` 同用） |
| `--instance-config <json\|file>` | `WidgetInstanceConfig`（camelCase）；值以 `{` 开头按内联 JSON，否则按文件路径（可加 `@` 前缀）。`columns/rows` 跟随视口，`instanceId` 缺省 `preview` |
| `--provider-host <exe>` | 显式指定共享底座 `provider-host.exe`（module 载体） |
| `--home <dir>` | 使用指定配置 home（不清理，可保留状态）；缺省每次运行创建临时隔离 home 并在结束后清理 |
| `--now <ISO8601>` | 固定时钟（如 `2026-01-02T12:00:00+08:00` 或 `2026-01-02`，按本地时区解释）；缺省 offline/fixture 模式取 `2026-01-02T12:00:00+08:00`，`--live` 未指定时用真实时间 |
| `--out <file.json\|file.png>` | `.json`：将渲染文档 JSON（含根级 `schemaVersion`）写入文件；`.png`：执行离屏光栅并写出 PNG（与 `--json` 互斥） |
| `--json` | stdout 输出统一信封 `{schemaVersion, ok, command, subject, issues[], data{}}`，`data` 为渲染文档主体（不能与 `.png` 输出同用） |
| `--verbose` | 将解析信息、provider 日志写 stderr |

**输出约定**

- 不带 `--json` 且不带 `--out`：stdout 为渲染文档 JSON 字节，摘要写 stderr；
- 带 `--out <file.json>`：文件为渲染文档 JSON，成功摘要写 stdout（`--json` 时为信封）；
- 带 `--out <file.png>`：文件为离屏光栅 PNG（8-bit RGB，面板尺寸 = `viewport.width × height`），成功摘要写 stdout（`rendered <id> <version> (<carrier>, <mode>) : <entries> entries, <items> items, <W>x<H> px -> <file> (<bytes> bytes)`）；
- 带 `--json`：信封写 stdout，成功/失败摘要与提示写 stderr；`--json` 与 `.png` 同时使用返回 `CLI002`（退出码 2）。

**退出码与错误码**

| 退出码 | 含义 | 典型错误码 |
| ---- | ---- | ---- |
| 0 | 成功 | — |
| 1 | manifest 校验失败或渲染失败 | `DPxxx`（校验）；`CLI005`（载体/渲染/离屏光栅失败） |
| 2 | 用法/参数错误 | `CLI002`（含 `--now` 非法、`--json` 与 `.png` 组合） |
| 4 | 环境错误 | `CLI004`（找不到 `provider-host.exe`、native provider 缺失、夹具文件缺失/非法等） |

错误码完整表见 [errors.md](errors.md)（`CLI005` 由 `LintIssueCatalog` 生成）。

## 2. 载体解析

| 载体 | `provider.kind` | 取帧方式 |
| ---- | ---- | ---- |
| 声明式 | 省略 / `declarative` | 进程内构造 `DeclarativeFrameEngine(manifest, instance)`，`SetGridSize` 后 `GetFrame(ProviderContext)` |
| 模块 | `module` | 拉起 `provider-host.exe --pipe ... --host-pid ... --module <manifest.id>`，经 `ProviderProcessClient` 走与宿主相同的长度前缀 JSON 管道（`init` → `frame` → `shutdown`） |
| 原生 | `native` | 拉起组件目录内 `provider.file` 指向的 `provider.exe`，同一管道协议；`.zip` 源暂不支持 native 载体 |

- `module` 载体的 `provider-host.exe` 定位顺序：`--provider-host` → `DESKTOPPALLET_HOME\widget\providers\provider-host.exe` → 程序目录下 `widget\providers\provider-host.exe` / `provider-host.exe` → 仓库构建产物 `src/DesktopPallet.ProviderHost/bin/**/provider-host.exe`（`--verbose` 之外不打印路径）。
- `script` 载体未启用（`CLI005`）。
- 子进程环境：`DESKTOPPALLET_HOME` 指向隔离 home，`DESKTOPPALLET_FIXTURE` 指向夹具（offline 为空夹具文件，live 置空），`DOTNET_ROLL_FORWARD=Major`（源码构建的框架依赖产物在更高运行时上前滚）；`provider-host` 的宿主存活看门狗仍生效，`shutdown` 后客户端有限等待并回收进程。

## 3. 渲染文档结构（`schemaVersion = 1`）

```jsonc
{
  "schemaVersion": 1,
  "generator": "dp render",
  "manifest": { "id", "name", "version", "kind", "carrier", "providerKind", "providerFile" },
  "viewport": {
    "columns", "rows", "theme", "scale", "dpiScale",
    "cellWidth", "cellHeight", "iconSize", "extX", "extY", "width", "height"
  },
  "fixtureMode": "offline",           // offline | fixture | live
  "frame": { /* 引擎原始 WidgetFrame，同 WidgetJsonContext 口径 */ },
  "displayList": {
    "columns", "rows", "totalRows",
    "entries": [ /* RenderEntry[] */ ]
  }
}
```

### 视口度量（固定夹具）

基准为 96 DPI、中等桌面图标 48px，与宿主 `DesktopMetrics` / `WidgetGeometry` 同源：

- `cellWidth = round(75 × scale)`、`cellHeight = round(98 × scale)`（宿主 `iconLogical + 27` / `iconLogical + 50` 公式）；
- `iconSize = round(48 × scale)`；`extX = round(cellWidth × 2 / 5)`、`extY = round(cellHeight × 2 / 5)`；
- `width = columns × cellWidth + 2 × extX`、`height = rows × cellHeight + 2 × extY`。

默认 `3×2 @ scale=1` 时：`cellWidth=75, cellHeight=98, extX=30, extY=39, width=285, height=274`。

### DisplayList 条目

- 坐标为**托盘面板局部物理像素**（原点 = 面板左上角，不含宿主窗口 `TrayPad` 留白）。
- 条目顺序固定：`panel` → `display` → `chrome/title`、`chrome/close`、`chrome/back`（存在左上返回槽位时）、`chrome/settings`、`chrome/fontScale`（`frame.fontScale` 声明时）→ `slot`（top / bottomRight / left / right）→ `topButton` → `extensionButton` → `scrollbar`（`trayScrollbar` / `content`）→ `emptyText`（无条目时）→ `item`。
- `kind` 取值：`panel`｜`display`｜`chrome`｜`slot`｜`topButton`｜`extensionButton`｜`scrollbar`｜`emptyText`｜`item`。
- `item` 携带：`index`、`rect`、`col/row/spanCols/spanRows`、`anchor`、`text/subText/icon/value/tooltip/commandId/action/target/coverPath/anim`，以及解析后的 `elements[]`（元素格坐标、清单行、分数/像素坐标与宿主 `WidgetRenderer.Draw` 同口径，见 `HeadlessLayout.ResolveElements`）。
- `.json` 输出只写非空/非默认字段，属性顺序固定（`RenderDocumentJson`），浮点格式由 `Utf8JsonWriter` 决定。

## 4. 确定性规则

同输入（同一 manifest + 同一选项 + 同一夹具）连续运行应得到**逐字节一致**的渲染文档：

1. **隔离 home**：每次运行使用独立临时 home（`<temp>/dp-render-<guid>/`，内含 `widget/providers`、`config/widgets`、`config/widget-data`、`config/widget-cache`），provider/引擎写入的配置与数据不跨运行泄漏；
2. **离线夹具默认开启**：不传 `--fixture` 时写入空夹具 `{}` 并设置 `DESKTOPPALLET_FIXTURE`，provider 的夹具钩子生效、不读真实系统数据；
3. **固定实例 id**：缺省 `preview`；无时间戳、无进程号、无本机绝对路径写入文档；
4. **固定度量/主题/缩放**：几何由 `--size/--theme/--scale` 唯一决定；
5. **输出字节稳定**：不依赖字典遍历顺序；provider 子进程日志只走 `--verbose`，不进入文档；
6. **固定时钟（D1-05）**：`DESKTOPPALLET_NOW` 传给子进程并作用于进程内声明式引擎，缺省 `2026-01-02T12:00:00+08:00`（`--now` 覆盖；`--live` 未指定 `--now` 时用真实时间）。已接入 `PreviewClock` 的时间依赖：`dp.shiji`（`DateTime.Today` → 日历/开始日期）、`dp.focus-timer`（`DateTimeOffset.UtcNow` → 计时截止时刻）、`dp.notes`（新便签 id 时间戳）。

**已知边界**

- 无头渲染不模拟 provider 交互状态：默认出帧为初始态（如 `focus-timer` 未开始、`shiji` 无数据空态）；需要状态时用 `--fixture` 或 `--home` 复用数据。`--home` 复用状态、`--live` 读真实系统数据、native provider 自身读取外部资源时，输出可复现性由夹具/provider 决定；
- 声明式引擎的标题宽度在无头环境下按 `HeadlessLayout.EstimateTextWidth` 估算（CJK/全角 1em、其余 0.56em、空白 0.3em），与 DirectWrite 实际测量可能有差异，只影响 `chrome/title` 框宽；
- 清单行文本尚未按自动换行/省略号测量高度（按声明行高计）；PNG 中由 DWrite 实际排版，可能与文档几何存在细微差异（以 DisplayList 结构断言为主，见 §7 降级规则）；
- PNG 输出为「原语 + 8 区 chrome」的简化光栅（非宿主 Liquid Glass 逐像素复刻），详见 §7。

## 5. 离线夹具格式

`--fixture` 文件为 JSON 对象（允许注释与尾逗号），顶层 section 全部可选；未知字段忽略，缺失按空数据处理。夹具钩子位于 `ProviderSdk/PreviewFixture.cs`，当前接入：

| section | 结构 | 消费方 |
| ---- | ---- | ---- |
| `perf` | 性能快照对象：`cpuPercent`、`logicalCores`、`memory{totalMb,availableMb,usedPercent}`、`disks[{mount,label,usedPercent,freeGb,totalGb}]`、`network{recvKbPerSec,sentKbPerSec,recvMb,sentMb}`、`volume{percent}`、`battery{present,percent,acOnline}`、`gpu{percent}`、`uptimeSec` 等（与 `SystemPerformanceProbe` 输出 JSON 同构） | `sample.system-resource`（`SystemPerformanceProbe.TryGetSnapshot`） |
| `clipboard` | 字符串数组，第一条在最上 | `dp.clipboard`（`ClipboardProvider.LoadFixtureHistory`，不写回存储） |
| `media.sessions` | 会话数组：`appId`、`appName`、`title`、`artist`、`playing`、`canToggle`、`canNext`、`canPrev`、`positionSec`、`durationSec` | `dp.media-control`（`MediaProbe.FixtureSessions`，不启动 GSMTC 轮询） |

示例：

```json
{
  "perf": {
    "cpuPercent": 37.5,
    "logicalCores": 8,
    "memory": { "totalMb": 16384, "availableMb": 8192, "usedPercent": 50 },
    "disks": [{ "mount": "C:", "label": "系统", "usedPercent": 42, "freeGb": 256, "totalGb": 512 }],
    "network": { "recvKbPerSec": 12.5, "sentKbPerSec": 2.5, "recvMb": 100, "sentMb": 20 },
    "uptimeSec": 7200
  },
  "clipboard": ["第二条（较旧）", "第一条（最新）"],
  "media": {
    "sessions": [
      {
        "appId": "Spotify", "appName": "Spotify", "title": "Fixture Song", "artist": "Fixture Artist",
        "playing": true, "canToggle": true, "canNext": true, "canPrev": true,
        "positionSec": 30, "durationSec": 180
      }
    ]
  }
}
```

夹具模式对声明式引擎本体不生效（模板等直接在进程内构建帧），仅带夹具钩子的 provider 响应；`--live` 不设夹具变量，provider 回落到真实采集路径。

## 6. 验证口径（D1-04 / D1-05）

- 8 个官方 manifest（`publish/widget-v3/` 7 个 + `publish/widget-v4-templates/_template`）均产出非空 `displayList.entries`（至少含 `panel`、`display`、`chrome`，空态含 `emptyText`）；
- 同一命令连续两次运行，`--out` JSON 文件与 stdout 原始字节逐字节一致（`sha256` 相同）；
- `--fixture` 下 `sample.system-resource` / `dp.clipboard` / `dp.media-control` 的帧内容来自夹具且两次运行一致；
- 错误路径：缺失路径返回 `DP702`（1）、未知参数/`--now` 非法/`--json`+`.png` 返回 `CLI002`（2）、缺失 `provider-host.exe` 或 native 可执行文件 `CLI004`（4）；
- `--out <a.png>` 对 8 个 manifest 均产出可解码 PNG（IHDR 宽高 = `viewport.width × height`，8-bit RGB，单 IDAT，CRC 校验通过），同一命令连续两次运行 `sha256` 相同；PNG 尺寸随 `--scale` 等比放大（如 `3x2 @1.5` → `429×412`）；
- 不改变宿主 `WidgetRenderer` 行为：D1-04/D1-05 未改动 `src/DesktopPallet.Host/**`。

## 7. 离屏光栅与降级规则（D1-05）

> 路线要求离线光栅（D2D + WIC）存在「离屏与屏上不一致」的风险，并约定**降级规则写入 spec、不承诺像素级一致**；本实现直接按降级方案落地。

### 7.1 技术路径

- 入口：`RenderRasterizer.ToPng(RenderDocument)` / `RenderBgra(...)`（`src/DesktopPallet.Render/RenderRasterizer.cs`）。
- 后端：Direct2D 1.0 **DC RenderTarget**（D2D 软件光栅）+ **DirectWrite** 文本；Vortice.Direct2D1 3.9.0，不引入 WIC 包。
  - 目标位图：GDI `CreateDIBSection` 32bpp 顶向下 DIB（`B8G8R8A8` 预乘），D2D 直接渲染到内存，读回 BGRA 像素；
  - D2D 固定 96 DPI（显式 `dpiX = dpiY = 96`），不受系统 DPI 缩放影响；
  - 不创建窗口/D3D 交换链/DComp，不引用 `DesktopPallet.Host`。
- PNG 编码：`PngWriter`（`src/DesktopPallet.Render/PngWriter.cs`）自实现 8-bit RGB（colorType 2）、filter 0、单 IDAT、`ZLibStream(CompressionLevel.Optimal)`、CRC32；无 `tEXt`/`tIME` 等易变 chunk。
- 固定色板：light = 画布 `#E8EAEE` / 面板 `#F4F5F7` / 显示区 `#FBFBFC` / 卡片 `#FFFFFF` / 强调 `#0067C0`；dark = 画布 `#0C0E12` / 面板 `#1F2126` / 显示区 `#17191D` / 卡片 `#2A2C31` / 强调 `#4CC2FF`；文本主色 `#1B1B1B`/`#FFFFFF`，次色 `#5B616B`/`#A9B0BC`。
- 字体：文本 `Segoe UI Variable Text` → 回退 `Segoe UI`；图标 `Segoe Fluent Icons` → 回退 `Segoe MDL2 Assets`（与宿主 `WidgetRenderer.ResolveFont` 相同）。

### 7.2 绘制内容（DisplayList → 画布）

| 条目 | 绘制方式 |
| ---- | ---- |
| `panel` | 先铺满画布底色，再按 `rect/radius` 填充面板色并描 1px 边框 |
| `display` | 填充显示区底色 |
| `chrome/close`、`chrome/back`、`chrome/settings`、`chrome/fontScale` | 圆角按钮底 + 图标字形（关闭 `\uE711`、其余经 `GlyphForIcon` 别名/`glyph:Exxx` 解析）；`visible=false` 的条目跳过 |
| `chrome/title` | 标题图标盒（20×scale 逻辑像素）+ 标题文本（13×scale Semibold，左对齐） |
| `slot`、`topButton`、`extensionButton` | 圆角按钮底 + 图标字形（17×scale） |
| `scrollbar` | 轨道（宽/2 圆角）+ 滑块（按 `value` 定位、`thumbLength` 高） |
| `emptyText` | 居中文本（12×scale，次色） |
| `item` | 内缩 2×scale 的圆角卡片（8×scale，卡片色 + 边框）；有 `elements` 时逐元素绘制，全部元素无内容时回退条目自身文本 |
| 元素（默认） | 垂直栈：图标字形（上）→ 主文本（字号 12×scale×`fontScale`）→ 副文本（10.5×scale）→ 进度条（底部，`value` 0..1）；`anchor` 含 `Left` 时左对齐 |
| 元素（`control`） | `input`/`dropdown`/`date` = 输入框底 + 文本（dropdown 带 `\uE70D`）；`label` = 文本；`radio` = 选中/未选前缀 + 文本；`toggle` = 开关轨道 + 滑块 |
| `item.Icon` / `el.Icon` | 别名映射与宿主 `WidgetRenderer.GlyphForIcon` 一致（`cpu/mem/time/disk/net/perf/settings/back/play/...`，未知回退文件夹字形 `\uE8B7`） |

### 7.3 明确不承诺 / 不绘制（降级边界）

- **不承诺与宿主逐像素一致**：宿主 `WidgetRenderer` 的 Liquid Glass 玻璃层、悬停高光/透镜动画、阴影、噪点、圆盘封面裁剪、位图缓存等均不复刻；`CoverPath`（媒体封面位图）与外部图片资源不加载；
- **不模拟交互态**：悬停/按下/活跃动画帧（`anim`）不参与绘制（固定为静止初始态）；
- **文本排版差异**：文本在 PNG 中用 DirectWrite 实际排版（`WordWrapping` 规则按矩形裁剪/换行），而 `displayList` 的几何估算不含文本换行测量；同一文本截断/换行位置可能与宿主不同，**快照门禁以 DisplayList 结构 + 关键几何为主，PNG 为可视化与辅助**（D1-06 采用相同口径）；
- **不绘制系统图标/资源位图**：`icon` 只按字形别名绘制；`glyph:Exxx` 依赖本机图标字体（缺失字体的机器上会显示回退方块）；
- **跨机器/跨运行时**：PNG 字节稳定性承诺范围为「同一机器 + 同一 .NET 运行时与 zlib 版本 + 同一字体版本」；不同 Windows 版本/字体/运行时上，字形光栅与压缩流可能不同，此时仅保证 DisplayList JSON 逐字节一致。

### 7.4 假时钟（`PreviewClock`）

- `ProviderSdk/PreviewClock.cs`：环境变量 `DESKTOPPALLET_NOW`（ISO 8601）；`Active/UtcNow/Now/Today`；`Reset()` 清除进程内缓存。
- 接入点：`dp.shiji`（`PreviewClock.Today`，5 处）、`dp.focus-timer`（`PreviewClock.UtcNow`，2 处）、`dp.notes`（新便签 id，1 处）；未设置或非法时回落到真实时间，宿主运行态不受影响。
- `HeadlessRenderer` 在每次渲染开始时设置 `DESKTOPPALLET_NOW`（保存并在结束时恢复），并传入 provider 子进程环境；`--verbose` 日志打印 `now=<ISO|live>`。

## 8. 快照回归（D1-06）

`dp test` 在无头渲染之上做基线比对：读取 `preview/cases.json` → 逐用例 `Render` + `ToPng` → 先比对渲染文档 JSON（结构 / 几何，JSON Pointer 差异明细），再比对 PNG 像素（容差 + `__snapshots__/<case>.diff.png` 差异图），`--update` 重写 `__snapshots__/<case>.json|.png`。参数、用例格式、比对规则与当前基线清单见 [SNAPSHOT_TESTING.md](SNAPSHOT_TESTING.md)。

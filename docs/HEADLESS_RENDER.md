# 无头渲染与取帧（D1-04）

> 实现：`src/DesktopPallet.Render/`（`HeadlessRenderer`、`HeadlessLayout`、`RenderDocument`）与 `src/DesktopPallet.Cli/RenderCommand.cs`。  
> 目标：在不创建宿主窗口、不接触真实桌面的前提下，从 `manifest.json` 得到可序列化、可断言、可复现的 **DisplayList**，为后续离屏光栅 `PNG`（D1-05）与 `dp test` 快照回归（D1-06）提供统一底座。

## 1. 用法

```bash
# 默认：渲染文档 JSON 写到 stdout（摘要写 stderr）
dp render publish/widget-v3/notes > notes.json

# 写入文件（同输入逐字节一致）
dp render publish/widget-v3/notes --out preview/notes.json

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
| `--out <file>` | 将渲染文档 JSON（含根级 `schemaVersion`）写入文件 |
| `--json` | stdout 输出统一信封 `{schemaVersion, ok, command, subject, issues[], data{}}`，`data` 为渲染文档主体 |
| `--verbose` | 将解析信息、provider 日志写 stderr |

**输出约定**

- 不带 `--json` 且不带 `--out`：stdout 为渲染文档 JSON 字节，摘要写 stderr；
- 带 `--out`：文件为渲染文档 JSON，成功摘要写 stdout（`--json` 时为信封）；
- 带 `--json`：信封写 stdout，成功/失败摘要与提示写 stderr。

**退出码与错误码**

| 退出码 | 含义 | 典型错误码 |
| ---- | ---- | ---- |
| 0 | 成功 | — |
| 1 | manifest 校验失败或渲染失败 | `DPxxx`（校验）；`CLI005`（载体/渲染失败） |
| 2 | 用法/参数错误 | `CLI002` |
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
5. **输出字节稳定**：不依赖字典遍历顺序；provider 子进程日志只走 `--verbose`，不进入文档。

**已知边界**

- `dp.shiji` 的空态/日历文案依赖系统当前日期（同一天内两次运行一致；跨天会变化，假时钟随 D1-05 引入）；
- 声明式引擎的标题宽度在无头环境下按 `HeadlessLayout.EstimateTextWidth` 估算（CJK/全角 1em、其余 0.56em、空白 0.3em），与 DirectWrite 实际测量可能有差异，只影响 `chrome/title` 框宽；
- 清单行文本换行测量尚未接入（D1-05）；`--fixture`/`--live` 或 `--home` 复用状态、native provider 自身读取外部资源时，输出可复现性由夹具/provider 决定；
- 渲染文档暂不含 PNG 像素输出（D1-05 接入 `DisplayList → PNG`）。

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

## 6. 验证口径（D1-04）

- 8 个官方 manifest（`publish/widget-v3/` 7 个 + `publish/widget-v4-templates/_template`）均产出非空 `displayList.entries`（至少含 `panel`、`display`、`chrome`，空态含 `emptyText`）；
- 同一命令连续两次运行，`--out` 文件与 stdout 原始字节逐字节一致（`sha256` 相同）；
- `--fixture` 下 `sample.system-resource` / `dp.clipboard` / `dp.media-control` 的帧内容来自夹具且两次运行一致；
- 错误路径：缺失路径返回 `DP702`（1）、未知参数 `CLI002`（2）、缺失 `provider-host.exe` 或 native 可执行文件 `CLI004`（4）。

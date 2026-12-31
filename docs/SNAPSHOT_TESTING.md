# 快照回归（D1-06：`dp test`）

> 实现：`src/DesktopPallet.Render/SnapshotComparer.cs`（结构/像素比对）、`PngReader.cs`（PNG 解码）、`src/DesktopPallet.Cli/TestCommand.cs`（`dp test`）。  
> 底座：[HEADLESS_RENDER.md](HEADLESS_RENDER.md)（`dp render` 的渲染文档与离屏 PNG）。  
> 定位：不创建宿主窗口、不依赖肉眼，对组件做「结构 + 几何 + 像素」回归门禁；**不替代**部署后宿主 UI 的目视验收。

## 1. 用法

```bash
# 运行某个组件/示例的全部快照用例（读取 <dir>/preview/cases.json 或 <dir>/cases.json）
dp test examples/hello-text

# 运行仓库根 preview/cases.json（官方插件用例，基线在 <仓库根>/__snapshots__/）
dp test .

# 直接指定 cases.json
dp test examples/hello-text/preview/cases.json

# 仅运行指定用例（可多次 --case）
dp test examples/hello-text --case hello-dark

# 有意变更后更新基线（重写 <case>.json / <case>.png，清除旧 <case>.diff.png）
dp test examples/hello-text --update

# 机器可读信封（data.cases[] 含结构差异明细与像素统计）
dp test examples/hello-text --json
```

| 参数 | 说明 |
| ---- | ---- |
| `[<dir \| cases.json>]` | 缺省当前目录。目录：依次查找 `<dir>/preview/cases.json`、`<dir>/cases.json`；文件：必须是 `cases.json` |
| `--update` | 重新渲染并重写基线 `<case>.json`、`<case>.png`，删除旧差异图 |
| `--case <name>` | 只运行指定用例（可重复）；名字不存在返回 `CLI002` |
| `--json` | stdout 输出统一信封；人类可读摘要与失败明细写 stderr |
| `--verbose` | 将渲染期日志（载体解析、provider 日志、清理提示）写 stderr |

**退出码与错误码**

| 退出码 | 含义 | 典型错误码 |
| ---- | ---- | ---- |
| 0 | 全部用例通过，或 `--update` 全部更新成功 | — |
| 1 | 至少一个用例快照失败（渲染文档差异 / 像素超容差 / 缺少基线 / 基线损坏 / manifest 校验失败） | `CLI006`（快照失败）、manifest 校验为 `DPxxx` |
| 2 | 用法/参数错误（未知参数、未知 `--case`、多余位置参数） | `CLI002` |
| 4 | 环境/配置错误（路径不存在、未找到 `cases.json`、`cases.json` 非法、夹具缺失、无法写入基线、缺少 `provider-host.exe`） | `CLI004` |

`CLI006` 见 [errors.md](errors.md)（由 `LintIssueCatalog` 生成）。全部用例仅因环境错误失败时返回 4；存在快照失败时返回 1。

## 2. 目录布局与解析规则

```
<baseDir>/                     # 示例组件目录 / 仓库根 / 任意组件目录
├── preview/cases.json         # 用例声明（也接受 <baseDir>/cases.json）
├── preview/fixtures/*.json    # 可选：dataFixtures 指向的夹具（相对 baseDir）
├── __snapshots__/
│   ├── <case>.json            # 基线：渲染文档（dp render 文档 JSON，schemaVersion = 1）
│   ├── <case>.png             # 基线：离屏光栅 PNG（8-bit RGB）
│   └── <case>.diff.png        # 失败时生成的差异图（通过/更新后自动删除）
└── ...
```

- **baseDir 规则**：`cases.json` 的父目录名为 `preview` 时，baseDir 取该 `preview` 的上一级；否则取 `cases.json` 所在目录。
  - 例：`examples/hello-text/preview/cases.json` → baseDir = `examples/hello-text`，基线在 `examples/hello-text/__snapshots__/`；
  - 例：仓库根 `preview/cases.json` → baseDir = 仓库根，基线在 `<仓库根>/__snapshots__/`。
- **widget 解析**：`case.widget` 相对 baseDir 解析；缺省 `.`（即 baseDir 自身，适用于组件自带 `preview/cases.json`）。仓库根 `preview/cases.json` 用 `widget` 指向 `examples/<name>` 或 `publish/widget-v3/<id>`。
- **dataFixtures 解析**：相对 baseDir 解析为夹具 JSON 文件，语义同 `dp render --fixture`。
- **基线入库**：`__snapshots__/` 建议随代码入库，评审时可直接查看 `.json` 与 `.png` 变更。

当前仓库内置的基线：

| 位置 | 用例 | 载体 |
| ---- | ---- | ---- |
| `examples/hello-text/` | `hello-light`、`hello-dark` | declarative（`text` 跨格） |
| `examples/static-items/` | `grid-light`、`grid-dark` | declarative（`items.static` + `text` + `button`） |
| 根 `preview/cases.json` | `dp-system-resource-fixture`（fixture：`preview/fixtures/desktop.json`）、`dp-notes-empty` | module（`publish/widget-v3/system-resource`、`notes`） |

## 3. `cases.json` 格式

```json
{
  "version": 1,
  "cases": [
    {
      "name": "dp-system-resource-fixture",
      "widget": "publish/widget-v3/system-resource",
      "size": "3x2",
      "theme": "light",
      "scale": 1.0,
      "dataFixtures": "preview/fixtures/desktop.json",
      "now": "2026-01-02T12:00:00+08:00",
      "instanceConfig": { "instanceId": "preview", "displayName": "系统资源" },
      "pixelTolerance": 8,
      "maxDiffPixelRatio": 0.002
    }
  ]
}
```

顶层字段：

| 字段 | 必填 | 说明 |
| ---- | ---- | ---- |
| `version` | 否 | 存在时必须为 `1` |
| `cases` | 是 | 非空数组，至少 1 个用例；用例 `name` 在文件内唯一 |

用例字段（未知字段会被拒绝，字段名以 `_` 开头的注释键忽略）：

| 字段 | 必填 | 缺省 | 说明 |
| ---- | ---- | ---- | ---- |
| `name` | 是 | — | 用例名，仅 `[A-Za-z0-9._-]` 且以字母/数字开头；决定基线文件名 `<name>.json/.png/.diff.png` |
| `widget` | 否 | `.` | manifest 文件、组件目录或 `.zip`，相对 baseDir |
| `size` | 否 | manifest 的 `columns`/`rows` | `CxR`（列 1..12，行 1..16） |
| `theme` | 否 | `light` | `light` / `dark` |
| `scale` | 否 | `1.0` | 缩放（0.5..4.0），同时作为 `DpiScale` |
| `instanceConfig` | 否 | — | 实例配置对象，或指向 JSON 文件的相对路径，或以内联 `{` 开头的字符串 |
| `dataFixtures` | 否 | — | 离线夹具 JSON 路径（相对 baseDir）；缺省为 offline 空夹具 |
| `now` | 否 | 渲染器默认固定时钟 `2026-01-02T12:00:00+08:00` | ISO 8601 固定时钟 |
| `pixelTolerance` | 否 | `8` | 单通道绝对差阈值（0..255）：任一通道差超过它即视为差异像素 |
| `maxDiffPixelRatio` | 否 | `0.002`（0.2%） | 允许的差异像素占比上限（0..1） |

## 4. 基线文件与比对流程

每个用例的执行顺序固定为：**渲染 → 结构比对 → 像素比对**。

### 4.1 渲染

通过 `HeadlessRenderer.Render(RenderRequest)` 得到 `RenderDocument`，再经 `RenderRasterizer.ToPng` 得到当前 PNG；不写任何临时产物到仓库。用例的 `size/theme/scale/instanceConfig/dataFixtures/now` 与 `dp render` 同名参数同义。

### 4.2 结构比对（主门禁）

基线 `<case>.json` 是 `dp render` 输出的完整渲染文档（`generator`、`manifest`、`viewport`、`fixtureMode`、`frame`、`displayList`）。

1. 基线文本与当前序列化结果逐字符相等 → 直接通过（`structure.ok = true`、`diffCount = 0`）；
2. 否则解析两份 JSON 做树比对（`SnapshotComparer.CompareJson`）：
   - 对象按键名排序比较（与字段顺序无关）；数组按下标逐项比较并单独报告长度差异；
   - 数值按数值语义比较（`1.0 == 1`），其余按原始字面量比较；
   - 每处差异给出 JSON Pointer 风格路径（如 `/displayList/entries/5/spanCols`、`/displayList/entries/5/rect/w`、`/frame/items/0/spanCols`）、`expected`（基线）与 `actual`（当前）；
   - 明细最多保留前 25 条（`diffCount` 仍统计总数并置 `truncated`），避免大改动刷屏。

因此只要 `manifest`、`viewport`、引擎帧或 DisplayList 的**文本 / 几何 / 顺序 / 结构**发生任何变化，结构比对即失败（例如修改一格 `spanCols` 会同时命中 `displayList` 几何与 `frame` 原语字段）。

### 4.3 像素比对（辅助门禁）

基线 `<case>.png` 用内置 `PngReader` 解码（支持 8-bit 灰度 / RGB / 灰度+Alpha / RGBA、非隔行、5 种扫描行滤波、多 IDAT；CRC 校验；不引入第三方包），当前 PNG 由 `RenderRasterizer.ToPng` 产出。

- **尺寸**：宽高不一致 → `sizeMismatch = true` 直接失败；差异画布取两图宽高的最大值，缺失区域全部按差异像素计；
- **差异像素**：取 R/G/B 三通道绝对差的最大值 `delta`，`delta > pixelTolerance` 记为差异像素，并记录 `maxChannelDelta`；
- **通过条件**：`!sizeMismatch` 且 `differingPixels / totalPixels <= maxDiffPixelRatio`；
- **差异图**：失败时写 `__snapshots__/<case>.diff.png`（尺寸 = 差异画布）：未差异区域为当前图（缺失时用基线图）的浅灰底图，差异像素标为红色 `(255,32,32)`；通过或 `--update` 后删除旧差异图。

容差用于吸收不同机器/字体版本的抗锯齿差异（默认 0.2% 像素、单通道 ±8）；门禁以结构比对为主，PNG 用于发现绘制回归（缺条目、颜色错位、裁剪异常等）。

### 4.4 缺少 / 损坏基线

- `<case>.json` 或 `<case>.png` 缺失 → 失败，`missingBaseline = true`，提示运行 `dp test --update`；不生成差异图；
- 基线 JSON 无法解析或基线 PNG 无法解码 → 对应用例失败，`structure` / `pixels` 为 `null`，`message` 说明原因，同样不生成差异图。

## 5. 输出格式

### 5.1 人类可读

- 通过：stdout 输出 `  ok       <name>`，末尾 `test ok: N passed, M failed (total T) (cases 文件)`；
- 更新：stdout 输出 `  updated  <name> -> __snapshots__/<name>.json, __snapshots__/<name>.png`；
- 失败：stderr 输出 `  FAIL     <name>` 与明细（结构差异前 10 条、像素计数/占比、差异图相对路径），末尾 `test failed: ...`。

### 5.2 `--json` 信封

`{ schemaVersion, ok, command: "test", subject: "<cases.json 相对 cwd 的路径>", issues[], data }`：

- `issues[]`：失败用例逐条汇总（快照失败为 `CLI006`，`path = cases/<name>`；manifest 校验失败为对应 `DPxxx`，`path = cases/<name>/<原路径>`；环境错误为 `CLI004`）；
- `data`：

| 字段 | 说明 |
| ---- | ---- |
| `casesFile` / `snapshotsDir` | 相对 baseDir 的 POSIX 风格路径（`preview/cases.json`、`__snapshots__`） |
| `update` | 是否 `--update` 模式 |
| `summary` | `{ total, passed, failed, updated }` |
| `cases[]` | 每个用例：`name`、`ok`、`status`（`passed`/`failed`/`updated`）、`widget`、`theme`、`size`、`scale`、`snapshotJson`、`snapshotPng`、`diffImage`、`missingBaseline`、`message` |
| `cases[].structure` | 未比对时为 `null`；否则 `{ ok, diffCount, truncated, diffs[{ path, expected, actual }] }` |
| `cases[].pixels` | 未比对时为 `null`；否则 `{ ok, sizeMismatch, width, height, baselineWidth, baselineHeight, actualWidth, actualHeight, channelTolerance, maxDiffPixelRatio, differingPixels, totalPixels, diffRatio, maxChannelDelta }`（`diffRatio` 保留 6 位小数） |

信封不含耗时、时间戳与绝对路径，同一输入连续运行输出逐字节一致。

## 6. 确定性边界

- **结构（`.json`）**：同一 manifest/夹具/时钟下渲染文档逐字节确定（见 [HEADLESS_RENDER.md](HEADLESS_RENDER.md) §5），跨机器可比对；
- **像素（`.png`）**：同一机器 + 同一 .NET 运行时/zlib/字体版本逐字节一致；跨机器时字形光栅与压缩流可能不同，由 `pixelTolerance` / `maxDiffPixelRatio` 吸收，跨机器 CI 若失败优先看结构差异与差异图定位，而非直接 `--update`；
- **交互/动画态不覆盖**：用例只采样初始静态帧（t=0，无 hover/focus），与 `dp render` 能力边界一致；
- **`--live` 与真实数据不参与快照**：`cases.json` 只支持 `dataFixtures`（离线夹具），不提供 live 字段，保证基线可复现；
- **module / native 载体**：需要可用的 `provider-host.exe`（仓库构建产物或部署目录，`dp` 自动探测）或组件内 native 可执行文件；缺失时用例以 `CLI004` 失败、整体退出码 4。

## 7. 验收口径（D1-06）

- 2 个示例（`examples/hello-text`、`examples/static-items`，各 2 个用例）与 1 个官方插件（根 `preview/cases.json` 的 `dp-system-resource-fixture` / `dp-notes-empty`）可运行 `dp test` 并通过；
- 修改 `examples/hello-text/manifest.json` 中 `text` 原语的 `spanCols`（3 → 2）后 `dp test examples/hello-text --json` 返回退出码 1，`issues[].code = CLI006`，结构差异含 `/displayList/entries/*/spanCols` 与 `/frame/items/0/spanCols`，像素比对同时超容差并生成 `__snapshots__/<case>.diff.png`；还原后重跑通过且旧差异图被清理；
- 仅替换基线 PNG（结构不变）时结构比对通过、像素比对失败并生成差异图；
- 缺失基线（删除 `__snapshots__/`）返回退出码 1 与「缺少基线快照」提示（`missingBaseline = true`）；`--update` 可重建；
- `--case` 过滤、未知用例 `CLI002`（2）、路径不存在 / `cases.json` 非法 `CLI004`（4）符合预期。

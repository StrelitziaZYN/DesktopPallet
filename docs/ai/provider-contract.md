# provider 管道契约（docs/ai/provider-contract.md）

> 适用：写/改 `provider.exe`（`native` 载体）、官方模块（`module` 载体走同一协议）、或宿主侧 `ExternalProvider` / `ProviderProtocol`。
> 源码真相源：协议与 DTO `src/DesktopPallet.Host/Providers/ProviderProtocol.cs`；宿主客户端 `src/DesktopPallet.Host/Providers/ExternalProvider.cs`；服务端循环 `src/DesktopPallet.ProviderSdk/ProviderRunner.cs`；帧模型 `src/DesktopPallet.Core/Widgets/WidgetModels.cs`；最小样例 `src/DesktopPallet.Providers.SampleNative/Program.cs`、`publish/widget-v4-templates/_sample-native/`。
> 本页核对日期 2026-12-31；协议「只增不改」，新字段必须带默认值。

## 1. 进程启动与生命周期

| 项 | 约定 |
| ---- | ---- |
| 命令行 | `<provider.exe> --pipe DesktopPallet.Provider.<guid> --host-pid <宿主 pid>`；`module` 载体为共享底座 `provider-host.exe` 追加 `--module <模块 id>` |
| 工作目录 | `provider.exe` 所在目录 |
| 环境变量 | `DESKTOPPALLET_HOME` = 部署根（`ConfigPaths.RootDirectory`），provider 内读写配置/数据走 `ConfigPaths` 即与宿主同一份目录 |
| 管道 | 命名管道 `\\.\pipe\<pipeName>`，字节模式、双工、单实例；宿主先创建客户端流并 `Connect(10000)`，provider 用 `NamedPipeServerStream(pipeName, InOut, 1, Byte, Async)` 等待连接；**10 秒内未连上即判失败** |
| 首包 | 连上后宿主立即发 `init`，`ok:false` 或超时 → 宿主结束进程并报错 |
| 串行 | 一请求一响应严格串行（宿主加锁）；单次往返超时 **15 秒** |
| 关闭 | 宿主发 `shutdown`，最多等回包 400 ms、等进程退出 400 ms，超时 `Kill(entireProcessTree: true)` |
| 看门狗 | 带 `--host-pid` 时，`ProviderRunner` 每 2 s 检查宿主进程，宿主消失即退出（退出码 0），避免孤儿进程 |
| 退出码 | 正常 0；`ProviderRunner.Run` 捕获未处理异常写 stderr 后返回 1 |
| 负载上限 | 单帧 body ≤ 64 MiB（`ProviderPipe.MaxFrameBytes`），`len <= 0` 视为协议错误 |

每个组件实例一个 provider 进程；`module` 与 `native` 走完全相同的管道协议，宿主侧无能力分支。

## 2. 帧格式

```
[4 字节 小端 int32 = body 字节长度][body：UTF-8 JSON]
```

- 一个帧 = 一个 JSON 对象（与 `manifest.ui` 静态基础帧同型）；请求为 `ProviderRequest`，响应为 `ProviderResponse`。
- 属性名一律 **camelCase**（如 `commandArgs`、`frameData`）；读取大小写不敏感；未知字段忽略；`byte[]` 在 JSON 中为 Base64 字符串。
- 必须循环读满（单次 `read` 可能只返回部分字节）；读到 EOF 表示管道断开 → 结束进程。
- 协议走命名管道，**不使用 stdin/stdout**（stdout/stderr 可自由打日志）。

## 3. 请求字段（ProviderRequest）

| 字段 | 类型 | 用于 op | 说明 |
| ---- | ---- | ---- | ---- |
| `op` | string | 全部 | `init` \| `frame` \| `invoke` \| `tick` \| `config` \| `updateConfig` \| `shutdown` |
| `manifest` | string | `init` | 插件 `manifest.json` 原文 |
| `instance` | string | `init` | 实例配置 JSON：`{instanceId, folderPath, displayName, columns, rows}`（`WidgetInstanceConfig`） |
| `meta` | string | `init` | 宿主元信息 JSON：`{version, isolationTier, dpiScale, theme}` |
| `context` | string | `frame` | 舞台上下文 JSON：`{instanceId, columns, rows, dpiScale, theme, configJson}`（`ProviderContext`） |
| `command` | string | `invoke` | 命令 id（条目/元素 `commandId` / `slots`/`topButtons` 回传值） |
| `commandArgs` | string | `invoke` | 命令可选参数（如原位编辑提交的新文本），无则 `""` |
| `config` | string | `updateConfig` | 新配置 JSON 字符串 |

未用到的字段为 `""`（缺省），可忽略。

## 4. 响应字段（ProviderResponse）

| 字段 | 类型 | 说明 |
| ---- | ---- | ---- |
| `ok` | bool | 本次 op 是否成功；`false` 时看 `error` |
| `error` | string | 错误文本（`ok:false` 时） |
| `frameData` | object \| null | `frame` 响应：**优先**读取的 `WidgetFrame` 对象（直嵌，省一次序列化） |
| `frame` | string | `frame` 响应：旧字段，`WidgetFrame` 再序列化成字符串；`frameData` 为空/缺失时宿主回退解析它 |
| `result` | string | `invoke` 响应：`WidgetResult` 的 JSON 字符串 `{"handled":true,"message":""}` |
| `config` | string | `config` 响应：实例配置 JSON 字符串 |
| `effects` | array | 舞台级效果 `[{type, ref}]`；宿主处理的 type：`pickFolder`、`shell.open`（`ref` 为路径/URL），其余记日志 `widget-effect-unhandled` |
| `logs` | string[] | 日志行，宿主写入 `host.log` |
| `attachments` | array | `[{key, bytes}]`，`bytes` 为 Base64；宿主按 `key` 存入实例级 `WidgetBlobStore`，帧内 `coverPath: "mem:<key>"` 即可引用（仅 `frame` 响应） |

响应缺省字段可省略；`ProviderRunner` 每次都会带 `ok`、`effects`、`logs`（可能为空数组）。

## 5. 七个 op

| op | 请求字段 | 响应字段 | 语义与宿主行为 |
| ---- | ---- | ---- | ---- |
| `init` | `manifest` + `instance` + `meta` | `ok` / `error` | 只发一次；provider 在此读取清单与实例、初始化状态。`ok:false` → 宿主销毁进程并抛错 |
| `frame` | `context` | `frameData`（或 `frame`）、`attachments`、`effects`、`logs` | 宿主刷新周期内反复调用，取当前画面。`ok:false` → 宿主记 `provider-frame-error` 并返回空 `WidgetFrame`（不崩）；超时 15 s 记 `provider-roundtrip-fail` |
| `invoke` | `command`（+ `commandArgs`） | `result`（`WidgetResult` JSON）、`effects`、`logs` | 用户交互（点击/区按钮/对话框动作/原位编辑）。`ok:false` 或 `result` 无法解析 → 宿主视为 `{"handled":false}` |
| `tick` | 无 | `ok`、`effects`、`logs` | 定时节拍。**现状：协议与 `ProviderRunner` 支持，但宿主当前没有调用点（`WidgetProviderAdapter.OnTick` 无调用方）**；provider 仍应实现并回 `ok:true`，勿依赖它做刷新 |
| `config` | 无 | `config` | 读取实例配置字符串。**现状：宿主当前未调用**（同上，以 `frame.context.configJson` / 自行读 `ConfigPaths` 为准） |
| `updateConfig` | `config` | `ok` | 写入配置；`ok` 即宿主返回值。**现状：宿主当前未调用** |
| `shutdown` | 无 | 先回 `ok` 再退出 | 宿主等待 400 ms 回包 + 400 ms 退出；实现上须**先写响应再释放资源**（见 `ProviderRunner` 的异步 Dispose 处理），否则被强杀 |

> 结论速记：当前宿主真正驱动的只有 `init` / `frame` / `invoke` / `shutdown`。需要周期刷新就把逻辑放在 `frame`（宿主按 `manifest.intervalMs` 周期取帧）；不要等待 `tick`。

## 6. 帧对象（`frameData`）常用字段

完整字段以 `Core/Widgets/WidgetModels.cs` 为准（`WidgetFrame`、`WidgetFrameItem`、`WidgetFrameElement`、`WidgetAnimDef`）。常用子集：

`WidgetFrame`：

| 字段 | 说明 |
| ---- | ---- |
| `title` / `icon` / `status` | 标题栏文本、图标别名、状态摘要 |
| `items[]` | 条目列表（核心） |
| `slots[]` | 外框槽位 `{slot, icon, commandId, tooltip}`（当前仅 `topLeft`） |
| `topButtons[]` | 上外延区按钮组，同槽位结构 |
| `titleCommandId` / `showSettingsButton` / `settingsButtonIcon` / `settingsButtonCommandId` / `settingsButtonInteractive` | 标题与设置按钮行为 |
| `extensionButtons[]` | 侧/底扩展按钮 `{slot,row,anchorY,icon,commandId,tooltip,tone}` |
| `emptyText` / `iconBadges` / `scrollbars[]` / `scrollMode` / `contentHeight` / `fontScale` / `sequence` | 空态、角标、滚动与序号（序号变化触发重绘） |

`WidgetFrameItem`：`text`、`subText`、`valueSuffix`、`icon`、`value`（0..1；`-1` 不显示进度）、`clickable`、`commandId`、`tooltip`、`target`、`action`、`layout`、`spanCols`、`spanRows`、`gridCol`/`gridRow`（`-1` 自动放置）、`coverPath`、`cellAnchor`、`anim{type,speed,running}`、`elements[]`。

`WidgetFrameElement`（条目内元素或浮层）：`text`、`subText`、`icon`、`value`、`col/row/spanCols/spanRows`（相对条目合并矩形的格偏移）、`commandId`、`units`（`px` 或 `cell`）、`x/y/w/h`、`iconOnly`、`cellAnchor`、`contentWidthRatio`、`fontScale`、`listRowHeight`、`textOverflow`、`textStyles[]`、`block`、`level`、`control`（`toggle`/`button`/`status`/`radio`/`input`/`date`/`label`/`dropdown`）。

- 动画 `anim.type`：`rotate` / `pulse` / `marquee`，`speed` 每拍推进量（rotate 为度），`running:false` 冻结相位；相位由宿主 `AnimClock`（约 33 ms/拍）推进，**不是** provider 自己重绘。
- 元素级交互：只有带 `commandId` 的元素参与命中与悬停高光。

## 7. 最小 Python provider（示意，约 40 行）

插件包内文件名必须是 `provider.exe`（可用任意语言/打包器产出）；以下为与协议直接兼容的伪代码骨架：

```python
import json, struct, sys

name = sys.argv[sys.argv.index("--pipe") + 1]
def read_exact(f, n):
    buf = b""
    while len(buf) < n:
        chunk = f.read(n - len(buf))
        if not chunk:
            return None
        buf += chunk
    return buf

def read_frame(f):
    head = read_exact(f, 4)
    if head is None:
        return None
    (size,) = struct.unpack("<i", head)
    return json.loads(read_exact(f, size).decode("utf-8"))

def write_frame(f, obj):
    body = json.dumps(obj, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    f.write(struct.pack("<i", len(body)) + body)

with open("\\\\.\\pipe\\" + name, "r+b", buffering=0) as pipe:
    while True:
        req = read_frame(pipe)
        if req is None:
            break
        op, resp = req.get("op"), {"ok": True}
        if op == "init":
            pass
        elif op == "frame":
            resp["frameData"] = {"title": "时钟", "items": [
                {"text": "12:00", "spanCols": 3, "cellAnchor": "center"}]}
        elif op == "invoke":
            resp["result"] = json.dumps({"handled": True, "message": ""})
        elif op == "shutdown":
            write_frame(pipe, resp)
            break
        elif op in ("tick", "config", "updateConfig"):
            pass
        else:
            resp = {"ok": False, "error": "unknown op " + str(op)}
        write_frame(pipe, resp)
```

要点：`frame` 应立刻返回缓存帧，耗时工作放后台线程；不要阻塞 15 s 以上；`init` 之前收到 `frame`/`invoke` 会得到 `ok:false`（`provider not initialized`）。

## 8. manifest 声明与打包

```json
"provider": { "kind": "native", "file": "provider.exe" }
```

- `file` 必须是包内相对路径（`DP603` 校验）；`native` 组件解包到 `widget/providers/<id>/`，每实例一进程。
- 声明式能表达就不要写 provider；写 provider 优先 `native`（第三方自带 exe）；`module` 仅官方内置模块使用，新增要在 `src/DesktopPallet.ProviderHost/ModuleRegistry.cs` 注册一行（id = manifest `id`），`minRuntimeVersion` 只对 `module` 有意义。
- 官方插件源码模板：`src/DesktopPallet.Providers.SampleNative/Program.cs`（C# 侧 `ProviderRunner.Run(args, factory)` 已托管管道循环，业务只需实现 `IWidgetProvider`）。

## 9. 排障速查

| 现象 | 原因 / 处置 |
| ---- | ---- |
| `init` 超时或 connect 失败 | 未解析 `--pipe`；10 s 内未打开管道；用了 stdout 而非命名管道；JSON 非 camelCase 字段名且大小写不匹配 |
| 所有调用 15 s 超时 | `frame` 内做了同步网络/磁盘重活；`provider-roundtrip-fail: op=frame 15000ms` 见 `host.log` |
| 帧空白 / `provider-frame-error` | 响应既无 `frameData` 也无 `frame`；`ok:false` 看 `error`；JSON 序列化异常（如 NaN/Infinity） |
| 点击无反应 | `invoke` 的 `result` 必须是 `{"handled":bool,"message":""}` 的 **JSON 字符串**；命令 id 与 manifest 声明一致 |
| 封面/图片不显示 | `attachments` 的 `key` 与条目 `coverPath`（`mem:<key>`）不一致，或 `bytes` 不是 Base64 |
| 残留进程 | 自实现循环时需自己实现 `--host-pid` 看门狗；用 `ProviderRunner` 自动具备 |
| 日志 | `stderr` 文本进宿主日志；响应 `logs[]` 进 `host.log` |

## 10. 改动本契约时

1. 只增不改：新字段给默认值，旧 provider/旧宿主仍能互通。
2. 同步四处：`ProviderProtocol.cs`（DTO）→ `ExternalProvider.cs`（请求/响应装配）→ `ProviderRunner.cs`（服务端分发）→ 本页。
3. 宿主与 provider 须同版本分发（共享底座与宿主同目录，V0.6.0 起）。
4. 涉及 `docs/ai/change-map.md` 的「改 provider 管道 / 拉起协议」行。

# 配置与运行

## 配置目录

所有配置位于**程序所在目录**（或 `DESKTOPPALLET_HOME` 指定的目录）的 `config` 文件夹内，首次启动自动生成；整个目录拷走即可迁移：

```text
<exeDir>\
  DesktopPallet.exe
  host.log                                 （仅排查时）运行与审计日志
  config\
    config.json                            托盘实例、几何、主题、开机启动
    media-covers\                          历史媒体封面缓存（新版封面只驻留内存不落盘；开机托盘启动时一次性清空旧文件）
    widgets\<widgetId>\<instanceId>.json   组件实例私有存储（dp.store）
  widgets\
    *.zip                                  组件包（仅 manifest.json）
```

- `host.log` 默认不产生（发布版无诊断残留）：需要排查时设环境变量 `DESKTOPPALLET_LOG=1` 后启动，日志写入程序目录 `host.log`。
- 旧版 `<exeDir>\config.json`、`<exeDir>\widgets\config\...` 与 `%LOCALAPPDATA%\DesktopPallet\config.json` 首次启动会自动迁移并改名留底。
- 程序目录不可写时弹窗报错并退出；`config\config.json` 修改后自动热更新。

`config.json` 示例：

```jsonc
{
  "schemaVersion": 2,
  "startWithWindows": true,
  "themeMode": "system",         // system | dark | light
  "iconPackId": "dp.fluent-ui-icons",        // 当前图标包（theme/icons/*.zip 的 manifest.id）
  "backgroundPackId": "dp.pure-color",       // 当前背景包（theme/backgrounds/*.zip 的 manifest.id）
  "widgets": [
    {
      "id": "…",                 // 32 位十六进制
      "kind": "folder-tray",     // folder-tray | system-resource | folder（旧内置）
      "widgetId": "dp.folder-tray",
      "folderPath": "D:\\SomeFolder",
      "displayName": "SomeFolder",
      "columns": 3, "rows": 4,
      "x": 515, "y": 691,
      "visible": true
    }
  ]
}
```

## 组件包部署

将官方插件包 `folder-tray.zip`、`media-control.zip`、`system-resource.zip` 放入 exe 同目录的 `widgets\` 即可启用；也可放入含 `manifest.json` 的开发目录。自 V0.3.0 起不做签名/信任校验，`widgets/` 目录即授权。组件规范见 [官方插件规范 v2.1](plugin-spec-v1.md)。

## 命令行

| 参数 | 说明 |
| ---- | ---- |
| （无参数） / `--resident` | 常驻宿主（托盘图标 + 所有托盘窗口） |
| `--change-path <id>`（或 `--create-tray`） | 打开“更改路径”/“创建托盘”对话框 |
| `--lint <manifest.json \| 插件目录 \| .zip>` | 按官方插件规范 v2.1 校验组件包（含 `dialogs[]` 格越界） |
| `--pack --dir <dir> --out <x.zip> […]` | 打包组件为 `.zip`（读取 `--dir/manifest.json` 并先 lint） |
| `--list-widgets` / `--purge-widget <id>` | 列出已加载组件 / 清理组件实例配置 |
| `--desktop-toggle` | 切换显示桌面（开发验证 Win+D 常驻） |

## 显示桌面常驻（Win+D）

托盘窗口在创建时以 `WS_CHILD` 子窗口嵌入承载桌面图标的 `Progman`/`WorkerW`（`host.log` 记录 `embed: mode=workerw-desktop; …`），显示桌面后仍随桌面层可见。

跨进程 `SetParent` 受 Windows 完整性级别限制：若程序所在目录带有 **Low 强制标签**（如沙箱工作区），进程以 Low IL 运行会得到 `ERROR_ACCESS_DENIED (5)`，此时自动回退置底工具窗口（`embed: mode=bottom-most; …`），Win+D 后托盘会被隐藏。将程序放在常规目录（桌面、`C:\Program Files\…`、用户目录）以普通 Medium IL 运行即可正常嵌入。

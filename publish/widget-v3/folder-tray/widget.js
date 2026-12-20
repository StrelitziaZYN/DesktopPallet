// DesktopPallet dp.folder-tray 组件（ABI 3，capabilities=7999）
// Core 提供通用外壳与受控能力：File（dp.fs.list 只读快照 + 目录监听）、Shell（dp.shell.open/openFolder/pickFolder）、
// FileOps（拖出/拖入真实移动文件，由 Core 在用户手势中执行）。
// Widget 只负责：把作用域条目映射成帧、设置页与命令；图标/缩略图/双击/右键菜单/拖放/滚动均由 Core 统一处理。
(function () {
  var displayName = "";
  var inSettings = false;

  function fsEntries() {
    if (typeof dp === "undefined" || !dp.fs) return [];
    var data = dp.fs.list();
    if (!data || !data.entries) return [];
    return data.entries;
  }

  function normalFrame() {
    var entries = fsEntries();
    var items = [];
    for (var i = 0; i < entries.length; i++) {
      var e = entries[i];
      if (!e || typeof e.ref !== "string") continue;
      // target：作用域一级条目引用（Core 校验后映射为真实路径）；action=open：Core 双击直接打开
      items.push({
        text: e.name,
        target: e.ref,
        action: "open",
        tooltip: e.name
      });
    }
    return {
      title: displayName || "文件夹",
      icon: "folder",
      titleCommandId: "openFolder",
      emptyText: "此文件夹为空",
      items: items,
      slots: []
    };
  }

  function settingsFrame() {
    return {
      title: (displayName || "文件夹") + " · 设置",
      icon: "folder",
      slots: [{ slot: "topLeft", icon: "back", commandId: "back", tooltip: "返回" }],
      items: [
        { text: "更改文件夹…", icon: "folder", commandId: "changeFolder", tooltip: "选择要显示的新文件夹" },
        { text: "刷新", icon: "gear", commandId: "refresh", tooltip: "重新读取文件夹内容" }
      ]
    };
  }

  return {
    init: function (env) {
      displayName = (env && env.config && env.config.displayName) || "";
    },

    onTick: function () {
      return inSettings ? settingsFrame() : normalFrame();
    },

    onCommand: function (id) {
      if (!id) return null;
      if (id === "settings") {
        inSettings = true;
        return settingsFrame();
      }
      if (id === "back" || id === "refresh") {
        inSettings = false;
        return normalFrame();
      }
      if (id === "openFolder") {
        if (dp.shell) dp.shell.openFolder();
        return inSettings ? settingsFrame() : normalFrame();
      }
      if (id === "changeFolder") {
        // Core 弹文件夹选择/更改路径对话框并更新实例配置后重建托盘
        if (dp.shell) dp.shell.pickFolder();
        return settingsFrame();
      }
      return inSettings ? settingsFrame() : normalFrame();
    }
  };
})();

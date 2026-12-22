// DesktopPallet dp.folder-tray 组件（ABI 4，capabilities=7999）
// Core 提供通用外壳与受控能力：File（dp.fs.list 只读快照 + 目录监听）、Shell（dp.shell.open/openFolder/pickFolder）、
// FileOps（拖出/拖入真实移动文件，由 Core 在用户手势中执行）、LocalStorage（dp.store 实例键值存储）。
// Widget 只负责：把作用域条目填入功能区标准单元格（声明占格数与锚点）、设置页与命令；
// 单元格划分/落位/裁剪、图标/缩略图/双击/右键菜单/拖放/滚动/标题等均由 Core 统一处理。
(function () {
  var STORE_SHOW_HIDDEN = "showHidden";
  var displayName = "";
  var folderPath = "";
  var inSettings = false;
  var showHidden = false;

  function storeGet(key, fallback) {
    try {
      if (typeof dp !== "undefined" && dp.store) {
        var v = dp.store.get(key);
        return v === undefined ? fallback : v;
      }
    } catch (e) {}
    return fallback;
  }

  function storeSet(key, value) {
    try {
      if (typeof dp !== "undefined" && dp.store) dp.store.set(key, value);
    } catch (e) {}
  }

  function loadShowHidden() {
    var v = storeGet(STORE_SHOW_HIDDEN, false);
    showHidden = v === true || v === "true";
  }

  function setShowHidden(on) {
    showHidden = !!on;
    storeSet(STORE_SHOW_HIDDEN, showHidden);
  }

  function fsEntries() {
    if (typeof dp === "undefined" || !dp.fs) return [];
    var data = dp.fs.list();
    if (!data || !data.entries) return [];
    return data.entries;
  }

  // 每个元素都显式声明在功能区标准单元格网格中的占格（1×1）与内容在格内的锚点（topCenter）。
  // 单元格尺寸与桌面图标网格一致，由 Core 按桌面网格度量统一计算与裁剪。
  function applyLayout(item) {
    item.spanCols = 1;
    item.spanRows = 1;
    item.cellAnchor = "topCenter";
    return item;
  }

  function normalFrame() {
    var entries = fsEntries();
    var items = [];
    var hiddenSkipped = 0;
    for (var i = 0; i < entries.length; i++) {
      var e = entries[i];
      if (!e || typeof e.ref !== "string") continue;
      if (!showHidden && e.hidden === true) {
        hiddenSkipped++;
        continue;
      }
      // target：作用域一级条目引用（Core 校验后映射为真实路径）；action=open：Core 双击直接打开
      items.push(applyLayout({
        text: e.name,
        target: e.ref,
        action: "open",
        tooltip: e.name
      }));
    }
    var emptyText = "此文件夹为空";
    if (items.length === 0 && hiddenSkipped > 0) emptyText = "此文件夹仅包含隐藏项目";
    return {
      title: displayName || "文件夹",
      icon: "folder",
      titleCommandId: "openFolder",
      emptyText: emptyText,
      items: items,
      slots: []
    };
  }

  function settingsFrame() {
    return {
      title: (displayName || "文件夹") + " · 设置",
      icon: "settings",
      slots: [{ slot: "topLeft", icon: "back", commandId: "back", tooltip: "返回" }],
      items: [
        applyLayout({
          text: "更改文件夹路径…",
          subText: folderPath || displayName || "未设置",
          icon: "folder",
          commandId: "changeFolder",
          tooltip: "选择要显示的新文件夹路径（立即生效）"
        }),
        applyLayout({
          text: "显示隐藏文件",
          subText: showHidden ? "开" : "关",
          icon: "settings",
          commandId: "toggleHidden",
          tooltip: "切换是否显示具有隐藏属性的文件和文件夹（立即生效并持久保存）"
        })
      ]
    };
  }

  function currentFrame() {
    return inSettings ? settingsFrame() : normalFrame();
  }

  return {
    init: function (env) {
      var cfg = (env && env.config) || {};
      displayName = cfg.displayName || "";
      folderPath = cfg.folderPath || "";
      loadShowHidden();
    },

    onTick: function () {
      return currentFrame();
    },

    onCommand: function (id) {
      if (!id) return null;
      if (id === "settings") {
        inSettings = true;
        return settingsFrame();
      }
      if (id === "back") {
        inSettings = false;
        return normalFrame();
      }
      if (id === "refresh") {
        return currentFrame();
      }
      if (id === "toggleHidden") {
        setShowHidden(!showHidden);
        return settingsFrame();
      }
      if (id === "openFolder") {
        if (dp.shell) dp.shell.openFolder();
        return currentFrame();
      }
      if (id === "changeFolder") {
        // Core 弹文件夹选择/更改路径对话框并更新实例配置后重载实例（立即生效）
        if (dp.shell) dp.shell.pickFolder();
        return settingsFrame();
      }
      return currentFrame();
    }
  };
})();

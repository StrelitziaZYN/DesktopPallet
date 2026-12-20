// DesktopPallet V2.0 示例组件：系统资源监视器（display-list）
// 约定：IIFE 返回 { init, onTick, onCommand }；dp 为宿主注入的只读能力快照。
// V1.3：顺序与显隐通过 dp.store 持久化到实例配置（config\widgets\sample.system-resource\<实例id>.json），
// 重启后由 init 恢复；新增监控项按默认顺序合并。
(function () {
  // 顺序状态与显示开关在 widget 闭包内维护，变更时写入 dp.store（Core 原子落盘）。
  var order = null;           // 首次拿到快照后初始化（含动态磁盘项）；可从 dp.store 恢复
  var enabled = {};           // id -> false 表示隐藏；未设置视为显示
  var inSettings = false;
  var lastToggle = { key: "", t: 0 }; // 双击检测（设置页内切换显示/隐藏）

  function loadState() {
    if (typeof dp === "undefined" || !dp.store) return;
    var o = dp.store.get("order");
    if (Object.prototype.toString.call(o) === "[object Array]") {
      var arr = [];
      for (var i = 0; i < o.length; i++) {
        if (typeof o[i] === "string" && arr.indexOf(o[i]) < 0) arr.push(o[i]);
      }
      if (arr.length > 0) order = arr;
    }
    var e = dp.store.get("enabled");
    if (e && typeof e === "object" && Object.prototype.toString.call(e) !== "[object Array]") {
      var clean = {};
      for (var k in e) {
        if (Object.prototype.hasOwnProperty.call(e, k) && typeof e[k] === "boolean") clean[k] = e[k];
      }
      enabled = clean;
    }
  }

  function saveState() {
    if (typeof dp === "undefined" || !dp.store) return;
    if (order) dp.store.set("order", order);
    dp.store.set("enabled", enabled);
  }

  function isEnabled(id) {
    return enabled[id] !== false;
  }

  function metrics() {
    var perf = (typeof dp !== "undefined" && dp.perf) ? dp.perf.snapshot() : null;
    var sys = (typeof dp !== "undefined" && dp.sys) ? dp.sys : null;
    var disks = (perf && perf.disks && perf.disks.length) ? perf.disks : [];
    return {
      cpu: perf ? perf.cpuPercent : (sys ? sys.cpuPercent : 0),
      cores: perf ? perf.logicalCores : (sys ? sys.logicalCores : 0),
      memTotal: perf && perf.memory ? perf.memory.totalMb : 0,
      memAvail: perf && perf.memory ? perf.memory.availableMb : 0,
      memUsed: perf && perf.memory ? perf.memory.usedPercent : 0,
      disks: disks,
      netDown: perf && perf.network ? perf.network.recvKbPerSec : 0,
      netUp: perf && perf.network ? perf.network.sentKbPerSec : 0,
      gpu: perf && perf.gpu ? perf.gpu.percent : -1,
      volume: perf && perf.volume ? perf.volume.percent : -1,
      batteryPresent: !!(perf && perf.battery && perf.battery.present),
      battery: perf && perf.battery ? perf.battery.percent : -1,
      acOnline: !!(perf && perf.battery && perf.battery.acOnline),
      uptime: perf ? perf.uptimeSec : (sys ? sys.uptimeSec : 0)
    };
  }

  function fmtUptime(sec) {
    sec = Math.max(0, Math.floor(sec || 0));
    var d = Math.floor(sec / 86400);
    var h = Math.floor((sec % 86400) / 3600);
    var m = Math.floor((sec % 3600) / 60);
    if (d > 0) return d + " 天 " + h + " 小时";
    if (h > 0) return h + " 小时 " + m + " 分";
    return m + " 分";
  }

  // 界面只显示最关键的短文本（避免列宽截断）；完整信息放进 tooltip
  function fmtUptimeShort(sec) {
    sec = Math.max(0, Math.floor(sec || 0));
    var d = Math.floor(sec / 86400);
    var h = Math.floor((sec % 86400) / 3600);
    var m = Math.floor((sec % 3600) / 60);
    if (d > 0) return d + "天" + h + "时";
    if (h > 0) return h + "时" + m + "分";
    return m + "分";
  }

  // 网络速率紧凑显示：KB/s 数值过大时换算为 M，避免列内文字过长
  function fmtRate(kb) {
    kb = Math.max(0, Number(kb) || 0);
    if (kb >= 1024) return (kb / 1024).toFixed(1) + "M";
    if (kb >= 100) return String(Math.round(kb));
    return String(Math.round(kb * 10) / 10);
  }

  // 当前可用监控项（按快照动态生成：GPU 不可用/无电池时自动不出现；磁盘逐盘一项）
  function buildMetas(m) {
    var arr = [];
    arr.push({
      id: "cpu", name: "CPU", icon: "cpu",
      subText: m.cpu + "%", value: m.cpu / 100,
      tooltip: "CPU " + m.cpu + "% · " + m.cores + " 逻辑核心"
    });
    arr.push({
      id: "mem", name: "内存", icon: "mem",
      subText: m.memUsed + "%", value: m.memUsed / 100,
      tooltip: "内存已用 " + m.memUsed + "% · 可用 " + m.memAvail + " / " + m.memTotal + " MB"
    });
    if (m.gpu >= 0) {
      arr.push({
        id: "gpu", name: "GPU", icon: "gpu",
        subText: m.gpu + "%", value: m.gpu / 100,
        tooltip: "GPU 利用率 " + m.gpu + "%"
      });
    }
    for (var i = 0; i < m.disks.length; i++) {
      var d = m.disks[i];
      arr.push({
        id: "disk:" + d.mount, name: "磁盘 " + d.mount, icon: "disk",
        subText: d.usedPercent + "%", value: d.usedPercent / 100,
        tooltip: d.mount + " 已用 " + d.usedPercent + "% · 可用 " + d.freeGb + " GB / 共 " + d.totalGb + " GB" + (d.label ? " · " + d.label : "")
      });
    }
    arr.push({
      id: "net", name: "网络", icon: "net",
      subText: "↓" + fmtRate(m.netDown) + " ↑" + fmtRate(m.netUp), value: -1,
      tooltip: "下载 " + m.netDown + " KB/s · 上传 " + m.netUp + " KB/s"
    });
    if (m.volume >= 0) {
      arr.push({
        id: "volume", name: "音量", icon: "volume",
        subText: m.volume + "%", value: m.volume / 100,
        tooltip: "系统音量 " + m.volume + "%"
      });
    }
    if (m.batteryPresent) {
      arr.push({
        id: "battery", name: "电池", icon: "battery",
        subText: m.battery + "%", value: m.battery / 100,
        tooltip: "电池 " + m.battery + "% · " + (m.acOnline ? "已接通电源" : "使用电池")
      });
    }
    arr.push({
      id: "uptime", name: "运行时间", icon: "time",
      subText: fmtUptimeShort(m.uptime), value: -1,
      tooltip: "系统已运行 " + fmtUptime(m.uptime)
    });
    return arr;
  }

  function defaultOrder(m) {
    var arr = ["cpu", "mem", "gpu"];
    for (var i = 0; i < m.disks.length; i++) arr.push("disk:" + m.disks[i].mount);
    arr.push("net", "volume", "battery", "uptime");
    return arr;
  }

  function ensureOrder(m) {
    var defaults = defaultOrder(m);
    if (!order) {
      order = defaults.slice();
    } else {
      // 保留已保存的相对顺序（丢弃已不存在的项，如已移除的磁盘），新出现的项按默认位置追加
      var saved = order;
      var merged = [];
      for (var i = 0; i < saved.length; i++) {
        if (defaults.indexOf(saved[i]) >= 0 && merged.indexOf(saved[i]) < 0) merged.push(saved[i]);
      }
      for (var j = 0; j < defaults.length; j++) {
        if (merged.indexOf(defaults[j]) < 0) merged.push(defaults[j]);
      }
      order = merged;
    }
    return order;
  }

  function mapOf(metas) {
    var map = {};
    for (var i = 0; i < metas.length; i++) map[metas[i].id] = metas[i];
    return map;
  }

  function normalFrame(status) {
    var m = metrics();
    var ord = ensureOrder(m);
    var map = mapOf(buildMetas(m));
    var items = [];
    for (var i = 0; i < ord.length; i++) {
      var meta = map[ord[i]];
      if (!meta || !isEnabled(ord[i])) continue;
      var item = {
        text: meta.name,
        subText: meta.subText,
        icon: meta.icon,
        value: meta.value,
        commandId: meta.id,
        tooltip: meta.tooltip
      };
      // 所有监控项统一走“图标 - 名称 - 数据”网格；是否显示进度条仅由 value(>=0) 决定
      items.push(item);
    }
    return {
      title: "系统资源",
      status: status || "QuickJS · v3 · 单击查看 · 设置内可排序/开关",
      icon: "perf",
      slots: [],
      items: items
    };
  }

  function settingsFrame() {
    var m = metrics();
    var ord = ensureOrder(m);
    var map = mapOf(buildMetas(m));
    var rows = [];
    for (var i = 0; i < ord.length; i++) {
      var meta = map[ord[i]];
      if (!meta) continue;
      var on = isEnabled(ord[i]);
      rows.push({
        text: meta.name,
        subText: on ? "已显示" : "已隐藏",
        icon: meta.icon,
        commandId: "toggle:" + ord[i],
        tooltip: (on ? "双击隐藏" : "双击显示") + " · 拖动可调整顺序"
      });
    }
    // 返回入口：按 Core 布局规范（dp.layout）声明左上角槽位，点击回传 back 命令
    return {
      title: "系统资源 · 设置",
      status: "双击切换显示/隐藏 · 拖动排序",
      icon: "perf",
      slots: [{ slot: "topLeft", icon: "back", commandId: "back", tooltip: "返回" }],
      items: rows
    };
  }

  return {
    init: function (env) {
      // 读取上次保存的顺序与显隐（重启/开机后恢复）；无存储能力时保持默认值
      loadState();
    },

    onTick: function () {
      return inSettings ? settingsFrame() : normalFrame();
    },

    onCommand: function (id) {
      if (!id) return null;

      // Core 在条目拖放时发来的通用命令：reorder:<from>:<to>
      if (id.indexOf("reorder:") === 0) {
        var parts = id.split(":");
        var from = parseInt(parts[1], 10);
        var to = parseInt(parts[2], 10);
        if (order && !isNaN(from) && !isNaN(to) && from >= 0 && to >= 0 && from < order.length && to < order.length && from !== to) {
          var moved = order.splice(from, 1)[0];
          order.splice(to, 0, moved);
          saveState();
        }
        return inSettings ? settingsFrame() : normalFrame("顺序已更新");
      }

      // 设置入口（标题栏齿轮按钮）
      if (id === "settings") {
        inSettings = true;
        lastToggle.key = "";
        return settingsFrame();
      }
      if (id === "back") {
        inSettings = false;
        return normalFrame();
      }

      // 设置页单项：双击切换显示/隐藏（首次点击只记录时间，第二次同项且在 450ms 内生效）
      if (id.indexOf("toggle:") === 0) {
        var key = id.substring(7);
        var now = Date.now();
        // 第一击在鼠标松开时到达，第二击由 Core 在 WM_LBUTTONDBLCLK 时补发；
        // 两击间隔受系统双击时间（默认 500ms）与按键/松开耗时影响，留足 900ms 判定窗
        if (lastToggle.key === key && now - lastToggle.t <= 900) {
          enabled[key] = enabled[key] === false ? true : false;
          lastToggle.key = "";
          lastToggle.t = 0;
          saveState();
          return settingsFrame();
        }
        lastToggle.key = key;
        lastToggle.t = now;
        return settingsFrame();
      }

      // 指标项单击：退出设置并展示该项详情
      inSettings = false;
      var m = metrics();
      var metas = buildMetas(m);
      var detail = "";
      for (var i = 0; i < metas.length; i++) {
        if (metas[i].id === id) { detail = metas[i].tooltip; break; }
      }
      return normalFrame(detail || "系统资源");
    }
  };
})();

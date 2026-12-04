const isLocalCompanion = document.querySelector('meta[name="wakfu-local-helper"]')?.content === "1" &&
  location.origin === "http://127.0.0.1:18432";

async function fetchLocalCompanion(path) {
  const response = await fetch(`/local-api/${path}`, {
    cache: "no-store",
    headers: { "X-Wakfu-Local": "1" },
    signal: AbortSignal.timeout(5000),
  });
  if (!response.ok) throw new DOMException(`Local log service: HTTP ${response.status}`, "NotReadableError");
  return response;
}

function createLocalLogHandle(name) {
  const endpoint = `logs/${name}`;
  const cursorKey = `wakfu-local-cursor:${name}`;
  return {
    name,
    async getFile() {
      const { size, generation, modified } = await (await fetchLocalCompanion(endpoint)).json();
      async function read(start, end) {
        const query = new URLSearchParams({ generation, start, end });
        return fetchLocalCompanion(`${endpoint}?${query}`);
      }
      return {
        name, size, generation, lastModified: modified,
        slice(start = 0, end = size) {
          return { text: async () => (await read(start, end)).text() };
        },
        async arrayBuffer() {
          return (await read(0, size)).arrayBuffer();
        },
      };
    },
    loadCursor(file) {
      try {
        const cursor = JSON.parse(sessionStorage.getItem(cursorKey));
        if (cursor?.generation === file.generation && Number.isSafeInteger(cursor.offset) &&
            cursor.offset >= 0 && cursor.offset <= file.size) return cursor.offset;
      } catch (error) {
        // A blocked or stale cursor does not prevent a fresh log session.
      }
      return null;
    },
    saveCursor(file, offset) {
      try {
        sessionStorage.setItem(cursorKey, JSON.stringify({ generation: file.generation, offset }));
      } catch (error) {
        // Keep reading in this tab if session storage is unavailable.
      }
    },
  };
}

function startLocalCompanion() {
  if (!isLocalCompanion) return;
  const drop = document.getElementById("drop-zone");
  const steps = document.getElementById("setup-steps");
  const panel = document.getElementById("local-companion-status");
  const button = document.getElementById("local-companion-btn");
  const warning = document.getElementById("local-companion-warning");
  const guidance = panel.querySelector("[data-local-guidance]");
  steps.hidden = true;
  button.hidden = false;
  drop.appendChild(panel);
  panel.hidden = false;

  const statusWindow = document.getElementById("local-companion-window");
  button.addEventListener("click", () => {
    statusWindow.appendChild(panel);
    statusWindow.showModal();
  });
  statusWindow.addEventListener("close", () => drop.appendChild(panel));

  const main = createLocalLogHandle("wakfu.log");
  const chat = createLocalLogHandle("wakfu_chat.log");
  let directory = null;
  let checking = false;
  let lastIssue = "";
  let issueCount = 0;

  function reportIssue(kind, message = "") {
    issueCount = lastIssue === kind ? issueCount + 1 : 1;
    lastIssue = kind;
    // A log pair may be briefly incomplete during discovery or rotation.
    const show = Boolean(kind) && issueCount >= 3;
    warning.textContent = show ? message : "";
    warning.hidden = !show;
    guidance.textContent = warning.textContent;
    guidance.hidden = !show;
  }

  async function check() {
    if (checking) return;
    checking = true;
    const heading = panel.querySelector("[data-local-heading]");
    const logIssue = "找不到或无法读取沃土日志。请使用 Windows 托盘的「选择日志目录」。";
    let serviceReady = false;
    try {
      const { source, frontend, protocol } = await (await fetchLocalCompanion("status")).json();
      if (protocol !== 1) throw new Error("Incompatible local protocol");
      serviceReady = true;
      panel.querySelector("[data-local-directory]").textContent = source.directory || "尚未找到日志目录";
      for (const file of source.files) {
        const label = panel.querySelector(`[data-local-log="${file.name}"]`);
        if (!label) continue;
        const recent = file.ready && Date.now() - file.modified < 15000;
        label.textContent = file.ready ? recent ? "有新写入" : "等待新日志" : source.directory ? "暂不可读" : "等待发现";
        label.style.color = recent ? "var(--btn-active-green)" :
          !file.ready && source.directory ? "var(--btn-active-red)" : "var(--text-color)";
        label.title = file.error || "";
      }
      const updateLabels = {
        checking: "检查中", current: "已是最新", downloading: "下载中",
        updated: "已更新，刷新可用", failed: "更新失败，仍可使用", offline: "镜像暂不可用",
      };
      panel.querySelector("[data-local-update]").textContent =
        `${frontend.version || "随包版本"} · ${updateLabels[frontend.status] || "等待检查"}`;
      if (source.files.every((file) => file.ready)) {
        if (fileHandle !== main || parseIntervalId === null || directory !== source.directory) {
          if (fileHandle === main && directory !== source.directory) returnToLogDrop();
          await startTracking(main, chat);
          directory = source.directory;
        }
        heading.textContent = "本地服务已连接";
        reportIssue("");
      } else {
        heading.textContent = "正在等待沃土日志";
        reportIssue("logs", logIssue);
      }
    } catch (error) {
      heading.textContent = serviceReady ? "无法读取沃土日志" : "本地服务暂不可用";
      if (serviceReady) {
        reportIssue("logs", logIssue);
      } else {
        reportIssue("service", "本地服务已断开。请从 Windows 托盘检查，或重新打开沃土伴侣本体。");
      }
      if (!warning.hidden && fileHandle === main && parseIntervalId !== null) {
        clearInterval(parseIntervalId);
        parseIntervalId = null;
      }
      console.warn("Local companion connection failed:", error);
    } finally {
      checking = false;
    }
  }
  void check();
  setInterval(check, 2000);
}

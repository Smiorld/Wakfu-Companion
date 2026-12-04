const localCompanionOrigin = "http://127.0.0.1:18432";
const localCompanionSite = {
  "https://smiorld.github.io": "github",
  "https://t2chips.flashhub.net": "oracle",
}[location.origin];
const localCompanionSameOrigin = document.querySelector('meta[name="wakfu-local-helper"]')?.content === "1" &&
  location.origin === localCompanionOrigin;
const localCompanionSession = (() => {
  if (!localCompanionSite) return null;
  const key = "wakfu-helper-session";
  const fragment = /^#wakfu-helper=([0-9A-F]{64})$/.exec(location.hash);
  if (fragment) {
    history.replaceState(history.state, "", location.pathname + location.search);
    try { sessionStorage.setItem(key, fragment[1]); } catch { /* Continue without reload persistence. */ }
    return fragment[1];
  }
  try { return sessionStorage.getItem(key); } catch { return null; }
})();
const isLocalCompanion = localCompanionSameOrigin || Boolean(localCompanionSession);

async function fetchLocalCompanion(path) {
  const response = await fetch(`${localCompanionOrigin}/local-api/${path}`, {
    cache: "no-store",
    credentials: "omit",
    headers: localCompanionSameOrigin ? { "X-Wakfu-Local": "1" } : { "X-Wakfu-Session": localCompanionSession },
    ...(!localCompanionSameOrigin && { targetAddressSpace: "loopback" }),
    signal: AbortSignal.timeout(5000),
  });
  if (!response.ok) throw new DOMException(`Local log service: HTTP ${response.status}`, "NotReadableError");
  return response;
}

async function detectLocalCompanion() {
  try {
    const response = await fetch(`${localCompanionOrigin}/local-api/availability`, {
      cache: "no-store",
      credentials: "omit",
      headers: { "X-Wakfu-Probe": "1" },
      targetAddressSpace: "loopback",
      signal: AbortSignal.timeout(3500),
    });
    if (response.ok && (await response.json()).protocol === 1) return true;
  } catch {
    // An absent Helper and blocked browser permission are indistinguishable here.
  }
  return false;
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
  const connect = document.getElementById("local-companion-connect");
  const onboarding = document.getElementById("helper-first-run");
  const release = document.getElementById("helper-release-link");
  const probeRetry = document.getElementById("helper-probe-retry");
  const notice = document.getElementById("helper-first-run-status");
  const manual = document.getElementById("helper-manual-toggle");
  const steps = document.getElementById("setup-steps");
  const serverTitle = document.getElementById("setup-step-server-title");
  let detecting = false;
  let connected = false;

  async function showDetection() {
    if (detecting) return;
    detecting = true;
    onboarding.hidden = false;
    notice.textContent = "正在检测本机 Helper…";
    release.hidden = connect.hidden = probeRetry.hidden = true;
    const detected = await detectLocalCompanion();
    detecting = false;
    if (connected) return;
    notice.textContent = detected
      ? "已检测到 Helper，连接后会自动读取沃土日志。"
      : "未检测到 Helper。请下载并启动；已启动时，请允许此网站访问本机后重新检测。";
    connect.hidden = !detected;
    release.hidden = detected;
    probeRetry.hidden = detected;
  }

  if (localCompanionSite) {
    connect.href = `${localCompanionOrigin}/launch/${localCompanionSite}`;
    steps.classList.add("helper-first");
    serverTitle.textContent = "选择服务器：";
    probeRetry.addEventListener("click", () => void showDetection());
    manual.hidden = isLocalCompanion;
    manual.addEventListener("click", () => {
      const show = steps.classList.toggle("show-manual");
      serverTitle.textContent = show ? "2. 选择服务器：" : "选择服务器：";
      manual.textContent = show ? "收起手动导入" : "手动导入日志";
      manual.setAttribute("aria-expanded", String(show));
    });
  }
  if (!isLocalCompanion) {
    if (localCompanionSite) void showDetection();
    return;
  }
  const drop = document.getElementById("drop-zone");
  const panel = document.getElementById("local-companion-status");
  const button = document.getElementById("local-companion-btn");
  const warning = document.getElementById("local-companion-warning");
  const guidance = panel.querySelector("[data-local-guidance]");
  const retry = panel.querySelector("[data-local-retry]");
  steps.hidden = !localCompanionSite;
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
  retry.addEventListener("click", () => void check());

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
      const { source, protocol } = await (await fetchLocalCompanion("status")).json();
      if (protocol !== 1) throw new Error("Incompatible local protocol");
      serviceReady = true;
      connected = true;
      retry.hidden = true;
      if (localCompanionSite) onboarding.hidden = true;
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
        connected = false;
        retry.hidden = false;
        if (localCompanionSite && onboarding.hidden) void showDetection();
        reportIssue("service", localCompanionSite
          ? "连不上 Helper。请确认 Helper 已启动，并在浏览器允许此网站访问本机。如果 Helper 重启过，请重新连接。"
          : "本地服务已断开。请从 Windows 托盘重新打开沃土伴侣。");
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

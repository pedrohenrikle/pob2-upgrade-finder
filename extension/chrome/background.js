(() => {
  "use strict";

  const ext = globalThis.browser ?? globalThis.chrome;
  const hasBrowserPromiseApi = typeof globalThis.browser !== "undefined";
  const DEFAULT_PORT = 5080;
  const TRADE_API_PREFIX = "https://www.pathofexile.com/api/trade2/";
  const POE_ORIGIN = "https://www.pathofexile.com";
  const EXT_VERSION = "1.0.1";
  const ALARM_NAME = "pob2-companion-keepalive";

  let ws = null;
  let connectSeq = 0;
  let reconnectTimer = null;
  let backoffMs = 3000;
  let currentPort = DEFAULT_PORT;
  let connected = false;
  let loggedIn = false;
  let hasHostPermission = true;
  let requestsHandled = 0;
  let lastError = "";
  let browserName = detectBrowser();

  function detectBrowser() {
    const ua = (navigator.userAgent || "").toLowerCase();
    if (ua.includes("firefox")) return "firefox";
    if (ua.includes("edg/")) return "edge";
    if (ua.includes("opr/") || ua.includes("opera")) return "opera";
    if (globalThis.navigator?.brave) return "brave";
    return "chrome";
  }

  function storageGet(keys) {
    if (hasBrowserPromiseApi) {
      return ext.storage.local.get(keys).then((d) => d || {}).catch(() => ({}));
    }
    return new Promise((resolve) => {
      try {
        ext.storage.local.get(keys, (data) => resolve(data || {}));
      } catch {
        resolve({});
      }
    });
  }

  function storageSet(obj) {
    if (hasBrowserPromiseApi) {
      return ext.storage.local.set(obj).catch(() => {});
    }
    return new Promise((resolve) => {
      try {
        ext.storage.local.set(obj, () => resolve());
      } catch {
        resolve();
      }
    });
  }

  function checkPermission() {
    if (!ext.permissions?.contains) return Promise.resolve(true);
    const req = { origins: [`${POE_ORIGIN}/*`] };
    if (hasBrowserPromiseApi) {
      return ext.permissions.contains(req).then((ok) => Boolean(ok)).catch(() => true);
    }
    return new Promise((resolve) => {
      try {
        ext.permissions.contains(req, (ok) => resolve(Boolean(ok)));
      } catch {
        resolve(true);
      }
    });
  }

  // Only checks whether the session cookie exists — never reads or transmits its value.
  function checkLoggedIn() {
    if (!ext.cookies?.get) return Promise.resolve(false);
    const req = { url: POE_ORIGIN, name: "POESESSID" };
    if (hasBrowserPromiseApi) {
      return ext.cookies.get(req).then((cookie) => Boolean(cookie && cookie.value)).catch(() => false);
    }
    return new Promise((resolve) => {
      try {
        ext.cookies.get(req, (cookie) => resolve(Boolean(cookie && cookie.value)));
      } catch {
        resolve(false);
      }
    });
  }

  function updateBadge() {
    try {
      const api = ext.action ?? ext.browserAction;
      if (!api?.setBadgeText) return;
      if (connected && loggedIn) {
        api.setBadgeText({ text: "ON" });
        api.setBadgeBackgroundColor?.({ color: "#2d8a5e" });
      } else if (connected) {
        api.setBadgeText({ text: "LOG" });
        api.setBadgeBackgroundColor?.({ color: "#b57d24" });
      } else {
        api.setBadgeText({ text: "" });
      }
    } catch {
      // Ignore badge update errors on older browsers.
    }
  }

  function sendWs(payload) {
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(JSON.stringify(payload));
    }
  }

  function scheduleReconnect() {
    if (reconnectTimer) clearTimeout(reconnectTimer);
    reconnectTimer = setTimeout(() => {
      reconnectTimer = null;
      connect();
    }, backoffMs);
    backoffMs = Math.min(15000, Math.round(backoffMs * 1.5));
  }

  async function refreshAuthAndNotify() {
    hasHostPermission = await checkPermission();
    loggedIn = hasHostPermission ? await checkLoggedIn() : false;
    updateBadge();
    if (connected) {
      sendWs({ type: "auth_status", loggedIn });
    }
  }

  async function handleTradeRequest(msg) {
    const id = msg.id || "";
    const url = typeof msg.url === "string" ? msg.url : "";
    if (!id || !url.startsWith(TRADE_API_PREFIX)) {
      sendWs({ type: "trade_response", id, status: 403, headers: {}, body: "", error: "URL não permitida." });
      return;
    }

    const method = (msg.method || "GET").toUpperCase();
    const fetchOpts = {
      method,
      credentials: "include",
      headers: { "Accept": "application/json" }
    };
    if (msg.body && method !== "GET" && method !== "HEAD") {
      fetchOpts.headers["Content-Type"] = "application/json";
      fetchOpts.body = msg.body;
    }

    try {
      const resp = await fetch(url, fetchOpts);
      const body = await resp.text();
      const headers = {};
      resp.headers.forEach((value, key) => {
        const k = key.toLowerCase();
        if (k.startsWith("x-rate-limit-") || k === "retry-after" || k === "content-type") {
          headers[k] = value;
        }
      });
      if (resp.status === 401 || resp.status === 403) {
        loggedIn = false;
        updateBadge();
      }
      requestsHandled += 1;
      sendWs({ type: "trade_response", id, status: resp.status, headers, body });
    } catch (err) {
      sendWs({ type: "trade_response", id, status: 0, headers: {}, body: "", error: String(err?.message || err) });
    }
  }

  async function connect(force = false) {
    if (!force && ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) {
      return;
    }

    const seq = ++connectSeq;
    if (ws) {
      const prev = ws;
      ws = null;
      connected = false;
      try { prev.close(); } catch {}
    }

    if (reconnectTimer) {
      clearTimeout(reconnectTimer);
      reconnectTimer = null;
    }

    const stored = await storageGet(["port"]);
    currentPort = Math.max(1, Math.min(65535, Number(stored.port) || DEFAULT_PORT));
    hasHostPermission = await checkPermission();
    loggedIn = hasHostPermission ? await checkLoggedIn() : false;

    if (seq !== connectSeq) return;

    const wsUrl = `ws://127.0.0.1:${currentPort}/ws/companion`;
    try {
      const sock = new WebSocket(wsUrl);
      ws = sock;

      sock.onopen = async () => {
        if (ws !== sock) return;
        connected = true;
        lastError = "";
        backoffMs = 3000;
        hasHostPermission = await checkPermission();
        loggedIn = hasHostPermission ? await checkLoggedIn() : false;
        updateBadge();
        sendWs({
          type: "hello",
          browser: browserName,
          version: EXT_VERSION,
          loggedIn
        });
      };

      sock.onmessage = async (event) => {
        if (ws !== sock) return;
        let msg = null;
        try { msg = JSON.parse(event.data); } catch { return; }
        if (!msg || !msg.type) return;

        if (msg.type === "ping") {
          hasHostPermission = await checkPermission();
          loggedIn = hasHostPermission ? await checkLoggedIn() : false;
          updateBadge();
          sendWs({ type: "pong", loggedIn });
        } else if (msg.type === "trade_request") {
          handleTradeRequest(msg);
        }
      };

      sock.onclose = () => {
        if (ws !== sock) return;
        ws = null;
        connected = false;
        updateBadge();
        scheduleReconnect();
      };

      sock.onerror = () => {
        if (ws !== sock) return;
        const portAtError = currentPort;
        lastError = `App local não encontrado na porta ${portAtError}.`;
        fetch(`http://127.0.0.1:${portAtError}/api/status`, { cache: "no-store" })
          .then((resp) => {
            if (ws !== sock || connected) return;
            if (resp.ok) {
              lastError = `App online na porta ${portAtError}, mas WebSocket bloqueado.`;
            }
          })
          .catch(() => {});
      };
    } catch (err) {
      if (seq !== connectSeq) return;
      connected = false;
      lastError = String(err?.message || err);
      updateBadge();
      scheduleReconnect();
    }
  }

  function ensureKeepaliveAlarm() {
    try {
      ext.alarms?.create(ALARM_NAME, { periodInMinutes: 1 });
    } catch {}
  }

  ext.alarms?.onAlarm?.addListener((alarm) => {
    if (alarm?.name === ALARM_NAME) {
      if (!connected) connect();
      else refreshAuthAndNotify();
    }
  });

  ext.cookies?.onChanged?.addListener((info) => {
    const c = info?.cookie;
    if (!c) return;
    if (c.name === "POESESSID" && (c.domain || "").includes("pathofexile.com")) {
      refreshAuthAndNotify();
    }
  });

  ext.runtime?.onInstalled?.addListener(() => {
    ensureKeepaliveAlarm();
    connect(true);
  });

  ext.runtime?.onStartup?.addListener(() => {
    ensureKeepaliveAlarm();
    connect(true);
  });

  ext.runtime?.onMessage?.addListener((msg, _sender, sendResponse) => {
    if (!msg || !msg.type) return false;
    if (msg.type === "get_state") {
      Promise.all([checkPermission(), checkLoggedIn()]).then(([perm, li]) => {
        const prevLoggedIn = loggedIn;
        connected = Boolean(ws && ws.readyState === WebSocket.OPEN);
        hasHostPermission = perm;
        loggedIn = perm && li;
        if (connected && loggedIn !== prevLoggedIn) {
          sendWs({ type: "auth_status", loggedIn });
        }
        if (!connected && (!ws || ws.readyState !== WebSocket.CONNECTING)) {
          connect();
        }
        updateBadge();
        sendResponse({
          connected,
          loggedIn,
          hasHostPermission,
          port: currentPort,
          requestsHandled,
          browser: browserName,
          version: EXT_VERSION,
          lastError
        });
      });
      return true;
    }
    if (msg.type === "reconnect") {
      backoffMs = 3000;
      connect(true).then(() => sendResponse({ ok: true }));
      return true;
    }
    if (msg.type === "set_port") {
      const p = Math.max(1, Math.min(65535, Number(msg.port) || DEFAULT_PORT));
      currentPort = p;
      backoffMs = 3000;
      storageSet({ port: p }).then(() => {
        connect(true);
        sendResponse({ ok: true, port: p });
      });
      return true;
    }
    if (msg.type === "refresh_auth") {
      refreshAuthAndNotify().then(() => sendResponse({ ok: true, loggedIn, hasHostPermission }));
      return true;
    }
    return false;
  });

  ensureKeepaliveAlarm();
  connect();
})();

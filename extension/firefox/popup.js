(() => {
  "use strict";

  const ext = globalThis.browser ?? globalThis.chrome;
  const hasBrowserPromiseApi = typeof globalThis.browser !== "undefined";
  const $ = (id) => document.getElementById(id);

  function sendMsg(msg) {
    if (hasBrowserPromiseApi) {
      return ext.runtime.sendMessage(msg).then((d) => d || {}).catch(() => ({}));
    }
    return new Promise((resolve) => {
      try {
        ext.runtime.sendMessage(msg, (data) => resolve(data || {}));
      } catch {
        resolve({});
      }
    });
  }

  function setBadge(el, cls, text) {
    el.className = `badge ${cls}`;
    el.textContent = "";
    const dot = document.createElement("span");
    dot.className = "dot";
    el.append(dot, document.createTextNode(text));
  }

  let detectedPort = 5080;

  async function render() {
    const st = await sendMsg({ type: "get_state" });
    $("subInfo").textContent = `v${st.version || "1.0.2"} · ${st.browser || "browser"}`;
    $("reqCount").textContent = String(st.requestsHandled || 0);
    if (st.port) detectedPort = Number(st.port) || 5080;

    if (st.connected) {
      setBadge($("appStatus"), "ok", "Conectado");
    } else if (st.searching) {
      setBadge($("appStatus"), "warn", "Procurando…");
    } else {
      setBadge($("appStatus"), "err", "Offline");
    }

    if (!st.hasHostPermission) {
      setBadge($("poeStatus"), "warn", "Sem permissão");
      $("permBox").classList.remove("hidden");
    } else if (st.loggedIn) {
      setBadge($("poeStatus"), "ok", "Logado");
      $("permBox").classList.add("hidden");
    } else {
      setBadge($("poeStatus"), "warn", "Deslogado");
      $("permBox").classList.add("hidden");
    }

    const reconBtn = $("reconnectBtn");
    reconBtn.disabled = Boolean(st.searching);
    reconBtn.textContent = st.searching ? "Procurando…" : "Reconectar";

    const errBox = $("errBox");
    if (!st.connected && !st.searching && st.lastError) {
      errBox.textContent = st.lastError;
      errBox.classList.remove("hidden");
    } else {
      errBox.classList.add("hidden");
    }
  }

  $("reconnectBtn").onclick = async () => {
    const reconBtn = $("reconnectBtn");
    reconBtn.disabled = true;
    reconBtn.textContent = "Procurando…";
    await sendMsg({ type: "reconnect" });
    render();
  };

  $("grantPermBtn").onclick = async () => {
    try {
      const req = { origins: ["https://www.pathofexile.com/*", "http://127.0.0.1/*"] };
      if (ext.permissions?.request) {
        const res = ext.permissions.request(req);
        if (res && typeof res.then === "function") await res;
      }
      await sendMsg({ type: "refresh_auth" });
      render();
    } catch {}
  };

  $("openAppBtn").onclick = () => {
    ext.tabs?.create({ url: `http://127.0.0.1:${detectedPort}` });
  };

  $("openTradeBtn").onclick = () => {
    ext.tabs?.create({ url: "https://www.pathofexile.com/trade2" });
  };

  render();
  setInterval(render, 2000);
})();

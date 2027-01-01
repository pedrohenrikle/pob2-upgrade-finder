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

  async function render() {
    const st = await sendMsg({ type: "get_state" });
    $("subInfo").textContent = `v${st.version || "1.0.0"} · ${st.browser || "browser"}`;
    $("reqCount").textContent = String(st.requestsHandled || 0);
    if (st.port) $("portInput").value = String(st.port);

    if (st.connected) {
      setBadge($("appStatus"), "ok", "Conectado");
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

    const errBox = $("errBox");
    if (!st.connected && st.lastError) {
      errBox.textContent = st.lastError;
      errBox.classList.remove("hidden");
    } else {
      errBox.classList.add("hidden");
    }
  }

  $("reconnectBtn").onclick = async () => {
    const port = Number($("portInput").value) || 5080;
    await sendMsg({ type: "set_port", port });
    setTimeout(render, 400);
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
    const port = Number($("portInput").value) || 5080;
    ext.tabs?.create({ url: `http://127.0.0.1:${port}` });
  };

  $("openTradeBtn").onclick = () => {
    ext.tabs?.create({ url: "https://www.pathofexile.com/trade2" });
  };

  render();
  setInterval(render, 2000);
})();

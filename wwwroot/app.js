(() => {
  "use strict";

  const ALL_SLOTS = [
    "Weapon 1", "Weapon 2", "Weapon 1 Swap", "Weapon 2 Swap",
    "Helmet", "Body Armour", "Gloves", "Boots", "Amulet", "Ring 1", "Ring 2", "Belt"
  ];
  const DEFAULT_SLOTS = new Set(ALL_SLOTS);
  const STATIC_SLOT_LABELS = {
    "Helmet": "Elmo", "Body Armour": "Peitoral",
    "Gloves": "Luvas", "Boots": "Botas", "Amulet": "Amuleto",
    "Ring 1": "Anel 1", "Ring 2": "Anel 2", "Belt": "Cinto"
  };
  const CATEGORY_LABEL_PT = {
    "Bow": "Arco", "Quiver": "Quiver", "Dagger": "Adaga", "Trap": "Armadilha",
    "Wand": "Varinha", "Staff": "Cajado", "Quarterstaff": "Bastão", "Sceptre": "Cetro",
    "Crossbow": "Besta", "Spear": "Lança", "Flail": "Mangual", "Claw": "Garra",
    "Talisman": "Talismã", "Shield": "Escudo", "Buckler": "Broquel", "Focus": "Foco",
    "1HSword": "Espada 1M", "2HSword": "Espada 2M", "1HAxe": "Machado 1M", "2HAxe": "Machado 2M",
    "1HMace": "Maça 1M", "2HMace": "Maça 2M", "1HWeapon": "Arma 1M", "2HWeapon": "Arma 2M",
    "FishingRod": "Vara de Pesca"
  };
  const FALLBACK_CATEGORY_MAP = {
    "Helmet": "armour.helmet", "Body Armour": "armour.chest", "Gloves": "armour.gloves",
    "Boots": "armour.boots", "Amulet": "accessory.amulet", "Ring 1": "accessory.ring",
    "Ring 2": "accessory.ring", "Belt": "accessory.belt"
  };
  const ARCHETYPE_PT = { attack: "Ataque", spell: "Magia", minion: "Minion" };

  const state = {
    status: null,
    build: null,
    preset: "balanced",
    results: null,
    activeSlotTab: null,
    currencies: [],
    ratesInEx: {},
    ratesLive: false,
    craftingMarket: null,
    updateInfo: null,
    statPresets: [],
    statSearchItems: [],
    customStats: [],
    lastBuildSig: null,
  };

  let toastTimer = null;
  let currencyReqSeq = 0;
  let craftingReqSeq = 0;
  let statSearchReqSeq = 0;
  let statSearchTimer = null;
  let statActiveIdx = -1;
  let lastModalTrigger = null;
  const inFlightVerifies = new Set();

  const $ = (id) => document.getElementById(id);

  function getGearForSlot(slot) {
    return state.build?.gear?.find(g => g.slot === slot) || null;
  }

  function hasWeaponSet2() {
    return Boolean(state.build?.gear?.some(g => (g.slot === "Weapon 1 Swap" || g.slot === "Weapon 2 Swap") && !g.isEmpty));
  }

  function getAllBuildSlots() {
    const out = [];
    const seen = new Set();
    for (const s of ALL_SLOTS) {
      out.push(s);
      seen.add(s);
    }
    for (const g of (state.build?.gear || [])) {
      if (g.slot && !seen.has(g.slot)) {
        out.push(g.slot);
        seen.add(g.slot);
      }
    }
    return out;
  }

  function getJewelIndex(slot) {
    const jewels = (state.build?.gear || []).filter(g => g.slotGroup === "jewel" || g.slot?.includes("Jewel"));
    const idx = jewels.findIndex(g => g.slot === slot);
    return idx >= 0 ? idx + 1 : 0;
  }

  function getSlotLabel(slot) {
    if (STATIC_SLOT_LABELS[slot]) return STATIC_SLOT_LABELS[slot];
    if (slot === "Flask 1") return "Flask Vida";
    if (slot === "Flask 2") return "Flask Mana";
    if (slot.startsWith("Charm ")) return slot;
    const g = getGearForSlot(slot);
    if (slot.includes("Jewel")) {
      const idx = getJewelIndex(slot);
      const isEmpty = g && g.isEmpty;
      const itemPrefix = slot.includes("Jewel Socket") ? ` (${slot.replace(/\s*Jewel Socket.*/, "")})` : "";
      const base = idx > 0 ? `Jewel ${idx}` : "Jewel";
      return `${base}${itemPrefix}${isEmpty ? " (vazio)" : ""}`;
    }
    if (slot === "Weapon 1" || slot === "Weapon 2" || slot === "Weapon 1 Swap" || slot === "Weapon 2 Swap") {
      const isSwap = slot.endsWith("Swap");
      const base = slot.startsWith("Weapon 1") ? "Arma 1" : "Arma 2";
      const prefix = hasWeaponSet2() ? (isSwap ? "Set II · " : "Set I · ") : "";
      if (!g) return `${prefix}${base}`;
      if (g.isEmpty || !g.categoryLabel) return `${prefix}${base} (vazio)`;
      return `${prefix}${base} (${CATEGORY_LABEL_PT[g.categoryLabel] || g.categoryLabel})`;
    }
    return slot;
  }

  function getSlotTradeCategory(slot) {
    const g = getGearForSlot(slot);
    if (g && g.tradeCategory) return g.tradeCategory;
    return FALLBACK_CATEGORY_MAP[slot] || "";
  }

  function getTargetOptions() {
    const w1 = getSlotLabel("Weapon 1");
    const w2 = getSlotLabel("Weapon 2");
    const opts = [
      { value: "Weapons,Amulet", label: "Armas / Amuleto" },
      { value: "ALL", label: "Todos os slots" },
      { value: "Body Armour,Amulet", label: "Peitoral / Amuleto" },
      { value: "Weapons,Gloves", label: "Armas / Luvas" },
      { value: "Weapons,Amulet,Ring", label: "Ofensivos (Armas/Joias)" },
      { value: "Helmet,Amulet", label: "Elmo / Amuleto" },
      { value: "Weapons", label: "Apenas Armas" },
      { value: "Weapon 1", label: w1 },
      { value: "Weapon 2", label: w2 },
    ];
    const ws1 = getGearForSlot("Weapon 1 Swap");
    const ws2 = getGearForSlot("Weapon 2 Swap");
    if (ws1 && !ws1.isEmpty) opts.push({ value: "Weapon 1 Swap", label: getSlotLabel("Weapon 1 Swap") });
    if (ws2 && !ws2.isEmpty) opts.push({ value: "Weapon 2 Swap", label: getSlotLabel("Weapon 2 Swap") });
    opts.push(
      { value: "Helmet", label: "Apenas Elmo" },
      { value: "Body Armour", label: "Apenas Peitoral" },
      { value: "Gloves", label: "Apenas Luvas" },
      { value: "Boots", label: "Apenas Botas" },
      { value: "Amulet", label: "Apenas Amuleto" },
      { value: "Ring", label: "Apenas Anéis" },
      { value: "Belt", label: "Apenas Cinto" },
    );
    if ((state.build?.gear || []).some(g => g.slotGroup === "jewel"))
      opts.push({ value: "Jewel", label: "Apenas Jewels" });
    if ((state.build?.gear || []).some(g => g.slotGroup === "flask"))
      opts.push({ value: "Flask", label: "Apenas Flasks" });
    if ((state.build?.gear || []).some(g => g.slotGroup === "charm"))
      opts.push({ value: "Charm", label: "Apenas Charms" });
    return opts;
  }

  function showToast(msg, ms = 3600) {
    const t = $("toast");
    t.textContent = msg;
    t.classList.remove("hidden");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => t.classList.add("hidden"), ms);
  }

  function esc(s) {
    return String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  }

  function tip(label, meaning, focusable = true) {
    const tab = focusable ? ' tabindex="0"' : "";
    return `<span class="tip"${tab} data-tip="${esc(meaning)}">${esc(label)}</span>`;
  }

  function fmtPct(v) {
    const n = Number(v || 0);
    const s = n >= 0 ? "+" : "";
    return `<span class="${n > 0.05 ? "pos" : n < -0.05 ? "neg" : ""}">${s}${n.toFixed(1)}%</span>`;
  }

  function fmtDiff(v, unit = "") {
    const n = Math.round(Number(v || 0));
    const s = n >= 0 ? "+" : "";
    return `<span class="${n > 0 ? "pos" : n < 0 ? "neg" : ""}">${s}${n}${unit}</span>`;
  }

  function fmtNum(v) {
    const n = Number(v || 0);
    return Math.abs(n - Math.round(n)) < 0.01 ? String(Math.round(n)) : n.toFixed(2).replace(/\.?0+$/, "");
  }

  function fmtDps(v) {
    return Number(v || 0).toLocaleString("pt-BR", { minimumFractionDigits: 1, maximumFractionDigits: 1 });
  }

  function fmtCompactDps(v) {
    const n = Number(v || 0);
    if (n >= 1000000) return `${(n / 1000000).toFixed(2).replace(".", ",")}M`;
    if (n >= 1000) return `${(n / 1000).toFixed(1).replace(".", ",")}k`;
    return Math.round(n).toLocaleString("pt-BR");
  }

  function getEffectiveDps(metrics, useFullDps) {
    if (!metrics) return 0;
    return useFullDps
      ? Number(metrics.fullDPS || metrics.effectiveDPS || 0)
      : Number(metrics.combinedDPS || metrics.effectiveDPS || 0);
  }

  function fmtGold(v) {
    const n = Math.round(Number(v || 0));
    return `${n.toLocaleString("pt-BR")} ouro`;
  }

  function buildDpsTooltip(baseM, newHit, newDot, newAvg, newSpd, newHitCh, newCritCh, newCritMult) {
    if (!baseM) return "";
    const lines = [
      `Hit DPS: ${fmtDps(baseM.totalDPS)} → ${fmtDps(newHit)}`,
      `Dano médio: ${fmtDps(baseM.averageDamage)} → ${fmtDps(newAvg)}`,
      `Vel.: ${Number(baseM.speed || 0).toFixed(2)}/s → ${Number(newSpd || 0).toFixed(2)}/s`,
      `Acerto: ${Math.round(baseM.hitChance || 0)}% → ${Math.round(newHitCh || 0)}%`,
      `Crítico: ${Number(baseM.critChance || 0).toFixed(2)}% → ${Number(newCritCh || 0).toFixed(2)}% (${Math.round(newCritMult || 0)}%)`,
    ];
    if ((baseM.totalDotDPS || 0) > 0.05 || (newDot || 0) > 0.05) {
      lines.splice(1, 0, `DoT/Ailments: ${fmtDps(baseM.totalDotDPS)} → ${fmtDps(newDot)}`);
    }
    return lines.join(" | ");
  }

  function hideFloatingTip() {
    const el = $("floatingTip");
    if (el) el.classList.remove("show");
  }

  function hideAttrPopover() {
    const el = $("attrPopover");
    if (el) el.classList.add("hidden");
  }

  (function initTooltips() {
    let activeEl = null;
    function hide() {
      activeEl = null;
      hideFloatingTip();
    }
    function show(target) {
      const text = target.getAttribute("data-tip");
      if (!text) return;
      const box = $("floatingTip");
      if (!box) return;
      activeEl = target;
      box.textContent = text;
      box.classList.add("show");
      const r = target.getBoundingClientRect();
      const br = box.getBoundingClientRect();
      let top = r.top - br.height - 8;
      if (top < 8) top = r.bottom + 8;
      let left = r.left + r.width / 2 - br.width / 2;
      left = Math.max(8, Math.min(window.innerWidth - br.width - 8, left));
      box.style.top = `${Math.round(top)}px`;
      box.style.left = `${Math.round(left)}px`;
    }
    document.addEventListener("pointerover", (e) => {
      const t = e.target.closest?.("[data-tip]");
      if (t) show(t);
    });
    document.addEventListener("pointerout", (e) => {
      if (!activeEl) return;
      const related = e.relatedTarget?.closest?.("[data-tip]");
      if (related !== activeEl) hide();
    });
    document.addEventListener("focusin", (e) => {
      const t = e.target.closest?.("[data-tip]");
      if (t) show(t);
    });
    document.addEventListener("focusout", (e) => {
      if (!activeEl) return;
      const related = e.relatedTarget?.closest?.("[data-tip]");
      if (related !== activeEl) hide();
    });
    window.addEventListener("scroll", hide, true);
  })();

  (function initAttrPopover() {
    const ATTR_LABELS = { str: "Força", dex: "Destreza", int: "Inteligência" };
    let hideTimer = null;
    let activeKey = null;

    function box() { return $("attrPopover"); }
    function cancelHide() { clearTimeout(hideTimer); hideTimer = null; }
    function hideNow() {
      cancelHide();
      activeKey = null;
      hideAttrPopover();
    }
    function scheduleHide() {
      cancelHide();
      hideTimer = setTimeout(hideNow, 220);
    }

    function positionBox(el, anchor) {
      const r = anchor.getBoundingClientRect();
      const br = el.getBoundingClientRect();
      let top = r.top - br.height - 8;
      if (top < 8) top = r.bottom + 8;
      let left = r.left + r.width / 2 - br.width / 2;
      left = Math.max(8, Math.min(window.innerWidth - br.width - 8, left));
      el.style.top = `${Math.round(top)}px`;
      el.style.left = `${Math.round(left)}px`;
    }

    function renderItemsList(key) {
      const panel = $("attrItemsPanel");
      if (!panel) return;
      const info = state.build?.attributes?.[key];
      const items = info?.items || [];
      if (!items.length) {
        panel.innerHTML = `<div class="attr-items-row"><span>Nenhuma peça equipada altera este atributo.</span></div>`;
      } else {
        panel.innerHTML = items.map(it => {
          const s = it.value >= 0 ? "+" : "";
          const cls = it.value < 0 ? "neg" : "";
          return `<div class="attr-items-row"><span>${esc(getSlotLabel(it.slot))} <span class="attr-item-sub">(${esc(it.itemName)})</span></span><strong class="${cls}">${s}${Math.round(it.value)}</strong></div>`;
        }).join("") + `<div class="attr-items-note">Impacto real ao remover cada peça (inclui % aumento da árvore).</div>`;
      }
      panel.classList.remove("hidden");
    }

    function showFor(anchor, key) {
      const info = state.build?.attributes?.[key];
      const el = box();
      if (!el || !info) return;
      cancelHide();
      if (activeKey === key && !el.classList.contains("hidden")) return;
      activeKey = key;
      const label = ATTR_LABELS[key] || key;
      const fromIt = Math.round(info.fromItems || 0);
      const sign = fromIt >= 0 ? "+" : "−";
      const itemsText = `${Math.abs(fromIt)} de <span class="attr-items-trigger" tabindex="0" data-attr-items="${esc(key)}">itens</span>`;
      el.innerHTML = `
        <div class="attr-pop-head">
          <strong>${Math.round(info.total || 0)}</strong> ${esc(label)} =
          <strong>${Math.round(info.baseAndTree || 0)}</strong> base/árvore ${sign} ${itemsText}
        </div>
        <div id="attrItemsPanel" class="attr-items-list hidden"></div>
      `;
      el.classList.remove("hidden");
      positionBox(el, anchor);
    }

    function expandItems(key) {
      cancelHide();
      renderItemsList(key);
      const anchor = document.querySelector(`[data-attr-key="${key}"]`);
      const el = box();
      if (anchor && el && !el.classList.contains("hidden")) positionBox(el, anchor);
    }

    document.addEventListener("pointerover", (e) => {
      const attrEl = e.target.closest?.("[data-attr-key]");
      if (attrEl) {
        showFor(attrEl, attrEl.getAttribute("data-attr-key"));
        return;
      }
      const itemsTrigger = e.target.closest?.("[data-attr-items]");
      if (itemsTrigger) {
        expandItems(itemsTrigger.getAttribute("data-attr-items"));
        return;
      }
      if (e.target.closest?.("#attrPopover")) cancelHide();
    });

    document.addEventListener("focusin", (e) => {
      const attrEl = e.target.closest?.("[data-attr-key]");
      if (attrEl) {
        showFor(attrEl, attrEl.getAttribute("data-attr-key"));
        return;
      }
      const itemsTrigger = e.target.closest?.("[data-attr-items]");
      if (itemsTrigger) {
        expandItems(itemsTrigger.getAttribute("data-attr-items"));
      }
    });

    document.addEventListener("pointerout", (e) => {
      if (!e.target.closest?.("[data-attr-key]") && !e.target.closest?.("#attrPopover")) return;
      const rel = e.relatedTarget;
      if (rel?.closest?.("[data-attr-key]") || rel?.closest?.("#attrPopover")) return;
      scheduleHide();
    });

    document.addEventListener("focusout", (e) => {
      if (!e.target.closest?.("[data-attr-key]") && !e.target.closest?.("#attrPopover")) return;
      const rel = e.relatedTarget;
      if (rel?.closest?.("[data-attr-key]") || rel?.closest?.("#attrPopover")) return;
      scheduleHide();
    });

    window.addEventListener("scroll", hideNow, true);
  })();

  function openModal(id, triggerEl) {
    const modal = $(id);
    if (!modal) return;
    lastModalTrigger = triggerEl || document.activeElement;
    modal.classList.remove("hidden");
    const firstFocusable = modal.querySelector("input:not([disabled]), textarea:not([disabled]), select:not([disabled]), button:not([disabled])");
    if (firstFocusable) firstFocusable.focus();
  }

  function closeModal(id) {
    const modal = $(id);
    if (!modal || modal.classList.contains("hidden")) return;
    modal.classList.add("hidden");
    if (lastModalTrigger && typeof lastModalTrigger.focus === "function") {
      lastModalTrigger.focus();
      lastModalTrigger = null;
    }
  }

  async function api(path, opts = {}) {
    const res = await fetch(path, {
      headers: { "Content-Type": "application/json", ...(opts.headers || {}) },
      ...opts,
    });
    const text = await res.text();
    let data = null;
    try { data = text ? JSON.parse(text) : null; } catch { data = { error: text }; }
    if (!res.ok) throw new Error(data?.error || `HTTP ${res.status}`);
    return data;
  }

  function updateSlotSummary() {
    const count = document.querySelectorAll("#slotCheckboxes input:checked").length;
    $("advancedFiltersSummary").textContent = `Filtros avançados · ${count} ${count === 1 ? "slot selecionado" : "slots selecionados"}`;
  }

  function renderSlotCheckboxes(resetDefaults = false) {
    const el = $("slotCheckboxes");
    const prevChecked = new Set(Array.from(el.querySelectorAll("input:checked")).map(i => i.value));
    const useDefaults = resetDefaults || prevChecked.size === 0;

    const all = getAllBuildSlots().filter(s => {
      if (s === "Weapon 1 Swap" || s === "Weapon 2 Swap") {
        const g = getGearForSlot(s);
        return Boolean(g && !g.isEmpty);
      }
      return true;
    });

    const gearSlots = all.filter(s => {
      const grp = getGearForSlot(s)?.slotGroup || "gear";
      return grp === "gear";
    });
    const jewelSlots = all.filter(s => getGearForSlot(s)?.slotGroup === "jewel");
    const utilSlots = all.filter(s => {
      const grp = getGearForSlot(s)?.slotGroup;
      return grp === "flask" || grp === "charm";
    });

    const renderGroup = (title, list, defaultOn) => {
      if (!list.length) return "";
      const items = list.map(s => {
        const g = getGearForSlot(s);
        const isEmptyWeapon = (s === "Weapon 1" || s === "Weapon 2" || s === "Weapon 1 Swap" || s === "Weapon 2 Swap") && g && g.isEmpty;
        const checked = !isEmptyWeapon && (useDefaults ? (defaultOn && (DEFAULT_SLOTS.has(s) || g?.slotGroup === "jewel")) : prevChecked.has(s));
        return `
          <label class="slot-chip${isEmptyWeapon ? " slot-chip-disabled" : ""}">
            <input type="checkbox" value="${esc(s)}" ${checked ? "checked" : ""} ${isEmptyWeapon ? "disabled" : ""} />
            <span>${esc(getSlotLabel(s))}</span>
          </label>
        `;
      }).join("");
      return `<div class="slot-group-block"><div class="slot-group-title">${esc(title)}</div><div class="slots-row">${items}</div></div>`;
    };

    const jewelGroupHtml = jewelSlots.length > 0
      ? renderGroup(`Jewels desbloqueadas (${jewelSlots.length})`, jewelSlots, true)
      : `<div class="slot-group-block"><div class="slot-group-title">Jewels desbloqueadas (0)</div><div class="small text-muted">Nenhuma jewel desbloqueada na árvore ou nos itens desta build.</div></div>`;

    el.innerHTML =
      renderGroup("Equipamento", gearSlots, true) +
      jewelGroupHtml +
      renderGroup("Flasks e Charms (opcionais)", utilSlots, false);

    el.querySelectorAll("input").forEach(inp => inp.onchange = updateSlotSummary);
    updateSlotSummary();
  }

  function updateCraftSummary() {
    const active = [];
    if ($("craftArtificerCheck")?.checked) active.push("Artificer's");
    if ($("craftRunesCheck")?.checked) active.push("Runas");
    if ($("craftSoulCoresCheck")?.checked) active.push("Soul Cores");
    if ($("craftQualityCheck")?.checked) active.push("Quality 20%");
    if ($("craftVaalCheck")?.checked) active.push("Vaal (RNG)");
    $("craftingSummary").textContent = active.length
      ? `Simular craft · ${active.join(", ")}`
      : "Simular craft · desativado";
  }

  async function loadCraftingMarket(league) {
    const seq = ++craftingReqSeq;
    try {
      const q = encodeURIComponent(league || "Conquerors of Wraeclast");
      const data = await api(`/api/market/crafting?league=${q}`);
      if (seq !== craftingReqSeq) return;
      state.craftingMarket = data;
      const p = data.currencyPricesEx || {};
      const parts = [];
      if (p.artificers) parts.push(`Artificer's ~${fmtNum(p.artificers)} ex`);
      if (p.whetstone) parts.push(`Whetstone ~${fmtNum(p.whetstone)} ex`);
      if (p.scrap) parts.push(`Scrap ~${fmtNum(p.scrap)} ex`);
      if (p.etcher) parts.push(`Etcher ~${fmtNum(p.etcher)} ex`);
      if (p.vaal) parts.push(`Vaal ~${fmtNum(p.vaal)} ex`);
      const augCount = (data.augments || []).length;
      if (augCount > 0) parts.push(`${augCount} runas/soul cores`);
      const hint = $("craftPricesHint");
      if (parts.length) {
        hint.textContent = `${data.live ? "Preços ao vivo" : "Preços estimados"}: ${parts.join(" · ")}`;
        hint.classList.remove("hidden");
      } else {
        hint.classList.add("hidden");
      }
    } catch {
      if (seq === craftingReqSeq) $("craftPricesHint").classList.add("hidden");
    }
  }

  function renderBuildSources(st) {
    const sel = $("buildSourceSelect");
    const opts = [];
    for (const b of (st.localBuilds || [])) {
      opts.push(`<option value="${esc(b.path)}">${esc(b.name)}</option>`);
    }
    if (!opts.length) opts.push(`<option value="">Nenhuma build .xml salva encontrada</option>`);
    sel.innerHTML = opts.join("");
  }

  function updateCurrencyLabels() {
    const curId = $("currencySelect").value;
    const opt = state.currencies.find(c => c.id === curId);
    const shortLabel = opt?.shortLabel || (curId === "" ? "ex eq." : curId);
    const fullName = opt?.isRelative
      ? "Valor equivalente em Exalted Orb (aceita qualquer moeda)"
      : (opt?.text || shortLabel);

    $("totalBudgetLabel").innerHTML = `Orçamento total (${tip(shortLabel, fullName)})`;
    $("maxPerSlotLabel").innerHTML = `Teto por peça (${tip(shortLabel, fullName)})`;
  }

  async function loadMarketCurrencies(league) {
    const seq = ++currencyReqSeq;
    try {
      const q = encodeURIComponent(league || "Conquerors of Wraeclast");
      const data = await api(`/api/market/currencies?league=${q}`);
      if (seq !== currencyReqSeq) return;
      state.currencies = data.currencies || [];
      state.ratesInEx = data.ratesInExalted || {};
      state.ratesLive = !!data.ratesLive;

      const sel = $("currencySelect");
      const prev = sel.value;
      sel.innerHTML = state.currencies.map(c => {
        const rateSuffix = (!c.isRelative && c.rateInExalted && c.id !== "exalted")
          ? ` (~${fmtNum(c.rateInExalted)} ex)`
          : "";
        return `<option value="${esc(c.id)}">${esc(c.text)}${esc(rateSuffix)}</option>`;
      }).join("");
      if (state.currencies.some(c => c.id === prev)) sel.value = prev;
      updateCurrencyLabels();

      const parts = [];
      if (state.ratesInEx.chaos) parts.push(`1 chaos ≈ ${fmtNum(state.ratesInEx.chaos)} ex`);
      if (state.ratesInEx.divine) parts.push(`1 divine ≈ ${fmtNum(state.ratesInEx.divine)} ex`);
      if (state.ratesInEx.regal) parts.push(`1 regal ≈ ${fmtNum(state.ratesInEx.regal)} ex`);
      if (state.ratesInEx.alch) parts.push(`1 alch ≈ ${fmtNum(state.ratesInEx.alch)} ex`);
      const hint = $("ratesHint");
      if (parts.length) {
        hint.textContent = `${state.ratesLive ? "Cotações ao vivo" : "Cotações estimadas"}: ${parts.join(" · ")}`;
        hint.classList.remove("hidden");
      } else {
        hint.classList.add("hidden");
      }
    } catch {
      if (seq === currencyReqSeq) $("ratesHint").classList.add("hidden");
    }
  }

  function formatTargetShort(t) {
    const hit = getTargetOptions().find(o => o.value === t);
    return hit ? hit.label : t;
  }

  function renderCustomStats() {
    const count = state.customStats.length;
    $("customStatsSummary").textContent = count > 0
      ? `Características obrigatórias · ${count} ${count === 1 ? "ativa" : "ativas"}`
      : "Características obrigatórias";

    const targetOpts = getTargetOptions();
    const listEl = $("activeCustomStats");
    if (!count) {
      listEl.innerHTML = `<div class="small text-muted">Nenhuma característica obrigatória. Use um atalho acima ou busque um mod do jogo.</div>`;
    } else {
      listEl.innerHTML = state.customStats.map((f, idx) => `
        <div class="custom-stat-row">
          <span class="custom-stat-label">${esc(f.label)}</span>
          <input class="input custom-stat-num" type="number" step="1" placeholder="Mín" aria-label="Valor mínimo" value="${f.min ?? ""}" data-stat-change="${idx}" data-field="min" />
          <input class="input custom-stat-num" type="number" step="1" placeholder="Máx" aria-label="Valor máximo" value="${f.max ?? ""}" data-stat-change="${idx}" data-field="max" />
          <select class="input custom-stat-target" aria-label="Slot alvo" data-stat-change="${idx}" data-field="targetSlot">
            ${targetOpts.map(o => `<option value="${esc(o.value)}" ${f.targetSlot === o.value ? "selected" : ""}>${esc(o.label)}</option>`).join("")}
          </select>
          <button type="button" class="btn-icon" aria-label="Remover característica" data-action="remove-stat" data-idx="${idx}">×</button>
        </div>
      `).join("");
    }

    const chipsEl = $("collapsedCustomChips");
    if (count > 0) {
      chipsEl.classList.remove("hidden");
      chipsEl.innerHTML = state.customStats.map((f, idx) => {
        const bound = f.min != null ? ` ≥ ${f.min}` : (f.max != null ? ` ≤ ${f.max}` : "");
        return `<span class="active-chip">${esc(f.label)}${bound} <span class="active-chip-target">(${esc(formatTargetShort(f.targetSlot))})</span> <button type="button" data-action="remove-stat" data-idx="${idx}" aria-label="Remover">×</button></span>`;
      }).join("");
    } else {
      chipsEl.classList.add("hidden");
      chipsEl.innerHTML = "";
    }
  }

  function closeStatDropdown() {
    const dd = $("statSearchResults");
    const inp = $("statSearchInput");
    statActiveIdx = -1;
    dd.classList.add("hidden");
    inp.setAttribute("aria-expanded", "false");
  }

  function addCustomStat(id, label, defaultMin = 1, defaultTarget = "ALL") {
    if (state.customStats.some(x => x.id === id)) {
      return showToast("Essa característica já está na lista.");
    }
    state.customStats.push({ id, label, min: defaultMin, max: null, targetSlot: defaultTarget });
    closeStatDropdown();
    $("statSearchInput").value = "";
    renderCustomStats();
  }

  function updateCustomStat(idx, field, val) {
    const f = state.customStats[idx];
    if (!f) return;
    if (field === "min" || field === "max") {
      f[field] = val === "" ? null : Number(val);
    } else {
      f[field] = val;
    }
    renderCustomStats();
  }

  function removeCustomStat(idx) {
    state.customStats.splice(idx, 1);
    renderCustomStats();
  }

  async function loadStatPresets() {
    try {
      state.statPresets = await api("/api/market/stats/presets");
      $("statPresetsRow").innerHTML = state.statPresets.map((p, idx) =>
        `<button type="button" class="stat-preset-btn" data-action="add-preset" data-idx="${idx}">${esc(p.label)}</button>`
      ).join("");
    } catch {}
  }

  function highlightStatOption(idx) {
    const opts = Array.from($("statSearchResults").querySelectorAll('[role="option"]'));
    opts.forEach((el, i) => el.classList.toggle("kb-active", i === idx));
    if (idx >= 0 && opts[idx]) opts[idx].scrollIntoView({ block: "nearest" });
  }

  function initStatSearch() {
    const inp = $("statSearchInput");
    const dd = $("statSearchResults");
    inp.addEventListener("input", () => {
      clearTimeout(statSearchTimer);
      const q = inp.value.trim();
      if (q.length < 2) {
        closeStatDropdown();
        return;
      }
      const seq = ++statSearchReqSeq;
      statSearchTimer = setTimeout(async () => {
        try {
          const items = await api(`/api/market/stats?q=${encodeURIComponent(q)}`);
          if (seq !== statSearchReqSeq) return;
          state.statSearchItems = items || [];
          statActiveIdx = -1;
          if (!state.statSearchItems.length) {
            dd.innerHTML = `<div class="stat-opt stat-opt-empty">Nenhum mod encontrado para "${esc(q)}"</div>`;
          } else {
            dd.innerHTML = state.statSearchItems.map((it, idx) =>
              `<div class="stat-opt" role="option" data-action="add-search-stat" data-idx="${idx}"><span>${esc(it.text)}</span><span class="stat-opt-type">${esc(it.type)}</span></div>`
            ).join("");
          }
          dd.classList.remove("hidden");
          inp.setAttribute("aria-expanded", "true");
        } catch {}
      }, 220);
    });

    inp.addEventListener("keydown", (e) => {
      if (dd.classList.contains("hidden")) return;
      const count = state.statSearchItems.length;
      if (e.key === "ArrowDown" && count > 0) {
        e.preventDefault();
        statActiveIdx = (statActiveIdx + 1) % count;
        highlightStatOption(statActiveIdx);
      } else if (e.key === "ArrowUp" && count > 0) {
        e.preventDefault();
        statActiveIdx = (statActiveIdx - 1 + count) % count;
        highlightStatOption(statActiveIdx);
      } else if (e.key === "Enter" && statActiveIdx >= 0 && state.statSearchItems[statActiveIdx]) {
        e.preventDefault();
        const it = state.statSearchItems[statActiveIdx];
        addCustomStat(it.id, it.text, 1, "ALL");
      } else if (e.key === "Escape") {
        e.preventDefault();
        closeStatDropdown();
      }
    });

    document.addEventListener("click", (e) => {
      if (!e.target.closest?.(".stat-search-wrap")) closeStatDropdown();
    });
  }

  let rateLimitTimer = null;

  function clearRateLimitTimer() {
    if (rateLimitTimer) {
      clearInterval(rateLimitTimer);
      rateLimitTimer = null;
    }
  }

  function renderStatusIndicator(st) {
    const dot = $("statusDot");
    const txt = $("statusText");
    const meter = $("quotaMeter");
    const qText = $("quotaText");
    const qFill = $("quotaFill");
    if (!dot || !txt || !st) return;

    const rl = st.rateLimit || null;
    if (!st.pobDetected) {
      dot.className = "status-dot err";
      txt.innerHTML = `${tip("PoB2", "Path of Building 2")} não encontrado`;
    } else {
      dot.className = "status-dot ok";
      txt.innerHTML = `${tip("PoB2", "Path of Building 2")} pronto`;
    }

    if (meter && qText && qFill) {
      const hard = rl?.searchHardCap5m || 0;
      if (rl && (hard > 0 || rl.isRateLimited)) {
        const used = rl.searchUsed5m || 0;
        const safe = rl.searchSafeCap5m || 50;
        const effHard = hard || 60;
        const pct = rl.isRateLimited ? 100 : Math.min(100, Math.round((used / Math.max(1, safe)) * 100));
        const margin = Math.max(0, effHard - safe);

        meter.classList.remove("hidden", "warn", "err");
        if ((rl.isRateLimited && !rl.isSoftLimited) || pct >= 95) meter.classList.add("err");
        else if (rl.isSoftLimited || pct >= 70) meter.classList.add("warn");

        qFill.style.width = `${pct}%`;
        qText.textContent = rl.isRateLimited
          ? (rl.isSoftLimited ? `Anti-ban · ${rl.waitSeconds}s` : `API em pausa · ${rl.waitSeconds}s`)
          : `${used}/${safe} buscas (5m)`;
        const baseSummary = rl.summary || `${used}/${safe} buscas (5m) · limite GGG ${effHard}`;
        meter.setAttribute("data-tip", `${baseSummary} (${margin} buscas reservadas pro seu navegador)`);
      } else {
        meter.classList.add("hidden");
      }
    }

    const compBadge = $("companionBadge");
    const compStatusEl = $("companionSettingsStatus");
    const comp = st.companion || null;
    if (compBadge) {
      if (comp?.connected && comp.loggedIn) {
        compBadge.className = "companion-pill ok tip";
        compBadge.textContent = "Extensão ativa";
        compBadge.setAttribute("data-tip", `${comp.browser || "Navegador"} logado no pathofexile.com · ${comp.requestsHandled || 0} buscas roteadas`);
      } else if (comp?.connected) {
        compBadge.className = "companion-pill warn tip";
        compBadge.textContent = "Extensão · logar PoE";
        compBadge.setAttribute("data-tip", "Extensão conectada, mas você está deslogado em pathofexile.com.");
      } else {
        compBadge.className = "companion-pill tip hidden";
      }
    }
    if (compStatusEl) {
      if (comp?.connected && comp.loggedIn) {
        compStatusEl.textContent = `Conectada (${comp.browser || "navegador"}) · logado · ${comp.requestsHandled || 0} buscas`;
        compStatusEl.className = "small pos";
      } else if (comp?.connected) {
        compStatusEl.textContent = `Conectada (${comp.browser || "navegador"}) · faça login em pathofexile.com`;
        compStatusEl.className = "small companion-warn-text";
      } else {
        compStatusEl.textContent = "Desconectada (opcional)";
        compStatusEl.className = "small text-muted";
      }
    }

    clearRateLimitTimer();
    if (rl?.isRateLimited && rl.waitSeconds > 0) {
      let remaining = rl.waitSeconds;
      rateLimitTimer = setInterval(() => {
        remaining -= 1;
        if (remaining <= 0) {
          clearRateLimitTimer();
          refreshRateLimitOnly();
          return;
        }
        if (qText) {
          qText.textContent = rl.isSoftLimited
            ? `Anti-ban · ${remaining}s`
            : `API em pausa · ${remaining}s`;
        }
      }, 1000);
    }
  }

  async function refreshRateLimitOnly() {
    try {
      const st = await api("/api/status");
      state.status = st;
      renderStatusIndicator(st);
    } catch {
      // Ignore transient status refresh failures.
    }
  }

  async function refreshStatus() {
    try {
      const st = await api("/api/status");
      state.status = st;
      renderStatusIndicator(st);

      $("cfgPoBDir").value = st.pobInstallDir || "";
      $("cfgPoBDocs").value = st.pobDocumentsDir || "";
      $("cfgCacheMin").value = st.cacheMinutes || 20;
      const verEl = $("appVersionMeta");
      if (verEl && st.appVersion) verEl.textContent = `Versão ${st.appVersion}`;
      renderBuildSources(st);

      if (st.currentBuild && !state.build) {
        state.build = st.currentBuild;
        renderBuild();
      } else if (st.pobDetected && !state.build && st.localBuilds?.length) {
        await loadSelectedLocalBuild(true);
      } else if (!state.build) {
        $("buildEmpty").textContent = st.pobDetected
          ? 'Nenhuma build .xml encontrada na pasta de builds do PoB2. Salve sua build no PoB2 ou use "Colar / enviar XML".'
          : "Instalação do PoB2 não encontrada. Configure o caminho em Configurações.";
      }

      const lg = $("leagueInput").value.trim();
      await Promise.all([loadMarketCurrencies(lg), loadCraftingMarket(lg)]);
      checkForUpdates(false);
    } catch (e) {
      showToast("Erro ao consultar status: " + e.message);
    }
  }

  function renderBuild() {
    const b = state.build;
    if (!b) return;
    $("buildEmpty").classList.add("hidden");
    $("buildSummary").classList.remove("hidden");
    $("skillControlsWrap").classList.remove("hidden");
    $("charTitle").innerHTML = `${esc(b.characterName)} — ${tip("Lv", "Nível")} ${b.level} ${esc(b.className)}`;
    const archLabel = ARCHETYPE_PT[b.archetype] || b.archetype || "";
    const w1 = getGearForSlot("Weapon 1");
    const w2 = getGearForSlot("Weapon 2");
    const ws1 = getGearForSlot("Weapon 1 Swap");
    const ws2 = getGearForSlot("Weapon 2 Swap");
    const set1Summary = [w1, w2]
      .filter(g => g && !g.isEmpty && g.categoryLabel)
      .map(g => CATEGORY_LABEL_PT[g.categoryLabel] || g.categoryLabel)
      .join(" + ");
    const set2Summary = [ws1, ws2]
      .filter(g => g && !g.isEmpty && g.categoryLabel)
      .map(g => CATEGORY_LABEL_PT[g.categoryLabel] || g.categoryLabel)
      .join(" + ");
    const gearSummary = [set1Summary, set2Summary ? `Set II: ${set2Summary}` : ""].filter(Boolean).join(" · ");
    $("charSub").textContent = [b.league, `${b.allocatedNodes} pontos na árvore`, archLabel ? `Foco: ${archLabel}` : "", gearSummary].filter(Boolean).join(" · ");
    const gearSig = (b.gear || []).map(g => `${g.slot}:${g.tradeCategory}:${g.isEmpty}`).join(",");
    const buildSig = `${b.characterName}|${b.sourceLabel}|${gearSig}`;
    const isNewBuild = state.lastBuildSig !== buildSig;
    state.lastBuildSig = buildSig;
    renderSlotCheckboxes(isNewBuild);
    renderCustomStats();
    $("buildSourceMeta").textContent = b.sourceLabel || "";
    if (isNewBuild || !$("leagueInput").value.trim()) $("leagueInput").value = b.league || "Conquerors of Wraeclast";
    if (isNewBuild || !$("maxLevelInput").value.trim()) $("maxLevelInput").value = b.level || 33;
    if (isNewBuild || !$("enemyLevelInput").value.trim()) $("enemyLevelInput").value = b.enemyLevel || b.level || 33;

    const groups = b.skillGroups || [];
    const fullDpsGroups = groups.filter(g => g.isFullDps);
    const gemSkills = groups.filter(g => !g.fromItem && !g.isFullDps);
    const itemSkills = groups.filter(g => g.fromItem);
    let opts = "";
    if (fullDpsGroups.length > 0 || itemSkills.length > 0) {
      if (fullDpsGroups.length > 0)
        opts += `<optgroup label="Full DPS">${fullDpsGroups.map(g => `<option value="${esc(g.name)}">${esc(g.name)}</option>`).join("")}</optgroup>`;
      if (gemSkills.length > 0)
        opts += `<optgroup label="Skills equipadas">${gemSkills.map(g => `<option value="${esc(g.name)}">${esc(g.name)}</option>`).join("")}</optgroup>`;
      if (itemSkills.length > 0)
        opts += `<optgroup label="Skills vindas de itens">${itemSkills.map(g => `<option value="${esc(g.name)}">${esc(g.name)} (item)</option>`).join("")}</optgroup>`;
    } else {
      opts = groups.map(g => `<option value="${esc(g.name)}">${esc(g.name)}</option>`).join("");
    }
    $("mainSkillSelect").innerHTML = opts;
    $("secSkillSelect").innerHTML = opts;
    $("mainSkillSelect").value = b.mainSkillName;
    $("secSkillSelect").value = b.secondarySkillName;

    const m = b.main;
    const s = b.secondary;
    const mainIsFull = Boolean(b.useFullDps);
    const secIsFull = b.secondarySkillName === "Full DPS (PoB2)";
    const mainDpsVal = getEffectiveDps(m, mainIsFull);
    const secDpsVal = getEffectiveDps(s, secIsFull);
    const fullSkills = b.fullDpsSkills || [];
    const mainDpsSub = (mainIsFull && fullSkills.length > 0)
      ? fullSkills.slice(0, 3).map(sk => `${esc(sk.name)} ${fmtCompactDps(sk.dps)}`).join(" + ")
      : `${tip("Hit", "Chance de Acerto")} ${Math.round(m.hitChance)}% · ${m.speed.toFixed(2)}/s · Crit ${Number(m.critChance || 0).toFixed(2)}%`;
    const strCls = m.reqStr > m.str ? "attr-bad" : "";
    const dexCls = m.reqDex > m.dex ? "attr-bad" : "";
    const intCls = m.reqInt > m.int ? "attr-bad" : "";

    $("baselineStats").innerHTML = `
      <div class="stat-item">
        <div class="stat-label">${esc(b.mainSkillName || "Skill Principal")}</div>
        <div class="stat-val">${fmtDps(mainDpsVal)} ${tip("DPS", mainIsFull ? "Full DPS combinado de todas as skills marcadas no PoB2" : "Dano por Segundo combinado (igual ao PoB2)")}</div>
        <div class="stat-sub">${mainDpsSub}</div>
      </div>
      <div class="stat-item">
        <div class="stat-label">${esc(b.secondarySkillName || "") || `Skill ${tip("Sec.", "Habilidade Secundária")}`}</div>
        <div class="stat-val">${fmtDps(secDpsVal)} ${tip("DPS", secIsFull ? "Full DPS combinado de todas as skills marcadas no PoB2" : "Dano por Segundo combinado (igual ao PoB2)")}</div>
        <div class="stat-sub">Inimigo ${tip("Lv", "Nível do inimigo usado pelo PoB2")} ${b.enemyLevel}</div>
      </div>
      <div class="stat-item">
        <div class="stat-label">${tip("EHP", "Vida Efetiva considerando defesas e resistências")} / Vida</div>
        <div class="stat-val">${Math.round(m.totalEHP).toLocaleString("pt-BR")}</div>
        <div class="stat-sub">Life ${Math.round(m.life)} · ${tip("ES", "Escudo de Energia")} ${Math.round(m.energyShield)}</div>
      </div>
      <div class="stat-item">
        <div class="stat-label">Resistências</div>
        <div class="stat-val stat-val-res">
          <span class="res-fire">${tip(`${Math.round(m.fireResist)}%`, "Resistência a Fogo")}</span> /
          <span class="res-cold">${tip(`${Math.round(m.coldResist)}%`, "Resistência a Gelo")}</span> /
          <span class="res-light">${tip(`${Math.round(m.lightningResist)}%`, "Resistência a Raio")}</span>
        </div>
        <div class="stat-sub">Chaos ${Math.round(m.chaosResist)}%</div>
      </div>
      <div class="stat-item">
        <div class="stat-label">Atributos (atual/${tip("req", "Requisito mínimo")})</div>
        <div class="stat-val stat-val-attr">
          <span class="tip ${strCls}" tabindex="0" data-attr-key="str">${Math.round(m.str)}/${Math.round(m.reqStr)} Str</span> ·
          <span class="tip ${dexCls}" tabindex="0" data-attr-key="dex">${Math.round(m.dex)}/${Math.round(m.reqDex)} Dex</span> ·
          <span class="tip ${intCls}" tabindex="0" data-attr-key="int">${Math.round(m.int)}/${Math.round(m.reqInt)} Int</span>
        </div>
        <div class="stat-sub">Evasion ${Math.round(m.evasion)} · Armour ${Math.round(m.armour)}</div>
      </div>
    `;

    const cc = b.calcConfig || {};
    const ailments = [];
    if ((m.igniteDPS || 0) > 0.05) ailments.push(`Ignite ${fmtDps(m.igniteDPS)}`);
    if ((m.bleedDPS || 0) > 0.05) ailments.push(`Bleed ${fmtDps(m.bleedDPS)}`);
    if ((m.poisonDPS || 0) > 0.05) ailments.push(`Poison ${fmtDps(m.poisonDPS)}`);
    if ((m.impaleDPS || 0) > 0.05) ailments.push(`Impale ${fmtDps(m.impaleDPS)}`);
    if ((m.cullingDPS || 0) > 0.05) ailments.push(`Culling ${fmtDps(m.cullingDPS)}`);
    const dotDetail = ailments.length ? ` (${ailments.join(", ")})` : "";
    const bossTxt = cc.enemyIsBoss && cc.enemyIsBoss !== "None" ? ` · Boss: ${cc.enemyIsBoss}` : "";

    const fullBreakdownHtml = fullSkills.length > 0
      ? fullSkills.map(sk => `<div class="calc-kv"><span>Full DPS · ${esc(sk.name)}</span><strong>${fmtDps(sk.dps)}</strong></div>`).join("")
      : "";

    $("calcBreakdownBody").innerHTML = `
      <div class="calc-grid">
        ${fullBreakdownHtml}
        ${(m.fullDPS || 0) > 0.05 ? `<div class="calc-kv"><span>Full DPS</span><strong>${fmtDps(m.fullDPS)}</strong></div>` : ""}
        <div class="calc-kv"><span>Hit DPS</span><strong>${fmtDps(m.totalDPS)}</strong></div>
        <div class="calc-kv"><span>DoT / Ailments</span><strong>${fmtDps(m.totalDotDPS)}${esc(dotDetail)}</strong></div>
        <div class="calc-kv"><span>Combined DPS</span><strong>${fmtDps(m.combinedDPS)}</strong></div>
        <div class="calc-kv"><span>Dano médio</span><strong>${fmtDps(m.averageDamage)}</strong></div>
        <div class="calc-kv"><span>Taxa (ataque/conj.)</span><strong>${Number(m.speed || 0).toFixed(2)}/s</strong></div>
        <div class="calc-kv"><span>Chance de acerto</span><strong>${Math.round(m.hitChance)}%</strong></div>
        <div class="calc-kv"><span>Crítico (efetivo)</span><strong>${Number(m.critChance || 0).toFixed(2)}% · ${Math.round(m.critMultiplier || 100)}%</strong></div>
      </div>
      <div class="calc-note">
        <strong>Config ativa do PoB2:</strong>
        Inimigo Lv ${cc.enemyLevel || b.enemyLevel}${esc(bossTxt)} ·
        Res. inimigo ${Math.round(cc.enemyFireResist || 0)}/${Math.round(cc.enemyColdResist || 0)}/${Math.round(cc.enemyLightningResist || 0)}/${Math.round(cc.enemyChaosResist || 0)}% ·
        Evasão ${Math.round(cc.enemyEvasion || 0).toLocaleString("pt-BR")} ·
        Armadura ${Math.round(cc.enemyArmour || 0).toLocaleString("pt-BR")} ·
        Pen. res. ${Math.round(cc.resistancePenalty || 0)}%
        <br />Configs e buffs importados do XML do PoB2.
      </div>
    `;
  }

  function clearResults() {
    state.results = null;
    state.activeSlotTab = null;
    $("combosSection").classList.add("hidden");
    $("slotsSection").classList.add("hidden");
    $("warningsBox").classList.add("hidden");
    $("warningsBox").innerHTML = "";
    $("searchStatus").textContent = "";
  }

  function renderAttrLine(m) {
    const f = (cur, req, label, name) => {
      const cls = req > cur ? "attr-bad" : "";
      return `<span class="${cls}">${Math.round(cur)}/${Math.round(req)} ${tip(label, name)}</span>`;
    };
    return `${f(m.str, m.reqStr, "Str", "Força")}, ${f(m.dex, m.reqDex, "Dex", "Destreza")}, ${f(m.int, m.reqInt, "Int", "Inteligência")}`;
  }

  function failsAttrs(m) {
    return Boolean(m && (m.reqStr > m.str || m.reqDex > m.dex || m.reqInt > m.int));
  }

  function formatDefenseFocusDeltas(it, focus) {
    if (!focus) return "";
    const parts = [];
    const push = (label, diff, pct) => {
      const d = Math.round(Number(diff || 0));
      if (d === 0 && Math.abs(Number(pct || 0)) < 0.05) return;
      const pctTxt = Math.abs(Number(pct || 0)) >= 0.05 ? ` (${fmtPct(pct)})` : "";
      parts.push(`${label} ${fmtDiff(d)}${pctTxt}`);
    };
    if (focus === "armour" || focus === "ar_ev" || focus === "ar_es") push("Arm", it.armourDiff, it.armourPct);
    if (focus === "evasion" || focus === "ar_ev" || focus === "ev_es") push("Eva", it.evasionDiff, it.evasionPct);
    if (focus === "es" || focus === "ev_es" || focus === "ar_es") push("ES", it.esDiff, it.esPct);
    return parts.join(" · ");
  }

  function formatComboDefenseLine(m, focus) {
    if (!focus || !m) return "";
    const parts = [];
    if (focus === "armour" || focus === "ar_ev" || focus === "ar_es") parts.push(`Arm ${Math.round(m.armour || 0).toLocaleString("pt-BR")}`);
    if (focus === "evasion" || focus === "ar_ev" || focus === "ev_es") parts.push(`Eva ${Math.round(m.evasion || 0).toLocaleString("pt-BR")}`);
    if (focus === "es" || focus === "ev_es" || focus === "ar_es") parts.push(`ES ${Math.round(m.energyShield || 0).toLocaleString("pt-BR")}`);
    return parts.join(" · ");
  }

  function renderCombosAndTabsOnly(res) {
    const combosSec = $("combosSection");
    if (res.combos?.length) {
      combosSec.classList.remove("hidden");
      const curLabel = res.budgetCurrencyLabel || "ex eq.";
      $("comboCurrencyBadge").textContent = `Base: ${curLabel}${res.ratesLive ? " · cotações ao vivo" : ""}`;
      $("combosGrid").innerHTML = res.combos.map((c, idx) => {
        const itemCount = (c.selected || []).length;
        const goldPart = c.totalGoldFee > 0
          ? ` · Ouro total (${itemCount} ${itemCount === 1 ? "item" : "itens"}): <span class="gold-text">${fmtGold(c.totalGoldFee)}</span>`
          : "";
        const craftPart = c.craftBreakdown
          ? ` · Craft: <span class="gold-text">${esc(c.craftBreakdown)}</span>${c.craftCostNormalized > 0 ? ` (≈ ${fmtNum(c.craftCostNormalized)} ${esc(c.budgetCurrencyLabel || curLabel)})` : ""}`
          : "";
        const rngBadge = c.hasRngCraft ? ` · ${tip("Vaal (RNG)", "Este combo inclui tentativa de +1 socket com Vaal Orb (custo de 1 tentativa).")}` : "";
        const mainIsFull = Boolean(state.build?.useFullDps);
        const secIsFull = state.build?.secondarySkillName === "Full DPS (PoB2)";
        const mainBaseVal = getEffectiveDps(state.build?.main, mainIsFull);
        const mainNewVal = getEffectiveDps(c.main, mainIsFull);
        const secBaseVal = getEffectiveDps(state.build?.secondary, secIsFull);
        const secNewVal = getEffectiveDps(c.secondary, secIsFull);
        const mainTip = buildDpsTooltip(state.build?.main, c.main.totalDPS, c.main.totalDotDPS, c.main.averageDamage, c.main.speed, c.main.hitChance, c.main.critChance, c.main.critMultiplier);
        const secTip = buildDpsTooltip(state.build?.secondary, c.secondary.totalDPS, c.secondary.totalDotDPS, c.secondary.averageDamage, c.secondary.speed, c.secondary.hitChance, c.secondary.critChance, c.secondary.critMultiplier);
        return `
          <div class="combo-card ${idx === 0 ? "primary" : ""}">
            <div class="combo-head">
              <h3>${esc(c.label)}</h3>
              <span class="pill ${c.usable ? "pill-ok" : "pill-warn"}">≈ ${fmtNum(c.totalCostNormalized)} ${esc(c.budgetCurrencyLabel || curLabel)} · ${c.usable ? "Equipável" : tip("Checar req.", "Requisito de atributos não atendido")}${rngBadge}</span>
            </div>
            ${(c.costBreakdown || c.craftBreakdown || c.totalGoldFee > 0) ? `<div class="combo-cost-sub">Itens: ${esc(c.costBreakdown || "—")}${craftPart}${goldPart}</div>` : ""}
            <div class="combo-metrics">
              <div class="combo-metric">${esc(state.build?.mainSkillName || "Principal")} ${tip("DPS", mainTip)}: <strong>${fmtDps(mainBaseVal)} → ${fmtDps(mainNewVal)}</strong> (${fmtPct(c.mainDpsPct)})</div>
              <div class="combo-metric">${tip("Sec.", secTip)}: <strong>${fmtDps(secBaseVal)} → ${fmtDps(secNewVal)}</strong> (${fmtPct(c.secDpsPct)})</div>
              <div class="combo-metric">${tip("EHP", "Vida Efetiva considerando defesas e resistências")}: <strong>${Math.round(c.main.totalEHP).toLocaleString("pt-BR")}</strong> (${fmtPct(c.ehpPct)})</div>
              <div class="combo-metric">Life: <strong>${Math.round(c.main.life)}</strong> (${fmtDiff(c.lifeDiff)} / ${fmtPct(c.lifePct)})${res.defenseFocus ? ` · ${esc(formatComboDefenseLine(c.main, res.defenseFocus))}` : ""}</div>
              <div class="combo-metric combo-metric-full">
                ${tip("Res", "Resistências Elementais")}:
                <strong class="res-fire">${tip(`${Math.round(c.main.fireResist)}%`, "Resistência a Fogo")}</strong> /
                <strong class="res-cold">${tip(`${Math.round(c.main.coldResist)}%`, "Resistência a Gelo")}</strong> /
                <strong class="res-light">${tip(`${Math.round(c.main.lightningResist)}%`, "Resistência a Raio")}</strong>
                &nbsp;·&nbsp; ${renderAttrLine(c.main)}${(hasWeaponSet2() && failsAttrs(c.secondary)) ? ` &nbsp;·&nbsp; Set II: ${renderAttrLine(c.secondary)}` : ""}
              </div>
            </div>
            <div class="combo-items">
              ${(c.selected || []).map(it => {
                const avail = it.availabilityStatus === "AVAILABLE" ? `<span class="avail-tag avail-ok">Disponível</span>`
                  : it.availabilityStatus === "SOLD" ? `<span class="avail-tag avail-sold">Vendido</span>`
                  : it.availabilityStatus === "UNCONFIRMED" ? `<span class="avail-tag avail-warn">Checar busca</span>` : "";
                const feeTag = it.goldFee > 0 ? ` · <span class="gold-text">${fmtGold(it.goldFee)}</span>` : "";
                const craftTag = it.craftSummary
                  ? `<div class="small text-muted"><span class="craft-tag">+Craft: ${esc(it.craftSummary)}</span>${it.craftIsRng ? `<span class="craft-rng-tag">Vaal (RNG)</span>` : ""}</div>`
                  : "";
                return `
                  <div class="combo-item-row">
                    <div class="combo-item-info">
                      <span><strong>${esc(getSlotLabel(it.slot))}:</strong> ${esc(it.name)} <span class="small text-muted">(${esc(it.priceStr)}${feeTag})</span> ${avail}</span>
                      <span class="small text-muted">${esc(it.typeLine)} · ${esc(it.trader)}</span>
                      ${craftTag}
                    </div>
                    <div class="combo-item-actions">
                      <button type="button" class="btn btn-ghost btn-sm" data-action="verify-one" data-slot="${esc(it.slot)}" data-id="${esc(it.id)}">Checar</button>
                      ${(it.directUrl || it.directTradeUrl)
                        ? `<a class="btn btn-secondary btn-sm" href="${esc(it.directUrl || it.directTradeUrl)}" target="_blank" rel="noopener" data-tip="Abre este anúncio direto no Trade sem gastar cota da API">Trade ↗</a>`
                        : `<button type="button" class="btn btn-secondary btn-sm" data-action="open-trade" data-slot="${esc(it.slot)}" data-id="${esc(it.id)}" data-tip="Abre diretamente este anúncio específico no site do Trade">Trade ↗</button>`}
                    </div>
                  </div>
                `;
              }).join("")}
            </div>
          </div>
        `;
      }).join("");
    } else if (res.slots?.length) {
      combosSec.classList.remove("hidden");
      $("comboCurrencyBadge").textContent = "";
      $("combosGrid").innerHTML = `<div class="empty-state">Nenhum combo de upgrade positivo encontrado nesse orçamento/teto. Tente aumentar o <strong>Teto por peça</strong> ou o <strong>Orçamento total</strong>.</div>`;
    } else {
      combosSec.classList.add("hidden");
    }

    const slotsSec = $("slotsSection");
    if (res.slots?.length) {
      slotsSec.classList.remove("hidden");
      if (!state.activeSlotTab || !res.slots.some(s => s.slot === state.activeSlotTab)) {
        state.activeSlotTab = res.slots[0].slot;
      }
      $("slotTabs").innerHTML = res.slots.map(s => {
        const active = s.slot === state.activeSlotTab;
        return `<button type="button" role="tab" aria-selected="${active ? "true" : "false"}" class="slot-tab ${active ? "active" : ""}" data-action="select-slot" data-slot="${esc(s.slot)}">${esc(getSlotLabel(s.slot))} (${s.items.length})</button>`;
      }).join("");
      renderActiveSlotTable();
    } else {
      slotsSec.classList.add("hidden");
    }
  }

  function renderResults(res) {
    state.results = res;
    if (res.build) {
      state.build = res.build;
      renderBuild();
    }

    const wBox = $("warningsBox");
    if (res.warnings?.length) {
      wBox.innerHTML = res.warnings.map(w => `<div>${esc(w)}</div>`).join("");
      wBox.classList.remove("hidden");
    } else {
      wBox.classList.add("hidden");
    }

    renderCombosAndTabsOnly(res);
  }

  function selectSlotTab(slot) {
    state.activeSlotTab = slot;
    document.querySelectorAll("#slotTabs .slot-tab").forEach(btn => {
      const active = btn.dataset.slot === slot;
      btn.classList.toggle("active", active);
      btn.setAttribute("aria-selected", active ? "true" : "false");
    });
    renderActiveSlotTable();
  }

  function renderActiveSlotTable() {
    const sr = state.results?.slots?.find(s => s.slot === state.activeSlotTab);
    if (!sr) return;
    const equipped = state.build?.gear?.find(g => g.slot === sr.slot);
    const eqText = equipped && equipped.name !== "(empty)"
      ? `Equipado: <strong>${esc(equipped.name)}</strong> (${esc(equipped.baseName)}${equipped.itemLevel ? `, ilvl ${equipped.itemLevel}` : ""})`
      : `Equipado: <em>vazio</em>`;

    $("slotTableContainer").innerHTML = `
      <div class="slot-toolbar">
        <div class="slot-equipped">${eqText}</div>
        <div class="slot-toolbar-meta">
          <span>Top ${sr.items.length} de ${sr.totalListings} anúncios · ${sr.fromCache ? "cache local" : "ao vivo"}</span>
          <button type="button" class="btn btn-secondary btn-sm" data-action="refresh-slot" data-slot="${esc(sr.slot)}" data-tip="Busca apenas este slot ao vivo (economiza cota da API)">Atualizar slot</button>
          ${sr.tradeUrl ? `<a class="btn btn-ghost btn-sm" href="${esc(sr.tradeUrl)}" target="_blank" rel="noopener">Busca completa ↗</a>` : ""}
        </div>
      </div>
      <div class="table-wrap">
        <table>
          <thead>
            <tr>
              <th>Item</th>
              <th>Preço</th>
              <th>${tip("Main DPS", "Dano por Segundo da habilidade principal")}</th>
              <th>${tip("EHP", "Vida Efetiva considerando defesas e resistências")}</th>
              <th>Life</th>
              <th>+${tip("Res", "Resistências Elementais")} (${tip("F", "Resistência a Fogo")}/${tip("C", "Resistência a Gelo")}/${tip("L", "Resistência a Raio")})</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            ${sr.items.map(it => {
              const avail = it.availabilityStatus === "AVAILABLE" ? `<span class="avail-tag avail-ok">Disponível</span>`
                : it.availabilityStatus === "SOLD" ? `<span class="avail-tag avail-sold">Vendido</span>`
                : it.availabilityStatus === "UNCONFIRMED" ? `<span class="avail-tag avail-warn">Checar busca</span>` : "";
              const defSubHtml = formatDefenseFocusDeltas(it, state.results?.defenseFocus);
              const defSub = defSubHtml ? `<div class="price-sub">${defSubHtml}</div>` : "";
              const sellerMeta = it.trader ? ` · Vendedor: <span class="seller-nick">${esc(it.trader)}</span>` : "";
              const normSub = (it.normalizedCost > 0 && it.priceCurrency && it.budgetCurrencyLabel && it.priceCurrency !== state.results?.budgetCurrencyId)
                ? `<div class="price-sub">≈ ${fmtNum(it.normalizedCost)} ${esc(it.budgetCurrencyLabel)}</div>` : "";
              const craftCostSub = it.craftCostNormalized > 0
                ? `<div class="craft-cost-sub">+craft ≈ ${fmtNum(it.craftCostNormalized)} (total ≈ ${fmtNum(it.totalCostNormalized)} ${esc(it.budgetCurrencyLabel || "")})</div>`
                : "";
              const goldSub = it.goldFee > 0 ? `<div class="gold-sub">${fmtGold(it.goldFee)}</div>` : "";
              const isSet2Only = (it.slot === "Weapon 1 Swap" || it.slot === "Weapon 2 Swap") && Math.abs(it.mainDpsPct) < 0.05 && Math.abs(it.secDpsPct) > 0.05;
              const dpsBase = isSet2Only ? state.build?.secondary : state.build?.main;
              const dpsNewVal = isSet2Only ? it.secDps : it.mainDps;
              const dpsTip = buildDpsTooltip(dpsBase, it.hitDps, it.dotDps, it.averageDamage, it.speed, it.hitChance, it.critChance, it.critMultiplier);
              const uncraftedSub = (it.craftSummary && Math.abs((it.mainDpsPct || 0) - (it.baseMainDpsPct || 0)) > 0.05)
                ? `<div class="price-sub">Sem craft: ${fmtPct(it.baseMainDpsPct)}</div>` : "";
              const dpsSub = (state.build?.secondarySkillName && state.build.secondarySkillName !== state.build.mainSkillName && (Math.abs(it.secDpsPct) > 0.05 || Math.abs(it.mainDpsPct) < 0.05))
                ? `<div class="price-sub">Sec: ${fmtPct(it.secDpsPct)} · → ${fmtDps(isSet2Only ? it.secDps : it.mainDps)}</div>${uncraftedSub}`
                : `<div class="price-sub">→ ${fmtDps(dpsNewVal)}</div>${uncraftedSub}`;
              const allMods = (it.mods || []).join(" • ");
              const respecMode = Boolean($("allowAttrRespecCheck")?.checked);
              const attrDeltas = [];
              if (Math.round(it.strDiff || 0) !== 0) attrDeltas.push(`${it.strDiff > 0 ? "+" : ""}${Math.round(it.strDiff)} Str`);
              if (Math.round(it.dexDiff || 0) !== 0) attrDeltas.push(`${it.dexDiff > 0 ? "+" : ""}${Math.round(it.dexDiff)} Dex`);
              if (Math.round(it.intDiff || 0) !== 0) attrDeltas.push(`${it.intDiff > 0 ? "+" : ""}${Math.round(it.intDiff)} Int`);
              const attrDeltaText = attrDeltas.length ? ` (${attrDeltas.join(", ")})` : "";
              const reqWarnTag = !it.usable
                ? `<span class="warn-tag">${respecMode ? tip("Respec", "Ignorado no ranking porque você marcou respec de atributos") : tip("Req", "Requisito mínimo de atributos não atendido")}: ${esc(it.reqIssue)}${esc(attrDeltaText)}</span>`
                : "";
              const helpAttrTag = (it.attrDeficitDelta || 0) < -0.5
                ? `<span class="attr-help-tag" tabindex="0" data-tip="Reduz seu déficit atual de atributos em ${Math.round(-it.attrDeficitDelta)} ponto(s)">Ajuda req.${esc(attrDeltaText)}</span>`
                : "";
              const craftTag = it.craftSummary
                ? `<span class="craft-tag">+Craft: ${esc(it.craftSummary)}</span>${it.craftIsRng ? `<span class="craft-rng-tag">Vaal (RNG)</span>` : ""}`
                : "";
              return `
                <tr>
                  <td class="item-cell">
                    <div class="item-title-row">
                      <strong>${esc(it.name)}</strong>
                      ${avail}
                    </div>
                    <div class="item-meta-row">${esc(it.typeLine)}${sellerMeta}</div>
                    ${(reqWarnTag || helpAttrTag || craftTag) ? `<div>${reqWarnTag}${helpAttrTag}${craftTag}</div>` : ""}
                    <div class="mods-line" title="${esc(allMods)}">${(it.mods || []).map(esc).join(" · ")}</div>
                  </td>
                  <td class="nowrap">${esc(it.priceStr)}${normSub}${craftCostSub}${goldSub}</td>
                  <td class="nowrap"><span class="tip" tabindex="0" data-tip="${esc(dpsTip)}">${fmtPct(it.mainDpsPct)}</span>${dpsSub}</td>
                  <td class="nowrap">${fmtPct(it.ehpPct)}${defSub}</td>
                  <td class="nowrap">${fmtDiff(it.lifeDiff)} <span class="small text-muted">(${fmtPct(it.lifePct)})</span></td>
                  <td class="nowrap">${fmtDiff(it.fireResDiff)} / ${fmtDiff(it.coldResDiff)} / ${fmtDiff(it.lightResDiff)}</td>
                  <td class="td-actions">
                    <button type="button" class="btn btn-ghost btn-sm" data-action="verify-one" data-slot="${esc(it.slot)}" data-id="${esc(it.id)}">Checar</button>
                    ${(it.directUrl || it.directTradeUrl)
                      ? `<a class="btn btn-secondary btn-sm" href="${esc(it.directUrl || it.directTradeUrl)}" target="_blank" rel="noopener" data-tip="Abre este anúncio direto no Trade sem gastar cota da API">Trade ↗</a>`
                      : `<button type="button" class="btn btn-secondary btn-sm" data-action="open-trade" data-slot="${esc(it.slot)}" data-id="${esc(it.id)}" data-tip="Abre diretamente este anúncio específico no site do Trade">Trade ↗</button>`}
                  </td>
                </tr>
              `;
            }).join("")}
          </tbody>
        </table>
      </div>
    `;
  }

  function findCandidate(slot, id) {
    const sr = state.results?.slots?.find(s => s.slot === slot);
    const hit = sr?.items?.find(i => i.id === id);
    if (hit) return { sr, it: hit };
    for (const c of state.results?.combos || []) {
      const ch = (c.selected || []).find(i => i.id === id && i.slot === slot);
      if (ch) return { sr: state.results?.slots?.find(s => s.slot === slot), it: ch };
    }
    return { sr: null, it: null };
  }

  function renderPendingTradeTab(win, itemName) {
    const doc = win.document;
    doc.title = "Buscando anúncio…";
    doc.body.textContent = "";
    const style = doc.createElement("style");
    style.textContent = "body{background:#0c0b0a;color:#ece7df;font-family:'Segoe UI',system-ui,sans-serif;display:grid;place-items:center;height:100vh;margin:0;text-align:center;padding:16px}";
    doc.head.appendChild(style);
    const msg = doc.createElement("p");
    msg.append("Localizando o anúncio exato de ");
    const strong = doc.createElement("strong");
    strong.textContent = itemName;
    msg.appendChild(strong);
    msg.append(" no Trade…");
    doc.body.appendChild(msg);
  }

  async function verifyOrOpenListing(slot, id, openInTab = false) {
    const { sr, it } = findCandidate(slot, id);
    if (!it) return;

    if (openInTab && it.directUrl && it.availabilityStatus !== "SOLD") {
      window.open(it.directUrl, "_blank", "noopener");
      return;
    }

    const verifyKey = `${slot}|${id}`;
    if (inFlightVerifies.has(verifyKey)) return;
    inFlightVerifies.add(verifyKey);

    const win = openInTab ? window.open("", "_blank") : null;
    if (win) renderPendingTradeTab(win, it.name);
    showToast(openInTab ? `Localizando anúncio exato de ${it.name}…` : `Verificando ${it.name}…`);

    try {
      const resp = await api("/api/trade/verify", {
        method: "POST",
        body: JSON.stringify({
          league: $("leagueInput").value.trim(),
          listingId: it.id,
          itemName: it.name,
          baseType: it.baseType || it.typeLine,
          typeLine: it.typeLine,
          rarity: it.rarity || "",
          ilvl: Number(it.ilvl) || 0,
          quality: Number(it.quality) || 0,
          sockets: Number(it.sockets) || 0,
          corrupted: Boolean(it.corrupted),
          category: sr?.tradeCategory || getSlotTradeCategory(slot),
          trader: it.trader,
          priceCurrency: it.priceCurrency || $("currencySelect").value,
          exactPrice: Number(it.priceAmount) || 0,
          maxPrice: Math.max(Number(it.priceAmount) || 1, Number($("maxPerSlotInput").value) || 2),
          status: $("statusSelect").value
        })
      });
      for (const s of state.results?.slots || []) {
        for (const x of s.items) {
          if (x.id === id) {
            x.availabilityStatus = resp.status;
            x.directUrl = resp.directUrl || null;
          }
        }
      }
      for (const c of state.results?.combos || []) {
        for (const x of c.selected || []) {
          if (x.id === id) {
            x.availabilityStatus = resp.status;
            x.directUrl = resp.directUrl || null;
          }
        }
      }
      if (state.results) renderCombosAndTabsOnly(state.results);

      if (resp.status === "AVAILABLE") {
        if (openInTab && resp.directUrl) {
          if (win && !win.closed) {
            try { win.opener = null; } catch {}
            win.location.href = resp.directUrl;
          } else {
            window.open(resp.directUrl, "_blank", "noopener");
          }
          showToast(resp.totalMatches === 1
            ? `Abrindo anúncio exato: ${it.name}`
            : `${it.name}: disponível (${resp.totalMatches} matches).`);
        } else {
          showToast(`${it.name}: disponível.`);
        }
      } else if (resp.status === "UNCONFIRMED") {
        if (openInTab && resp.directUrl) {
          if (win && !win.closed) {
            try { win.opener = null; } catch {}
            win.location.href = resp.directUrl;
          } else {
            window.open(resp.directUrl, "_blank", "noopener");
          }
          showToast(`Muitos anúncios parecidos (${resp.totalMatches}) — abrindo busca filtrada para localizar ${it.trader || it.name}.`, 6000);
        } else {
          showToast(`${it.name}: muitos anúncios parecidos (${resp.totalMatches}) — clique em "Trade ↗" para conferir na busca filtrada.`, 5000);
        }
      } else if (resp.status === "SOLD") {
        if (win && !win.closed) win.close();
        showToast(`${it.name} já foi vendido ou removido do Trade.`);
      } else {
        if (win && !win.closed) win.close();
        showToast(`Erro ao verificar: ${resp.error || "desconhecido"}`);
      }
    } catch (e) {
      if (win && !win.closed) win.close();
      showToast("Erro ao verificar: " + e.message);
    } finally {
      inFlightVerifies.delete(verifyKey);
      refreshRateLimitOnly();
    }
  }

  async function loadSelectedLocalBuild(silent = false) {
    const sourcePath = $("buildSourceSelect").value;
    const body = sourcePath ? { sourcePath } : {};
    $("loadLocalBtn").disabled = true;
    if (!silent) showToast("Carregando build…");
    try {
      state.build = await api("/api/build/load-local", { method: "POST", body: JSON.stringify(body) });
      clearResults();
      renderBuild();
      if (!silent) showToast(`Build carregada: ${state.build.characterName}`);
    } catch (e) {
      if (!silent) showToast("Erro: " + e.message, 5000);
      else $("buildEmpty").textContent = "Não foi possível carregar automaticamente: " + e.message;
    } finally {
      $("loadLocalBtn").disabled = false;
    }
  }

  function buildSearchPayload(slots, forceRefresh, onlyCache) {
    const allowArtificer = Boolean($("craftArtificerCheck")?.checked);
    const allowRunes = Boolean($("craftRunesCheck")?.checked);
    const allowSoulCores = Boolean($("craftSoulCoresCheck")?.checked);
    const allowQuality = Boolean($("craftQualityCheck")?.checked);
    const allowVaalSocket = Boolean($("craftVaalCheck")?.checked);
    const craftEnabled = allowArtificer || allowRunes || allowSoulCores || allowQuality || allowVaalSocket;
    return {
      league: $("leagueInput").value.trim(),
      maxLevelReq: Number($("maxLevelInput").value) || state.build.level,
      priceCurrency: $("currencySelect").value,
      maxPricePerSlot: Number($("maxPerSlotInput").value) || 2,
      totalBudget: Number($("totalBudgetInput").value) || 7,
      status: $("statusSelect").value,
      preset: state.preset,
      defenseFocus: $("defenseFocusSelect")?.value || "",
      slots,
      customStats: state.customStats,
      forceRefresh,
      onlyCache,
      allowAttrRespec: Boolean($("allowAttrRespecCheck")?.checked),
      craft: {
        enabled: craftEnabled,
        allowArtificer,
        allowRunes,
        allowSoulCores,
        allowQuality,
        allowVaalSocket
      }
    };
  }

  async function refreshSingleSlot(slot) {
    if (!state.build || !slot) return;
    $("searchBtn").disabled = true;
    $("optimizeCacheBtn").disabled = true;
    $("searchSpinner").classList.remove("hidden");
    $("searchStatus").textContent = `Atualizando ${getSlotLabel(slot)}…`;
    try {
      const res = await api("/api/search-evaluate", {
        method: "POST",
        body: JSON.stringify(buildSearchPayload([slot], true, false))
      });
      if (res.warnings?.length) {
        showToast(res.warnings[0], 5000);
      }
      const updatedSlot = res.slots?.[0];
      if (!updatedSlot) {
        showToast(`Nenhum anúncio retornado para ${getSlotLabel(slot)}.`);
        return;
      }
      if (state.results) {
        const idx = (state.results.slots || []).findIndex(s => s.slot === slot);
        if (idx >= 0) state.results.slots[idx] = updatedSlot;
        else state.results.slots.push(updatedSlot);
        const allSlots = state.results.slots.map(s => s.slot);
        try {
          const comboRes = await api("/api/search-evaluate", {
            method: "POST",
            body: JSON.stringify(buildSearchPayload(allSlots, false, true))
          });
          state.activeSlotTab = slot;
          renderResults(comboRes);
        } catch {
          state.activeSlotTab = slot;
          renderCombosAndTabsOnly(state.results);
        }
      } else {
        state.activeSlotTab = slot;
        renderResults(res);
      }
      showToast(`${getSlotLabel(slot)} atualizado (${updatedSlot.items.length} itens).`);
      $("searchStatus").textContent = `Slot ${getSlotLabel(slot)} atualizado às ${new Date().toLocaleTimeString("pt-BR")}`;
    } catch (e) {
      showToast("Erro ao atualizar slot: " + e.message, 5000);
      $("searchStatus").textContent = "";
    } finally {
      $("searchBtn").disabled = false;
      $("optimizeCacheBtn").disabled = false;
      $("searchSpinner").classList.add("hidden");
      refreshRateLimitOnly();
    }
  }

  async function runSearch(onlyCache = false) {
    if (!state.build) return showToast("Carregue uma build primeiro.");
    const slots = Array.from(document.querySelectorAll("#slotCheckboxes input:checked")).map(i => i.value);
    if (!slots.length) return showToast("Selecione pelo menos um slot em Filtros avançados.");

    $("searchBtn").disabled = true;
    $("optimizeCacheBtn").disabled = true;
    $("searchSpinner").classList.remove("hidden");
    $("searchStatus").textContent = onlyCache
      ? "Recalculando no cache…"
      : "Consultando o Trade e simulando no PoB2…";

    try {
      const res = await api("/api/search-evaluate", {
        method: "POST",
        body: JSON.stringify(buildSearchPayload(slots, false, onlyCache))
      });
      renderResults(res);
      $("searchStatus").textContent = `Atualizado às ${new Date().toLocaleTimeString("pt-BR")}${res.usedCompanion ? " · via extensão" : ""}`;
    } catch (e) {
      $("searchStatus").textContent = "";
      showToast("Erro: " + e.message, 5000);
    } finally {
      $("searchBtn").disabled = false;
      $("optimizeCacheBtn").disabled = false;
      $("searchSpinner").classList.add("hidden");
      refreshRateLimitOnly();
    }
  }

  $("loadLocalBtn").onclick = () => loadSelectedLocalBuild(false);
  $("currencySelect").onchange = updateCurrencyLabels;
  $("leagueInput").onchange = () => {
    const lg = $("leagueInput").value.trim();
    loadMarketCurrencies(lg);
    loadCraftingMarket(lg);
  };
  ["craftArtificerCheck", "craftRunesCheck", "craftSoulCoresCheck", "craftQualityCheck", "craftVaalCheck"].forEach(id => {
    const el = $(id);
    if (el) el.onchange = updateCraftSummary;
  });

  $("recalcBuildBtn").onclick = async () => {
    if (!state.build) return;
    const body = {
      mainSkillName: $("mainSkillSelect").value,
      secondarySkillName: $("secSkillSelect").value,
      enemyLevel: Number($("enemyLevelInput").value) || 0,
      league: $("leagueInput").value.trim()
    };
    try {
      state.build = await api("/api/build/recalc", { method: "POST", body: JSON.stringify(body) });
      renderBuild();
      showToast("Build recalculada.");
    } catch (e) { showToast("Erro: " + e.message, 5000); }
  };

  $("openXmlBtn").onclick = (e) => openModal("xmlModal", e.currentTarget);
  $("settingsBtn").onclick = (e) => openModal("settingsModal", e.currentTarget);
  document.querySelectorAll("[data-close]").forEach(b => {
    b.onclick = () => closeModal(b.dataset.close);
  });
  document.querySelectorAll(".modal").forEach(m => {
    m.addEventListener("click", (e) => {
      if (e.target === m) closeModal(m.id);
    });
  });

  $("xmlFileInput").onchange = async (e) => {
    const f = e.target.files?.[0];
    if (f) $("xmlTextarea").value = await f.text();
  };
  $("submitXmlBtn").onclick = async () => {
    const xml = $("xmlTextarea").value.trim();
    if (!xml) return showToast("Cole ou selecione um arquivo XML.");
    try {
      state.build = await api("/api/build/load-xml", { method: "POST", body: JSON.stringify({ xml, label: "XML Importado" }) });
      closeModal("xmlModal");
      clearResults();
      renderBuild();
      showToast("Build XML carregada.");
    } catch (e) { showToast("Erro no XML: " + e.message, 5000); }
  };

  $("saveSettingsBtn").onclick = async () => {
    try {
      await api("/api/settings", {
        method: "POST",
        body: JSON.stringify({
          poBInstallDir: $("cfgPoBDir").value.trim(),
          poBDocumentsDir: $("cfgPoBDocs").value.trim(),
          cacheMinutes: Number($("cfgCacheMin").value) || 20
        })
      });
      closeModal("settingsModal");
      showToast("Configurações salvas.");
      refreshStatus();
    } catch (e) { showToast("Erro ao salvar: " + e.message); }
  };

  async function checkForUpdates(manual = false) {
    const btn = $("updateBannerBtn");
    const chkBtn = $("checkUpdateBtn");
    if (manual && chkBtn) chkBtn.disabled = true;
    try {
      const info = await api(`/api/update/check${manual ? "?force=true" : ""}`);
      state.updateInfo = info;
      if (info.updateAvailable) {
        const sizeMb = info.assetSize > 0 ? ` (${(info.assetSize / 1048576).toFixed(1)} MB)` : "";
        btn.textContent = `Atualizar (v${info.latestVersion})`;
        btn.setAttribute("data-tip", info.canSelfUpdate
          ? `Nova versão disponível${sizeMb}. Clique para baixar e reiniciar automaticamente.`
          : "Nova versão disponível no GitHub. Clique para abrir a página de download.");
        btn.classList.remove("hidden");
        if (manual) showToast(`Nova versão disponível: v${info.latestVersion}`);
      } else {
        btn.classList.add("hidden");
        if (manual) {
          showToast(info.error
            ? `Não foi possível checar atualização: ${info.error}`
            : `Você já está na versão mais recente (${info.currentVersion}).`);
        }
      }
    } catch (e) {
      if (manual) showToast("Erro ao verificar atualização: " + e.message);
    } finally {
      if (manual && chkBtn) chkBtn.disabled = false;
    }
  }

  async function applyUpdate() {
    const info = state.updateInfo;
    if (!info || !info.updateAvailable) return;
    if (!info.canSelfUpdate) {
      if (info.releaseUrl) window.open(info.releaseUrl, "_blank", "noopener");
      return;
    }

    const btn = $("updateBannerBtn");
    const prevVersion = info.currentVersion;
    btn.disabled = true;
    btn.textContent = "Atualizando…";
    showToast(`Baixando v${info.latestVersion} e reiniciando o app…`, 15000);

    try {
      await api("/api/update/apply", { method: "POST" });
      const deadline = Date.now() + 45000;
      const poll = async () => {
        if (Date.now() > deadline) {
          btn.disabled = false;
          btn.textContent = `Atualizar (v${info.latestVersion})`;
          showToast("O app está reiniciando — atualize a página (F5) em alguns segundos.", 8000);
          return;
        }
        try {
          const st = await api("/api/status");
          if (st && st.appVersion && st.appVersion !== prevVersion) {
            window.location.reload();
            return;
          }
        } catch {}
        setTimeout(poll, 1200);
      };
      setTimeout(poll, 1800);
    } catch (e) {
      btn.disabled = false;
      btn.textContent = `Atualizar (v${info.latestVersion})`;
      showToast("Falha ao atualizar: " + e.message, 6000);
    }
  }

  $("clearCacheBtn").onclick = async () => {
    try {
      await api("/api/cache/clear", { method: "POST" });
      showToast("Cache limpo.");
    } catch (e) {
      showToast("Erro ao limpar cache: " + e.message);
    }
  };

  document.querySelectorAll("#presetPills .preset").forEach(btn => {
    btn.onclick = () => {
      document.querySelectorAll("#presetPills .preset").forEach(b => {
        b.classList.remove("active");
        b.setAttribute("aria-pressed", "false");
      });
      btn.classList.add("active");
      btn.setAttribute("aria-pressed", "true");
      state.preset = btn.dataset.preset;
    };
  });

  $("companionBadge").onclick = (e) => {
    refreshRateLimitOnly();
    openModal("settingsModal", e.currentTarget);
  };
  $("openExtFolderBtn").onclick = async () => {
    try {
      await api("/api/companion/open-folder", { method: "POST" });
      showToast("Pasta da extensão aberta no Explorer.");
    } catch (e) {
      showToast("Erro ao abrir pasta: " + e.message);
    }
  };
  $("updateBannerBtn").onclick = () => applyUpdate();
  $("checkUpdateBtn").onclick = () => checkForUpdates(true);
  $("searchBtn").onclick = () => runSearch(false);
  $("optimizeCacheBtn").onclick = () => runSearch(true);

  document.addEventListener("keydown", (e) => {
    if (e.key !== "Escape") return;
    hideFloatingTip();
    hideAttrPopover();
    closeStatDropdown();
    if (!$("xmlModal").classList.contains("hidden")) closeModal("xmlModal");
    if (!$("settingsModal").classList.contains("hidden")) closeModal("settingsModal");
  });

  document.addEventListener("click", (e) => {
    const el = e.target.closest?.("[data-action]");
    if (!el) return;
    const action = el.dataset.action;
    if (action === "select-slot") {
      selectSlotTab(el.dataset.slot);
    } else if (action === "refresh-slot") {
      refreshSingleSlot(el.dataset.slot);
    } else if (action === "verify-one") {
      verifyOrOpenListing(el.dataset.slot, el.dataset.id, false);
    } else if (action === "open-trade") {
      verifyOrOpenListing(el.dataset.slot, el.dataset.id, true);
    } else if (action === "remove-stat") {
      removeCustomStat(Number(el.dataset.idx));
    } else if (action === "add-preset") {
      const p = state.statPresets[Number(el.dataset.idx)];
      if (p) addCustomStat(p.id, p.text, p.defaultMin, p.defaultTarget);
    } else if (action === "add-search-stat") {
      const it = state.statSearchItems[Number(el.dataset.idx)];
      if (it) addCustomStat(it.id, it.text, 1, "ALL");
    }
  });

  document.addEventListener("change", (e) => {
    const el = e.target.closest?.("[data-stat-change]");
    if (!el) return;
    updateCustomStat(Number(el.dataset.statChange), el.dataset.field, el.value);
  });

  renderSlotCheckboxes();
  renderCustomStats();
  updateCraftSummary();
  initStatSearch();
  loadStatPresets();
  refreshStatus();
})();

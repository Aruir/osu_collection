// tosu 插件：osu_filter_sync 搜索面板
// tosu 覆盖层不把鼠标键盘给插件，所以在游戏里由 osu_filter_sync.exe 读取输入并转发过来（SSE 的 in 事件），
// 这里还原成普通的 DOM 事件；在浏览器里直接打开时用的就是浏览器自己的事件，两边走同一套控件代码。
{
    const $ = (id) => document.getElementById(id);
    // 只有真正显示在游戏画面里（tosu 覆盖层是 Electron）才走转发；tosu 控制台里的预览也是 iframe，不能算
    const framed = window.self !== window.top;
    const ingame = framed && navigator.userAgent.includes("Electron/");
    // 覆盖层页面被别的程序打开：OBS 直播源，或 tosu 4.5.2 及更早的旧式覆盖层（不是 Electron）。两种都用不了面板，
    // 不能把整个面板摊在画面上。tosu 控制台里的预览不在此列，照常显示
    const foreign = framed && !ingame && (() => {
        try { return window.top.location.pathname.startsWith("/api/ingame"); } catch { return true; }
    })();
    const folder = decodeURIComponent(location.pathname).split("/").filter((s) => s && !s.includes(".html")).pop() || "";

    let port = 24151;
    let showHint = true;
    let state = null;
    let lists = { keys: [], types: [], rc: [], dln: [] };
    let source = null;
    let retry = 0;
    const pointer = $("pointer");
    let place = null; // 插件在覆盖层里的位置 {left, top, scale}

    const el = (tag, cls, text) => {
        const e = document.createElement(tag);
        if (cls) e.className = cls;
        if (text != null) e.textContent = text;
        return e;
    };

    // ---- 发命令：一次只发一个，保证顺序；同一条件只留最新值 ----
    const queue = new Map();
    let sending = false;
    async function flush() {
        if (sending) return;
        sending = true;
        while (queue.size) {
            const [key, params] = queue.entries().next().value;
            queue.delete(key);
            try { await fetch(`http://127.0.0.1:${port}/cmd?${new URLSearchParams(params)}`, { method: "POST" }); } catch { queue.clear(); }
        }
        sending = false;
    }
    function send(params) {
        const key = params.op === "type" ? `type${params.v}${Math.random()}` : params.op + (params.row || "");
        queue.delete(key);
        queue.set(key, params);
        flush();
    }
    const set = (row, v) => send({ op: "set", row, v });

    // ---- 双滑块 ----
    let drag = null; // {slider, side}
    function makeSlider(name, minRow, maxRow, model) {
        const root = el("div", "slider");
        const text = el("span", "text");
        const track = el("div", "track");
        const fill = el("div", "fill");
        const thumbs = [el("div", "thumb"), el("div", "thumb")];
        track.append(fill, ...thumbs);
        root.append(el("span", "name", name), text, track);
        $("sliders").append(root);
        const s = { root, track, pos: [0, 1], n: 1, last: "", touched: 0 };

        s.show = () => {
            const [lo, hi] = s.pos;
            const pct = (p) => (s.n > 0 ? (p / s.n) * 100 : 0);
            thumbs[0].style.left = pct(lo) + "%";
            thumbs[1].style.left = pct(hi) + "%";
            fill.style.left = pct(lo) + "%";
            fill.style.right = 100 - pct(hi) + "%";
            const a = lo > 0 ? model.label(lo) : "";
            const b = hi < s.n ? model.label(hi) : "";
            text.textContent = a && b ? (a === b ? a : `${a} – ${b}`) : a ? `≥ ${a}` : b ? `≤ ${b}` : model.off?.() || "不限";
            text.classList.toggle("off", !a && !b);
        };
        s.update = () => {
            s.n = model.count();
            root.classList.toggle("disabled", s.n < 1);
            if (drag?.slider === s || Date.now() - s.touched < 600) return; // 正在拖或刚松手：以手上的位置为准，不被旧状态拉回去
            s.pos = model.read(s.n);
            s.last = s.pos.join();
            s.show();
        };
        // 两端 = 不限；只发有变化的一侧
        s.commit = () => {
            if (s.pos.join() === s.last) return;
            const [oldLo, oldHi] = s.last.split(",").map(Number);
            s.last = s.pos.join();
            s.touched = Date.now();
            const [lo, hi] = s.pos;
            if (lo !== oldLo) set(minRow, lo > 0 ? model.value(lo) : "");
            if (hi !== oldHi) set(maxRow, hi < s.n ? model.value(hi) : "");
        };
        s.at = (x) => {
            const r = track.getBoundingClientRect();
            return Math.round(Math.max(0, Math.min(1, (x - r.left) / r.width)) * s.n);
        };
        s.move = (side, p) => {
            const [lo, hi] = s.pos;
            s.pos = side === 0 ? [Math.max(0, Math.min(p, hi)), hi] : [lo, Math.min(s.n, Math.max(p, lo))];
            thumbs[0].classList.toggle("act", side === 0);
            thumbs[1].classList.toggle("act", side === 1);
            s.show();
            s.commit();
        };
        s.nearest = (x) => {
            const p = s.at(x);
            const [lo, hi] = s.pos;
            if (lo === hi) return p < lo || (p === lo && lo === s.n) ? 0 : 1;
            return Math.abs(p - lo) <= Math.abs(p - hi) ? 0 : 1;
        };
        track.addEventListener("pointerdown", (e) => {
            if (e.button) return;
            e.preventDefault();
            drag = { slider: s, side: s.nearest(e.clientX) };
            track.classList.add("drag");
            s.move(drag.side, s.at(e.clientX));
        });
        // 滚轮：微调离鼠标最近的一端
        track.addEventListener("wheel", (e) => {
            e.preventDefault();
            const side = s.nearest(e.clientX);
            s.move(side, s.pos[side] + (e.deltaY < 0 ? 1 : -1));
        }, { passive: false });
        return s;
    }
    window.addEventListener("pointermove", (e) => { if (drag) drag.slider.move(drag.side, drag.slider.at(e.clientX)); });
    const endDrag = () => {
        if (!drag) return;
        drag.slider.track.classList.remove("drag");
        drag = null;
    };
    window.addEventListener("pointerup", endDrag);
    window.addEventListener("pointercancel", endDrag);

    const numeric = (minRow, maxRow, step, max, fmt) => ({
        count: () => Math.round(max / step),
        label: (p) => fmt(p * step),
        value: (p) => String(Math.round(p * step * 100) / 100),
        read: (n) => [state.v[minRow], state.v[maxRow]].map((v, i) => (v == null ? (i ? n : 0) : Math.max(0, Math.min(n, Math.round(v / step))))),
    });
    // 难度：同一键数的难度由易到难排成一条；没选键数、列表里混着几种键数时没法排，先让人选键数
    const prefix = (s) => /^\((\d+)k\)\s*/i.exec(s)?.[1] || "";
    const difficulty = (list, minRow, maxRow) => {
        const items = () => (new Set(lists[list].map(prefix)).size > 1 ? [] : lists[list]);
        return {
            count: () => items().length - 1,
            label: (p) => (items()[p] || "").replace(/^\(\d+k\)\s*/i, ""),
            value: (p) => items()[p],
            off: () => (lists[list].length && !items().length ? state.v[minRow] || state.v[maxRow] || "先选键数" : ""),
            read: (n) => {
                const all = items();
                const lo = all.indexOf(state.v[minRow]);
                const hi = all.indexOf(state.v[maxRow]);
                return [Math.max(0, lo), hi < 0 ? Math.max(0, n) : hi];
            },
        };
    };
    const sliders = [
        makeSlider("Sunny 星数", "starMin", "starMax", numeric("starMin", "starMax", 0.1, 12, (v) => v.toFixed(1) + "★")),
        makeSlider("LN 占比", "lnMin", "lnMax", numeric("lnMin", "lnMax", 1, 100, (v) => v + "%")),
        makeSlider("常规难度", "rcMin", "rcMax", difficulty("rc", "rcMin", "rcMax")),
        makeSlider("LN 难度", "dlnMin", "dlnMax", difficulty("dln", "dlnMin", "dlnMax")),
    ];

    // ---- 标签 ----
    function chips(host, items, isOn, onClick) {
        const sig = JSON.stringify(items);
        if (host.dataset.sig !== sig) {
            host.dataset.sig = sig;
            host.replaceChildren(...items.map(([label, value]) => {
                const b = el("button", "chip", label);
                b.type = "button";
                b.dataset.v = value;
                b.onclick = () => onClick(value);
                return b;
            }));
        }
        for (const b of host.children) {
            const on = isOn(b.dataset.v);
            b.classList.toggle("on", on);
            b.setAttribute("aria-pressed", on);
        }
    }

    // ---- 搜索框 ----
    let typed = null; // 正在输入的内容；null = 没在输入，显示主程序里的值
    let typedAt = 0;
    const input = $("searchInput");
    function editSearch(v) {
        typed = v.slice(0, 200);
        typedAt = Date.now();
        set("search", typed);
        render();
    }
    function focusSearch(on) {
        if (!ingame) return;
        send({ op: "focus", v: on ? 1 : 0 });
        if (on) typed = typed ?? state?.v.search ?? "";
    }
    $("search").onclick = (e) => { if (e.target.id !== "searchClear") ingame ? focusSearch(true) : input.focus(); };
    $("searchClear").onclick = () => { input.value = ""; editSearch(""); };
    input.addEventListener("input", (e) => { if (!e.isComposing) editSearch(input.value); });
    input.addEventListener("compositionend", () => editSearch(input.value));
    $("close").onclick = () => send({ op: "open", v: 0 });
    $("hint").onclick = () => send({ op: "open", v: 1 });
    $("action").onclick = () => { typed = null; send({ op: state.ready ? "clear" : "scan" }); };

    // ---- 光标校准：对准两个十字，算出“游戏光标坐标 → 画面坐标”的换算 ----
    let points = [];
    let lastProblem = null;
    let problemAt = 0;
    const px = () => devicePixelRatio || 1; // 系统缩放不是 100% 时，1 个 CSS 像素对应多个画面像素
    function targetAt(i) {
        if (!i) return [40, 40];
        // 第二个点放在右下角，但不能超出游戏画面（窗口模式下插件可能有一部分在画面外）
        const w = Math.min(innerWidth, ((outerWidth || Infinity) / px() - place.left) / place.scale); // 刚加载时 outerWidth 可能是 0
        const h = Math.min(innerHeight, ((outerHeight || Infinity) / px() - place.top) / place.scale);
        return [Math.max(140, w - 40), Math.max(140, h - 40)];
    }
    function showTarget() {
        const [x, y] = targetAt(points.length);
        const mark = document.querySelector("#target i");
        mark.style.left = x + "px";
        mark.style.top = y + "px";
        $("step").textContent = points.length + 1;
    }
    $("calibrate").onclick = () => { points = []; send({ op: "calib", v: 1 }); };
    function calibratePoint(m) {
        if (!state?.calib || !place) return;
        const [x, y] = targetAt(points.length);
        points.push([m.rx, m.ry, (place.left + x * place.scale) * px(), (place.top + y * place.scale) * px()]);
        if (points.length < 2) { showTarget(); return; }
        send({ op: "calib", v: points.flat().join() });
        points = [];
    }

    // ---- 渲染 ----
    function render() {
        const s = state;
        const calib = ingame && !!s?.open && s.calib;
        $("target").hidden = !calib;
        if (calib) {
            showTarget();
            $("panel").hidden = $("hint").hidden = true;
            pointer.style.display = "none";
            reportRect();
            return;
        }
        points = [];
        const open = !!s && (s.open || !ingame);
        $("panel").hidden = !open;
        const hint = $("hint");
        // 用不了的原因只在游戏里提示 10 秒，之后不再挡画面（这时也不知道是否在打图）
        const problem = !s ? (ingame ? "搜索面板：请先运行 osu_filter_sync.exe" : "未连接：请先运行 osu_filter_sync.exe，并确认端口一致")
            : ingame && s.hooked === false ? "搜索面板：等待注入 osu!（需勾选「游戏内实时筛选」）" : "";
        if (problem !== lastProblem) {
            lastProblem = problem;
            problemAt = Date.now();
            if (problem) setTimeout(render, 10100);
        }
        const stale = problem && ingame && Date.now() - problemAt > 10000;
        hint.hidden = open || (ingame && (!showHint || s?.playing || stale));
        if (!open) {
            hint.replaceChildren(...(problem ? [problem] : [el("b", "", "搜索谱面"), ` ${s.hotkey}` + (s.lib ? " · " + s.lib : "")]));
            typed = null;
            reportRect();
            return;
        }
        $("close").hidden = !ingame;
        $("hits").textContent = s.hits.toLocaleString("en-US");
        $("total").textContent = s.ready ? `/ ${s.total.toLocaleString("en-US")} 个难度` : "还没有扫描";

        if (typed != null && !(ingame && s.typing) && Date.now() - typedAt > 800) typed = null;
        const q = typed ?? s.v.search;
        const st = $("searchText");
        st.hidden = !ingame;
        st.className = (q ? "" : "empty") + (s.typing ? " caret" : "");
        st.replaceChildren(el("span", "", q || (s.typing ? "" : "点这里搜索曲名、谱师")));
        $("search").classList.toggle("focus", ingame && s.typing);
        $("searchClear").hidden = !q;
        input.hidden = ingame;
        if (!ingame && document.activeElement !== input) input.value = s.v.search;

        $("filters").hidden = !s.ready;
        if (s.ready) {
            chips($("keys"), [["不限", 0], ...lists.keys.map((k) => [k + "K", k])], (v) => +v === s.v.keys, (v) => set("keys", v || ""));
            chips($("types"), [["不限", ""], ...lists.types.map((t) => [t, t])], (v) => (v ? s.v.types.includes(v) : !s.v.types.length), (v) => send({ op: "type", v }));
            for (const x of sliders) x.update();
        }
        const action = $("action");
        action.textContent = s.ready ? "清空全部条件" : s.busy ? "正在扫描…" : "扫描谱面";
        action.className = s.ready ? "" : "primary";
        const finding = ingame && s.cursor === "none" ? "正在识别游戏光标，请多晃动几下鼠标，再停一下" : "";
        $("msg").textContent = finding || s.msg || s.lib;
        $("msg").className = s.msg && !finding ? "" : "info";
        $("calibrate").hidden = !ingame || !!finding;
        $("cur").textContent = s.cur ? "当前：" + s.cur : "";
        reportRect();
    }

    // ---- 用户在 tosu 编辑模式里把框拖小时，整个面板等比缩小，不要被裁掉 ----
    function fit() {
        if (!ingame || $("panel").hidden) return;
        const p = $("panel");
        const k = Math.max(0.4, Math.min(1, innerWidth / 560, innerHeight / p.offsetHeight));
        p.style.transform = k < 1 ? `scale(${k})` : "";
    }

    // ---- 告诉主程序面板占了哪块屏幕（只有这块的点击会被拦下）----
    let sentRect = null;
    function reportRect() {
        if (!ingame) return;
        fit();
        const box = !$("panel").hidden ? $("panel") : !$("hint").hidden && state && !lastProblem ? $("hint") : null;
        let v = "";
        if (box && place) {
            const r = box.getBoundingClientRect();
            const w = Math.min(r.right, innerWidth) - r.left;
            const h = Math.min(r.bottom, innerHeight) - r.top;
            v = [place.left + r.left * place.scale, place.top + r.top * place.scale, w * place.scale, h * place.scale].map((n) => Math.round(n * px())).join();
        }
        if (v === sentRect) return;
        sentRect = v;
        send({ op: "rect", v, size: `${outerWidth},${outerHeight}` });
    }

    // ---- 把转发来的输入还原成 DOM 事件 ----
    let hovered = null;
    let downAt = null;
    function hover(target) {
        const h = target?.closest("button, #search, .track") || null;
        if (h === hovered) return;
        hovered?.classList.remove("hover");
        h?.classList.add("hover");
        hovered = h;
    }
    function onInput(m) {
        if (m.t === "k") {
            const cur = typed ?? state?.v.search ?? "";
            if (m.vk === 8) editSearch(m.ctrl ? "" : [...cur].slice(0, -1).join(""));
            else if (m.vk === 46) editSearch("");
            else if (m.v) editSearch(cur + m.v);
            return;
        }
        if (m.t === "c") { calibratePoint(m); return; }
        if (m.t === "b") return;
        if (m.t === "l" || !place) { pointer.style.display = "none"; hover(null); return; }
        const x = (m.x / px() - place.left) / place.scale;
        const y = (m.y / px() - place.top) / place.scale;
        pointer.removeAttribute("hidden");
        pointer.style.display = "";
        pointer.style.transform = `translate(${x - 2}px, ${y - 2}px)`;
        const target = document.elementFromPoint(x, y) || document.documentElement;
        const fire = (type, Cls = PointerEvent, extra = {}) => target.dispatchEvent(new Cls(type, { bubbles: true, cancelable: true, clientX: x, clientY: y, ...extra }));
        if (m.t === "m") { hover(target); fire("pointermove"); }
        else if (m.t === "d") {
            downAt = target;
            if (state?.typing && !target.closest("#search")) focusSearch(false);
            fire("pointerdown");
        } else if (m.t === "u") {
            fire("pointerup");
            const b = target.closest("button, #search");
            if (b && b === downAt?.closest("button, #search")) b.click();
            downAt = null;
        } else if (m.t === "w") {
            if (fire("wheel", WheelEvent, { deltaY: -m.d })) target.closest(".scroll")?.scrollBy(0, -m.d / 2);
        }
    }

    // ---- 连接 osu_filter_sync ----
    function connect() {
        clearTimeout(retry);
        if (source) source.close();
        sentRect = null;
        const src = source = new EventSource(`http://127.0.0.1:${port}/events?embed=${ingame ? 1 : 0}`);
        const on = (name, fn) => src.addEventListener(name, (e) => { try { fn(JSON.parse(e.data)); } catch (err) { console.error(name, err); } });
        on("state", (d) => {
            if (!d.open) pointer.style.display = "none";
            state = d;
            render();
        });
        on("lists", (d) => { lists = d; render(); });
        on("in", onInput);
        src.onerror = () => {
            state = null;
            pointer.style.display = "none";
            render();
            src.close(); // 浏览器对“连接被拒绝”可能不再自动重连，统一自己重连
            if (source === src) retry = setTimeout(connect, 2000);
        };
    }

    // ---- tosu：插件设置 + 自己在覆盖层里的位置 ----
    function socket(name, onMessage, every) {
        const path = encodeURI(name);
        const ws = new WebSocket(`ws://${location.host}/websocket/commands?l=${path}`);
        let timer = 0;
        const ask = () => ws.send(`getSettings:${path}:`);
        ws.onopen = () => { ask(); if (every) timer = setInterval(ask, every); };
        ws.onmessage = (e) => {
            try {
                const d = JSON.parse(e.data);
                if (["getSettings", "updateSettings"].includes(d.command) && d.message && typeof d.message === "object") onMessage(d.message);
            } catch { /* 不是设置消息 */ }
        };
        ws.onclose = () => { clearInterval(timer); setTimeout(() => socket(name, onMessage, every), 3000); };
    }
    function applySettings(m) {
        if (typeof m.showHint === "boolean") showHint = m.showHint;
        const p = Number(m.port);
        if (Number.isInteger(p) && p > 0 && p < 65536 && p !== port) { port = p; connect(); }
        render();
    }
    // 当前配置方案里本插件的那一项（新旧版 tosu 的层级不同，都从 overlays 数组里找）
    function applyPlace(m) {
        const profiles = Array.isArray(m.profiles) ? m.profiles : [m];
        const p = profiles.find((x) => x.id === m.ingame_profile) || profiles[0];
        const o = (p?.overlays || []).find((x) => x.folderName === folder);
        const next = o ? { left: +o.left || 0, top: +o.top || 0, scale: +o.scale || 1 } : null;
        if (JSON.stringify(next) === JSON.stringify(place)) return;
        place = next;
        reportRect();
    }

    if (foreign) {
        // OBS 里什么都不显示；旧版 tosu 提示一次
        if (!window.obsstudio && !navigator.userAgent.includes("OBS/")) {
            $("hint").textContent = "搜索面板需要 tosu 4.8.0 或更新的版本，请更新 tosu";
            $("hint").hidden = false;
            setTimeout(() => { $("hint").hidden = true; }, 15000);
        }
    } else {
        document.body.classList.add(ingame ? "ingame" : "page");
        window.addEventListener("resize", reportRect);
        new ResizeObserver(reportRect).observe($("panel"));
        render();
        connect();
        socket(folder, applySettings);
        if (ingame) socket("__ingame__", applyPlace, 2000);
    }
}

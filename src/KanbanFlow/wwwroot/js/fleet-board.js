const stores = new WeakMap();

function reducedMotion() {
    return window.matchMedia && window.matchMedia("(prefers-reduced-motion: reduce)").matches;
}

function tiles(root) {
    return [...root.querySelectorAll("[data-flip-id]")];
}

function snapshot(root) {
    const map = new Map();
    for (const el of tiles(root)) {
        const id = el.getAttribute("data-flip-id");
        if (!id) continue;
        const rect = el.getBoundingClientRect();
        map.set(id, { x: rect.left, y: rect.top, w: rect.width, h: rect.height });
    }
    return map;
}

export function capture(root) {
    if (!root) return;
    stores.set(root, snapshot(root));
}

export function play(root, durationMs) {
    if (!root) return;
    const first = stores.get(root) ?? new Map();
    const last = snapshot(root);
    stores.set(root, last);
    if (reducedMotion()) return;

    const duration = Math.max(180, durationMs || 340);
    const seen = new Set();
    for (const el of tiles(root)) {
        const id = el.getAttribute("data-flip-id");
        if (!id) continue;
        seen.add(id);
        const from = first.get(id);
        const to = last.get(id);
        if (!to) continue;
        if (el.classList.contains("leaving")) {
            el.animate(
                [
                    { opacity: 1, transform: "scale(1)" },
                    { opacity: 0, transform: "scale(0.96)" }
                ],
                { duration, easing: "cubic-bezier(.2,.8,.2,1)" }
            );
            continue;
        }
        if (!from) {
            el.animate(
                [
                    { opacity: 0, transform: "scale(0.96)" },
                    { opacity: 1, transform: "scale(1)" }
                ],
                { duration, easing: "cubic-bezier(.2,.8,.2,1)" }
            );
            continue;
        }
        const dx = from.x - to.x;
        const dy = from.y - to.y;
        if (Math.abs(dx) < 0.5 && Math.abs(dy) < 0.5) continue;
        el.animate(
            [
                { transform: `translate(${dx}px, ${dy}px)` },
                { transform: "translate(0, 0)" }
            ],
            { duration, easing: "cubic-bezier(.2,.8,.2,1)" }
        );
    }
}

export function bindPreviewFallbacks(root) {
    if (!root) return;
    for (const img of root.querySelectorAll(".preview img")) {
        img.onload = () => {
            img.hidden = false;
            img.style.display = "";
            const host = img.parentElement;
            if (!host) return;
            for (const node of host.querySelectorAll("pre, p")) node.hidden = true;
        };
        img.onerror = () => {
            img.hidden = true;
            img.style.display = "none";
            const host = img.parentElement;
            if (!host) return;
            for (const node of host.querySelectorAll("pre, p")) node.hidden = false;
            if (!host.querySelector("pre, p")) {
                const fallback = document.createElement("pre");
                fallback.textContent = img.getAttribute("data-preview-fallback") || "No terminal output or heartbeat status yet";
                host.appendChild(fallback);
            }
        };
        if (img.complete && img.naturalWidth > 0) img.onload();
    }
}

export function scrollStrip(root, direction) {
    const row = root?.querySelector("[data-testid='fleet-live-row']");
    if (!row) return;
    const delta = Math.max(180, Math.floor(row.clientWidth * 0.8)) * (direction < 0 ? -1 : 1);
    row.scrollBy({ left: delta, behavior: reducedMotion() ? "auto" : "smooth" });
}

const orgObservers = new WeakMap();

export function fitOrg(root, requested, preserveScroll) {
    const org = root?.querySelector("[data-testid='fleet-org-chart']");
    const tree = org?.querySelector(".tree");
    if (!org || !tree) return 1;

    const savedScroll = org.scrollLeft;
    tree.style.zoom = "1";
    tree.style.transform = "";
    const panel = org.closest(".org-panel") ?? org;
    const available = Math.max(160, (panel.clientWidth || org.clientWidth) - 8);
    const needed = Math.max(tree.scrollWidth, 1);
    const fit = needed > available ? Math.max(0.2, available / needed) : 1;
    const scale = typeof requested === "number" && Number.isFinite(requested)
        ? Math.min(1.6, Math.max(0.2, requested))
        : fit;
    tree.style.zoom = String(scale);
    org.dataset.scale = String(scale);
    org.dataset.zoomMode = typeof requested === "number" ? "manual" : "fit";
    org.scrollLeft = preserveScroll === true
        ? savedScroll
        : (org.scrollWidth > org.clientWidth + 1
            ? 0
            : Math.max(0, (org.scrollWidth - org.clientWidth) / 2));

    if (!orgObservers.has(org) && typeof ResizeObserver === "function") {
        const observer = new ResizeObserver(() => {
            if (org.dataset.fitting === "1") return;
            org.dataset.fitting = "1";
            const scale = org.dataset.scale;
            if (org.dataset.zoomMode === "fit") fitOrg(root, null, true);
            else if (scale) fitOrg(root, Number(scale), true);
            delete org.dataset.fitting;
        });
        observer.observe(org);
        orgObservers.set(org, observer);
    }
    return scale;
}

export function preload(src) {
    if (!src) return Promise.resolve(false);
    return new Promise((resolve) => {
        const image = new Image();
        image.onload = () => resolve(true);
        image.onerror = () => resolve(false);
        image.src = src;
    });
}

export function prefersReducedMotion() {
    return reducedMotion();
}

export function focusCard(root, cardId) {
    if (!root || !cardId) return false;
    const tile = root.querySelector(`[data-testid="fleet-tile-${cardId}"]`);
    const queued = root.querySelector(`[data-testid="fleet-queue-item-${cardId}"]`);
    const el = tile || queued;
    if (!el) return false;
    root.querySelectorAll(".fleet-focus").forEach(node => node.classList.remove("fleet-focus"));
    el.classList.add("fleet-focus");
    el.scrollIntoView({ block: "center", inline: "nearest" });
    if (!el.hasAttribute("tabindex")) el.setAttribute("tabindex", "-1");
    el.focus({ preventScroll: true });
    return true;
}

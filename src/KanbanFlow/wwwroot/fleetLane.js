let listeners;

export function listen(component) {
    stop();
    listeners = new AbortController();
    const options = { signal: listeners.signal };
    window.addEventListener("popstate", () => component.invokeMethodAsync("DismissAsync"), options);
    window.addEventListener("keydown", event => {
        if (event.key === "Escape" && !event.target.closest?.("dialog.worker-sheet[open]") && document.getElementById("fleet-lane-heading")) {
            event.preventDefault();
            component.invokeMethodAsync("EscapeAsync");
        }
    }, options);
    const query = new URLSearchParams(location.search);
    if (!query.has("lane")) return null;
    const key = [query.get("machine") ?? "", query.get("lane")];
    const project = location.pathname.startsWith("/project/") ? location.pathname.split("/").pop()
        : location.pathname === "/fleet" ? query.get("project") : null;
    // A directly loaded link needs a map entry to return to as well.
    history.replaceState(history.state, "", project ? "/project/" + project + "?view=fleet" : "/fleet");
    show(...key, project, false);
    return key;
}

export function show(machine, lane, project, replace) {
    const query = new URLSearchParams({ lane });
    if (machine) query.set("machine", machine);
    if (project) query.set("project", project);
    const url = "/fleet?" + query;
    // Keep the project map mounted while the nonmodal drawer is visible.
    if (replace) history.replaceState(history.state, "", url);
    else history.pushState(history.state, "", url);
}

export function back() { history.back(); }
export function restore(id) { document.getElementById(id)?.focus(); }
export function stop() { listeners?.abort(); }

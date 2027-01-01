let listeners;

export function listen(component) {
    stop();
    listeners = new AbortController();
    const options = { signal: listeners.signal };
    window.addEventListener("popstate", () => component.invokeMethodAsync("DismissAsync"), options);
    window.addEventListener("keydown", event => {
        if (event.key === "Escape" && document.getElementById("fleet-lane-heading")) {
            event.preventDefault();
            component.invokeMethodAsync("EscapeAsync");
        }
    }, options);
    const query = new URLSearchParams(location.search);
    if (!query.has("lane") || !query.has("machine")) return null;
    const key = [query.get("machine"), query.get("lane")];
    const project = location.pathname.split("/").pop();
    // A directly loaded link needs a map entry to return to as well.
    history.replaceState(history.state, "", "/project/" + project + "?view=fleet");
    show(...key, project, false);
    return key;
}

export function show(machine, lane, project, replace) {
    const url = "/fleet?" + new URLSearchParams({ lane, machine, project });
    // Keep the project map mounted while the nonmodal drawer is visible.
    if (replace) history.replaceState(history.state, "", url);
    else history.pushState(history.state, "", url);
}

export function back() { history.back(); }
export function restore(id) { document.getElementById(id)?.focus(); }
export function stop() { listeners?.abort(); }

import test from "node:test";
import assert from "node:assert/strict";
import { listen, stop } from "../src/KanbanFlow/wwwroot/fleetLane.js";

function load(search) {
    const entries = [];
    globalThis.window = new EventTarget();
    globalThis.location = new URL("https://example.org/fleet" + search);
    globalThis.history = {
        replaceState: (_, __, url) => entries[0] = url,
        pushState: (_, __, url) => entries.push(url)
    };
    const key = listen({});
    stop();
    return { key, entries };
}

test("lane-only links reach the server for machine resolution", () => {
    const { key, entries } = load("?lane=codex-3");
    assert.deepEqual(key, ["", "codex-3"]);
    assert.deepEqual(entries, ["/fleet", "/fleet?lane=codex-3"]);
});

test("reloading a project drawer keeps the project map as the Back destination", () => {
    const link = "/fleet?lane=codex-3&machine=pc%3ADesk&project=10";
    assert.deepEqual(load(new URL(link, "https://example.org").search).entries,
        ["/project/10?view=fleet", link]);
});

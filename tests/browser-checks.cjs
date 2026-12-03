const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const data = {};
const marker = "test-token";
const markerUrl = "chrome-extension://test/marker.html#" + marker;
const savedTabs = [
    { id: 12, index: 2, url: "https://example.org/c", pinned: false, active: false, groupId: 4 },
    { id: 10, index: 0, url: "edge://newtab/", pinned: true, active: true, groupId: -1 },
    { id: 11, index: 1, url: "https://example.org/b", pinned: false, active: false, groupId: 4 }
];

const calls = [];
let mode = "capture";
const event = { addListener() {} };
const url = path => "chrome-extension://test/" + path;
const chrome = {
    runtime: { getURL: url, onStartup: event, onInstalled: event, onMessage: event },
    alarms: { create() {}, onAlarm: event },
    storage: { session: {
        get: async key => Object.hasOwn(data, key) ? { [key]: data[key] } : {},
        set: async value => Object.assign(data, value),
        remove: async key => delete data[key]
    } },
    windows: {
        getAll: async () => [],
        get: async id => ({ id, type: "normal", tabs: (mode === "capture" ? savedTabs : [{ id: 15, url: markerUrl }]).slice() }),
        create: async options => { calls.push(["window", options.url]); return { id: 8 }; },
        onCreated: event,
        onRemoved: event
    },
    tabs: {
        create: async options => { calls.push(["tab", options.url, options.pinned]); return { id: calls.length }; },
        group: async options => { calls.push(["group", ...options.tabIds]); return 73; },
        update: async id => calls.push(["active", id]),
        remove: async id => calls.push(["remove", id])
    },
    tabGroups: {
        get: async id => ({ id, title: "Work", color: "blue", collapsed: true, windowId: 5 }),
        update: async (id, value) => calls.push(["group options", id, value])
    }
};

async function main() {
    const context = vm.createContext({ chrome });
    vm.runInContext(fs.readFileSync("browser/background.js", "utf8"), context);
    const execute = vm.runInContext("execute", context);
    const result = await execute({ action: "capture", window: 5 });
    assert.deepEqual(Array.from(result.content.tabs, tab => tab.url),
        ["windows-sessions:new-tab", "https://example.org/b", "https://example.org/c"]);
    savedTabs[0].url = "chrome://settings/";
    await assert.rejects(execute({ action: "capture", window: 5 }), /cannot be restored/);
    savedTabs[0].url = "https://example.org/c";

    mode = "restore";
    await execute({ action: "prepare", key: "snapshot", marker });
    await execute({ action: "populate", key: "snapshot", marker, window: 8, content: result.content });
    assert.equal(calls[0][1], markerUrl);
    assert.deepEqual(calls[1], ["tab", undefined, true]);
    assert.deepEqual(calls[4], ["group", 3, 4]);
    assert.equal(calls.at(-1)[2].collapsed, true);
    assert.equal(data.snapshot.complete, true);
    assert.equal((await execute({ action: "prepare", key: "snapshot", marker })).existing, true);
    console.log("PASS Browser tab ordering, unsupported URL guard, grouping, and restore retry");
}

main().catch(error => { console.error(error); process.exitCode = 1; });

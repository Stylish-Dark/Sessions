const host = "com.windows_sessions.browser";
let connection;

let profilePromise;

function profileId() {
    profilePromise ??= (async () => {
        let { profile } = await chrome.storage.local.get("profile");
        if (!profile) {
            profile = crypto.randomUUID();
            await chrome.storage.local.set({ profile });
        }
        return profile;
    })();
    return profilePromise;
}

async function hasWindows() {
    return (await chrome.windows.getAll({ windowTypes: ["normal"] })).some(window => !window.incognito);
}

async function connect(force = false) {
    if (connection || (!force && !await hasWindows())) return;
    const profile = await profileId();
    if (connection) return;
    const port = chrome.runtime.connectNative(host);
    connection = port;
    port.onDisconnect.addListener(() => {
        void chrome.runtime.lastError;
        if (connection === port) connection = undefined;
    });
    port.onMessage.addListener(async command => {
        let reply;
        try { reply = await execute(command); }
        catch (error) { reply = { error: error.message }; }
        if (connection === port) port.postMessage(reply);
    });
    port.postMessage({ kind: "ready", profile });
}

const markerUrl = marker => chrome.runtime.getURL("marker.html") + "#" + marker;

async function markerTab(window, marker) {
    const info = await chrome.windows.get(window, { populate: true });
    if (info.incognito || info.type !== "normal")
        throw new Error("This browser window cannot be restored.");
    const tab = info.tabs.find(t => (t.pendingUrl || t.url) === markerUrl(marker));
    if (!tab) throw new Error("The temporary restore tab is missing.");
    return { tab, info };
}

async function execute(command) {
    switch (command.action) {
        case "capture":
            return capture(command.window);
        case "track": {
            await capture(command.window);
            await chrome.storage.session.set({ [command.key]: { id: command.window, complete: true } });
            return { ok: true };
        }
        case "prepare":
            return prepare(command);
        case "populate":
            return populate(command);
        case "cancel": {
            const { info } = await markerTab(command.window, command.marker);
            if (info.tabs.length === 1) await chrome.windows.remove(command.window);
            return { ok: true };
        }
        default:
            throw new Error("Unsupported browser operation.");
    }
}

function storedUrl(url) {
    if (/^(chrome|edge|opera):\/\/(newtab|startpage)\/?$/i.test(url || ""))
        return "windows-sessions:new-tab";
    return url;
}

async function capture(window) {
    const info = await chrome.windows.get(window, { populate: true });
    if (info.incognito || info.type !== "normal")
        throw new Error("Only ordinary browser windows can be saved.");

    const tabs = info.tabs.sort((a, b) => a.index - b.index).map(tab => ({
        url: storedUrl(tab.pendingUrl || tab.url),
        pinned: tab.pinned,
        active: tab.active,
        group: tab.groupId ?? -1
    }));
    if (tabs.some(tab => !tab.url || !/^(https?:\/\/|about:blank$|windows-sessions:new-tab$)/i.test(tab.url)))
        throw new Error("This window has internal, temporary or local tabs that cannot be restored. Move them to another desktop.");

    const ids = [...new Set(tabs.map(tab => tab.group).filter(group => group !== -1))];
    const groups = await Promise.all(ids.map(async id => {
        const group = await chrome.tabGroups.get(id);
        if (group.windowId !== window) throw new Error("A browser tab group changed during capture.");
        return { id, title: group.title || "", color: group.color, collapsed: group.collapsed };
    }));
    return { content: { tabs, groups } };
}

async function prepare({ key, marker }) {
    const stored = await chrome.storage.session.get(key);
    if (stored[key] !== undefined) {
        try {
            const known = await chrome.windows.get(stored[key].id, { populate: true });
            if (!stored[key].complete) {
                if (known.tabs.length !== 1 || known.tabs[0].url !== markerUrl(stored[key].marker))
                    throw new Error("A previous restore left tabs open. Close that incomplete browser window before retrying.");
                await chrome.windows.remove(known.id);
            } else {
                return { window: known.id, existing: true };
            }
        } catch (error) {
            if (!String(error.message).includes("No window with id")) throw error;
        }
        await chrome.storage.session.remove(key);
    }
    const info = await chrome.windows.create({ url: markerUrl(marker), focused: true, type: "normal" });
    await chrome.storage.session.set({ [key]: { id: info.id, marker, complete: false } });
    return { window: info.id, existing: false };
}

async function populate({ window, key, marker, content }) {
    const { tab: placeholder, info } = await markerTab(window, marker);
    if (info.tabs.length !== 1) throw new Error("The new browser window already contains other tabs.");

    const ids = [];
    for (const tab of content.tabs) {
        const options = { windowId: window, active: false, pinned: tab.pinned };
        if (tab.url !== "windows-sessions:new-tab") options.url = tab.url;
        const created = await chrome.tabs.create(options);
        ids.push(created.id);
    }
    const restoredGroups = [];
    for (const group of content.groups) {
        const tabIds = ids.filter((_, index) => content.tabs[index].group === group.id);
        const groupId = await chrome.tabs.group({ tabIds, createProperties: { windowId: window } });
        await chrome.tabGroups.update(groupId, { title: group.title, color: group.color });
        restoredGroups.push({ id: groupId, collapsed: group.collapsed });
    }

    await chrome.tabs.update(ids[content.tabs.findIndex(tab => tab.active)], { active: true });
    await chrome.tabs.remove(placeholder.id);
    for (const group of restoredGroups) {
        if (group.collapsed) await chrome.tabGroups.update(group.id, { collapsed: true });
    }
    await chrome.storage.session.set({ [key]: { id: window, complete: true } });
    return { ok: true };
}

chrome.runtime.onStartup.addListener(() => { void connect(true); });
chrome.runtime.onInstalled.addListener(() => { void connect(); });
chrome.windows.onCreated.addListener(() => { void connect(); });
chrome.windows.onRemoved.addListener(async id => {
    // Restore IDs are session-local. Discard records when the associated window closes.
    const saved = await chrome.storage.session.get(null);
    const keys = Object.keys(saved).filter(key => saved[key].id === id);
    if (keys.length) await chrome.storage.session.remove(keys);
    // A native port must not keep a windowless profile alive.
    if (connection && !await hasWindows()) connection.disconnect();
});
chrome.alarms.onAlarm.addListener(alarm => { if (alarm.name === "windows-sessions") void connect(); });
chrome.runtime.onMessage.addListener((message, _, reply) => {
    if (message?.action !== "profile") return false;
    profileId().then(async profile => { await connect(true); reply({ profile }); }, () => reply({}));
    return true;
});
chrome.alarms.create("windows-sessions", { periodInMinutes: 0.5 });
void connect();

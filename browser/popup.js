const directory = document.querySelector("#directory");
const status = document.querySelector("#status");
const button = document.querySelector("button");
chrome.storage.local.get("directory").then(data => { directory.value = data.directory || ""; });

document.querySelector("form").addEventListener("submit", async event => {
    event.preventDefault();
    button.disabled = true;
    status.textContent = "Linking…";
    try {
        const value = directory.value.trim();
        if (!/^[A-Za-z0-9 _-]*$/.test(value))
            throw new Error("Enter the folder name only, such as Profile 1.");
        const { id, incognito, type } = await chrome.windows.getCurrent();
        if (incognito || type !== "normal") throw new Error("Use a regular browser window.");
        const { profile } = await chrome.runtime.sendMessage({ action: "profile" });
        const result = await chrome.runtime.sendNativeMessage("com.windows_sessions.browser", {
            kind: "map", profile, window: id, directory: value
        });
        if (!result?.ok) throw new Error(result?.error || "The browser window could not be linked.");
        await chrome.storage.local.set({ directory: value });
        status.textContent = "Window linked.";
    } catch (error) {
        status.textContent = error.message;
    } finally {
        button.disabled = false;
    }
});

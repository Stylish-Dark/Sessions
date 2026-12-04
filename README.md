# Windows Sessions

Windows Sessions saves native Windows 11 desktops so their working environments can be closed and reopened later. This is a developer preview. Start with disposable Explorer windows on a separate desktop.

## Run

Use the Windows x64 preview build on Windows 11 24H2 or 25H2 (build 26100 or 26200). Extract the ZIP and run `WindowsSessions.exe`. The bundle includes .NET. No administrator privileges are required.

- **New** creates and opens a real Windows virtual desktop. Existing Task View and shortcuts still work.
- **Save** writes the desktop name, position in Task View, along with supported Explorer folders, browser tabs and window placement to local storage.
- **Save & Close** commits the snapshot first. It requests ordinary window closure, checks for remaining windows, then removes the native desktop.
- **Open** switches to an open desktop or recreates a saved desktop. **Retry Restore** fills in missing folders after an interrupted close or restore. A row's context menu exposes **Restore Last Save** for a desktop that stayed open.
- **Suspend / Resume** pauses eligible window processes on another desktop and releases them when you switch back to it, click Resume, or exit the utility. It requires no browser setup or saved snapshot. Processes with windows on multiple desktops, pinned windows, Windows shell processes, and processes without an identifiable window stay running. Suspension targets CPU activity. It keeps the process state in memory.
- **Rename** updates the native desktop or saved name. **Delete Save** removes the saved entry from the current catalog. Closing the utility window hides it in the system tray.

## Current scope

Explorer support covers windows with one confirmed tab on a drive-letter folder. Additional Explorer tabs, open editor documents, Firefox and terminals are pending for Save & Close. An unrecognized window or unlinked browser in the selected desktop blocks Save & Close before any window is closed. Pinned windows remain independent. Desktop operations and restoration still need interactive Windows testing.

Saved state is stored under `%LOCALAPPDATA%\Windows Sessions`. The local catalog keeps its previous readable generation. Recovery after an interrupted close or restore never repeats a shutdown automatically.

### Browser setup

This preview includes a Chromium extension and a local native-messaging bridge. Chrome and Edge use the documented host registration. Opera's host registration and workspace behavior still need an installed-browser check.

1. Extract the entire ZIP to the folder where you will keep the utility. Start `WindowsSessions.exe`.
2. Right-click the Windows Sessions tray icon and select **Browser Setup**. It registers the extracted executable as a per-user host. Repeat if you move the executable.
3. In `chrome://extensions`, `edge://extensions` or `opera://extensions`, enable Developer mode and load the extracted `browser` folder as an unpacked extension. Do this in each profile you want to use.
4. In each browser window you want captured, click the Windows Sessions extension and choose **Link this browser window**. Set the optional folder name for a non-default profile, such as `Profile 1`. The mapping uses the browser's native window handle and lasts while Windows Sessions is running. A window restored by Windows Sessions is linked automatically.
5. Save or use **Save & Close** in Windows Sessions. Reopen the session with **Open**. If an installed browser fails to start the right profile without a window, open that profile normally, let its extension reconnect, then use **Retry Restore**.

The extension captures web tab addresses, order, pinned/active tabs, and group names, colors and collapse state when the browser makes them available. Web addresses are stored locally in the session catalog. Internal pages beyond ordinary new tabs, private windows and local pages are blocked. Web content reloads on reopen. Page drafts, navigation history, Opera workspace assignments and downloads in progress are outside the snapshot. Save & Close requests normal window closure and honors a browser window that remains open. Shared browser processes and browser-owned background mode can keep running after a session closes.

## Build and checks

Requires .NET 8 SDK. The normal preview build is Windows x64.

```powershell
dotnet run --project tests/StoreChecks.csproj -c Release
node tests/browser-checks.cjs
dotnet publish src/WindowsSessions.csproj -c Release -r win-x64 --self-contained true -p:UseAppHost=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o output/win-x64
```

### Interactive Windows test

1. Use a fresh desktop and open two File Explorer windows, each with one ordinary folder. Keep another Explorer window on a different desktop.
2. Save & Close the test desktop. Confirm it disappears from Task View and the other desktop's window stays open.
3. Quit Windows Sessions from the tray, restart Windows, then reopen the saved session. Compare the restored folders, placement, name and Task View position.
4. Repeat with an unsaved document, unlinked browser or a second Explorer tab on the test desktop. Confirm a blocker is reported and none of the session's windows close.
5. Remove a saved folder before reopening. Confirm the UI reports incomplete restoration, retains the saved entry and can retry without duplicating existing matched folders.
6. Link a Chrome or Edge window on each of two desktops, using the same profile. Save & Close one desktop with pinned and grouped tabs. Confirm the other desktop's browser stays open, then reopen and compare the tabs and groups. For Opera, start by checking host registration and retry after switching profiles. Repeat after the browser is fully exited and after restarting Windows.
7. Repeat after changing display topology and across the targeted Windows builds. Record the exact OS build, Explorer version and which cases pass.

### Interactive suspension test

1. Open a standalone application on Desktop 2 and leave Desktop 1 active. Select Desktop 2 and click **Suspend**. In Task Manager or Process Explorer, confirm the application stops using CPU.
2. Click **Resume**. Repeat, then switch to Desktop 2 with Win+Ctrl+Right and confirm it resumes automatically.
3. Put windows that share one process on both desktops and repeat. The shared process should remain running while an unrelated eligible process on Desktop 2 suspends.
4. Suspend a test application again, then close the utility via its tray **Exit** command. Also test terminating the utility in Task Manager. Windows should release the process state object in both cases and resume the suspended application. Do not use unsaved work as the test case.

The private desktop COM declarations were adapted from MScholtes/VirtualDesktop at revision `a725cbd3cdb9e977678eeaf034a7cc96d2e74bc6`. See `THIRD-PARTY-NOTICES.txt`.

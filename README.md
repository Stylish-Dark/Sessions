# Windows Sessions

Windows Sessions saves native Windows 11 desktops so their working environments can be closed and reopened later. This is the first developer preview. Start with disposable Explorer windows on a separate desktop.

## Run

Use the Windows x64 preview build on Windows 11 24H2 or 25H2 (build 26100 or 26200). Extract the ZIP and run `WindowsSessions.exe`. The bundle includes .NET. No administrator privileges are required.

- **New** creates and opens a real Windows virtual desktop. Existing Task View and shortcuts still work.
- **Save** writes the desktop name, position in Task View, and supported Explorer folders and window placements to local storage.
- **Save & Close** commits the snapshot first. It requests ordinary window closure, checks for remaining windows, then removes the native desktop.
- **Open** switches to an open desktop or recreates a saved desktop. **Retry Restore** fills in missing folders after an interrupted close or restore. A row's context menu exposes **Restore Last Save** for a desktop that stayed open.
- **Rename** updates the native desktop or saved name. **Delete Save** removes the saved entry from the current catalog. Closing the utility window hides it in the system tray.

## Current scope

The first state adapter targets File Explorer windows with one confirmed tab on a drive-letter folder. If Windows does not expose enough information to prove this, or any unsupported window belongs to the desktop, Save & Close stops before closing anything. Browser windows, additional Explorer tabs, open editor documents, terminals and suspension are still pending. Pinned windows remain independent. Desktop removal and folder placement depend on the Explorer build and are pending interactive verification.

Saved state is stored under `%LOCALAPPDATA%\Windows Sessions`. The local catalog keeps its previous readable generation. If a close or restore is interrupted, no shutdown is replayed automatically. Explorer runs in shared shell processes. The utility requests scoped window closure and leaves those processes running.

## Build and checks

Requires .NET 8 SDK. The normal preview build is Windows x64.

```powershell
dotnet run --project tests/StoreChecks.csproj -c Release
dotnet publish src/WindowsSessions.csproj -c Release -r win-x64 --self-contained true -p:UseAppHost=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o output/win-x64
```

### Interactive Windows test

1. Use a fresh desktop and open two File Explorer windows, each with one ordinary folder. Keep another Explorer window on a different desktop.
2. Save & Close the test desktop. Confirm it disappears from Task View and the other desktop's window stays open.
3. Quit Windows Sessions from the tray, restart Windows, then reopen the saved session. Compare the restored folders, placement, name and Task View position.
4. Repeat with an unsaved document, browser or a second Explorer tab on the test desktop. Confirm a blocker is reported and none of the session's windows close.
5. Remove a saved folder before reopening. Confirm the UI reports incomplete restoration, retains the saved entry and can retry without duplicating existing matched folders.
6. Repeat after changing display topology and across the targeted Windows builds. Record the exact OS build, Explorer version and which cases pass.

The private desktop COM declarations were adapted from MScholtes/VirtualDesktop at revision `a725cbd3cdb9e977678eeaf034a7cc96d2e74bc6`. See `THIRD-PARTY-NOTICES.txt`.

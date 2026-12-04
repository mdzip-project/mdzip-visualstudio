# MDZip Editor for Visual Studio

Open, edit and save [MDZip](https://mdzip.org) (`.mdz`) files in Visual Studio 2026: Markdown and its images in one file. Copilot can read, search and edit them through the MDZip MCP server, which ships with the extension.

**Status: preview.** Tested in Visual Studio Community 2026 (18.11), including a 146 MB archive. It isn't on the Visual Studio Marketplace yet; the listing is ready in [`marketplace/`](marketplace/).

## Features

- Full editing with live preview, the same editor as the VS Code extension and MDZip Studio. Save, Save As, Save All and the save prompt on close work as for any other file.
- Images inside the archive, and HTML such as `<img align="right">` with text wrapping.
- Large archives: the file's bytes never pass through Visual Studio's process.
- **Copilot (MCP):** Tools > Connect MDZip to Copilot (MCP)... adds the bundled MDZip MCP server to `%USERPROFILE%\.mcp.json`, after showing the entry and asking. In Copilot Chat, switch to Agent mode, open Tools and tick the MDZip tools.
- An open file reloads when it changes on disk (Copilot, git, another program). With unsaved changes, it asks first.

## How it works

- A classic in-process extension (VSSDK, .NET Framework 4.8) registers an editor for `.mdz` (`MdzipPackage.cs`, `MdzEditorFactory.cs`) and the Tools menu command (`MdzipCommands.vsct`, `McpSetup.cs`).
- Each open file is an `MdzEditorPane`: a document window hosting WebView2, which runs [`@mdzip/editor`](https://www.npmjs.com/package/@mdzip/editor). All archive work happens there (`@mdzip/editor` and `@mdzip/core-js`); the C# side moves the file's bytes, keeps Visual Studio's dirty marker in step, and handles saving, closing and reloading. That avoids needing MDZip.Core, which targets .NET 8 and 10 and can't load inside Visual Studio.
- The two sides talk through WebView2 messages; `webview/src/main.ts` lists them.
- **File bytes never pass through Visual Studio's process** (`FileBridge.cs`). Archives can be hundreds of MB, and WebView2 holds a copy of anything sent through the host several times over: a 146 MB upload cost devenv about 1.2 GB. So the page reads the file from a URL the extension streams from disk, writes its edits to a scratch file in `%TEMP%\MDZip.VisualStudio` through a file handle the extension gives it, and Save copies that file over the real one.
- **Saving from Visual Studio waits for the editor.** The page writes the scratch file 600 ms after the last change and tells Visual Studio whether it holds every edit. If it doesn't when File > Save, Save All or the close prompt runs, the extension holds that save (or the close) back, asks the page to write now, and runs it again. Ctrl+S inside the editor does the same itself.
- **Copilot:** the MCP server is [`@mdzip/mcp-server`](https://www.npmjs.com/package/@mdzip/mcp-server), copied into the extension by the web view build. Setup copies it to `%LOCALAPPDATA%\MDZip.VisualStudio\mcp` (the extension's own folder changes with every update; the copy is refreshed when the extension loads) and runs it on Node.js 20 or later: the one on PATH, or the copy Visual Studio ships. It passes `--max-file-mb 1024`: the server's default of 100 MB refused books.mdz (146 MB), which it handles in under a second per call at about 270 MB of memory.

## Testing

Two large-file tests, each capped at 6 GB so a runaway can't take the machine down:

- `webview/test/harness.mjs`: the page alone in headless Chromium (Playwright) with a fake Visual Studio. Opens a file, types, presses Ctrl+S and prints the browser's memory.
- `test/HostHarness`: the page in WebView2 with the extension's own `FileBridge.cs`, in a Windows job object with a memory limit. Opens, types, then either presses Ctrl+S (`ctrl-s`) or asks for the edits the way a save from Visual Studio's menus does (`flush`), and saves to a second file, logging the host's memory to `<out>.log`.

```powershell
cd webview; $env:PLAYWRIGHT_PATH = '<some node_modules>\playwright'; node test/harness.mjs ..\..\TestFiles\books.mdz
dotnet build test/HostHarness -c Release; test\HostHarness\bin\Release\net48\HostHarness.exe books.mdz out.mdz 6000 flush
```

With books.mdz (146 MB, 766 files): opens in about 2 seconds, the page peaks at about 2 GB, and the host stays at about 33 MB.

## Build

Needs Visual Studio 2022 or later to build (any edition; the extension development workload isn't required, the VSSDK build tools come from NuGet) and Node.js.

```powershell
./build.ps1
```

Then double-click `src/MDZip.VisualStudio/bin/Release/net48/MDZip.VisualStudio.vsix`, or run `VSIXInstaller.exe` on it, and open a `.mdz` file in Visual Studio. If Visual Studio says the package didn't load right after an update, restart it (or run `devenv /updateconfiguration`).

## Releasing

1. Set the version in `source.extension.vsixmanifest` and `MdzipPackage.cs`, commit, and push a tag such as `v0.2.0`.
2. `.github/workflows/release.yml` builds the `.vsix` and attaches it to a draft pre-release.
3. Publishing the release sends the `.vsix` to the Visual Studio Marketplace with `marketplace/publishManifest.json` and `marketplace/overview.md`, if the `VS_MARKETPLACE_PAT` secret is set (an Azure DevOps token with Marketplace > Manage for the `mdzip-project` publisher). The listing links to this repository, so it must be public first.

## Known gaps

- Visual Studio 2026 only: the scratch-file handle needs the WebView2 version Visual Studio 2026 ships. Visual Studio 2022 may work but hasn't been tried.
- If an editor still has unwritten edits when you exit Visual Studio and choose Save, the file is saved but Visual Studio stays open: exit again.
- A reload after an outside change reopens the file at its first document.
- The theme follows Visual Studio's light or dark background, not its exact colours.
- No diff or merge views (the VS Code extension has these).

## License

Apache-2.0

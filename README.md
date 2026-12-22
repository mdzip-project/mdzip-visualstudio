# MDZip Editor for Visual Studio

Open, edit and save [MDZip](https://mdzip.org) (`.mdz`) files in Visual Studio 2026: Markdown and its images in one file. Browse and manage an archive's files in the **MDZip Contents** window, search inside every archive in a solution with **MDZip Search**, compare versions and resolve Git merge conflicts inside an archive, and let Copilot, Claude Code, Codex or Cursor read, search and edit them through the MDZip MCP server, which ships with the extension.

**Status: preview.** On the [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=mdzip-project.mdzip-visualstudio). 0.2.x was tested in Visual Studio Community 2026 (18.11), including a 146 MB archive.

## Features

- Full editing with live preview, the same editor as the VS Code extension and MDZip Studio. Save, Save As, Save All and the save prompt on close work as for any other file.
- Images inside the archive, and HTML such as `<img align="right">` with text wrapping.
- Large archives: the file's bytes never pass through Visual Studio's process.
- **MDZip Contents** (View > Other Windows, or Tools > MDZip): the files inside the active `.mdz` as a tree, docked with Solution Explorer and opened the first time you open an archive. A click shows a file in the editor; Enter or a double-click also moves focus there. The toolbar and right-click menu add documents, folders and files (or drag files in from File Explorer), rename and move (also by dragging), delete, make the entry point, copy a path, extract to a folder (with links to open the file and its folder afterwards), edit the manifest, and add README.md or AGENTS.md. Changes are ordinary edits: the file shows as modified and Save writes them. The editor's own contents pane is hidden while this window replaces it; Tools > MDZip > Show Contents Pane in the Editor brings it back.
- **MDZip Search** (View > Other Windows, or Tools > MDZip > Search MDZip Archives): finds text in the Markdown documents of every `.mdz` in the solution's folder (or the open folder), a folder you choose, or one archive, with match case and regular expressions. Results are listed by archive and document; a double-click opens the archive at the last heading above the match. Visual Studio's own Find in Files can't look inside archives.
- **Compare:** Tools > MDZip > Compare with Last Commit shows the file beside its last committed version in a document tab, file by file inside the archive, as source or rendered; Compare with Another Archive takes any two. Both are also on the MDZip Contents menu, and the first on an `.mdz` tab's menu and an `.mdz` file's menu in Solution Explorer.
- **Merge conflicts:** an `.mdz` that a Git merge left in conflict says so across the top of its editor; Resolve Conflicts there (or Tools > MDZip > Resolve Merge Conflicts) opens both sides over an editable result. Each choice is saved to the file straight away; Complete Merge marks it resolved (`git add`). Merge Again puts the conflicts back. Git can only merge inside an archive with the merge driver, `mdz merge` from the [MDZip CLI](https://github.com/mdzip-project/mdzip-cli) 2.2 or later: Tools > MDZip > Set Up the Git Merge Driver adds it to the clone and to `.gitattributes`. Without it, the tab offers either whole version, a comparison of the two, or setting it up and merging again.
- **AI apps (MCP):** Tools > MDZip > Connect to... adds the bundled MDZip MCP server to the settings of Copilot in Visual Studio (`%USERPROFILE%\.mcp.json`), Claude Code (`~/.claude.json`), Codex (`~/.codex/config.toml`), Cursor (`~/.cursor/mcp.json`) or the GitHub Copilot app and CLI (`~/.copilot/mcp-config.json`), after showing the entry and asking. Copy MCP Server Settings puts the `mcpServers` form on the clipboard for anything else; MCP Server Status shows which apps are connected. In Copilot Chat, switch to Agent mode, open Tools and tick the MDZip tools.
- **Download Web Images…** (Tools > MDZip, or the MDZip Contents menu): copies the images a document loads from the web into the archive's `images/` folder and points the document at them, as MDZip Studio 1.10 does. It asks first, with **Note where each one came from** (recorded in the manifest's `assetSources`), shows progress with Cancel, then lists each image it couldn't get and why, with Undo. Adding a Markdown file that uses web images to an archive offers the same. Status badges stay links. Nothing is downloaded without asking, and opening a file never contacts a website.
- **Images from the web** aren't loaded, to protect your privacy: loading one tells its website the document was opened. A bar across the top of the editor says how many weren't loaded, like Outlook's and File Explorer's previews, with **Show Images** (this tab), **Always Show**, and a **Settings** link to Tools > Options > MDZip > **Show images from the web**, where the choice is kept. After Always Show, the bar says how to turn it off.
- An open file reloads when it changes on disk (an AI app, git, another program). With unsaved changes, it asks first.

## How it works

- A classic in-process extension (VSSDK, .NET Framework 4.8) registers an editor for `.mdz` (`MdzipPackage.cs`, `MdzEditorFactory.cs`) and the Tools menu command (`MdzipCommands.vsct`, `McpSetup.cs`).
- Each open file is an `MdzEditorPane`: a document window hosting WebView2, which runs [`@mdzip/editor`](https://www.npmjs.com/package/@mdzip/editor). All archive work happens there (`@mdzip/editor` and `@mdzip/core-js`); the C# side moves the file's bytes, keeps Visual Studio's dirty marker in step, and handles saving, closing and reloading. That avoids needing MDZip.Core, which targets .NET 8 and 10 and can't load inside Visual Studio.
- The two sides talk through WebView2 messages; `webview/src/main.ts` lists them.
- **The tool windows don't touch the file.** The archive lives in the editor page, with any unsaved edits, so MDZip Contents shows the file list the page reports (`contents`) and sends every change back to it (`act`, carried out in `webview/src/contents.ts`). `ContentsService.cs` follows which editor is active. Files to add are served to the page from disk (`FileBridge.ServeFile`): Chromium won't read files under AppData through a file handle. Extracting writes through a handle to the chosen folder.
- **MDZip Search reads archives on disk** (`ArchiveSearch.cs`, .NET's `ZipArchive`), so an open file's unsaved edits aren't searched; the window says so. It follows the MCP server's limits: archives up to 1 GB, documents up to 64 MB however big their header claims, and at most 10 times an archive's size unpacked. Its results match the server's `mdz_search_text` (both find 165 matches for "Marlow" in books.mdz).
- **Compare and merge** (`ComparePane.cs`, `CompareCommands.cs`) run `@mdzip/editor`'s diff and merge views in a second page, `WebView/compare.html` (`webview/src/compare.ts`). `GitFile.cs` gets the versions by running `git` (the one on PATH, or Visual Studio's own) into files under `%TEMP%\MDZip.VisualStudio`, which the page reads like any other file and which are deleted with the tab. A merge writes through a scratch file as the editor does, one save at a time.
- **Download Web Images** (`webview/src/web-images.ts`, `WebImageFetch.cs`): `@mdzip/editor` finds the images, rewrites the documents and builds the new archive (`downloadWebImagesIntoArchive`); Visual Studio does the downloading. The page asks for each image (`fetchImage`), and the extension downloads it and serves the bytes back once from `https://mdzip-file.vs/image/<token>`. The page can't download them itself: its Content-Security-Policy only lets it reach the extension, and a browser can't refuse a public name that points at the local network. `WebImageFetch.cs` follows Studio's rules: `https` only, checked again on each redirect (at most 5); no address on this computer or the local network, checked on the address it connects to; no cookies, credentials, referrer or proxy; 20 seconds and 20 MB per image, 100 MB and 200 images in all (the last two are `@mdzip/editor`'s). .NET Framework's `HttpClient` can't check the address it connects to, so it speaks HTTP/1.1 over its own TLS connection. The result opens unsaved, as an edit; Undo or closing without saving puts the document back.
- **Images from the web:** the page's Content-Security-Policy refuses them, and the page counts each address the browser refused (`securitypolicyviolation`) and reports it (`blockedImages`); `WebImagesNotice.cs` shows the bar (`WebImagesBar`, shared by the editor and compare tabs). A meta Content-Security-Policy can't be loosened once the page has loaded, so the web view build writes a second copy of each page, `WebView/index-web-images.html` and `compare-web-images.html`, that allows `https:` images. A tab loads that copy when the setting is on, and Show Images navigates to it: the editor saves any changes first, because the page reopens the file; a merge waits until its last change is saved.
- **Starting WebView2** (`WebViewStarter.cs`): all tabs share one environment. Visual Studio closes and reopens tabs as it restores a session, so a tab that closes while its browser starts isn't an error; any other failure is written to the activity log and retried.
- **File bytes never pass through Visual Studio's process** (`FileBridge.cs`). Archives can be hundreds of MB, and WebView2 holds a copy of anything sent through the host several times over: a 146 MB upload cost devenv about 1.2 GB. So the page reads the file from a URL the extension streams from disk, writes its edits to a scratch file in `%TEMP%\MDZip.VisualStudio` through a file handle the extension gives it, and Save copies that file over the real one.
- **Saving from Visual Studio waits for the editor.** The page writes the scratch file 600 ms after the last change and tells Visual Studio whether it holds every edit. If it doesn't when File > Save, Save All or the close prompt runs, the extension holds that save (or the close) back, asks the page to write now, and runs it again. Ctrl+S inside the editor does the same itself.
- **MCP:** the server is [`@mdzip/mcp-server`](https://www.npmjs.com/package/@mdzip/mcp-server) 0.5.1, copied into the extension by the web view build (with a `VERSION` file for MCP Server Status). Setup copies it to `%LOCALAPPDATA%\MDZip.VisualStudio\mcp` (the extension's own folder changes with every update; the copy is refreshed when the extension loads) and runs it on Node.js 20 or later: the one on PATH, or the copy Visual Studio ships. It passes `--max-file-mb 1024`, the server's default since 0.5 (0.3's 100 MB refused books.mdz). Visual Studio 2026 has no documented way for an extension to offer an MCP server to Copilot itself, so Copilot gets it through `.mcp.json` like the other apps.

## Testing

- `webview/test/harness.mjs`: the page alone in headless Chromium (Playwright) with a fake Visual Studio. Opens a file, types, presses Ctrl+S and prints the browser's memory, stopping above a limit.
- `webview/test/contents.mjs`: the page with a fake Visual Studio, driven the way MDZip Contents and MDZip Search drive it: checks the file list, then new document, rename, move a folder, entry point, add a file, README/AGENTS, delete, extract and open at a line, checking the list after each. Passes on developer-guide.mdz and books.mdz.
- `webview/test/compare.mjs`: the compare and merge page with a fake Visual Studio, on an `.mdz` in conflict: both comparisons, then accepting changes, saving in turn, and completing.
- `webview/test/compare-web-images.mjs`: the compare page with its real Content-Security-Policy and faked web images: `compare.html` reports each blocked address once and loads none; `compare-web-images.html` loads them and reports none.
- `webview/test/web-images.mjs`: Download Web Images in the page with a fake Visual Studio that answers each download, on `test/fixtures/web-images.mdz`: the offer, Not now, Cancel, the download with and without noting sources, the failure list, Undo, the offer after adding a Markdown file, and the message when there's nothing to download.
- `test/WebImageHarness`: `WebImageFetch.cs` against a fake web server: refused addresses (local, private, http, a public name that resolves to a local address), redirects, chunked answers, status codes, size and time limits, a 429 retried once, and Cancel. `--live` also downloads a real image.
- `test/GitHarness`: `GitFile.cs` on repositories it makes: committed versions, the sides of a conflict, taking a side, the merge driver, and `.gitattributes`. Needs `git`, `mdz` 2.2 or later, and three versions of an archive.
- `test/HostHarness`: the page in WebView2 with the extension's own `FileBridge.cs`, in a Windows job object with a memory limit. Opens, types, then either presses Ctrl+S (`ctrl-s`) or asks for the edits the way a save from Visual Studio's menus does (`flush`), and saves to a second file, logging the host's memory to `<out>.log`. `handles` instead adds a file served from disk, extracts the archive into a real folder, saves, and checks both. `webimages` runs Download Web Images with real downloads (it contacts the websites in the file) and checks the saved file has them. `blocked` checks that the page reports the web images its Content-Security-Policy refused, then loads `index-web-images.html` as Show Images does and checks they load. For both, use `links/web-images/web-images.mdz` from mdzip-test-files: its working images are pinned, and it lists what each case should do.
- `test/SearchHarness`: `ArchiveSearch.cs` on its own, on a folder or one archive.
- `test/McpHarness`: the settings edits of `McpSetup.cs` on sample text; it touches no real settings file. Run it with `dotnet run --project test/McpHarness`.

```powershell
cd webview; $env:PLAYWRIGHT_PATH = '<some node_modules>\playwright'; node test/harness.mjs ..\..\TestFiles\books.mdz; node test/contents.mjs ..\..\TestFiles\books.mdz; node test/web-images.mjs; node test/compare-web-images.mjs
dotnet build test/HostHarness -c Release; test\HostHarness\bin\Release\net48\HostHarness.exe books.mdz out.mdz 6000 flush
dotnet build test/WebImageHarness -c Release; test\WebImageHarness\bin\Release\net48\WebImageHarness.exe
dotnet build test/SearchHarness -c Release; test\SearchHarness\bin\Release\net48\SearchHarness.exe ..\TestFiles Marlow --case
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
- A search result opens at the last heading above the match, not the line itself: the editor has no "go to line".
- New Folder makes a folder that is kept only once a file is in it (most archives store no empty folders).
- Extracting into a folder under AppData can fail: Chromium protects those folders.
- The theme follows Visual Studio's light or dark background, not its exact colours.
- Visual Studio's own Git Changes window still opens its built-in view for an `.mdz`: it has no documented way to hand the file to another one. Use the commands above.
- Compare and merge are for `.mdz` files only; Visual Studio's own tools handle `.md`.
- Download Web Images is offered for an open `.mdz` and when a Markdown file is added to one. The extension has no command that turns a `.md` into an `.mdz`, so there's no conversion to offer it on. Images pasted as Markdown or HTML text aren't offered on each paste; use the command.

## License

Apache-2.0

# MDZip for Visual Studio (prototype)

Open, edit and save [MDZip](https://mdzip.org) (`.mdz`) files in Visual Studio 2022 and 2026: Markdown and its images in one file.

**Status: prototype.** It opens, edits and saves `.mdz` files and has been tried in Visual Studio Community 2026 (18.11). It isn't on the Visual Studio Marketplace.

## How it works

- A classic in-process extension (VSSDK, .NET Framework 4.8) registers an editor for `.mdz` (`MdzipPackage.cs`, `MdzEditorFactory.cs`).
- Each open file is an `MdzEditorPane`: a document window hosting WebView2, which runs [`@mdzip/editor`](https://www.npmjs.com/package/@mdzip/editor), the same editor as the VS Code extension and MDZip Studio. Editing, images, and HTML such as `<img align="right">` with text wrapping all come from it.
- All archive work happens in the web view (`@mdzip/editor` and `@mdzip/core-js`). The C# side only moves the file's bytes, keeps Visual Studio's dirty marker in step, and handles Save, Save As and the save prompt on close. That avoids needing MDZip.Core, which targets .NET 8 and 10 and can't load inside Visual Studio.
- The two sides talk through WebView2 messages; `webview/src/main.ts` lists them.
- File bytes never pass through Visual Studio's process (`FileBridge.cs`). Archives can be hundreds of MB, and WebView2 holds a copy of anything sent through the host several times over: a 146 MB upload cost devenv about 1.2 GB. So the page reads the file from a URL the extension streams from disk, writes its edits to a scratch file in %TEMP%MDZip.VisualStudio through a file handle the extension gives it, and Save copies that file over the real one.

## Testing large files

Two tests, each capped at 6 GB so a runaway can't take the machine down:

- `webview/test/harness.mjs`: the page alone in headless Chromium (Playwright) with a fake Visual Studio. Opens a file, types, presses Ctrl+S and prints the browser's memory.
- `test/HostHarness`: the page in WebView2 with the extension's own `FileBridge.cs`, in a Windows job object with a memory limit. Opens, types, presses Ctrl+S and saves to a second file, logging the host's memory to `<out>.log`.

```powershell
cd webview; $env:PLAYWRIGHT_PATH = '<a node_modules>/playwright'; node test/harness.mjs ....TestFilesooks.mdz
dotnet build test/HostHarness -c Release; test/HostHarness/bin/Release/net48/HostHarness.exe books.mdz out.mdz
```

With books.mdz (146 MB, 766 files): opens in about 2 seconds, the page peaks at about 2 GB, and the host stays at about 33 MB.

## Build

Needs Visual Studio 2022 or later (any edition; the extension development workload isn't required, the VSSDK build tools come from NuGet) and Node.js.

```powershell
./build.ps1
```

Then double-click `src/MDZip.VisualStudio/bin/Release/net48/MDZip.VisualStudio.vsix`, or run `VSIXInstaller.exe` on it, and open a `.mdz` file in Visual Studio.

## Known gaps

- Ctrl+S inside the editor is handled by the web view; whether Visual Studio also sees it hasn't been checked.
- A save started from Visual Studio (File > Save, Save All, the close prompt) saves what the editor last wrote to the scratch file, 600 ms after the last change, so a keystroke made just before could be missed. Ctrl+S in the editor flushes first.
- Changes made to the file outside Visual Studio aren't picked up while it's open.
- The theme follows Visual Studio's light or dark background, not its exact colours.
- No MCP server, diff or merge views (the VS Code extension has these).

## License

Apache-2.0

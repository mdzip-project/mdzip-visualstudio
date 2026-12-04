# MDZip for Visual Studio (prototype)

Open, edit and save [MDZip](https://mdzip.org) (`.mdz`) files in Visual Studio 2022 and 2026: Markdown and its images in one file.

**Status: prototype.** It opens, edits and saves `.mdz` files and has been tried in Visual Studio Community 2026 (18.11). It isn't on the Visual Studio Marketplace.

## How it works

- A classic in-process extension (VSSDK, .NET Framework 4.8) registers an editor for `.mdz` (`MdzipPackage.cs`, `MdzEditorFactory.cs`).
- Each open file is an `MdzEditorPane`: a document window hosting WebView2, which runs [`@mdzip/editor`](https://www.npmjs.com/package/@mdzip/editor), the same editor as the VS Code extension and MDZip Studio. Editing, images, and HTML such as `<img align="right">` with text wrapping all come from it.
- All archive work happens in the web view (`@mdzip/editor` and `@mdzip/core-js`). The C# side only reads and writes the file's bytes, keeps Visual Studio's dirty marker in step, and handles Save, Save As and the save prompt on close. That avoids needing MDZip.Core, which targets .NET 8 and 10 and can't load inside Visual Studio.
- The two sides talk through WebView2 messages; `webview/src/main.ts` lists them.

## Build

Needs Visual Studio 2022 or later (any edition; the extension development workload isn't required, the VSSDK build tools come from NuGet) and Node.js.

```powershell
./build.ps1
```

Then double-click `src/MDZip.VisualStudio/bin/Release/net48/MDZip.VisualStudio.vsix`, or run `VSIXInstaller.exe` on it, and open a `.mdz` file in Visual Studio.

## Known gaps

- Ctrl+S inside the editor is handled by the web view; whether Visual Studio also sees it hasn't been checked.
- A save started from Visual Studio (File > Save, Save All, the close prompt) writes the bytes from the editor's last change event, so a keystroke made in the same instant could be missed. Ctrl+S in the editor flushes first.
- Changes made to the file outside Visual Studio aren't picked up while it's open.
- The theme follows Visual Studio's light or dark background, not its exact colours.
- No MCP server, diff or merge views (the VS Code extension has these).

## License

Apache-2.0

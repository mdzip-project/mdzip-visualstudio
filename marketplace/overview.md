# MDZip Editor for Visual Studio

Open, edit and save [MDZip](https://mdzip.org) (`.mdz`) files in Visual Studio 2026. An `.mdz` file is Markdown and its images in one portable file: a zip with a manifest, readable by any zip tool.

**Preview.** This is an early release. Please report problems on [GitHub](https://github.com/mdzip-project/mdzip-visualstudio/issues).

![The MDZip editor in Visual Studio: Markdown source, live preview, and the MDZip Contents window](https://raw.githubusercontent.com/mdzip-project/mdzip-visualstudio/main/marketplace/screenshot.jpg)

## Features

- **Full editing.** Open an `.mdz` file and edit its Markdown with a live preview, the same editor as MDZip for VS Code and MDZip Studio. Save, Save As and the save prompt on close all work as they do for any other file.
- **Images that stay with the document.** Add, replace and view the images inside the archive. HTML such as `<img align="right">` wraps text around an image.
- **Images from the web, into the file.** **Download Web Images...** (Tools > MDZip) copies the images a document loads from the web into the archive, so it works offline. It asks first, can note where each one came from, and lists any it couldn't get, with the reason. Images from the web aren't loaded until you say so, to protect your privacy: a bar at the top of the editor says how many, with **Show Images** and **Always Show**.
- **Large files.** Archives of hundreds of MB open in seconds; the file's bytes never pass through Visual Studio's own process.
- **MDZip Contents window.** The files inside the open archive as a tree, docked with Solution Explorer. Click a file to show it; add documents, folders and files (or drag them in from File Explorer), rename, move, delete, extract, and set the entry point.
- **Search inside archives.** MDZip Search finds text in the Markdown of every `.mdz` in your solution's folder, a folder you choose, or one archive, with match case and regular expressions. Visual Studio's Find in Files can't look inside archives.
- **Compare versions.** See an archive beside its last committed version, or beside another archive, file by file, as source or rendered.
- **Resolve merge conflicts.** When a Git merge leaves conflicts in an `.mdz`, resolve them document by document, with both sides over an editable result. Merging inside an archive uses the `mdz merge` driver from the [MDZip CLI](https://github.com/mdzip-project/mdzip-cli); Tools > MDZip > Set Up the Git Merge Driver turns it on.
- **AI apps can work with your documents.** Tools > MDZip > Connect to... adds the MDZip MCP server, shipped with the extension, to Copilot in Visual Studio, Claude Code, Codex, Cursor or the GitHub Copilot app and CLI. They can then list, read, search and edit `.mdz` files, and an open file reloads when one of them changes it.
- **Untouched content is kept.** Saving rewrites only what you changed; other entries and unknown manifest fields come through as they were.

## Compare and merge

**Tools > MDZip > Compare with Last Commit** shows what changed inside an archive, as source or rendered:

![Comparing a document inside an .mdz with its last commit, both versions rendered, with removed words in red and added words in green](https://raw.githubusercontent.com/mdzip-project/mdzip-visualstudio/main/marketplace/compare.png)

When a Git merge leaves conflicts, select **Resolve Conflicts** at the top of the editor. Both sides are shown above the result, which you can edit:

![The merge tab, with the incoming and current versions of a document above the editable result](https://raw.githubusercontent.com/mdzip-project/mdzip-visualstudio/main/marketplace/merge.png)

## Using Copilot with .mdz files

1. Choose **Tools > MDZip > Connect to Copilot in Visual Studio (MCP)...** and confirm. It adds an `MDZip` server to `%USERPROFILE%\.mcp.json` (other servers in the file are kept).
2. Open GitHub Copilot Chat, switch to **Agent** mode, select **Tools** and tick the MDZip tools (Visual Studio starts them turned off).
3. Ask, for example, "Summarize C:\notes\meeting.mdz" or "Add a Next steps section to report.mdz".

The server runs on Node.js 20 or later: the one on your PATH, or the copy Visual Studio ships with its web development workloads. It accepts archives up to 1 GB; change `--max-file-mb` in the entry to allow more or less.

## Requirements

Visual Studio 2026 (any edition) on Windows. Copilot integration needs GitHub Copilot with agent mode.

## Learn more

- [mdzip.org](https://mdzip.org): the format, and other apps that open `.mdz` files
- [The MDZip MCP server](https://mdzip.org/mcp)
- [Source code](https://github.com/mdzip-project/mdzip-visualstudio)

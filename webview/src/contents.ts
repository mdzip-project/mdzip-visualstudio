// The page's side of the MDZip Contents and MDZip Search tool windows
// (ContentsToolWindow.cs, SearchToolWindow.cs). The archive lives here, in
// the editor, so the tool windows never read or change the file themselves:
// the page reports its file list ('contents') and carries out what they ask
// ('act'). Edits made this way are ordinary editor edits: they mark the file
// dirty, and Save writes them, like any other change.

import { marked } from 'marked';
import { AGENTS_GUIDE_PATH, agentsGuideMarkdown } from '@mdzip/core-js';
import { assignMdzipHeadingIds, collectMdzipHeadingIds, scanMarkdownWebImages, type MdzipWorkspaceView, type MdzipWorkspaceSnapshot } from '@mdzip/editor';

export type ContentsKind = 'document' | 'image' | 'manifest' | 'file';

export interface ContentsFile {
  path: string;
  kind: ContentsKind;
  size?: number;
}

export interface ContentsMessage {
  type: 'contents';
  files: ContentsFile[];
  /** Directory entries stored in the archive (they may be empty). */
  folders: string[];
  entryPoint: string | null;
  currentPath: string | null;
  readOnly: boolean;
}

/** What the Contents tool window shows, from the editor's snapshot. */
export function contentsMessage(snapshot: MdzipWorkspaceSnapshot): ContentsMessage {
  const sizes = new Map<string, number>();
  for (const asset of snapshot.workspace?.assets ?? []) sizes.set(asset.path, asset.byteSize);
  const files: ContentsFile[] = [];
  const folders: string[] = [];
  for (const entry of snapshot.content?.paths ?? []) {
    if (entry.isDirectory) {
      const folder = entry.path.replace(/\/+$/, '');
      if (folder) folders.push(folder);
      continue;
    }
    const kind: ContentsKind = entry.path.toLowerCase() === 'manifest.json' ? 'manifest' : entry.isMarkdown ? 'document' : entry.isImage ? 'image' : 'file';
    files.push({ path: entry.path, kind, size: sizes.get(entry.path) });
  }
  return {
    type: 'contents',
    files,
    folders,
    entryPoint: snapshot.content?.entryPoint || snapshot.workspace?.entryPoint || null,
    currentPath: snapshot.currentPath || null,
    readOnly: snapshot.mode === 'read-only',
  };
}

/** The id of the last heading starting on or before `line` (1-based), or undefined. */
export function headingAnchorBeforeLine(markdown: string, line: number): string | undefined {
  const tokens = marked.lexer(markdown);
  assignMdzipHeadingIds(tokens);
  let anchor: string | undefined;
  let startLine = 1;
  // Top-level tokens tile the source: their raw text joined is the whole input.
  for (const token of tokens) {
    if (startLine > line) break;
    const ids = collectMdzipHeadingIds([token]);
    if (ids.length > 0) anchor = ids[ids.length - 1];
    startLine += (token.raw.match(/\n/g) ?? []).length;
  }
  return anchor;
}

function joinPath(dir: string | undefined, name: string): string {
  const clean = name.replace(/\\/g, '/').replace(/^\/+|\/+$/g, '');
  return dir ? `${dir.replace(/\/+$/, '')}/${clean}` : clean;
}

function filesUnder(snapshot: MdzipWorkspaceSnapshot, folder: string): string[] {
  const prefix = folder.replace(/\/+$/, '') + '/';
  return (snapshot.content?.paths ?? []).filter((e) => !e.isDirectory && e.path.startsWith(prefix)).map((e) => e.path);
}

function exists(snapshot: MdzipWorkspaceSnapshot, path: string): boolean {
  const lower = path.toLowerCase();
  return (snapshot.content?.paths ?? []).some((e) => e.path.toLowerCase() === lower);
}

async function documentText(snapshot: MdzipWorkspaceSnapshot, path: string): Promise<string | undefined> {
  const doc = snapshot.workspace?.documents.find((d) => d.path === path);
  if (!doc) return undefined;
  if (doc.readText && (doc.isLazy || !doc.text)) return doc.readText();
  return doc.text;
}

/** Writes extracted files under a folder the host gave a writable handle to. */
async function writeInto(dir: FileSystemDirectoryHandle, path: string, bytes: Uint8Array): Promise<void> {
  const parts = path.split('/').filter((p) => p && p !== '.' && p !== '..');
  const name = parts.pop();
  if (!name) return;
  let folder = dir;
  for (const part of parts) folder = await folder.getDirectoryHandle(part, { create: true });
  const file = await folder.getFileHandle(name, { create: true });
  const stream = await file.createWritable();
  await stream.write(new Blob([bytes as BlobPart]));
  await stream.close();
}

const README_TEXT = `# About This File

This is an **MDZip (\`.mdz\`)** file: a ZIP archive that packages a Markdown document, together with any images or other assets it uses, into one portable file.

## How to open it

- **Visual Studio:** install the [MDZip Editor](https://marketplace.visualstudio.com/items?itemName=mdzip-project.mdzip-visualstudio) and open this file directly.
- **VS Code:** install the [MDZip extension](https://marketplace.visualstudio.com/items?itemName=mdzip-project.mdzip-vscode).
- **Anywhere else:** \`.mdz\` is a standard ZIP file. Extract it with any ZIP tool. The Markdown document is usually \`index.md\`; if a \`manifest.json\` file is present, its \`entryPoint\` field names it.

Learn more: https://mdzip.org
`;

function agentsText(): string {
  return agentsGuideMarkdown({
    addedBy: 'The [MDZip Editor for Visual Studio](https://mdzip.org/visualstudio) added this file',
    mcpSetupHint: 'In Visual Studio with the MDZip Editor installed, Tools > MDZip > Connect ... sets one up.',
  });
}

export interface ActMessage {
  type: 'act';
  action: string;
  path?: string;
  to?: string;
  dir?: string;
  name?: string;
  line?: number;
  paths?: string[];
  folders?: string[];
  kind?: 'README' | 'AGENTS';
  /** addFiles: each file's name and the URL Visual Studio serves it from. */
  files?: { name: string; url: string }[];
}

export interface ActEvents {
  /** addFiles added Markdown documents that use this many images from the web (only called when there are some). */
  addedWebImages?: (count: number) => void;
}

/**
 * Carries out one action from a tool window. Returns a message for Visual
 * Studio to show when the action finished with something to say, or throws.
 */
export async function runAction(view: MdzipWorkspaceView, snapshot: MdzipWorkspaceSnapshot, message: ActMessage, handles: unknown[], events: ActEvents = {}): Promise<string | undefined> {
  switch (message.action) {
    case 'open': {
      if (!message.path) return;
      let anchor: string | undefined;
      if (message.line && message.line > 1) {
        const text = await documentText(snapshot, message.path);
        if (text !== undefined) anchor = headingAnchorBeforeLine(text, message.line);
      }
      await view.openPath(message.path, anchor ? { anchor } : undefined);
      view.focus();
      return;
    }
    case 'newDocument': {
      let path = joinPath(message.dir, message.name ?? 'untitled.md');
      if (!/\.[^/.]+$/.test(path)) path += '.md';
      if (exists(snapshot, path)) throw new Error(`"${path}" already exists.`);
      const base = path.slice(path.lastIndexOf('/') + 1).replace(/\.[^.]+$/, '');
      await view.addAsset(path, new TextEncoder().encode(`# ${base}\n`));
      await view.openPath(path);
      return;
    }
    case 'addSupportFile': {
      const path = message.kind === 'AGENTS' ? AGENTS_GUIDE_PATH : 'README.md';
      if (exists(snapshot, path)) {
        await view.openPath(path);
        return;
      }
      await view.addAsset(path, new TextEncoder().encode(message.kind === 'AGENTS' ? agentsText() : README_TEXT));
      await view.openPath(path);
      return;
    }
    case 'rename': {
      if (!message.path || !message.to) return;
      const from = message.path.replace(/\/+$/, '');
      const to = message.to.replace(/\\/g, '/').replace(/^\/+|\/+$/g, '');
      if (from === to) return;
      const under = filesUnder(snapshot, from);
      if (under.length > 0) {
        // A folder: move every file in it.
        for (const file of under) {
          if (!(await view.renameFile(file, to + file.slice(from.length)))) throw new Error(`Couldn't move ${file}.`);
        }
        return;
      }
      if (exists(snapshot, to)) throw new Error(`"${to}" already exists.`);
      if (!(await view.renameFile(from, to))) throw new Error(`Couldn't rename ${from}.`);
      return;
    }
    case 'delete': {
      const targets = new Set<string>(message.paths ?? []);
      for (const folder of message.folders ?? []) for (const file of filesUnder(snapshot, folder)) targets.add(file);
      for (const path of targets) await view.removeFile(path);
      return;
    }
    case 'setEntryPoint': {
      if (message.path && !(await view.setEntryPoint(message.path))) throw new Error(`Couldn't make ${message.path} the entry point.`);
      return;
    }
    case 'addFiles': {
      // The files picked (or dropped) in Visual Studio, which serves each from disk.
      const webImages = new Set<string>();
      for (const file of message.files ?? []) {
        const response = await fetch(file.url);
        if (!response.ok) throw new Error(`Couldn't read ${file.name} (${response.status}).`);
        const bytes = new Uint8Array(await response.arrayBuffer());
        const path = joinPath(message.dir, file.name);
        if (exists(snapshot, path)) await view.replaceAsset(path, bytes);
        else await view.addAsset(path, bytes);
        if (/\.(?:md|markdown)$/i.test(path)) for (const url of scanMarkdownWebImages(new TextDecoder().decode(bytes)).urls) webImages.add(url);
      }
      if (webImages.size) events.addedWebImages?.(webImages.size);
      return;
    }
    case 'extract': {
      const dir = handles[0] as FileSystemDirectoryHandle | undefined;
      if (!dir) throw new Error('Visual Studio gave the editor no folder to write to.');
      const picked = [...(message.paths ?? []), ...(message.folders ?? [])];
      const files = await view.extractFiles(picked, { includeFolders: true });
      // Inside a picked folder, keep the paths below it; a picked file goes to the top.
      const strip = (path: string): string => {
        for (const folder of message.folders ?? []) {
          if (folder && path.startsWith(folder + '/')) return path.slice(folder.lastIndexOf('/') + 1);
        }
        return (message.paths ?? []).includes(path) ? path.slice(path.lastIndexOf('/') + 1) : path;
      };
      for (const file of files) await writeInto(dir, strip(file.path), file.bytes);
      return `Extracted ${files.length} file${files.length === 1 ? '' : 's'}.`;
    }
  }
  return undefined;
}

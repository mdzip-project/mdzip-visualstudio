// The MDZip editor inside Visual Studio's WebView2. All archive work (open,
// edit, save) happens here, in @mdzip/editor and @mdzip/core-js; the C#
// side (MdzEditorPane.cs) only reads and writes the file's bytes.
//
// File bytes never pass through Visual Studio's process (WebView2 buffers a
// request body there several times over: a 146 MB upload cost devenv 1.2 GB):
//   - the page reads the file from GET https://mdzip-file.vs/file, which the
//     C# side (FileBridge.cs) streams from disk;
//   - with 'open', Visual Studio sends a writable handle to an empty scratch
//     file (FileSystemFileHandle, in event.additionalObjects); after edits the
//     page writes its bytes there, and Save copies that file over the real one.
//
// Messages from Visual Studio (PostWebMessageAsJson...):
//   { type: 'open', fileName, colorScheme } + scratch handle   load (or reload) the file
//   { type: 'flush' }                          write the scratch file now (a save from Visual Studio is waiting)
//   { type: 'persisted' }                      the file was saved: clear dirty
//   { type: 'colorScheme', colorScheme }       Visual Studio's theme changed
//   { type: 'navigation', visible }            show or hide the editor's own contents pane
//   { type: 'act', id, action, ... } + handles a Contents or Search tool window action (contents.ts)
//   { type: 'webImages' }                      Download Web Images: offer to copy the web images into the file
//   { type: 'fetchedImage', id, ok, ... }      one image Visual Studio downloaded, or why not (web-images.ts)
// Messages to Visual Studio (chrome.webview.postMessage):
//   { type: 'ready' }                          the page is loaded; send 'open'
//   { type: 'opened' }                         the file is shown
//   { type: 'dirty', dirty }                   unsaved changes or not
//   { type: 'stale' }                          an edit isn't in the scratch file yet
//   { type: 'written', current }               the scratch file was written; current: it has every edit
//   { type: 'save' }                           Ctrl+S: the scratch file was just written; save it
//   { type: 'contents', files, folders, entryPoint, currentPath, readOnly }  the file list changed (contents.ts)
//   { type: 'acted', id, message? }            an 'act' finished
//   { type: 'error', message }
//   { type: 'notice', message }                something to tell the user (nothing to download)
//   { type: 'fetchImage', id, url }            download one image (only after the user said yes)
//   { type: 'cancelImages' }                   stop downloading
//   { type: 'blockedImages', count }           images from the web the page's CSP didn't load (0 after reopening); Visual Studio shows a bar
import { MdzipWorkspaceView, downloadWebImagesIntoArchive, scanArchiveWebImages, type MdzipWorkspaceSnapshot } from '@mdzip/editor';
import { contentsMessage, runAction, type ActMessage } from './contents';
import { askToDownload, hostImageFetcher, noWebImagesMessage, showProgress, showResult, type FetchedImageMessage } from './web-images';

interface HostBridge {
  postMessage(message: unknown): void;
  addEventListener(type: 'message', listener: (event: { data: unknown; additionalObjects?: unknown[] }) => void): void;
}

const host = (window as unknown as { chrome?: { webview?: HostBridge } }).chrome?.webview;
// In Visual Studio the page is https://mdzip.vs/; the page test (test/harness.mjs)
// serves it from localhost and answers on /__mdzfile instead.
const FILE_HOST = location.hostname === 'mdzip.vs' ? 'https://mdzip-file.vs' : location.origin + '/__mdzfile';
// Wait this long after the last change before writing the scratch file, so a
// big archive isn't written on every keystroke.
const WRITE_DELAY_MS = 600;

function post(message: Record<string, unknown>): void {
  host?.postMessage(message);
}

function errorText(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function createWorker(): Worker | undefined {
  try {
    return new Worker('mdz-archive.worker.js', { type: 'module' });
  } catch (error) {
    console.error('[MDZip] Archive worker unavailable; parsing on the main thread.', error);
    return undefined;
  }
}

const root = document.getElementById('mdzip-editor-root')!;
let view: MdzipWorkspaceView | null = null;
let scratch: FileSystemFileHandle | null = null;
let pendingBytes: Uint8Array | null = null;
let writeTimer: number | undefined;
let writing: Promise<boolean> = Promise.resolve(true);
let saving = false;
// False while a file is opening: the editor reports a change as it loads,
// and writing the whole archive then would only copy it for nothing.
let acceptChanges = false;
// Counts edits, so a write can tell whether anything changed after its bytes
// were taken. Visual Studio holds back a save until the scratch file is current.
let changeSeq = 0;
let stale = false;
let pendingSeq = 0;
// The editor's latest state, for the Contents tool window and its actions.
let snapshot: MdzipWorkspaceSnapshot | null = null;
let contentsTimer: number | undefined;
let lastContents = '';
// The editor's own contents pane: hidden while the Contents tool window replaces it.
let navigationVisible = false;
let fileName = 'document.mdz';
let colorScheme: 'light' | 'dark' = 'dark';
// What Visual Studio was last told about unsaved changes.
let dirty = false;
// After Download Web Images reopens the archive, the editor thinks it's
// unchanged; it isn't until Visual Studio saves it.
let forcedDirty = false;
// Download Web Images is running (or showing its result, which can undo it).
let webImagesBusy = false;
// Counts opens from Visual Studio: a download whose file was reloaded meanwhile is dropped.
let openCount = 0;
const imageFetcher = hostImageFetcher(post);

// Images from the web the page's Content-Security-Policy blocked (it allows
// them only when Visual Studio serves the page with them on). Counted from
// what the browser actually refused, each address once. Plain http images
// aren't counted: they never load, even with web images on.
const blockedImages = new Set<string>();
let blockedTimer: number | undefined;
let blockedReported = 0;

function reportBlockedImages(): void {
  window.clearTimeout(blockedTimer);
  blockedTimer = window.setTimeout(() => {
    if (blockedImages.size === blockedReported) return;
    blockedReported = blockedImages.size;
    post({ type: 'blockedImages', count: blockedReported });
  }, 250);
}

document.addEventListener('securitypolicyviolation', (event) => {
  if (event.effectiveDirective !== 'img-src' || !/^https:\/\//i.test(event.blockedURI)) return;
  blockedImages.add(event.blockedURI);
  reportBlockedImages();
});

function postDirty(editorDirty: boolean): void {
  dirty = editorDirty || forcedDirty;
  post({ type: 'dirty', dirty });
}

function scheduleContents(next: MdzipWorkspaceSnapshot): void {
  snapshot = next;
  window.clearTimeout(contentsTimer);
  contentsTimer = window.setTimeout(() => {
    if (!snapshot) return;
    const message = contentsMessage(snapshot);
    const json = JSON.stringify(message);
    // Typing changes the snapshot all the time; the list only now and then.
    if (json === lastContents) return;
    lastContents = json;
    post(message as unknown as Record<string, unknown>);
  }, 120);
}

function markEdited(): void {
  if (!acceptChanges) return;
  changeSeq++;
  if (!stale) {
    stale = true;
    post({ type: 'stale' });
  }
}

// Write bytes to the scratch file. Writes run one at a time, in order; the
// browser writes to a swap file and swaps it in on close(), so Visual Studio
// never sees a half-written file.
// Resolves false if the write failed (the page has already reported it).
function write(bytes: Uint8Array, seq: number): Promise<boolean> {
  const target = scratch;
  writing = writing.then(async () => {
    if (!target) throw new Error('Visual Studio gave the editor no file to write to');
    const stream = await target.createWritable();
    await stream.write(new Blob([bytes as BlobPart]));
    await stream.close();
    const current = seq === changeSeq;
    if (current) stale = false;
    post({ type: 'written', current });
    return true;
  }).catch((error) => {
    post({ type: 'error', message: 'Could not keep your changes for saving: ' + errorText(error) });
    return false;
  });
  return writing;
}

function scheduleWrite(bytes: Uint8Array): void {
  if (!acceptChanges) return;
  markEdited();
  pendingBytes = bytes;
  pendingSeq = changeSeq;
  window.clearTimeout(writeTimer);
  writeTimer = window.setTimeout(() => {
    const bytesToWrite = pendingBytes;
    pendingBytes = null;
    if (bytesToWrite) void write(bytesToWrite, pendingSeq);
  }, WRITE_DELAY_MS);
}

async function open(name: string, scheme: 'light' | 'dark', handle: FileSystemFileHandle | null): Promise<void> {
  acceptChanges = false;
  openCount++;
  lastContents = '';
  stale = false;
  forcedDirty = false;
  fileName = name;
  colorScheme = scheme;
  scratch = handle;
  window.clearTimeout(writeTimer);
  pendingBytes = null;
  const response = await fetch(FILE_HOST + '/file?t=' + Date.now());
  if (!response.ok) throw new Error('Visual Studio could not read the file (' + response.status + ')');
  const bytes = new Uint8Array(await response.arrayBuffer());
  await show(bytes);
  post({ type: 'opened' });
  if (snapshot) scheduleContents(snapshot);
}

// Shows archive bytes in a new editor, at `initialPath` if given.
async function show(bytes: Uint8Array, initialPath?: string): Promise<void> {
  acceptChanges = false;
  // A new editor: count again (after Download Web Images, only the ones left).
  blockedImages.clear();
  reportBlockedImages();
  window.clearTimeout(writeTimer);
  pendingBytes = null;
  view?.destroy();
  view = new MdzipWorkspaceView(root, {
    controls: { preset: 'hosted-editor', search: true, navigation: navigationVisible },
    initialColorScheme: colorScheme,
    // Edits count in onChanged and the input events below, not here: this
    // fires after onChanged for the same edit and would make that write look stale.
    onDirtyChanged: (snapshot) => postDirty(snapshot.dirty),
    onChanged: (changed) => scheduleWrite(changed),
    onFailed: (error: unknown) => post({ type: 'error', message: errorText(error) }),
    onSnapshotChanged: (next) => scheduleContents(next),
    onSelectionChanged: (next) => scheduleContents(next),
  });
  await view.open(bytes, { mode: 'editable', fileName, worker: createWorker(), ...(initialPath ? { initialPath } : {}) });
  document.getElementById('mdzip-loading')?.remove();
  acceptChanges = true;
}

// Bytes the editor now shows that Visual Studio hasn't saved: write them
// to the scratch file and keep the file marked unsaved until it's saved.
function markUnsaved(bytes: Uint8Array): Promise<boolean> {
  changeSeq++;
  stale = true;
  post({ type: 'stale' });
  forcedDirty = true;
  postDirty(true);
  return write(bytes, changeSeq);
}

// The archive as it is now, with every edit.
async function currentBytes(): Promise<Uint8Array | null> {
  const flushed = await view?.flush();
  return flushed ? new Uint8Array(await flushed.bytes.arrayBuffer()) : null;
}

/**
 * Download Web Images: asks, downloads (Visual Studio fetches each image),
 * reopens the archive with them, unsaved, and lists what failed. `quiet`:
 * say nothing if there's nothing to download (after adding files).
 */
async function downloadWebImages(quiet: boolean): Promise<void> {
  if (!view || webImagesBusy) return;
  webImagesBusy = true;
  const opened = openCount;
  try {
    const before = await currentBytes();
    if (!before) return;
    const scan = await scanArchiveWebImages(before);
    if (!scan.urls.length) {
      if (!quiet) post({ type: 'notice', message: noWebImagesMessage(scan.badges.length) });
      return;
    }
    const choice = await askToDownload(colorScheme, { count: scan.urls.length, badges: scan.badges.length });
    if (!choice) return;

    const controller = new AbortController();
    const progress = showProgress(colorScheme);
    void progress.canceled.then(() => {
      controller.abort();
      imageFetcher.cancel();
    });
    let result;
    try {
      result = await downloadWebImagesIntoArchive(before, imageFetcher.fetcher, {
        recordSources: choice.recordSources,
        signal: controller.signal,
        onProgress: (p) => progress.update(p),
      });
    } finally {
      progress.close();
    }
    // Canceled, or the file was reloaded from disk meanwhile: change nothing.
    if (result.canceled || opened !== openCount) return;

    const path = snapshot?.currentPath ?? undefined;
    const wasDirty = dirty;
    if (result.added.length) {
      await show(result.bytes, path);
      await markUnsaved(result.bytes);
    }
    if ((await showResult(colorScheme, result)) === 'undo' && opened === openCount) {
      await show(before, path);
      if (wasDirty) await markUnsaved(before);
      else {
        forcedDirty = false;
        postDirty(false);
        // The scratch file still holds the downloaded images; put the archive back.
        await write(before, changeSeq);
      }
    }
  } catch (error) {
    post({ type: 'error', message: 'Could not download the images: ' + errorText(error) });
  } finally {
    webImagesBusy = false;
  }
}

// Commit pending editor text and write the scratch file. Resolves false if
// that failed (already reported).
async function flushAndWrite(): Promise<boolean> {
  if (!view) return false;
  window.clearTimeout(writeTimer);
  pendingBytes = null;
  const flushed = await view.flush();
  if (!flushed) return false;
  // The bytes hold every edit made up to now.
  const seq = changeSeq;
  return write(new Uint8Array(await flushed.bytes.arrayBuffer()), seq);
}

// Ctrl+S: write the scratch file, then ask Visual Studio to save it (it
// copies the file and answers 'persisted').
async function save(): Promise<void> {
  if (!view || saving) return;
  saving = true;
  try {
    if (await flushAndWrite()) post({ type: 'save' });
  } catch (error) {
    post({ type: 'error', message: 'Save failed: ' + errorText(error) });
  } finally {
    saving = false;
  }
}

// A save from Visual Studio (File > Save, Save All, the close prompt) is
// waiting: write the scratch file now and say whether it's current.
async function flushForHost(): Promise<void> {
  try {
    if (!stale) {
      post({ type: 'written', current: true });
      return;
    }
    if (!(await flushAndWrite())) post({ type: 'written', current: false, failed: true });
  } catch (error) {
    post({ type: 'error', message: 'Could not keep your changes for saving: ' + errorText(error) });
    post({ type: 'written', current: false, failed: true });
  }
}

// Edits the editor hasn't reported yet (typing it commits a moment later).
for (const type of ['beforeinput', 'paste', 'cut', 'drop']) document.addEventListener(type, markEdited, true);

async function act(message: ActMessage & { id?: number }, handles: unknown[]): Promise<void> {
  try {
    if (!view || !snapshot) throw new Error('The file is still opening.');
    if (webImagesBusy) throw new Error('Wait for Download Web Images to finish.');
    let addedWebImages = 0;
    const text = await runAction(view, snapshot, message, handles, { addedWebImages: (count) => (addedWebImages = count) });
    post({ type: 'acted', id: message.id, message: text });
    // A Markdown document added with images from the web: offer to copy them in.
    if (addedWebImages > 0) void downloadWebImages(true);
  } catch (error) {
    post({ type: 'acted', id: message.id });
    post({ type: 'error', message: errorText(error) });
  }
}

host?.addEventListener('message', (event) => {
  const message = event.data as { type?: string; fileName?: string; colorScheme?: 'light' | 'dark'; visible?: boolean; navigation?: boolean };
  switch (message.type) {
    case 'open':
      if (typeof message.navigation === 'boolean') navigationVisible = message.navigation;
      void open(message.fileName ?? 'document.mdz', message.colorScheme ?? 'dark', (event.additionalObjects?.[0] as FileSystemFileHandle | undefined) ?? null).catch((error) =>
        post({ type: 'error', message: 'Could not open the file: ' + errorText(error) }),
      );
      break;
    case 'flush':
      void flushForHost();
      break;
    case 'persisted':
      forcedDirty = false;
      dirty = false;
      view?.markPersisted();
      break;
    case 'colorScheme':
      if (message.colorScheme) {
        colorScheme = message.colorScheme;
        view?.setColorScheme(message.colorScheme);
      }
      break;
    case 'webImages':
      void downloadWebImages(false);
      break;
    case 'fetchedImage':
      imageFetcher.answer(event.data as FetchedImageMessage);
      break;
    case 'navigation':
      navigationVisible = message.visible === true;
      view?.setControls({ preset: 'hosted-editor', search: true, navigation: navigationVisible });
      break;
    case 'act':
      void act(event.data as ActMessage & { id?: number }, event.additionalObjects ?? []);
      break;
  }
});

// Ctrl+S while the editor has focus: WebView2 gets the key before Visual
// Studio does, so save from here.
window.addEventListener(
  'keydown',
  (event) => {
    if ((event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === 's') {
      event.preventDefault();
      void save();
    }
  },
  true,
);

post({ type: 'ready' });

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
//   { type: 'persisted' }                      the file was saved: clear dirty
//   { type: 'colorScheme', colorScheme }       Visual Studio's theme changed
// Messages to Visual Studio (chrome.webview.postMessage):
//   { type: 'ready' }                          the page is loaded; send 'open'
//   { type: 'opened' }                         the file is shown
//   { type: 'dirty', dirty }                   unsaved changes or not
//   { type: 'written' }                        the scratch file holds the latest bytes
//   { type: 'save' }                           Ctrl+S: the scratch file was just written; save it
//   { type: 'error', message }
import { MdzipWorkspaceView } from '@mdzip/editor';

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

// Write bytes to the scratch file. Writes run one at a time, in order; the
// browser writes to a swap file and swaps it in on close(), so Visual Studio
// never sees a half-written file.
// Resolves false if the write failed (the page has already reported it).
function write(bytes: Uint8Array): Promise<boolean> {
  const target = scratch;
  writing = writing.then(async () => {
    if (!target) throw new Error('Visual Studio gave the editor no file to write to');
    const stream = await target.createWritable();
    await stream.write(new Blob([bytes as BlobPart]));
    await stream.close();
    post({ type: 'written' });
    return true;
  }).catch((error) => {
    post({ type: 'error', message: 'Could not keep your changes for saving: ' + errorText(error) });
    return false;
  });
  return writing;
}

function scheduleWrite(bytes: Uint8Array): void {
  if (!acceptChanges) return;
  pendingBytes = bytes;
  window.clearTimeout(writeTimer);
  writeTimer = window.setTimeout(() => {
    const bytesToWrite = pendingBytes;
    pendingBytes = null;
    if (bytesToWrite) void write(bytesToWrite);
  }, WRITE_DELAY_MS);
}

async function open(fileName: string, colorScheme: 'light' | 'dark', handle: FileSystemFileHandle | null): Promise<void> {
  acceptChanges = false;
  scratch = handle;
  window.clearTimeout(writeTimer);
  pendingBytes = null;
  const response = await fetch(FILE_HOST + '/file?t=' + Date.now());
  if (!response.ok) throw new Error('Visual Studio could not read the file (' + response.status + ')');
  const bytes = new Uint8Array(await response.arrayBuffer());

  view?.destroy();
  view = new MdzipWorkspaceView(root, {
    controls: { preset: 'hosted-editor', search: true },
    initialColorScheme: colorScheme,
    onDirtyChanged: (snapshot) => post({ type: 'dirty', dirty: snapshot.dirty }),
    onChanged: (changed) => scheduleWrite(changed),
    onFailed: (error: unknown) => post({ type: 'error', message: errorText(error) }),
  });
  await view.open(bytes, { mode: 'editable', fileName, worker: createWorker() });
  document.getElementById('mdzip-loading')?.remove();
  acceptChanges = true;
  post({ type: 'opened' });
}

// Ctrl+S: commit pending editor text, write the scratch file, then ask
// Visual Studio to save it (it copies the file and answers 'persisted').
async function save(): Promise<void> {
  if (!view || saving) return;
  saving = true;
  try {
    window.clearTimeout(writeTimer);
    pendingBytes = null;
    const flushed = await view.flush();
    if (!flushed) return;
    if (await write(new Uint8Array(await flushed.bytes.arrayBuffer()))) post({ type: 'save' });
  } catch (error) {
    post({ type: 'error', message: 'Save failed: ' + errorText(error) });
  } finally {
    saving = false;
  }
}

host?.addEventListener('message', (event) => {
  const message = event.data as { type?: string; fileName?: string; colorScheme?: 'light' | 'dark' };
  switch (message.type) {
    case 'open':
      void open(message.fileName ?? 'document.mdz', message.colorScheme ?? 'dark', (event.additionalObjects?.[0] as FileSystemFileHandle | undefined) ?? null).catch((error) =>
        post({ type: 'error', message: 'Could not open the file: ' + errorText(error) }),
      );
      break;
    case 'persisted':
      view?.markPersisted();
      break;
    case 'colorScheme':
      if (message.colorScheme) view?.setColorScheme(message.colorScheme);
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

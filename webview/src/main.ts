// The MDZip editor inside Visual Studio's WebView2. All archive work (open,
// edit, save) happens here, in @mdzip/editor and @mdzip/core-js; the C#
// side (MdzEditorPane.cs) only reads and writes the file's bytes.
//
// Messages from Visual Studio (PostWebMessageAsJson):
//   { type: 'open', fileName, base64, colorScheme }  load a file
//   { type: 'save' }                                  flush and send the bytes back
//   { type: 'persisted' }                             the bytes were written: clear dirty
//   { type: 'colorScheme', colorScheme }              Visual Studio's theme changed
// Messages to Visual Studio (chrome.webview.postMessage):
//   { type: 'ready' }                                 the page is loaded; send 'open'
//   { type: 'opened' }                                the file is shown
//   { type: 'dirty', dirty }                          unsaved changes or not
//   { type: 'changed', base64 }                       current bytes after a change
//   { type: 'saveBytes', base64 }                     bytes to write, for a save
//   { type: 'error', message }
import { MdzipWorkspaceView } from '@mdzip/editor';

interface HostBridge {
  postMessage(message: unknown): void;
  addEventListener(type: 'message', listener: (event: { data: unknown }) => void): void;
}

const host = (window as unknown as { chrome?: { webview?: HostBridge } }).chrome?.webview;

function post(message: Record<string, unknown>): void {
  host?.postMessage(message);
}

function bytesToBase64(bytes: Uint8Array): string {
  let binary = '';
  const chunk = 0x8000;
  for (let i = 0; i < bytes.length; i += chunk) {
    binary += String.fromCharCode(...bytes.subarray(i, i + chunk));
  }
  return btoa(binary);
}

function base64ToBytes(base64: string): Uint8Array {
  const binary = atob(base64);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
  return bytes;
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
let saving = false;

async function open(fileName: string, base64: string, colorScheme: 'light' | 'dark'): Promise<void> {
  view?.destroy();
  view = new MdzipWorkspaceView(root, {
    controls: { preset: 'hosted-editor', search: true },
    initialColorScheme: colorScheme,
    onDirtyChanged: (snapshot) => post({ type: 'dirty', dirty: snapshot.dirty }),
    onChanged: (bytes) => post({ type: 'changed', base64: bytesToBase64(bytes) }),
    onFailed: (error: unknown) => post({ type: 'error', message: error instanceof Error ? error.message : String(error) }),
  });
  await view.open(base64ToBytes(base64), { mode: 'editable', fileName, worker: createWorker() });
  document.getElementById('mdzip-loading')?.remove();
  post({ type: 'opened' });
}

// Save: commit pending editor text, then hand the bytes to Visual Studio,
// which writes the file and answers 'persisted'.
async function save(): Promise<void> {
  if (!view || saving) return;
  saving = true;
  try {
    const flushed = await view.flush();
    if (!flushed) return;
    const bytes = new Uint8Array(await flushed.bytes.arrayBuffer());
    post({ type: 'saveBytes', base64: bytesToBase64(bytes) });
  } catch (error) {
    post({ type: 'error', message: 'Save failed: ' + (error instanceof Error ? error.message : String(error)) });
  } finally {
    saving = false;
  }
}

host?.addEventListener('message', (event) => {
  const message = event.data as { type?: string; fileName?: string; base64?: string; colorScheme?: 'light' | 'dark' };
  switch (message.type) {
    case 'open':
      void open(message.fileName ?? 'document.mdz', message.base64 ?? '', message.colorScheme ?? 'dark').catch((error) =>
        post({ type: 'error', message: 'Could not open the file: ' + (error instanceof Error ? error.message : String(error)) }),
      );
      break;
    case 'save':
      void save();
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

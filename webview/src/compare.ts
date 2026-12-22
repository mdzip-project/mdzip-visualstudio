// The compare and merge tabs inside Visual Studio (ComparePane.cs): two
// versions of an .mdz side by side, or the conflicts a Git merge left in one,
// with @mdzip/editor's MdzipDiffView and MdzipMergeView.
//
// As in main.ts, file bytes never pass through Visual Studio's process: the
// page reads each version from a https://mdzip-file.vs/add/... URL, and writes
// the merged archive to a scratch file through a writable handle, which
// Visual Studio then copies over the real one.
//
// Messages from Visual Studio:
//   { type: 'diff', before, after, rendered, colorScheme, colors }          show a comparison
//   { type: 'merge', fileName, url, versions, oursLabel, theirsLabel, keepMode, colorScheme, colors } + scratch handle
//   { type: 'saved' }                        the scratch file was copied (or that failed); the next write may start
//   { type: 'notice', text, actions }        show a bar of choices above the view (no text: hide it)
//   { type: 'theme', colorScheme, colors }   Visual Studio's theme changed
// Messages to Visual Studio:
//   { type: 'ready' }                        the page is loaded
//   { type: 'loaded', conflicts }            the view is shown
//   { type: 'refresh' }                      read both versions again
//   { type: 'rendered', rendered }           the rendered/source choice changed
//   { type: 'written' }                      the scratch file holds the merged archive: save it
//   { type: 'busy', busy }                   typing that isn't saved yet, or all saved: closing the tab waits for it
//   { type: 'complete', remaining }          Complete Merge, after every change was saved
//   { type: 'action', id }                   a choice in the bar
//   { type: 'error', message }
//   { type: 'blockedImages', count }         images from the web the page's CSP didn't load (0 for a new view); Visual Studio shows a bar
import { MdzipDiffView, type MdzipDiffSideInput, type MdzipDiffViewOptions } from '@mdzip/editor/diff-view';
import { MdzipMergeView, type MdzipMergeViewOptions } from '@mdzip/editor/merge-view';
import { watchBlockedImages } from './blocked-images';

interface HostBridge {
  postMessage(message: unknown): void;
  addEventListener(type: 'message', listener: (event: { data: unknown; additionalObjects?: unknown[] }) => void): void;
}
type Scheme = 'light' | 'dark';
interface Look { colorScheme: Scheme; colors?: Record<string, string> }
interface SideMessage { label: string; fileName: string; url?: string; missingMessage?: string }
interface DiffMessage extends Look { type: 'diff'; before: SideMessage; after: SideMessage; rendered?: boolean }
type Versions = Record<'base' | 'ours' | 'theirs', string | null>;
interface MergeMessage extends Look {
  type: 'merge'; fileName: string; url: string; versions?: Versions | null;
  oursLabel?: string; theirsLabel?: string; keepMode?: boolean;
}
interface NoticeMessage { type: 'notice'; text?: string; actions?: { id: string; label: string }[] }
type HostMessage = DiffMessage | MergeMessage | NoticeMessage | { type: 'saved' } | ({ type: 'theme' } & Look);

const host = (window as unknown as { chrome?: { webview?: HostBridge } }).chrome?.webview;
const root = document.getElementById('root')!;
const loading = document.getElementById('loading')!;
const notice = document.getElementById('notice')!;

let diffView: MdzipDiffView | null = null;
let mergeView: MdzipMergeView | null = null;
let lastDiff: DiffMessage | null = null;
let generation = 0;

function post(message: Record<string, unknown>): void {
  host?.postMessage(message);
}

// Counts the images from the web the page blocked, for Visual Studio's bar.
const blockedImages = watchBlockedImages(post);

function errorText(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function applyLook(look: Look): void {
  document.documentElement.style.colorScheme = look.colorScheme;
  for (const [name, value] of Object.entries(look.colors ?? {})) document.documentElement.style.setProperty('--mdzip-' + name, value);
}

async function read(url: string): Promise<Uint8Array> {
  const response = await fetch(url);
  if (!response.ok) throw new Error('Visual Studio could not read a version of the file (' + response.status + ')');
  return new Uint8Array(await response.arrayBuffer());
}

/** Starts a load: clears the last view, and returns a check for whether a newer load has replaced it. */
function begin(text: string): () => boolean {
  const mine = ++generation;
  loading.textContent = text;
  loading.hidden = false;
  root.hidden = true;
  diffView?.destroy();
  diffView = null;
  mergeView?.destroy();
  mergeView = null;
  root.replaceChildren();
  return () => mine === generation;
}

function shown(conflicts?: number): void {
  loading.hidden = true;
  root.hidden = false;
  post({ type: 'loaded', conflicts });
}

// ---------- Compare ----------

async function showDiff(message: DiffMessage): Promise<void> {
  lastDiff = message;
  applyLook(message);
  blockedImages.reset();
  const current = begin('Loading comparison…');
  const side = async (input: SideMessage): Promise<MdzipDiffSideInput> => ({
    bytes: input.url ? await read(input.url) : undefined,
    label: input.label,
    fileName: input.fileName,
    missingMessage: input.missingMessage,
  });
  const [before, after] = await Promise.all([side(message.before), side(message.after)]);
  if (!current()) return;
  const options: MdzipDiffViewOptions = {
    before,
    after,
    showUnchanged: true,
    navigationVisible: true,
    rendered: message.rendered ?? false,
    colorScheme: message.colorScheme,
    toolbarDensity: 'dense',
    onRenderedChanged(rendered) {
      if (lastDiff) lastDiff = { ...lastDiff, rendered };
      post({ type: 'rendered', rendered });
    },
    toolbarActions: [{ id: 'refresh', label: 'Refresh comparison', icon: 'refresh', run: () => post({ type: 'refresh' }) }],
    onFailed: (error) => post({ type: 'error', message: errorText(error) }),
  };
  const view = new MdzipDiffView(root, options);
  diffView = view;
  await view.open(options);
  if (current()) shown();
}

// ---------- Merge ----------

let scratch: FileSystemFileHandle | null = null;
let pending: Uint8Array | null = null;
let writing: Promise<void> | null = null;
let saved: (() => void) | null = null;
/** The last change couldn't be written: Complete Merge tries it again first. */
let unwritten = false;

// The merge view reports typing a moment after it stops; wait a little longer than that.
const SETTLE_MS = 1000;
let busy = false;
let settleTimer: number | undefined;

function setBusy(value: boolean): void {
  if (busy === value) return;
  busy = value;
  post({ type: 'busy', busy });
}

function typed(): void {
  if (!mergeView) return;
  setBusy(true);
  window.clearTimeout(settleTimer);
  settleTimer = window.setTimeout(() => {
    settleTimer = undefined;
    if (!writing) setBusy(false);
  }, SETTLE_MS);
}
for (const type of ['beforeinput', 'keydown', 'paste', 'cut', 'drop', 'click']) root.addEventListener(type, typed, true);

/** Hands changes to Visual Studio one at a time; while one is being saved, only the newest of the rest is kept. */
function queueWrite(bytes: Uint8Array): void {
  pending = bytes;
  if (writing) return;
  setBusy(true);
  writing = (async () => {
    try {
      while (pending) {
        const next = pending;
        pending = null;
        if (!scratch) throw new Error('Visual Studio gave the page no file to write to.');
        const stream = await scratch.createWritable();
        await stream.write(new Blob([next as BlobPart]));
        await stream.close();
        unwritten = false;
        const copied = new Promise<void>((resolve) => { saved = resolve; });
        post({ type: 'written' });
        await copied;
      }
    } catch (error) {
      unwritten = true;
      post({ type: 'error', message: 'Could not save the merge: ' + errorText(error) });
    } finally {
      writing = null;
      if (settleTimer === undefined) setBusy(false);
    }
  })();
}

async function showMerge(message: MergeMessage, handle: FileSystemFileHandle | undefined): Promise<void> {
  applyLook(message);
  blockedImages.reset();
  const rendered = message.keepMode ? mergeView?.isRendered ?? false : false;
  const selected = message.keepMode ? mergeView?.selectedFile : null;
  const current = begin('Loading conflicts…');
  lastDiff = null;
  pending = null;
  // Wait for a save that's under way, so it can't land in the new scratch file.
  await writing;
  unwritten = false;
  const version = async (url: string | null) => (url ? { bytes: await read(url) } : null);
  const [bytes, base, ours, theirs] = await Promise.all([
    read(message.url), version(message.versions?.base ?? null), version(message.versions?.ours ?? null), version(message.versions?.theirs ?? null),
  ]);
  if (!current()) return;
  scratch = handle ?? null;
  const options: MdzipMergeViewOptions = {
    bytes,
    fileName: message.fileName,
    versions: message.versions ? { base, ours, theirs } : undefined,
    oursLabel: message.oursLabel,
    theirsLabel: message.theirsLabel,
    // Source by default: the result can be edited there.
    rendered,
    colorScheme: message.colorScheme,
    toolbarDensity: 'dense',
    onChange(change) {
      if (change.bytes && current()) queueWrite(change.bytes);
    },
    async onComplete(event) {
      const bytes = unwritten ? mergeView?.getArchiveBytes() : null;
      if (bytes) queueWrite(bytes);
      while (writing) await writing;
      // A failure was already reported: the file doesn't have the last change, so don't complete.
      if (!unwritten) post({ type: 'complete', remaining: event.remaining });
    },
    onFailed: (error) => post({ type: 'error', message: errorText(error) }),
  };
  const view = new MdzipMergeView(root, options);
  mergeView = view;
  await view.open(options);
  if (selected && view.files.some((file) => file.path === selected)) await view.selectFile(selected);
  if (current()) shown(view.conflictCount);
}

/**
 * Changes an open merge between light and dark. MdzipMergeView takes its color
 * scheme only when it opens a file, which would drop the undo history, so this
 * sets the classes and the field it uses for what it draws next.
 */
function recolorMerge(look: Look): void {
  applyLook(look);
  if (!mergeView) return;
  (mergeView as unknown as { colorScheme: Scheme }).colorScheme = look.colorScheme;
  for (const element of root.querySelectorAll('.mdzip-diff-root')) {
    element.classList.toggle('mdzip-diff-scheme-dark', look.colorScheme === 'dark');
    element.classList.toggle('mdzip-diff-scheme-light', look.colorScheme === 'light');
  }
  for (const element of root.querySelectorAll('.mdzip-diff-preview-scope')) element.classList.toggle('mdzip-theme-dark', look.colorScheme === 'dark');
}

// ---------- The bar of choices ----------

function showNotice(message: NoticeMessage): void {
  notice.hidden = !message.text;
  const text = document.createElement('span');
  text.textContent = message.text ?? '';
  notice.replaceChildren(text, ...(message.actions ?? []).map((action) => {
    const button = document.createElement('button');
    button.type = 'button';
    button.textContent = action.label;
    button.addEventListener('click', () => post({ type: 'action', id: action.id }));
    return button;
  }));
}

function run(work: Promise<void>): void {
  work.catch((error) => {
    loading.textContent = errorText(error);
    post({ type: 'error', message: errorText(error) });
  });
}

host?.addEventListener('message', (event) => {
  const message = event.data as HostMessage;
  switch (message.type) {
    case 'diff':
      run(showDiff(message));
      break;
    case 'merge':
      run(showMerge(message, event.additionalObjects?.[0] as FileSystemFileHandle | undefined));
      break;
    case 'saved':
      saved?.();
      saved = null;
      break;
    case 'notice':
      showNotice(message);
      break;
    case 'theme':
      // A merge keeps its undo history: only its colors change. A comparison is drawn again.
      if (lastDiff) run(showDiff({ ...lastDiff, colorScheme: message.colorScheme, colors: message.colors }));
      else recolorMerge(message);
      break;
  }
});

// The merge saves itself, and reloading the page would throw its undo history away.
window.addEventListener('keydown', (event) => {
  const key = event.key.toLowerCase();
  if ((event.ctrlKey && !event.altKey && (key === 's' || key === 'r')) || key === 'f5') event.preventDefault();
});

post({ type: 'ready' });

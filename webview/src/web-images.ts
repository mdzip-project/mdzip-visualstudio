// Download Web Images (as in MDZip Studio 1.10, studio#45): copies a
// document's web images into the .mdz. Finding and rewriting them is
// @mdzip/editor's (downloadWebImagesIntoArchive); the download is Visual
// Studio's (WebImageFetch.cs), which checks every address before it connects.
// The page can't download them itself: its Content-Security-Policy only lets
// it reach https://mdzip-file.vs, and a browser fetch can't refuse a public
// name that points at the local network.
//
// Messages:
//   to Visual Studio:   { type: 'fetchImage', id, url }   download one image
//                       { type: 'cancelImages' }          stop them all
//   from Visual Studio: { type: 'fetchedImage', id, ok, url? , reason?, status? }
//                       url: where the page reads the bytes from, once
//
// The dialogs are drawn here, in the page, in greyscale.
import type { MdzipWebImageDownloadResult, MdzipWebImageFailureReason, MdzipWebImageFetcher, MdzipWebImageFetchResult } from '@mdzip/editor';

export interface FetchedImageMessage {
  type: 'fetchedImage';
  id: number;
  ok: boolean;
  url?: string;
  reason?: MdzipWebImageFailureReason;
  status?: number;
}

export interface HostImageFetcher {
  fetcher: MdzipWebImageFetcher;
  /** Hand it each 'fetchedImage' message. */
  answer(message: FetchedImageMessage): void;
  /** Stops every download (Visual Studio's too); each pending one resolves 'canceled'. */
  cancel(): void;
}

/** The download function for @mdzip/editor: asks Visual Studio for each image. */
export function hostImageFetcher(post: (message: Record<string, unknown>) => void): HostImageFetcher {
  let nextId = 0;
  const pending = new Map<number, (result: MdzipWebImageFetchResult) => void>();
  const settle = (id: number, result: MdzipWebImageFetchResult) => {
    const resolve = pending.get(id);
    pending.delete(id);
    resolve?.(result);
  };
  return {
    fetcher: (url, { signal }) => new Promise((resolve) => {
      if (signal?.aborted) return resolve({ ok: false, reason: 'canceled' });
      const id = ++nextId;
      pending.set(id, resolve);
      signal?.addEventListener('abort', () => settle(id, { ok: false, reason: 'canceled' }), { once: true });
      post({ type: 'fetchImage', id, url });
    }),
    answer: (message) => {
      if (!pending.has(message.id)) return;
      if (!message.ok || !message.url) {
        settle(message.id, { ok: false, reason: message.reason ?? 'network', ...(message.status ? { status: message.status } : {}) });
        return;
      }
      fetch(message.url)
        .then(async (response) => {
          if (!response.ok) throw new Error(String(response.status));
          settle(message.id, { ok: true, bytes: new Uint8Array(await response.arrayBuffer()) });
        })
        .catch(() => settle(message.id, { ok: false, reason: 'network' }));
    },
    cancel: () => {
      post({ type: 'cancelImages' });
      for (const id of [...pending.keys()]) settle(id, { ok: false, reason: 'canceled' });
    },
  };
}

// ---------- Words (the same as Studio's src/app/core/web-images.ts) ----------

/** "6 images" / "1 image". */
export function imageCount(count: number): string {
  return `${count} image${count === 1 ? '' : 's'}`;
}

/** Why one image couldn't be copied, in plain words. */
export function webImageFailureText(reason: MdzipWebImageFailureReason, status?: number): string {
  switch (reason) {
    case 'not-https': return "not a secure (https) address, so it wasn't downloaded";
    case 'local-address': return 'on this computer or your local network';
    case 'not-found': return 'not found' + (status ? ` (${status})` : '');
    case 'refused':
      return status === 429
        ? 'the website said too many requests (429); try again later'
        : 'the website refused' + (status ? ` (${status})` : '');
    case 'server-error': return 'the website had a problem' + (status ? ` (${status})` : '');
    case 'timeout': return 'took too long';
    case 'too-large': return 'too large (over 20 MB)';
    case 'total-too-large': return 'over the 100 MB limit for all images together';
    case 'too-many': return 'over the limit of 200 images';
    case 'not-image': return "what came back isn't an image";
    case 'canceled': return 'canceled';
    case 'network': return "couldn't connect";
  }
  return "couldn't connect";
}

/** A short line for the address in the result list: host and path, no scheme or query. */
export function shortImageUrl(url: string): string {
  try {
    const parsed = new URL(url);
    const text = `${parsed.host}${parsed.pathname}`;
    return text.length > 70 ? `${text.slice(0, 40)}…${text.slice(-28)}` : text;
  } catch {
    return url;
  }
}

/** The result dialog's first sentence. */
export function webImageResultSummary(result: Pick<MdzipWebImageDownloadResult, 'added' | 'failed'>): string {
  const added = result.added.length;
  const failed = result.failed.length;
  if (!added && !failed) return 'There were no images to download.';
  if (!failed) return `Added ${imageCount(added)} to the file.`;
  const rest = failed === 1
    ? "1 couldn't be added and still loads from the web:"
    : `${failed} couldn't be added and still load from the web:`;
  return added ? `Added ${imageCount(added)} to the file. ${rest}` : `No images were added. ${rest.replace(/^1 couldn't/, "It couldn't").replace(/^\d+ couldn't/, "They couldn't")}`;
}

/** What to say when there's nothing to download. */
export function noWebImagesMessage(badges: number): string {
  return badges
    ? 'This document has no images from the web to download (status badges stay links).'
    : 'This document has no images from the web.';
}

// ---------- Dialogs ----------

const STYLE = `
.mdz-wi-backdrop { position: fixed; inset: 0; z-index: 1000; display: flex; align-items: center; justify-content: center; background: rgba(0,0,0,.45); font: 13px "Segoe UI", sans-serif; }
.mdz-wi-dialog { box-sizing: border-box; width: min(92vw, 500px); max-height: 86vh; overflow: auto; padding: 16px 18px 14px; border: 1px solid #3f3f46; border-radius: 4px; background: #252526; color: #e0e0e0; box-shadow: 0 8px 28px rgba(0,0,0,.5); }
.mdz-wi-light .mdz-wi-dialog { border-color: #c8c8c8; background: #fafafa; color: #1e1e1e; box-shadow: 0 8px 28px rgba(0,0,0,.25); }
.mdz-wi-dialog h2 { margin: 0 0 10px; font-size: 15px; font-weight: 600; }
.mdz-wi-dialog p { margin: 0 0 10px; line-height: 1.45; }
.mdz-wi-dialog .mdz-wi-hint { color: #a0a0a0; font-size: 12px; }
.mdz-wi-light .mdz-wi-dialog .mdz-wi-hint { color: #616161; }
.mdz-wi-dialog label { display: flex; gap: 6px; align-items: center; margin: 0 0 10px; }
.mdz-wi-dialog ul { margin: 0 0 10px; padding-left: 18px; max-height: 40vh; overflow: auto; }
.mdz-wi-dialog li { margin: 0 0 4px; overflow-wrap: anywhere; }
.mdz-wi-dialog code { font: 12px Consolas, monospace; }
.mdz-wi-dialog progress { width: 100%; margin: 0 0 10px; accent-color: #8a8a8a; }
.mdz-wi-buttons { display: flex; justify-content: flex-end; gap: 8px; margin-top: 6px; }
.mdz-wi-buttons button { min-width: 80px; padding: 4px 12px; border: 1px solid #5a5a5a; border-radius: 2px; background: transparent; color: inherit; font: inherit; cursor: pointer; }
.mdz-wi-buttons button:hover { background: rgba(128,128,128,.18); }
.mdz-wi-buttons button.mdz-wi-primary { border-color: #d0d0d0; background: #d0d0d0; color: #1e1e1e; }
.mdz-wi-light .mdz-wi-buttons button { border-color: #a0a0a0; }
.mdz-wi-light .mdz-wi-buttons button.mdz-wi-primary { border-color: #3c3c3c; background: #3c3c3c; color: #fff; }
.mdz-wi-buttons button:focus-visible { outline: 1px solid #9a9a9a; outline-offset: 2px; }
`;

function ensureStyle(): void {
  if (document.getElementById('mdz-wi-style')) return;
  const style = document.createElement('style');
  style.id = 'mdz-wi-style';
  style.textContent = STYLE;
  document.head.appendChild(style);
}

function el<K extends keyof HTMLElementTagNameMap>(tag: K, props: Partial<HTMLElementTagNameMap[K]> & { className?: string } = {}, children: (Node | string)[] = []): HTMLElementTagNameMap[K] {
  const node = Object.assign(document.createElement(tag), props);
  for (const child of children) node.append(child);
  return node;
}

interface DialogButton<T> {
  label: string;
  value: T;
  primary?: boolean;
}

interface OpenDialog<T> {
  done: Promise<T>;
  close(value: T): void;
  body: HTMLElement;
}

/** A modal dialog over the editor. Escape picks `escape`; Enter the primary button. */
function openDialog<T>(colorScheme: 'light' | 'dark', title: string, content: Node[], buttons: DialogButton<T>[], escape: T | undefined): OpenDialog<T> {
  ensureStyle();
  const backdrop = el('div', { className: 'mdz-wi-backdrop' + (colorScheme === 'light' ? ' mdz-wi-light' : '') });
  const titleId = 'mdz-wi-title-' + Math.random().toString(36).slice(2);
  const body = el('div', { className: 'mdz-wi-body' }, content);
  const row = el('div', { className: 'mdz-wi-buttons' });
  const dialog = el('div', { className: 'mdz-wi-dialog' }, [el('h2', { id: titleId }, [title]), body, row]);
  dialog.setAttribute('role', 'dialog');
  dialog.setAttribute('aria-modal', 'true');
  dialog.setAttribute('aria-labelledby', titleId);
  backdrop.append(dialog);
  const previous = document.activeElement as HTMLElement | null;
  let resolve!: (value: T) => void;
  const done = new Promise<T>((r) => (resolve = r));
  let closed = false;
  const close = (value: T) => {
    if (closed) return;
    closed = true;
    backdrop.remove();
    previous?.focus?.();
    resolve(value);
  };
  let primary: HTMLButtonElement | undefined;
  for (const button of buttons) {
    const node = el('button', { type: 'button', className: button.primary ? 'mdz-wi-primary' : '', textContent: button.label });
    node.addEventListener('click', () => close(button.value));
    row.append(node);
    if (button.primary) primary = node;
  }
  backdrop.addEventListener('keydown', (event) => {
    event.stopPropagation();
    if (event.key === 'Escape' && escape !== undefined) {
      event.preventDefault();
      close(escape);
    } else if (event.key === 'Tab') {
      // Keep focus inside the dialog.
      const focusable = [...dialog.querySelectorAll<HTMLElement>('button, input')].filter((n) => !(n as HTMLInputElement).disabled);
      const index = focusable.indexOf(document.activeElement as HTMLElement);
      const next = event.shiftKey ? (index <= 0 ? focusable.length - 1 : index - 1) : (index + 1) % focusable.length;
      event.preventDefault();
      focusable[next]?.focus();
    }
  });
  document.body.append(backdrop);
  (primary ?? row.querySelector('button'))?.focus();
  return { done, close, body };
}

export interface WebImagesOffer {
  count: number;
  badges: number;
}

/** "This document uses 6 images from the web…": resolves the choice, or null for Not now. */
export function askToDownload(colorScheme: 'light' | 'dark', offer: WebImagesOffer, recordSources = true): Promise<{ recordSources: boolean } | null> {
  const record = el('input', { type: 'checkbox', checked: recordSources, className: 'mdz-wi-record' });
  const content: Node[] = [
    el('p', {}, [`This document uses ${imageCount(offer.count)} from the web. They still load from their websites, so the file isn't self-contained. Download them into the file?`]),
  ];
  if (offer.badges > 0) {
    content.push(el('p', { className: 'mdz-wi-hint' }, [
      `${offer.badges === 1 ? '1 status badge stays a link' : offer.badges + ' status badges stay links'}, since it's meant to show the latest status.`,
    ]));
  }
  content.push(el('label', {}, [record, 'Note where each one came from']));
  content.push(el('p', { className: 'mdz-wi-hint' }, ["Downloading contacts those websites. Only copy images you're allowed to share."]));
  const dialog = openDialog<boolean>(colorScheme, 'Images from the web', content, [
    { label: 'Not now', value: false },
    { label: 'Download', value: true, primary: true },
  ], false);
  return dialog.done.then((yes) => (yes ? { recordSources: record.checked } : null));
}

export interface ProgressDialog {
  update(progress: { done: number; total: number }): void;
  close(): void;
  /** Resolves when Cancel is chosen. */
  canceled: Promise<void>;
}

/** "Downloading 3 of 6…" with Cancel. */
export function showProgress(colorScheme: 'light' | 'dark'): ProgressDialog {
  const text = el('p', { className: 'mdz-wi-progress-text' }, ['Downloading…']);
  const bar = el('progress', { max: 1, value: 0 });
  const dialog = openDialog<'cancel' | 'closed'>(colorScheme, 'Downloading images', [text, bar], [{ label: 'Cancel', value: 'cancel' }], 'cancel');
  return {
    update: ({ done, total }) => {
      text.textContent = `Downloading ${done < total ? done + 1 : total} of ${total}…`;
      bar.max = total || 1;
      bar.value = done;
    },
    close: () => dialog.close('closed'),
    canceled: dialog.done.then((value) => (value === 'cancel' ? undefined : new Promise<void>(() => {}))),
  };
}

/** The result: what was added, and why each failure failed. Resolves 'undo' or 'ok'. */
export function showResult(colorScheme: 'light' | 'dark', result: Pick<MdzipWebImageDownloadResult, 'added' | 'failed'>): Promise<'undo' | 'ok'> {
  const content: Node[] = [el('p', { className: 'mdz-wi-summary' }, [webImageResultSummary(result)])];
  if (result.failed.length) {
    content.push(el('ul', { className: 'mdz-wi-failures' }, result.failed.map((item) => {
      const code = el('code', { title: item.url }, [shortImageUrl(item.url)]);
      return el('li', {}, [code, ' — ', webImageFailureText(item.reason, item.status)]);
    })));
  }
  const buttons: DialogButton<'undo' | 'ok'>[] = [];
  if (result.added.length) {
    content.push(el('p', { className: 'mdz-wi-hint' }, ["The document isn't saved yet."]));
    buttons.push({ label: 'Undo', value: 'undo' });
  }
  buttons.push({ label: 'OK', value: 'ok', primary: true });
  return openDialog(colorScheme, 'Images from the web', content, buttons, 'ok').done;
}

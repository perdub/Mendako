import type { GmMenuCommand, GmNotificationDetails, GmOpenInTabOptions } from './types';

export function gmAddStyle(css: string): HTMLStyleElement {
  const style = document.createElement('style');
  style.setAttribute('data-mendako-gm', '1');
  style.textContent = css;
  const target = document.head || document.documentElement;
  target.appendChild(style);
  return style;
}

export function gmAddElement<K extends keyof HTMLElementTagNameMap>(
  parentOrTag: Node | K,
  tagOrAttrs?: K | Record<string, unknown>,
  attrs?: Record<string, unknown>,
): HTMLElement {
  let parent: Node;
  let tag: string;
  let props: Record<string, unknown>;

  if (typeof parentOrTag === 'string') {
    parent = document.head || document.documentElement;
    tag = parentOrTag;
    props = (tagOrAttrs as Record<string, unknown>) || {};
  } else {
    parent = parentOrTag;
    tag = String(tagOrAttrs || 'div');
    props = attrs || {};
  }

  const el = document.createElement(tag);
  for (const [key, val] of Object.entries(props)) {
    if (key === 'textContent') {
      el.textContent = String(val ?? '');
    } else if (val !== undefined && val !== null) {
      el.setAttribute(key, String(val));
    }
  }
  parent.appendChild(el);
  return el;
}

export function gmSetClipboard(text: string): void {
  if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
    void navigator.clipboard.writeText(String(text)).catch(() => {
      legacyCopy(String(text));
    });
    return;
  }
  legacyCopy(String(text));
}

function legacyCopy(text: string): void {
  const ta = document.createElement('textarea');
  ta.value = text;
  ta.style.position = 'fixed';
  ta.style.opacity = '0';
  document.documentElement.appendChild(ta);
  ta.select();
  try {
    document.execCommand('copy');
  } catch {
    // Ignore copy failure
  }
  ta.remove();
}

export function gmOpenInTab(
  url: string,
  options?: boolean | GmOpenInTabOptions,
): { close: () => void; closed: boolean } {
  const active = typeof options === 'boolean' ? !options : (options?.active ?? true);
  const win = window.open(url, '_blank', 'noopener,noreferrer');
  if (win && !active) {
    try {
      win.blur();
      window.focus();
    } catch {
      // Ignore focus error
    }
  }
  return {
    get closed() {
      return win ? win.closed : true;
    },
    close() {
      try {
        win?.close();
      } catch {
        // Ignore close error
      }
    },
  };
}

export function gmNotification(
  textOrDetails: string | GmNotificationDetails,
  title?: string,
): void {
  const details: GmNotificationDetails =
    typeof textOrDetails === 'string'
      ? { text: textOrDetails, title }
      : textOrDetails;

  if (typeof Notification !== 'undefined' && Notification.permission === 'granted') {
    const n = new Notification(details.title || 'Mendako', {
      body: details.text,
      icon: details.image,
    });
    if (details.onclick) n.onclick = details.onclick;
    if (details.timeout && details.timeout > 0) {
      window.setTimeout(() => {
        n.close();
        details.ondone?.();
      }, details.timeout);
    }
    return;
  }

  console.info(`[Mendako GM Notification] ${details.title ? `${details.title}: ` : ''}${details.text}`);
  details.ondone?.();
}

export class GmMenuRegistry {
  private nextId = 1;
  private readonly commands = new Map<string, GmMenuCommand>();

  register(caption: string, callback: () => void, accessKey?: string): string {
    const id = `gm-cmd-${this.nextId}`;
    this.nextId += 1;
    this.commands.set(id, { id, caption, accessKey, callback });
    return id;
  }

  unregister(id: string): void {
    this.commands.delete(id);
  }

  list(): GmMenuCommand[] {
    return Array.from(this.commands.values());
  }
}

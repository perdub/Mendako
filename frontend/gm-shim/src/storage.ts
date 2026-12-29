import type { GmValue, GmValueChangeListener } from './types';

interface ListenerRecord {
  id: number;
  name: string;
  callback: GmValueChangeListener;
}

export class GmStorage {
  private readonly prefix: string;
  private nextListenerId = 1;
  private readonly listeners = new Map<number, ListenerRecord>();
  private readonly memoryFallback = new Map<string, string>();
  private storageListenerBound = false;

  constructor(namespaceKey = 'default') {
    const safeNs = namespaceKey.replace(/[^a-zA-Z0-9._-]/g, '_').slice(0, 64) || 'default';
    this.prefix = `__mendako_gm:${safeNs}:`;
    this.bindCrossTabSync();
  }

  private fullKey(name: string): string {
    return `${this.prefix}${name}`;
  }

  private readRaw(key: string): string | null {
    try {
      return window.localStorage.getItem(key);
    } catch {
      return this.memoryFallback.get(key) ?? null;
    }
  }

  private writeRaw(key: string, value: string): void {
    try {
      window.localStorage.setItem(key, value);
    } catch {
      this.memoryFallback.set(key, value);
    }
  }

  private removeRaw(key: string): void {
    try {
      window.localStorage.removeItem(key);
    } catch {
      this.memoryFallback.delete(key);
    }
  }

  private decode<T extends GmValue>(raw: string | null): T | undefined {
    if (raw === null) return undefined;
    try {
      return JSON.parse(raw) as T;
    } catch {
      return raw as unknown as T;
    }
  }

  private notify(
    name: string,
    oldValue: GmValue | undefined,
    newValue: GmValue | undefined,
    remote: boolean,
  ): void {
    for (const rec of this.listeners.values()) {
      if (rec.name === name) {
        try {
          rec.callback(name, oldValue, newValue, remote);
        } catch {
          // Ignore listener exceptions
        }
      }
    }
  }

  private bindCrossTabSync(): void {
    if (this.storageListenerBound || typeof window === 'undefined') return;
    this.storageListenerBound = true;
    window.addEventListener('storage', (ev) => {
      if (!ev.key || !ev.key.startsWith(this.prefix)) return;
      const name = ev.key.slice(this.prefix.length);
      this.notify(name, this.decode(ev.oldValue), this.decode(ev.newValue), true);
    });
  }

  getValue<T extends GmValue = GmValue>(name: string, defaultValue?: T): T | undefined {
    const raw = this.readRaw(this.fullKey(name));
    if (raw === null) return defaultValue;
    return this.decode<T>(raw);
  }

  setValue(name: string, value: GmValue): void {
    const key = this.fullKey(name);
    const oldValue = this.decode(this.readRaw(key));
    const encoded = JSON.stringify(value);
    this.writeRaw(key, encoded);
    this.notify(name, oldValue, value, false);
  }

  deleteValue(name: string): void {
    const key = this.fullKey(name);
    const oldValue = this.decode(this.readRaw(key));
    this.removeRaw(key);
    this.notify(name, oldValue, undefined, false);
  }

  listValues(): string[] {
    const out: string[] = [];
    try {
      for (let i = 0; i < window.localStorage.length; i += 1) {
        const k = window.localStorage.key(i);
        if (k && k.startsWith(this.prefix)) {
          out.push(k.slice(this.prefix.length));
        }
      }
      return out;
    } catch {
      for (const k of this.memoryFallback.keys()) {
        if (k.startsWith(this.prefix)) {
          out.push(k.slice(this.prefix.length));
        }
      }
      return out;
    }
  }

  addValueChangeListener(name: string, callback: GmValueChangeListener): number {
    const id = this.nextListenerId;
    this.nextListenerId += 1;
    this.listeners.set(id, { id, name, callback });
    return id;
  }

  removeValueChangeListener(listenerId: number): void {
    this.listeners.delete(listenerId);
  }
}

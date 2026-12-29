import { gmAddElement, gmAddStyle, GmMenuRegistry, gmNotification, gmOpenInTab, gmSetClipboard } from './dom';
import { createDefaultMetadata, parseUserScriptMetadata } from './metadata';
import { GmStorage } from './storage';
import type { GmAsyncApi, GmInfo, GmScriptMetadata, GmValue } from './types';
import { gmXmlHttpRequest } from './xhr';

const INSTALLED_KEY = Symbol.for('mendako.gm_shim.v1');

function buildInfo(meta: GmScriptMetadata): GmInfo {
  return {
    script: meta,
    scriptMetaStr: meta.rawHeader,
    scriptHandler: 'Mendako',
    version: '1.0.0',
    platform: {
      os: navigator.platform || 'unknown',
      browserName: 'browser',
      arch: 'unknown',
    },
    injectInto: 'page',
  };
}

export function createGmScope(metaInput?: Partial<GmScriptMetadata> | string) {
  const meta =
    typeof metaInput === 'string'
      ? parseUserScriptMetadata(metaInput)
      : { ...createDefaultMetadata(), ...metaInput };
  const storage = new GmStorage(meta.namespace + ':' + meta.name);
  const menu = new GmMenuRegistry();
  const info = buildInfo(meta);

  const GM: GmAsyncApi = {
    info,
    getValue: async <T extends GmValue = GmValue>(name: string, defaultValue?: T) =>
      storage.getValue<T>(name, defaultValue),
    setValue: async (name: string, value: GmValue) => {
      storage.setValue(name, value);
    },
    deleteValue: async (name: string) => {
      storage.deleteValue(name);
    },
    listValues: async () => storage.listValues(),
    addStyle: async (css: string) => gmAddStyle(css),
    addElement: async (parentOrTag, tagOrAttrs, attrs) =>
      gmAddElement(parentOrTag, tagOrAttrs, attrs),
    setClipboard: async (text: string) => {
      gmSetClipboard(text);
    },
    openInTab: async (url, options) => gmOpenInTab(url, options),
    notification: async (textOrDetails, title) => {
      gmNotification(textOrDetails, title);
    },
    registerMenuCommand: async (caption, callback, accessKey) =>
      menu.register(caption, callback, accessKey),
    unregisterMenuCommand: async (id) => {
      menu.unregister(id);
    },
    xmlHttpRequest: gmXmlHttpRequest,
    getResourceText: async () => '',
    getResourceUrl: async () => '',
  };

  return {
    unsafeWindow: window,
    GM,
    GM_info: info,
    GM_getValue: <T extends GmValue = GmValue>(name: string, defaultValue?: T) =>
      storage.getValue<T>(name, defaultValue),
    GM_setValue: (name: string, value: GmValue) => storage.setValue(name, value),
    GM_deleteValue: (name: string) => storage.deleteValue(name),
    GM_listValues: () => storage.listValues(),
    GM_addValueChangeListener: (
      name: string,
      cb: Parameters<GmStorage['addValueChangeListener']>[1],
    ) => storage.addValueChangeListener(name, cb),
    GM_removeValueChangeListener: (id: number) => storage.removeValueChangeListener(id),
    GM_addStyle: gmAddStyle,
    GM_addElement: gmAddElement,
    GM_setClipboard: gmSetClipboard,
    GM_openInTab: gmOpenInTab,
    GM_notification: gmNotification,
    GM_registerMenuCommand: (caption: string, cb: () => void, accessKey?: string) =>
      menu.register(caption, cb, accessKey),
    GM_unregisterMenuCommand: (id: string) => menu.unregister(id),
    GM_xmlhttpRequest: gmXmlHttpRequest,
    GM_log: (...args: unknown[]) => console.log('[Mendako GM]', ...args),
    GM_getResourceText: () => '',
    GM_getResourceURL: () => '',
    listMenuCommands: () => menu.list(),
  };
}

function installGlobalShim() {
  const win = window as unknown as Record<string | symbol, unknown>;
  if (win[INSTALLED_KEY]) return;
  win[INSTALLED_KEY] = true;

  const scope = createGmScope({ name: 'Mendako Global Userscript Environment' });

  Object.assign(win, {
    unsafeWindow: scope.unsafeWindow,
    GM: scope.GM,
    GM_info: scope.GM_info,
    GM_getValue: scope.GM_getValue,
    GM_setValue: scope.GM_setValue,
    GM_deleteValue: scope.GM_deleteValue,
    GM_listValues: scope.GM_listValues,
    GM_addValueChangeListener: scope.GM_addValueChangeListener,
    GM_removeValueChangeListener: scope.GM_removeValueChangeListener,
    GM_addStyle: scope.GM_addStyle,
    GM_addElement: scope.GM_addElement,
    GM_setClipboard: scope.GM_setClipboard,
    GM_openInTab: scope.GM_openInTab,
    GM_notification: scope.GM_notification,
    GM_registerMenuCommand: scope.GM_registerMenuCommand,
    GM_unregisterMenuCommand: scope.GM_unregisterMenuCommand,
    GM_xmlhttpRequest: scope.GM_xmlhttpRequest,
    GM_log: scope.GM_log,
    GM_getResourceText: scope.GM_getResourceText,
    GM_getResourceURL: scope.GM_getResourceURL,
    __mendakoGM: {
      createScope: createGmScope,
      parseMetadata: parseUserScriptMetadata,
      listMenuCommands: scope.listMenuCommands,
    },
  });
}

installGlobalShim();

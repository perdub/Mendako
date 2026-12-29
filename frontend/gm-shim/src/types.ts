export type GmValue = string | number | boolean | null | GmValue[] | { [key: string]: GmValue };

export interface GmScriptMetadata {
  name: string;
  namespace: string;
  version: string;
  description: string;
  author: string;
  match: string[];
  include: string[];
  exclude: string[];
  grant: string[];
  require: string[];
  runAt: string;
  rawHeader: string;
}

export interface GmInfo {
  script: GmScriptMetadata;
  scriptMetaStr: string;
  scriptHandler: string;
  version: string;
  platform: {
    os: string;
    browserName: string;
    arch: string;
  };
  injectInto: 'page';
}

export interface GmXhrResponse<T = string> {
  readyState: number;
  status: number;
  statusText: string;
  responseHeaders: string;
  responseText: string;
  response: T;
  finalUrl: string;
}

export interface GmXhrDetails<T = string> {
  method?: string;
  url: string;
  headers?: Record<string, string>;
  data?: string | URLSearchParams | FormData | Blob | ArrayBuffer;
  responseType?: 'text' | 'json' | 'arraybuffer' | 'blob';
  timeout?: number;
  overrideMimeType?: string;
  anonymous?: boolean;
  withCredentials?: boolean;
  onload?: (response: GmXhrResponse<T>) => void;
  onerror?: (response: GmXhrResponse<T>) => void;
  ontimeout?: () => void;
  onabort?: () => void;
  onreadystatechange?: (response: GmXhrResponse<T>) => void;
  onprogress?: (event: { loaded: number; total: number; lengthComputable: boolean }) => void;
}

export interface GmXhrHandle {
  abort: () => void;
}

export interface GmNotificationDetails {
  text: string;
  title?: string;
  image?: string;
  timeout?: number;
  onclick?: () => void;
  ondone?: () => void;
}

export interface GmOpenInTabOptions {
  active?: boolean;
  insert?: boolean;
  setParent?: boolean;
}

export interface GmMenuCommand {
  id: string;
  caption: string;
  accessKey?: string;
  callback: () => void;
}

export type GmValueChangeListener = (
  name: string,
  oldValue: GmValue | undefined,
  newValue: GmValue | undefined,
  remote: boolean,
) => void;

export interface GmAsyncApi {
  info: GmInfo;
  getValue: <T extends GmValue = GmValue>(name: string, defaultValue?: T) => Promise<T | undefined>;
  setValue: (name: string, value: GmValue) => Promise<void>;
  deleteValue: (name: string) => Promise<void>;
  listValues: () => Promise<string[]>;
  addStyle: (css: string) => Promise<HTMLStyleElement>;
  addElement: <K extends keyof HTMLElementTagNameMap>(
    parentOrTag: Node | K,
    tagOrAttrs?: K | Record<string, unknown>,
    attrs?: Record<string, unknown>,
  ) => Promise<HTMLElement>;
  setClipboard: (text: string, info?: string) => Promise<void>;
  openInTab: (url: string, options?: boolean | GmOpenInTabOptions) => Promise<{ close: () => void; closed: boolean }>;
  notification: (textOrDetails: string | GmNotificationDetails, title?: string) => Promise<void>;
  registerMenuCommand: (caption: string, callback: () => void, accessKey?: string) => Promise<string>;
  unregisterMenuCommand: (id: string) => Promise<void>;
  xmlHttpRequest: <T = string>(details: GmXhrDetails<T>) => GmXhrHandle;
  getResourceText: (name: string) => Promise<string>;
  getResourceUrl: (name: string) => Promise<string>;
}

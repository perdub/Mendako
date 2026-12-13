import type { Monaco } from '@monaco-editor/react';

export interface MonacoDisposable {
  dispose(): void;
}

export interface MonacoPosition {
  lineNumber: number;
  column: number;
}

export interface MonacoModel {
  uri: unknown;
  getValue(): string;
  getWordUntilPosition(position: MonacoPosition): { startColumn: number; endColumn: number };
}

export interface MonacoStandaloneEditor {
  getModel(): MonacoModel | null;
  getValue(): string;
  revealLineInCenter(lineNumber: number): void;
  setPosition(position: MonacoPosition): void;
  focus(): void;
}

interface MonacoCompletionContext {
  triggerCharacter?: string;
}

export interface ScriptDiagnosticDto {
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
  severity: 'error' | 'warning' | 'info' | string;
  code: string;
  message: string;
}

export interface ScriptCompletionItemDto {
  label: string;
  kind: string;
  insertText: string;
  detail?: string | null;
  sortText: string;
  filterText: string;
}

export interface ScriptHoverDto {
  markdown: string;
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
}

export interface ScriptDefinitionDto {
  kind: 'source' | 'metadata' | string;
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
  symbolName?: string | null;
  previewCode?: string | null;
}

interface PendingRequest {
  resolve: (value: unknown) => void;
  reject: (err: Error) => void;
  timer: number;
}

export type LanguageWsStatus = 'connecting' | 'connected' | 'disconnected' | 'error';

export class ScriptLanguageWsClient {
  private ws: WebSocket | null = null;
  private connectPromise: Promise<WebSocket> | null = null;
  private nextId = 1;
  private pending = new Map<string, PendingRequest>();
  private disposed = false;
  private onDiagnostics?: (diagnostics: ScriptDiagnosticDto[]) => void;
  private onStatusChange?: (status: LanguageWsStatus) => void;

  constructor(
    onDiagnostics?: (diagnostics: ScriptDiagnosticDto[]) => void,
    onStatusChange?: (status: LanguageWsStatus) => void,
  ) {
    this.onDiagnostics = onDiagnostics;
    this.onStatusChange = onStatusChange;
  }

  public setDiagnosticsHandler(handler: (diagnostics: ScriptDiagnosticDto[]) => void): void {
    this.onDiagnostics = handler;
  }

  public setStatusHandler(handler: (status: LanguageWsStatus) => void): void {
    this.onStatusChange = handler;
  }

  public async syncDiagnostics(code: string): Promise<ScriptDiagnosticDto[]> {
    const res = (await this.sendRequest({ type: 'sync', code })) as {
      diagnostics?: ScriptDiagnosticDto[];
    };
    const items = res.diagnostics ?? [];
    this.onDiagnostics?.(items);
    return items;
  }

  public async getCompletions(
    code: string,
    line: number,
    column: number,
    triggerChar?: string,
  ): Promise<ScriptCompletionItemDto[]> {
    const res = (await this.sendRequest({
      type: 'completion',
      code,
      line,
      column,
      triggerChar,
    })) as { items?: ScriptCompletionItemDto[] };
    return res.items ?? [];
  }

  public async getHover(code: string, line: number, column: number): Promise<ScriptHoverDto | null> {
    const res = (await this.sendRequest({
      type: 'hover',
      code,
      line,
      column,
    })) as { hover?: ScriptHoverDto | null };
    return res.hover ?? null;
  }

  public async getDefinition(
    code: string,
    line: number,
    column: number,
  ): Promise<ScriptDefinitionDto | null> {
    const res = (await this.sendRequest({
      type: 'definition',
      code,
      line,
      column,
    })) as { definition?: ScriptDefinitionDto | null };
    return res.definition ?? null;
  }

  public dispose(): void {
    this.disposed = true;
    for (const req of this.pending.values()) {
      window.clearTimeout(req.timer);
      req.reject(new Error('Language client disposed.'));
    }
    this.pending.clear();
    if (this.ws && this.ws.readyState <= WebSocket.OPEN) {
      this.ws.close();
    }
    this.ws = null;
    this.connectPromise = null;
  }

  private async ensureSocket(): Promise<WebSocket> {
    if (this.disposed) {
      throw new Error('Language client disposed.');
    }
    if (this.ws && this.ws.readyState === WebSocket.OPEN) {
      return this.ws;
    }
    if (this.connectPromise) {
      return this.connectPromise;
    }

    const protocol = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
    const url = `${protocol}//${window.location.host}/api/scripts/ws`;
    this.onStatusChange?.('connecting');

    this.connectPromise = new Promise<WebSocket>((resolve, reject) => {
      const socket = new WebSocket(url);

      socket.onopen = () => {
        this.ws = socket;
        this.connectPromise = null;
        this.onStatusChange?.('connected');
        resolve(socket);
      };

      socket.onmessage = (event) => {
        try {
          const msg = JSON.parse(String(event.data)) as { id?: string; error?: string };
          if (!msg.id) return;
          const entry = this.pending.get(msg.id);
          if (!entry) return;
          this.pending.delete(msg.id);
          window.clearTimeout(entry.timer);
          if (msg.error) {
            entry.reject(new Error(msg.error));
          } else {
            entry.resolve(msg);
          }
        } catch {
          // Ignore malformed server payload
        }
      };

      socket.onerror = () => {
        this.connectPromise = null;
        this.onStatusChange?.('error');
        reject(new Error('WebSocket language connection failed.'));
      };

      socket.onclose = () => {
        if (this.ws === socket) {
          this.ws = null;
        }
        this.connectPromise = null;
        if (!this.disposed) {
          this.onStatusChange?.('disconnected');
        }
      };
    });

    return this.connectPromise;
  }

  private async sendRequest(payload: Record<string, unknown>): Promise<unknown> {
    const socket = await this.ensureSocket();
    const id = String(this.nextId++);

    return new Promise((resolve, reject) => {
      const timer = window.setTimeout(() => {
        this.pending.delete(id);
        reject(new Error('Language server request timed out.'));
      }, 6000);

      this.pending.set(id, { resolve, reject, timer });
      socket.send(JSON.stringify({ id, ...payload }));
    });
  }
}

function mapCompletionKind(monaco: Monaco, kind: string): number {
  const k = monaco.languages.CompletionItemKind;
  switch (kind) {
    case 'Method':
      return k.Method;
    case 'Property':
      return k.Property;
    case 'Field':
      return k.Field;
    case 'Class':
      return k.Class;
    case 'Interface':
      return k.Interface;
    case 'Struct':
      return k.Struct;
    case 'Enum':
      return k.Enum;
    case 'EnumMember':
      return k.EnumMember;
    case 'Keyword':
      return k.Keyword;
    case 'Variable':
      return k.Variable;
    case 'Module':
      return k.Module;
    case 'Constant':
      return k.Constant;
    case 'Event':
      return k.Event;
    case 'Function':
      return k.Function;
    case 'Snippet':
      return k.Snippet;
    default:
      return k.Text;
  }
}

export function registerCSharpLanguageProviders(
  monaco: Monaco,
  client: ScriptLanguageWsClient,
  onMetadataDefinition: (def: ScriptDefinitionDto) => void,
): MonacoDisposable[] {
  const completionDisposable = monaco.languages.registerCompletionItemProvider('csharp', {
    triggerCharacters: ['.'],
    provideCompletionItems: async (
      model: MonacoModel,
      position: MonacoPosition,
      context: MonacoCompletionContext,
    ) => {
      try {
        const word = model.getWordUntilPosition(position);
        const range = {
          startLineNumber: position.lineNumber,
          endLineNumber: position.lineNumber,
          startColumn: word.startColumn,
          endColumn: word.endColumn,
        };
        const items = await client.getCompletions(
          model.getValue(),
          position.lineNumber,
          position.column,
          context.triggerCharacter,
        );

        return {
          suggestions: items.map((item) => ({
            label: item.label,
            kind: mapCompletionKind(monaco, item.kind),
            insertText: item.insertText,
            detail: item.detail ?? undefined,
            sortText: item.sortText,
            filterText: item.filterText,
            range,
          })),
        };
      } catch {
        return { suggestions: [] };
      }
    },
  });

  const hoverDisposable = monaco.languages.registerHoverProvider('csharp', {
    provideHover: async (model: MonacoModel, position: MonacoPosition) => {
      try {
        const hover = await client.getHover(
          model.getValue(),
          position.lineNumber,
          position.column,
        );
        if (!hover) return null;
        return {
          range: new monaco.Range(
            hover.startLine,
            hover.startColumn,
            hover.endLine,
            hover.endColumn,
          ),
          contents: [{ value: hover.markdown }],
        };
      } catch {
        return null;
      }
    },
  });

  const definitionDisposable = monaco.languages.registerDefinitionProvider('csharp', {
    provideDefinition: async (model: MonacoModel, position: MonacoPosition) => {
      try {
        const def = await client.getDefinition(
          model.getValue(),
          position.lineNumber,
          position.column,
        );
        if (!def) return null;

        if (def.kind === 'metadata') {
          onMetadataDefinition(def);
          return null;
        }

        return {
          uri: model.uri,
          range: new monaco.Range(
            def.startLine,
            def.startColumn,
            def.endLine,
            def.endColumn,
          ),
        };
      } catch {
        return null;
      }
    },
  });

  return [completionDisposable, hoverDisposable, definitionDisposable];
}

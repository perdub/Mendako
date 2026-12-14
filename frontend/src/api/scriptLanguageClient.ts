import type { Monaco } from '@monaco-editor/react';
import type * as monacoEditor from 'monaco-editor';

export type MonacoStandaloneEditor = monacoEditor.editor.IStandaloneCodeEditor;
export type MonacoDisposable = monacoEditor.IDisposable;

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
  documentation?: string | null;
  sortText: string;
  filterText: string;
  itemId?: string | null;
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

export interface ScriptTextEditDto {
  startLine: number;
  startColumn: number;
  endLine: number;
  endColumn: number;
  newText: string;
}

export interface ScriptCodeActionDto {
  title: string;
  kind: string;
  isPreferred: boolean;
  diagnosticCode?: string | null;
  edits: ScriptTextEditDto[];
}

export interface ScriptSignatureParameterDto {
  label: string;
  documentation?: string | null;
}

export interface ScriptSignatureInformationDto {
  label: string;
  documentation?: string | null;
  parameters: ScriptSignatureParameterDto[];
}

export interface ScriptSignatureHelpDto {
  signatures: ScriptSignatureInformationDto[];
  activeSignature: number;
  activeParameter: number;
}

const CSHARP_TOKEN_COLORS: Record<string, string> = {
  namespace: 'D4D4D4',
  class: '4EC9B0',
  struct: '86C691',
  interface: 'B8D7A3',
  enum: 'B8D7A3',
  delegate: '4EC9B0',
  typeParameter: 'B8D7A3',
  method: 'DCDCAA',
  property: '9CDCFE',
  field: '9CDCFE',
  enumMember: '4FC1FF',
  event: 'DCDCAA',
  parameter: '9CDCFE',
  variable: '9CDCFE',
  constant: '4FC1FF',
  controlKeyword: 'C586C0',
  keyword: '569CD6',
  operator: 'D4D4D4',
  string: 'CE9178',
  stringEscape: 'D7BA7D',
  number: 'B5CEA8',
  comment: '6A9955',
  preprocessor: '9B9B9B',
};

export const CSHARP_SEMANTIC_LEGEND: monacoEditor.languages.SemanticTokensLegend = {
  tokenTypes: Object.keys(CSHARP_TOKEN_COLORS),
  tokenModifiers: ['static'],
};

export const MENDAKO_CSHARP_THEME = 'mendako-csharp-dark';

const SEMANTIC_STYLE_ELEMENT_ID = 'mendako-csharp-semantic-token-styles';

export function ensureSemanticTokenStyles(): void {
  if (typeof document === 'undefined') return;
  if (document.getElementById(SEMANTIC_STYLE_ELEMENT_ID)) return;

  const css = Object.entries(CSHARP_TOKEN_COLORS)
    .map(([token, hex]) => `.monaco-editor .view-lines .mendako-tok-${token} { color: #${hex} !important; }`)
    .join('\n');

  const styleEl = document.createElement('style');
  styleEl.id = SEMANTIC_STYLE_ELEMENT_ID;
  styleEl.textContent = css;
  document.head.appendChild(styleEl);
}

export function buildSemanticTokenDecorations(
  monaco: Monaco,
  model: monacoEditor.editor.ITextModel,
  data: Uint32Array,
): monacoEditor.editor.IModelDeltaDecoration[] {
  const tokenTypes = CSHARP_SEMANTIC_LEGEND.tokenTypes;
  const lineCount = model.getLineCount();
  const decorations: monacoEditor.editor.IModelDeltaDecoration[] = [];

  let line = 1;
  let col = 1;

  for (let i = 0; i + 4 < data.length; i += 5) {
    const deltaLine = data[i];
    const deltaStart = data[i + 1];
    const length = data[i + 2];
    const tokenTypeIdx = data[i + 3];

    if (deltaLine > 0) {
      line += deltaLine;
      col = deltaStart + 1;
    } else {
      col += deltaStart;
    }

    if (length <= 0 || line < 1 || line > lineCount) continue;
    const tokenName = tokenTypes[tokenTypeIdx];
    if (!tokenName) continue;

    const maxCol = model.getLineMaxColumn(line);
    const endCol = col + length;
    if (col < 1 || endCol > maxCol) continue;

    decorations.push({
      range: new monaco.Range(line, col, line, endCol),
      options: {
        inlineClassName: `mendako-tok-${tokenName}`,
      },
    });
  }

  return decorations;
}

export function defineMendakoCSharpTheme(monaco: Monaco): void {
  ensureSemanticTokenStyles();
  monaco.editor.defineTheme(MENDAKO_CSHARP_THEME, {
    base: 'vs-dark',
    inherit: true,
    rules: Object.entries(CSHARP_TOKEN_COLORS).map(([token, foreground]) => ({
      token,
      foreground,
    })),
    colors: {
      'editor.background': '#1e1e1e',
      'editorLineNumber.foreground': '#5a5a5a',
      'editorLineNumber.activeForeground': '#c6c6c6',
      'editor.lineHighlightBackground': '#262626',
    },
  });
}

interface PendingRequest {
  type: string;
  sentAt: number;
  resolve: (value: unknown) => void;
  reject: (err: Error) => void;
  timer: number;
}

class RequestCancelledError extends Error {
  constructor() {
    super('Request cancelled.');
    this.name = 'RequestCancelledError';
  }
}

export type LanguageWsStatus = 'connecting' | 'connected' | 'disconnected' | 'error';

export class ScriptLanguageWsClient {
  private ws: WebSocket | null = null;
  private connectPromise: Promise<WebSocket> | null = null;
  private nextId = 1;
  private pending = new Map<string, PendingRequest>();
  private latestIdByType = new Map<string, string>();
  private disposed = false;
  private onDiagnostics?: (diagnostics: ScriptDiagnosticDto[]) => void;
  private onStatusChange?: (status: LanguageWsStatus, latencyMs?: number) => void;
  private reconnectTimer: number | null = null;

  constructor(
    onDiagnostics?: (diagnostics: ScriptDiagnosticDto[]) => void,
    onStatusChange?: (status: LanguageWsStatus, latencyMs?: number) => void,
  ) {
    this.onDiagnostics = onDiagnostics;
    this.onStatusChange = onStatusChange;
  }

  public setDiagnosticsHandler(handler: (diagnostics: ScriptDiagnosticDto[]) => void): void {
    this.onDiagnostics = handler;
  }

  public setStatusHandler(handler: (status: LanguageWsStatus, latencyMs?: number) => void): void {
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

  public async getSemanticTokens(
    code: string,
    token?: monacoEditor.CancellationToken,
  ): Promise<Uint32Array> {
    const res = (await this.sendRequest({ type: 'semanticTokens', code }, token)) as {
      data?: number[];
    };
    return new Uint32Array(res.data ?? []);
  }

  public async getCompletions(
    code: string,
    line: number,
    column: number,
    triggerChar?: string,
    token?: monacoEditor.CancellationToken,
  ): Promise<ScriptCompletionItemDto[]> {
    const res = (await this.sendRequest(
      {
        type: 'completion',
        code,
        line,
        column,
        triggerChar,
      },
      token,
    )) as { items?: ScriptCompletionItemDto[] };
    return res.items ?? [];
  }

  public async resolveCompletion(
    itemId: string,
    token?: monacoEditor.CancellationToken,
  ): Promise<ScriptCompletionItemDto | null> {
    const res = (await this.sendRequest(
      {
        type: 'completionResolve',
        itemId,
      },
      token,
    )) as { item?: ScriptCompletionItemDto | null };
    return res.item ?? null;
  }

  public async getHover(
    code: string,
    line: number,
    column: number,
    token?: monacoEditor.CancellationToken,
  ): Promise<ScriptHoverDto | null> {
    const res = (await this.sendRequest(
      {
        type: 'hover',
        code,
        line,
        column,
      },
      token,
    )) as { hover?: ScriptHoverDto | null };
    return res.hover ?? null;
  }

  public async getSignatureHelp(
    code: string,
    line: number,
    column: number,
    token?: monacoEditor.CancellationToken,
  ): Promise<ScriptSignatureHelpDto | null> {
    const res = (await this.sendRequest(
      {
        type: 'signatureHelp',
        code,
        line,
        column,
      },
      token,
    )) as { signatureHelp?: ScriptSignatureHelpDto | null };
    return res.signatureHelp ?? null;
  }

  public async getDefinition(
    code: string,
    line: number,
    column: number,
    token?: monacoEditor.CancellationToken,
  ): Promise<ScriptDefinitionDto | null> {
    const res = (await this.sendRequest(
      {
        type: 'definition',
        code,
        line,
        column,
      },
      token,
    )) as { definition?: ScriptDefinitionDto | null };
    return res.definition ?? null;
  }

  public async getCodeActions(
    code: string,
    startLine: number,
    startColumn: number,
    endLine: number,
    endColumn: number,
    includeRefactorings = true,
    token?: monacoEditor.CancellationToken,
  ): Promise<ScriptCodeActionDto[]> {
    const res = (await this.sendRequest(
      {
        type: 'codeActions',
        code,
        startLine,
        startColumn,
        endLine,
        endColumn,
        includeRefactorings,
      },
      token,
    )) as { actions?: ScriptCodeActionDto[] };
    return res.actions ?? [];
  }

  public async formatDocument(
    code: string,
    token?: monacoEditor.CancellationToken,
  ): Promise<ScriptTextEditDto[]> {
    const res = (await this.sendRequest({ type: 'format', code }, token)) as {
      edits?: ScriptTextEditDto[];
    };
    return res.edits ?? [];
  }

  public async getRenameEdits(
    code: string,
    line: number,
    column: number,
    newName: string,
    token?: monacoEditor.CancellationToken,
  ): Promise<ScriptTextEditDto[]> {
    const res = (await this.sendRequest(
      {
        type: 'rename',
        code,
        line,
        column,
        newName,
      },
      token,
    )) as { edits?: ScriptTextEditDto[] };
    return res.edits ?? [];
  }

  public dispose(): void {
    this.disposed = true;
    if (this.reconnectTimer !== null) {
      window.clearTimeout(this.reconnectTimer);
      this.reconnectTimer = null;
    }
    for (const req of this.pending.values()) {
      window.clearTimeout(req.timer);
      req.reject(new Error('Language client disposed.'));
    }
    this.pending.clear();
    this.latestIdByType.clear();
    if (this.ws && this.ws.readyState <= WebSocket.OPEN) {
      this.ws.close();
    }
    this.ws = null;
    this.connectPromise = null;
  }

  private cancelRequest(targetId: string): void {
    const entry = this.pending.get(targetId);
    if (!entry) return;
    this.pending.delete(targetId);
    window.clearTimeout(entry.timer);
    if (this.ws && this.ws.readyState === WebSocket.OPEN) {
      this.ws.send(JSON.stringify({ type: 'cancel', targetId }));
    }
    entry.reject(new RequestCancelledError());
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
          const msg = JSON.parse(String(event.data)) as {
            id?: string;
            error?: string;
            cancelled?: boolean;
          };
          if (!msg.id) return;
          const entry = this.pending.get(msg.id);
          if (!entry) return;
          this.pending.delete(msg.id);
          window.clearTimeout(entry.timer);
          if (msg.cancelled) {
            entry.reject(new RequestCancelledError());
          } else if (msg.error) {
            entry.reject(new Error(msg.error));
          } else {
            const latency = Math.max(1, Math.round(performance.now() - entry.sentAt));
            this.onStatusChange?.('connected', latency);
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
          if (this.reconnectTimer === null) {
            this.reconnectTimer = window.setTimeout(() => {
              this.reconnectTimer = null;
              if (!this.disposed) {
                void this.ensureSocket().catch(() => {});
              }
            }, 1500);
          }
        }
      };
    });

    return this.connectPromise;
  }

  private async sendRequest(
    payload: { type: string } & Record<string, unknown>,
    token?: monacoEditor.CancellationToken,
  ): Promise<unknown> {
    if (token?.isCancellationRequested) {
      throw new RequestCancelledError();
    }

    const socket = await this.ensureSocket();
    if (token?.isCancellationRequested) {
      throw new RequestCancelledError();
    }

    const previousId = this.latestIdByType.get(payload.type);
    if (previousId) {
      this.cancelRequest(previousId);
    }

    const id = String(this.nextId++);
    this.latestIdByType.set(payload.type, id);

    return new Promise((resolve, reject) => {
      let tokenSub: MonacoDisposable | undefined;
      const cleanup = () => {
        tokenSub?.dispose();
        if (this.latestIdByType.get(payload.type) === id) {
          this.latestIdByType.delete(payload.type);
        }
      };

      const timer = window.setTimeout(() => {
        cleanup();
        this.pending.delete(id);
        reject(new Error('Language server request timed out.'));
      }, 6000);

      this.pending.set(id, {
        type: payload.type,
        sentAt: performance.now(),
        resolve: (val) => {
          cleanup();
          resolve(val);
        },
        reject: (err) => {
          cleanup();
          reject(err);
        },
        timer,
      });

      if (token) {
        tokenSub = token.onCancellationRequested(() => {
          this.cancelRequest(id);
        });
      }

      socket.send(JSON.stringify({ id, ...payload }));
    });
  }
}

function mapCompletionKind(monaco: Monaco, kind: string): monacoEditor.languages.CompletionItemKind {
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

function toMonacoRange(monaco: Monaco, edit: ScriptTextEditDto): monacoEditor.IRange {
  return new monaco.Range(edit.startLine, edit.startColumn, edit.endLine, edit.endColumn);
}

type CompletionWithMeta = monacoEditor.languages.CompletionItem & { _itemId?: string | null };

function isZeroArgMethodWithoutOverloads(detail?: string | null): boolean {
  if (!detail) return false;
  if (/\(\+\s*\d+\s*overload/i.test(detail)) return false;
  const openIdx = detail.indexOf('(');
  const closeIdx = detail.indexOf(')', openIdx + 1);
  if (openIdx < 0 || closeIdx < 0) return false;
  return detail.slice(openIdx + 1, closeIdx).trim().length === 0;
}

function buildCompletionInsert(
  monaco: Monaco,
  item: ScriptCompletionItemDto,
  hasTrailingCallOrGeneric: boolean,
): {
  insertText: string;
  insertTextRules?: monacoEditor.languages.CompletionItemInsertTextRule;
  command?: monacoEditor.languages.Command;
} {
  if (hasTrailingCallOrGeneric || (item.kind !== 'Method' && item.kind !== 'Function')) {
    return { insertText: item.insertText };
  }

  if (isZeroArgMethodWithoutOverloads(item.detail)) {
    return {
      insertText: `${item.insertText}()$0`,
      insertTextRules: monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet,
    };
  }

  return {
    insertText: `${item.insertText}($0)`,
    insertTextRules: monaco.languages.CompletionItemInsertTextRule.InsertAsSnippet,
    command: {
      id: 'editor.action.triggerParameterHints',
      title: 'Trigger Parameter Hints',
    },
  };
}

export function registerCSharpLanguageProviders(
  monaco: Monaco,
  client: ScriptLanguageWsClient,
  onMetadataDefinition: (def: ScriptDefinitionDto) => void,
): MonacoDisposable[] {
  const langConfigDisposable = monaco.languages.setLanguageConfiguration('csharp', {
    comments: {
      lineComment: '//',
      blockComment: ['/*', '*/'],
    },
    brackets: [
      ['{', '}'],
      ['[', ']'],
      ['(', ')'],
    ],
    autoClosingPairs: [
      { open: '{', close: '}' },
      { open: '[', close: ']' },
      { open: '(', close: ')' },
      { open: '"', close: '"', notIn: ['string'] },
      { open: "'", close: "'", notIn: ['string'] },
    ],
    surroundingPairs: [
      { open: '{', close: '}' },
      { open: '[', close: ']' },
      { open: '(', close: ')' },
      { open: '"', close: '"' },
      { open: "'", close: "'" },
      { open: '<', close: '>' },
    ],
    indentationRules: {
      increaseIndentPattern: /^.*\{[^}"']*$/,
      decreaseIndentPattern: /^\s*\}.*$/,
    },
    onEnterRules: [
      {
        beforeText: /^\s*\/\/\/.*$/,
        action: { indentAction: monaco.languages.IndentAction.None, appendText: '/// ' },
      },
      {
        beforeText: /^.*\{\s*$/,
        afterText: /^\s*\}.*$/,
        action: { indentAction: monaco.languages.IndentAction.IndentOutdent },
      },
    ],
  });

  const completionDisposable = monaco.languages.registerCompletionItemProvider('csharp', {
    triggerCharacters: ['.'],
    provideCompletionItems: async (
      model: monacoEditor.editor.ITextModel,
      position: monacoEditor.Position,
      context: monacoEditor.languages.CompletionContext,
      token: monacoEditor.CancellationToken,
    ) => {
      try {
        const word = model.getWordUntilPosition(position);
        const range = {
          startLineNumber: position.lineNumber,
          endLineNumber: position.lineNumber,
          startColumn: word.startColumn,
          endColumn: word.endColumn,
        };
        const afterText = model.getLineContent(position.lineNumber).slice(word.endColumn - 1);
        const hasTrailingCallOrGeneric = /^\s*[<(]/.test(afterText);

        const items = await client.getCompletions(
          model.getValue(),
          position.lineNumber,
          position.column,
          context.triggerCharacter,
          token,
        );

        return {
          suggestions: items.map((item): CompletionWithMeta => {
            const insertion = buildCompletionInsert(monaco, item, hasTrailingCallOrGeneric);
            return {
              label: item.label,
              kind: mapCompletionKind(monaco, item.kind),
              insertText: insertion.insertText,
              insertTextRules: insertion.insertTextRules,
              command: insertion.command,
              detail: item.detail ?? undefined,
              documentation: item.documentation ?? undefined,
              sortText: item.sortText,
              filterText: item.filterText,
              range,
              _itemId: item.itemId,
            };
          }),
        };
      } catch {
        return { suggestions: [] };
      }
    },
    resolveCompletionItem: async (
      item: monacoEditor.languages.CompletionItem,
      token: monacoEditor.CancellationToken,
    ) => {
      const meta = item as CompletionWithMeta;
      if (!meta._itemId) return item;
      try {
        const resolved = await client.resolveCompletion(meta._itemId, token);
        if (resolved) {
          const full = resolved.detail ?? '';
          const newlineIdx = full.indexOf('\n');
          const summary = newlineIdx >= 0 ? full.slice(0, newlineIdx).trim() : full.trim();
          const docs = newlineIdx >= 0 ? full.slice(newlineIdx + 1).trim() : '';
          return {
            ...item,
            detail: summary || item.detail,
            documentation: docs || resolved.documentation || item.documentation,
          };
        }
      } catch {
        // Ignore cancellation/resolve failure
      }
      return item;
    },
  });

  const semanticTokensDisposable = monaco.languages.registerDocumentSemanticTokensProvider('csharp', {
    getLegend: () => CSHARP_SEMANTIC_LEGEND,
    provideDocumentSemanticTokens: async (
      model: monacoEditor.editor.ITextModel,
      _lastResultId: string | null,
      token: monacoEditor.CancellationToken,
    ) => {
      try {
        const data = await client.getSemanticTokens(model.getValue(), token);
        return { data };
      } catch {
        return null;
      }
    },
    releaseDocumentSemanticTokens: () => {},
  });

  const signatureHelpDisposable = monaco.languages.registerSignatureHelpProvider('csharp', {
    signatureHelpTriggerCharacters: ['(', ','],
    signatureHelpRetriggerCharacters: [','],
    provideSignatureHelp: async (
      model: monacoEditor.editor.ITextModel,
      position: monacoEditor.Position,
      token: monacoEditor.CancellationToken,
    ) => {
      try {
        const sig = await client.getSignatureHelp(
          model.getValue(),
          position.lineNumber,
          position.column,
          token,
        );
        if (!sig || sig.signatures.length === 0) return null;
        return {
          value: {
            signatures: sig.signatures.map((s) => ({
              label: s.label,
              documentation: s.documentation ?? undefined,
              parameters: s.parameters.map((p) => ({
                label: p.label,
                documentation: p.documentation ?? undefined,
              })),
            })),
            activeSignature: sig.activeSignature,
            activeParameter: sig.activeParameter,
          },
          dispose: () => {},
        };
      } catch {
        return null;
      }
    },
  });

  const hoverDisposable = monaco.languages.registerHoverProvider('csharp', {
    provideHover: async (
      model: monacoEditor.editor.ITextModel,
      position: monacoEditor.Position,
      token: monacoEditor.CancellationToken,
    ) => {
      try {
        const hover = await client.getHover(
          model.getValue(),
          position.lineNumber,
          position.column,
          token,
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
    provideDefinition: async (
      model: monacoEditor.editor.ITextModel,
      position: monacoEditor.Position,
      token: monacoEditor.CancellationToken,
    ) => {
      try {
        const def = await client.getDefinition(
          model.getValue(),
          position.lineNumber,
          position.column,
          token,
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

  const codeActionDisposable = monaco.languages.registerCodeActionProvider(
    'csharp',
    {
      provideCodeActions: async (
        model: monacoEditor.editor.ITextModel,
        range: monacoEditor.Range,
        context: monacoEditor.languages.CodeActionContext,
        token: monacoEditor.CancellationToken,
      ) => {
        try {
          const includeRefactorings = context.trigger !== monaco.languages.CodeActionTriggerType.Auto;
          const actions = await client.getCodeActions(
            model.getValue(),
            range.startLineNumber,
            range.startColumn,
            range.endLineNumber,
            range.endColumn,
            includeRefactorings,
            token,
          );

          const monacoActions: monacoEditor.languages.CodeAction[] = actions.map((action) => ({
            title: action.title,
            kind: action.kind,
            isPreferred: action.isPreferred,
            edit: {
              edits: action.edits.map((e) => ({
                resource: model.uri,
                versionId: undefined,
                textEdit: {
                  range: toMonacoRange(monaco, e),
                  text: e.newText,
                },
              })),
            },
          }));

          return {
            actions: monacoActions,
            dispose: () => {},
          };
        } catch {
          return { actions: [], dispose: () => {} };
        }
      },
    },
    {
      providedCodeActionKinds: ['quickfix', 'refactor'],
    },
  );

  const formattingDisposable = monaco.languages.registerDocumentFormattingEditProvider('csharp', {
    provideDocumentFormattingEdits: async (
      model: monacoEditor.editor.ITextModel,
      _options: monacoEditor.languages.FormattingOptions,
      token: monacoEditor.CancellationToken,
    ) => {
      try {
        const edits = await client.formatDocument(model.getValue(), token);
        return edits.map((e) => ({
          range: toMonacoRange(monaco, e),
          text: e.newText,
        }));
      } catch {
        return [];
      }
    },
  });

  const renameDisposable = monaco.languages.registerRenameProvider('csharp', {
    provideRenameEdits: async (
      model: monacoEditor.editor.ITextModel,
      position: monacoEditor.Position,
      newName: string,
      token: monacoEditor.CancellationToken,
    ) => {
      try {
        const edits = await client.getRenameEdits(
          model.getValue(),
          position.lineNumber,
          position.column,
          newName,
          token,
        );
        return {
          edits: edits.map((e) => ({
            resource: model.uri,
            versionId: undefined,
            textEdit: {
              range: toMonacoRange(monaco, e),
              text: e.newText,
            },
          })),
        };
      } catch (err) {
        return {
          edits: [],
          rejectReason: err instanceof Error ? err.message : 'Rename failed.',
        };
      }
    },
  });

  return [
    langConfigDisposable,
    completionDisposable,
    semanticTokensDisposable,
    signatureHelpDisposable,
    hoverDisposable,
    definitionDisposable,
    codeActionDisposable,
    formattingDisposable,
    renameDisposable,
  ];
}

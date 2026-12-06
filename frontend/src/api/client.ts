export interface NodeProperty {
  key: string;
  label: string;
  description?: string;
  readOnly: boolean;
  value?: string | null;
}

export interface PipelineNode {
  id: string;
  name: string;
  nextId?: string | null;
  properties: NodeProperty[];
}

export interface CompileResult {
  success: boolean;
  compiledTypes?: string[];
  error?: string;
}

export interface DbTable {
  name: string;
  columns: string[];
  rows: Record<string, unknown>[];
}

export interface DebugInfo {
  isDebug: boolean;
}

async function requestJson<T>(url: string, init?: RequestInit): Promise<T> {
  const response = await fetch(url, init);
  if (!response.ok) {
    throw new Error(`HTTP ${response.status} on ${url}`);
  }
  return (await response.json()) as T;
}

export const api = {
  getPipeline: () => requestJson<PipelineNode[]>('/api/pipeline'),
  getScripts: () => requestJson<string[]>('/api/scripts'),
  getDebugInfo: () => requestJson<DebugInfo>('/api/debug/info'),
  getDebugDb: () => requestJson<{ tables: DbTable[] }>('/api/debug/db'),
  compileScript: async (code: string): Promise<CompileResult> => {
    const response = await fetch('/api/scripts/compile', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ code }),
    });
    return (await response.json()) as CompileResult;
  },
};

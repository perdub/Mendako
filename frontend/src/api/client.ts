export type PropertyKind = 'string' | 'number' | 'boolean' | 'array';

export interface GraphObjectData {
  visibleName?: string | null;
  x: number;
  y: number;
  color?: string | null;
}

export interface NodeProperty {
  key: string;
  label: string;
  description?: string | null;
  readOnly: boolean;
  kind: PropertyKind;
  elementKind?: PropertyKind | null;
  value?: unknown;
}

export interface NodeLink {
  key: string;
  label: string;
  targetId?: string | null;
}

export interface PipelineNode {
  id: string;
  scriptFullName: string;
  isEnter: boolean;
  graphObject: GraphObjectData;
  properties: NodeProperty[];
  links: NodeLink[];
}

export interface PipelineGraphDetails {
  id: string;
  name: string;
  scriptType: string;
  hash: string;
  enterId?: string | null;
  nodes: PipelineNode[];
}

export interface ScriptDescriptor {
  fullName: string;
  shortName: string;
  properties: NodeProperty[];
  links: NodeLink[];
}

export interface SavePipelineNodePayload {
  id: string;
  scriptFullName: string;
  graphObject: GraphObjectData;
  properties: Record<string, unknown>;
  links: Record<string, string | null>;
}

export interface SavePipelineGraphPayload {
  enterId?: string | null;
  nodes: SavePipelineNodePayload[];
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

export interface ServerSetting {
  key: string;
  value: string | null;
  updatedAtUtc?: string | null;
}

export interface ServiceStatus {
  service: string;
  status: string;
  transports: string[];
  pipelineNodeCount: number;
  discoveredScriptCount: number;
  utcTime: string;
}

async function requestJson<T>(url: string, init?: RequestInit): Promise<T> {
  const response = await fetch(url, init);
  if (!response.ok) {
    let message = `HTTP ${response.status} on ${url}`;
    try {
      const body = (await response.json()) as { error?: string };
      if (body?.error) {
        message = body.error;
      }
    } catch {
      // Ignore non-JSON error body
    }
    throw new Error(message);
  }
  return (await response.json()) as T;
}

export const api = {
  getStatus: () => requestJson<ServiceStatus>('/api/status'),
  getPipeline: (graph = 'dns') =>
    requestJson<PipelineGraphDetails>(`/api/pipeline?graph=${encodeURIComponent(graph)}`),
  savePipeline: (payload: SavePipelineGraphPayload, graph = 'dns') =>
    requestJson<PipelineGraphDetails>(`/api/pipeline?graph=${encodeURIComponent(graph)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    }),
  getScripts: () => requestJson<string[]>('/api/scripts'),
  getScriptCatalog: () => requestJson<ScriptDescriptor[]>('/api/scripts/catalog'),
  getDebugInfo: () => requestJson<DebugInfo>('/api/debug/info'),
  getDebugDb: () => requestJson<{ tables: DbTable[] }>('/api/debug/db'),
  getServerSettings: () => requestJson<ServerSetting[]>('/api/settings'),
  getServerSetting: (key: string) =>
    requestJson<ServerSetting>(`/api/settings/${encodeURIComponent(key)}/get`),
  setServerSetting: (key: string, value: string) =>
    requestJson<ServerSetting>(`/api/settings/${encodeURIComponent(key)}/set`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ value }),
    }),
  compileScript: async (code: string): Promise<CompileResult> => {
    const response = await fetch('/api/scripts/compile', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ code }),
    });
    return (await response.json()) as CompileResult;
  },
};

import type { Edge, Node } from '@xyflow/react';
import type {
  NodeLink,
  NodeProperty,
  PipelineNode,
  PropertyKind,
  ScriptDescriptor,
} from '../../api/client';
import type { NodeOrientation } from '../../settings/storage';

const NODE_CONFIG_STORAGE_KEY = 'mendako.pipeline.copiedNodeConfig.v1';
const GRAPH_NODES_STORAGE_KEY = 'mendako.pipeline.copiedGraphNodes.v1';
const DNS_ENTER_FULL_NAME = 'Mendako.Scripts.Default.Dns.DnsEnter';

export interface CopiedNodeConfigPayload {
  kind: 'mendako-node-config';
  scriptFullName: string;
  visibleName: string | null;
  description?: string | null;
  colorHex: string | null;
  orientation: NodeOrientation;
  properties: Record<string, unknown>;
}

export interface SerializedPipelineNode {
  id: string;
  scriptFullName: string;
  isEnter?: boolean;
  missingScriptFullName?: string | null;
  graphObject: {
    visibleName: string | null;
    description?: string | null;
    x: number;
    y: number;
    color: string | null;
  };
  orientation: NodeOrientation;
  properties: Record<string, unknown>;
  links?: Array<{ key: string; label: string; isCollection?: boolean }>;
  propertyDefs?: NodeProperty[];
}

export interface SerializedPipelineEdge {
  source: string;
  sourceHandle: string;
  target: string;
  targetHandle?: string | null;
}

export interface CopiedGraphNodesPayload {
  kind: 'mendako-graph-nodes';
  nodes: SerializedPipelineNode[];
  edges: SerializedPipelineEdge[];
}

export interface MissingScriptInfo {
  isMissing: boolean;
  missingScriptFullName: string | null;
}

export function clonePropertyValue(value: unknown): unknown {
  if (Array.isArray(value)) {
    return value.map((item) => clonePropertyValue(item));
  }
  return value;
}

export function isEnterPipelineNode(node: {
  isEnter?: boolean;
  scriptFullName?: string;
}): boolean {
  return Boolean(node.isEnter) || node.scriptFullName === DNS_ENTER_FULL_NAME;
}

export function getMissingScriptInfo(
  data: Record<string, unknown> | undefined,
  node: PipelineNode,
): MissingScriptInfo {
  const dataScript =
    typeof data?.scriptFullName === 'string' ? data.scriptFullName : undefined;
  const effectiveScript = dataScript ?? node.scriptFullName;
  const nodeRecord = node as unknown as Record<string, unknown>;
  const rawMissing =
    typeof data?.missingScriptFullName === 'string'
      ? data.missingScriptFullName
      : typeof nodeRecord.missingScriptFullName === 'string'
        ? nodeRecord.missingScriptFullName
        : null;
  const missingScriptFullName =
    rawMissing?.trim()
      ? rawMissing.trim()
      : node.isMissing
        ? node.scriptFullName
        : null;
  const isMissing =
    Boolean(node.isMissing) ||
    effectiveScript.endsWith('MissingScriptPlaceholder') ||
    Boolean(missingScriptFullName);
  return { isMissing, missingScriptFullName };
}

function isCompatiblePropertyValue(
  kind: PropertyKind,
  elementKind: PropertyKind | null | undefined,
  value: unknown,
): boolean {
  if (kind === 'boolean') {
    return typeof value === 'boolean';
  }
  if (kind === 'number') {
    return value === null || (typeof value === 'number' && Number.isFinite(value));
  }
  if (kind === 'string' || kind === 'enum') {
    return value === null || typeof value === 'string';
  }
  if (kind === 'array') {
    if (!Array.isArray(value)) return false;
    if (!elementKind) return true;
    return value.every((item) => isCompatiblePropertyValue(elementKind, null, item));
  }
  return false;
}

function inferPropertyKind(value: unknown): {
  kind: PropertyKind;
  elementKind?: PropertyKind | null;
} {
  if (typeof value === 'boolean') return { kind: 'boolean' };
  if (typeof value === 'number') return { kind: 'number' };
  if (Array.isArray(value)) {
    const first = value[0];
    if (typeof first === 'boolean') return { kind: 'array', elementKind: 'boolean' };
    if (typeof first === 'number') return { kind: 'array', elementKind: 'number' };
    return { kind: 'array', elementKind: 'string' };
  }
  return { kind: 'string' };
}

function isValidNodeConfigPayload(value: unknown): value is CopiedNodeConfigPayload {
  if (!value || typeof value !== 'object') return false;
  const obj = value as Record<string, unknown>;
  return (
    obj.kind === 'mendako-node-config' &&
    typeof obj.scriptFullName === 'string' &&
    obj.scriptFullName.length > 0 &&
    typeof obj.properties === 'object' &&
    obj.properties !== null &&
    !Array.isArray(obj.properties)
  );
}

function isValidGraphNodesPayload(value: unknown): value is CopiedGraphNodesPayload {
  if (!value || typeof value !== 'object') return false;
  const obj = value as Record<string, unknown>;
  if (obj.kind !== 'mendako-graph-nodes') return false;
  if (!Array.isArray(obj.nodes) || !Array.isArray(obj.edges)) return false;
  return obj.nodes.every(
    (n) =>
      n &&
      typeof n === 'object' &&
      typeof (n as Record<string, unknown>).id === 'string' &&
      typeof (n as Record<string, unknown>).scriptFullName === 'string',
  );
}

async function tryWriteClipboardText(text: string): Promise<void> {
  try {
    if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(text);
    }
  } catch {
    // Ignore clipboard permission errors; localStorage remains available.
  }
}

async function tryReadClipboardText(): Promise<string | null> {
  try {
    if (typeof navigator !== 'undefined' && navigator.clipboard?.readText) {
      const text = await navigator.clipboard.readText();
      return text || null;
    }
  } catch {
    // Ignore clipboard permission errors; fall back to localStorage.
  }
  return null;
}

export function buildCopiedNodeConfig(
  node: PipelineNode,
  orientation: NodeOrientation,
): CopiedNodeConfigPayload {
  const properties: Record<string, unknown> = {};
  for (const prop of node.properties) {
    if (!prop.readOnly) {
      properties[prop.key] = clonePropertyValue(prop.value ?? null);
    }
  }

  return {
    kind: 'mendako-node-config',
    scriptFullName: node.scriptFullName,
    visibleName: node.graphObject.visibleName?.trim() || null,
    description: node.graphObject.description?.trim() || null,
    colorHex: node.graphObject.color ?? null,
    orientation,
    properties,
  };
}

export async function saveCopiedNodeConfig(
  payload: CopiedNodeConfigPayload,
): Promise<void> {
  const json = JSON.stringify(payload, null, 2);
  try {
    localStorage.setItem(NODE_CONFIG_STORAGE_KEY, json);
  } catch {
    // Ignore storage quota errors.
  }
  await tryWriteClipboardText(json);
}

export function hasStoredNodeConfig(): boolean {
  try {
    const raw = localStorage.getItem(NODE_CONFIG_STORAGE_KEY);
    if (!raw) return false;
    return isValidNodeConfigPayload(JSON.parse(raw));
  } catch {
    return false;
  }
}

export async function loadCopiedNodeConfig(): Promise<CopiedNodeConfigPayload | null> {
  const clipText = await tryReadClipboardText();
  if (clipText) {
    try {
      const parsed: unknown = JSON.parse(clipText);
      if (isValidNodeConfigPayload(parsed)) {
        return parsed;
      }
    } catch {
      // Ignore non-JSON clipboard text.
    }
  }

  try {
    const raw = localStorage.getItem(NODE_CONFIG_STORAGE_KEY);
    if (!raw) return null;
    const parsed: unknown = JSON.parse(raw);
    return isValidNodeConfigPayload(parsed) ? parsed : null;
  } catch {
    return null;
  }
}

export function applyCopiedNodeConfig(
  targetNode: PipelineNode,
  config: CopiedNodeConfigPayload,
  catalog: ScriptDescriptor[],
): {
  updatedNode: PipelineNode;
  orientation: NodeOrientation;
  copiedPropCount: number;
} {
  const descriptor = catalog.find((d) => d.fullName === targetNode.scriptFullName);
  const descriptorPropMap = new Map<string, NodeProperty>();
  for (const prop of descriptor?.properties ?? targetNode.properties) {
    descriptorPropMap.set(prop.key, prop);
  }

  const sameScript = config.scriptFullName === targetNode.scriptFullName;
  let copiedPropCount = 0;

  const nextProperties = targetNode.properties.map((prop) => {
    if (prop.readOnly) return prop;
    if (!Object.prototype.hasOwnProperty.call(config.properties, prop.key)) {
      return prop;
    }

    const descriptorProp = descriptorPropMap.get(prop.key);
    if (!sameScript && !descriptorProp) {
      return prop;
    }

    const candidate = config.properties[prop.key];
    const targetKind = descriptorProp?.kind ?? prop.kind;
    const targetElemKind = descriptorProp?.elementKind ?? prop.elementKind;
    if (!isCompatiblePropertyValue(targetKind, targetElemKind, candidate)) {
      return prop;
    }

    copiedPropCount += 1;
    return {
      ...prop,
      value: clonePropertyValue(candidate),
    };
  });

  const nextVisibleName = config.visibleName?.trim()
    ? config.visibleName.trim()
    : (targetNode.graphObject.visibleName ?? null);

  const nextDescription = config.description?.trim()
    ? config.description.trim()
    : (targetNode.graphObject.description ?? null);

  const nextColor =
    typeof config.colorHex === 'string' && config.colorHex.trim()
      ? config.colorHex.trim()
      : null;

  const orientation: NodeOrientation =
    config.orientation === 'vertical' ? 'vertical' : 'horizontal';

  return {
    updatedNode: {
      ...targetNode,
      graphObject: {
        ...targetNode.graphObject,
        visibleName: nextVisibleName,
        description: nextDescription,
        color: nextColor,
      },
      properties: nextProperties,
    },
    orientation,
    copiedPropCount,
  };
}

export function buildCopiedGraphNodes(
  rfNodes: Node[],
  rfEdges: Edge[],
): CopiedGraphNodesPayload {
  const copyableRfNodes = rfNodes.filter((rfNode) => {
    const pNode = rfNode.data?.node as PipelineNode | undefined;
    return Boolean(pNode && !isEnterPipelineNode(pNode));
  });

  const includedIds = new Set(copyableRfNodes.map((n) => n.id));

  const nodes: SerializedPipelineNode[] = copyableRfNodes.map((rfNode) => {
    const pNode = rfNode.data.node as PipelineNode;
    const orientation =
      (rfNode.data?.orientation as NodeOrientation | undefined) ?? 'horizontal';
    const { missingScriptFullName } = getMissingScriptInfo(
      rfNode.data as Record<string, unknown> | undefined,
      pNode,
    );

    const properties: Record<string, unknown> = {};
    for (const prop of pNode.properties) {
      if (!prop.readOnly) {
        properties[prop.key] = clonePropertyValue(prop.value ?? null);
      }
    }

    return {
      id: pNode.id,
      scriptFullName: pNode.scriptFullName,
      ...(missingScriptFullName ? { missingScriptFullName } : {}),
      graphObject: {
        visibleName: pNode.graphObject.visibleName?.trim() || null,
        description: pNode.graphObject.description?.trim() || null,
        x: Math.round(rfNode.position.x),
        y: Math.round(rfNode.position.y),
        color: pNode.graphObject.color ?? null,
      },
      orientation,
      properties,
      links: pNode.links.map((l) => ({
        key: l.key,
        label: l.label,
        ...(l.isCollection ? { isCollection: true } : {}),
      })),
      propertyDefs: pNode.properties.map((p) => ({
        ...p,
        value: clonePropertyValue(p.value),
      })),
    };
  });

  const edges: SerializedPipelineEdge[] = rfEdges
    .filter((edge) => includedIds.has(edge.source) && includedIds.has(edge.target))
    .map((edge) => ({
      source: edge.source,
      sourceHandle: edge.sourceHandle ?? 'Next',
      target: edge.target,
      ...(edge.targetHandle ? { targetHandle: edge.targetHandle } : {}),
    }));

  return {
    kind: 'mendako-graph-nodes',
    nodes,
    edges,
  };
}

export async function saveCopiedGraphNodes(
  payload: CopiedGraphNodesPayload,
): Promise<string> {
  const json = JSON.stringify(payload, null, 2);
  try {
    localStorage.setItem(GRAPH_NODES_STORAGE_KEY, json);
  } catch {
    // Ignore storage quota errors.
  }
  await tryWriteClipboardText(json);
  return json;
}

export function hasStoredGraphNodes(): boolean {
  try {
    const raw = localStorage.getItem(GRAPH_NODES_STORAGE_KEY);
    if (!raw) return false;
    return isValidGraphNodesPayload(JSON.parse(raw));
  } catch {
    return false;
  }
}

export async function loadCopiedGraphNodes(): Promise<{
  payload: CopiedGraphNodesPayload;
  signature: string;
} | null> {
  const clipText = await tryReadClipboardText();
  if (clipText) {
    try {
      const parsed: unknown = JSON.parse(clipText);
      if (isValidGraphNodesPayload(parsed)) {
        return { payload: parsed, signature: JSON.stringify(parsed) };
      }
    } catch {
      // Ignore non-JSON clipboard text.
    }
  }

  try {
    const raw = localStorage.getItem(GRAPH_NODES_STORAGE_KEY);
    if (!raw) return null;
    const parsed: unknown = JSON.parse(raw);
    if (!isValidGraphNodesPayload(parsed)) return null;
    return { payload: parsed, signature: JSON.stringify(parsed) };
  } catch {
    return null;
  }
}

function buildPropertiesFromSerialized(
  serialized: SerializedPipelineNode,
  descriptor: ScriptDescriptor | undefined,
): NodeProperty[] {
  const rawProps = serialized.properties ?? {};

  if (descriptor) {
    return descriptor.properties.map((prop) => {
      const hasOverride =
        !prop.readOnly && Object.prototype.hasOwnProperty.call(rawProps, prop.key);
      const overrideVal = hasOverride ? rawProps[prop.key] : prop.value;
      const safeVal = isCompatiblePropertyValue(prop.kind, prop.elementKind, overrideVal)
        ? clonePropertyValue(overrideVal)
        : clonePropertyValue(prop.value);
      return {
        ...prop,
        value: safeVal,
      };
    });
  }

  if (Array.isArray(serialized.propertyDefs) && serialized.propertyDefs.length > 0) {
    return serialized.propertyDefs.map((prop) => ({
      ...prop,
      value: Object.prototype.hasOwnProperty.call(rawProps, prop.key)
        ? clonePropertyValue(rawProps[prop.key])
        : clonePropertyValue(prop.value),
    }));
  }

  return Object.entries(rawProps).map(([key, value]) => {
    const inferred = inferPropertyKind(value);
    return {
      key,
      label: key,
      description: null,
      readOnly: false,
      kind: inferred.kind,
      elementKind: inferred.elementKind ?? null,
      value: clonePropertyValue(value),
    };
  });
}

function buildLinksFromSerialized(
  serialized: SerializedPipelineNode,
  descriptor: ScriptDescriptor | undefined,
  outgoingEdges: SerializedPipelineEdge[],
): NodeLink[] {
  const baseLinks = descriptor
    ? descriptor.links.map((l) => ({ ...l, targetId: null, targetIds: l.isCollection ? [] : undefined }))
    : Array.isArray(serialized.links) && serialized.links.length > 0
      ? serialized.links.map((l) => ({
          key: l.key,
          label: l.label || l.key,
          targetId: null,
          ...(l.isCollection ? { isCollection: true, targetIds: [] } : {}),
        }))
      : null;

  if (baseLinks) {
    return baseLinks.map((l) => {
      if (!l.isCollection) return l;
      const matchedTargets = outgoingEdges
        .filter((e) => e.sourceHandle.startsWith(`${l.key}:`))
        .sort((a, b) => Number(a.sourceHandle.slice(l.key.length + 1)) - Number(b.sourceHandle.slice(l.key.length + 1)))
        .map((e) => e.target);
      return { ...l, targetIds: matchedTargets };
    });
  }

  const seen = new Set<string>();
  const derived: NodeLink[] = [];
  for (const edge of outgoingEdges) {
    const key = edge.sourceHandle || 'Next';
    if (!seen.has(key)) {
      seen.add(key);
      derived.push({ key, label: key, targetId: null });
    }
  }
  return derived.length > 0 ? derived : [{ key: 'Next', label: 'Next', targetId: null }];
}

export interface MaterializedPasteResult {
  nodes: Array<{
    pipelineNode: PipelineNode;
    orientation: NodeOrientation;
    missingScriptFullName?: string;
  }>;
  edges: SerializedPipelineEdge[];
}

export function materializePastedGraph(
  payload: CopiedGraphNodesPayload,
  catalog: ScriptDescriptor[],
  placement:
    | { mode: 'offset'; offsetX: number; offsetY: number }
    | { mode: 'anchor'; flowX: number; flowY: number },
): MaterializedPasteResult {
  const validSourceNodes = payload.nodes.filter(
    (n) => !isEnterPipelineNode({ isEnter: n.isEnter, scriptFullName: n.scriptFullName }),
  );

  if (validSourceNodes.length === 0) {
    return { nodes: [], edges: [] };
  }

  let deltaX = 0;
  let deltaY = 0;
  if (placement.mode === 'offset') {
    deltaX = placement.offsetX;
    deltaY = placement.offsetY;
  } else {
    const minX = Math.min(...validSourceNodes.map((n) => n.graphObject?.x ?? 0));
    const minY = Math.min(...validSourceNodes.map((n) => n.graphObject?.y ?? 0));
    deltaX = Math.round(placement.flowX - minX);
    deltaY = Math.round(placement.flowY - minY);
  }

  const idMap = new Map<string, string>();
  for (const node of validSourceNodes) {
    idMap.set(node.id, crypto.randomUUID());
  }

  const nodes = validSourceNodes.map((src) => {
    const newId = idMap.get(src.id)!;
    const descriptor = catalog.find((d) => d.fullName === src.scriptFullName);
    const outgoingEdges = payload.edges.filter((e) => e.source === src.id);
    const nextX = Math.round((src.graphObject?.x ?? 0) + deltaX);
    const nextY = Math.round((src.graphObject?.y ?? 0) + deltaY);

    const pipelineNode: PipelineNode = {
      id: newId,
      scriptFullName: src.scriptFullName,
      isEnter: false,
      graphObject: {
        visibleName: src.graphObject?.visibleName?.trim() || null,
        description: src.graphObject?.description?.trim() || null,
        x: nextX,
        y: nextY,
        color: src.graphObject?.color ?? null,
      },
      properties: buildPropertiesFromSerialized(src, descriptor),
      links: buildLinksFromSerialized(src, descriptor, outgoingEdges),
    };

    const orientation: NodeOrientation =
      src.orientation === 'vertical' ? 'vertical' : 'horizontal';

    return {
      pipelineNode,
      orientation,
      ...(src.missingScriptFullName
        ? { missingScriptFullName: src.missingScriptFullName }
        : {}),
    };
  });

  const edges: SerializedPipelineEdge[] = [];
  const seenSourceHandles = new Set<string>();
  for (const edge of payload.edges) {
    const newSource = idMap.get(edge.source);
    const newTarget = idMap.get(edge.target);
    if (!newSource || !newTarget) continue;

    const sourceHandle = edge.sourceHandle || 'Next';
    const handleKey = `${newSource}::${sourceHandle}`;
    if (seenSourceHandles.has(handleKey)) continue;
    seenSourceHandles.add(handleKey);

    edges.push({
      source: newSource,
      sourceHandle,
      target: newTarget,
      ...(edge.targetHandle ? { targetHandle: edge.targetHandle } : {}),
    });
  }

  return { nodes, edges };
}

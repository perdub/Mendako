import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  Background,
  BackgroundVariant,
  Controls,
  MarkerType,
  Panel,
  Position,
  ReactFlow,
  ReactFlowProvider,
  SelectionMode,
  useEdgesState,
  useNodesState,
  useReactFlow,
  useUpdateNodeInternals,
  type Connection,
  type Edge,
  type FinalConnectionState,
  type Node,
  type OnConnectStartParams,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import {
  BookOpen,
  Check,
  CheckCircle2,
  ChevronRight,
  ClipboardCopy,
  ClipboardPaste,
  Copy,
  Folder,
  History,
  Plus,
  RotateCcw,
  Save,
  Search,
  Trash2,
  X,
} from 'lucide-react';
import {
  api,
  type PipelineGraphDetails,
  type PipelineGraphVersionDto,
  type PipelineNode,
  type SavePipelineGraphPayload,
  type ScriptDescriptor,
} from '../../api/client';
import {
  clearPipelineDraft,
  loadNodeOrientations,
  loadPipelineDraft,
  loadPipelineViewport,
  saveNodeOrientation,
  savePipelineDraft,
  savePipelineViewport,
  type FrontendSettings,
  type NodeOrientation,
} from '../../settings/storage';
import { PipelineEdge } from './PipelineEdge';
import { PipelineInspector } from './PipelineInspector';
import { PipelineNodeCard } from './PipelineNodeCard';
import {
  applyCopiedNodeConfig,
  buildCopiedGraphNodes,
  buildCopiedNodeConfig,
  hasStoredGraphNodes,
  hasStoredNodeConfig,
  isEnterPipelineNode,
  loadCopiedGraphNodes,
  loadCopiedNodeConfig,
  materializePastedGraph,
  saveCopiedGraphNodes,
  saveCopiedNodeConfig,
} from './pipelineClipboard';

interface PendingConnection {
  source: string;
  sourceHandle: string;
}

type ContextMenuState =
  | {
      kind: 'pane';
      clientX: number;
      clientY: number;
      flowX: number;
      flowY: number;
      directAddSubmenu: boolean;
      pendingConnection?: PendingConnection;
    }
  | {
      kind: 'node';
      clientX: number;
      clientY: number;
      nodeId: string;
    }
  | {
      kind: 'selection';
      clientX: number;
      clientY: number;
    };

const DEFAULT_NODE_PALETTE = [
  '#68B67B', // Emerald
  '#2DD4BF', // Teal
  '#38BDF8', // Sky
  '#818CF8', // Indigo
  '#A78BFA', // Violet
  '#F59E0B', // Amber
] as const;

function getDefaultNodeColor(descriptor: ScriptDescriptor): string {
  const key = `${descriptor.fullName} ${descriptor.shortName} ${descriptor.category ?? ''}`.toLowerCase();
  if (key.includes('switch')) return '#F59E0B';
  if (key.includes('cache')) return '#38BDF8';
  if (key.includes('upstream') || key.includes('forward')) return '#818CF8';
  if (key.includes('block') || key.includes('filter') || key.includes('drop')) return '#F43F5E';
  if (key.includes('response') || key.includes('generate')) return '#F59E0B';
  if (key.includes('client') || key.includes('auth')) return '#2DD4BF';
  if (key.includes('sni') || key.includes('proxy') || key.includes('rewrite')) return '#A78BFA';
  if (key.includes('zone') || key.includes('allow')) return '#68B67B';

  let hash = 0;
  for (let i = 0; i < descriptor.fullName.length; i++) {
    hash = (hash * 31 + descriptor.fullName.charCodeAt(i)) | 0;
  }
  return DEFAULT_NODE_PALETTE[Math.abs(hash) % DEFAULT_NODE_PALETTE.length];
}

const NODE_TYPES = {
  pipelineNode: PipelineNodeCard,
};

const EDGE_TYPES = {
  pipeline: PipelineEdge,
};

function parseCollectionHandle(
  sourceHandle: string,
  links: PipelineNode['links'],
): { link: PipelineNode['links'][number]; index: number } | null {
  for (const link of links) {
    if (!link.isCollection) continue;
    const prefix = `${link.key}:`;
    if (sourceHandle.startsWith(prefix)) {
      const idx = Number(sourceHandle.slice(prefix.length));
      if (Number.isInteger(idx) && idx >= 0) {
        return { link, index: idx };
      }
    }
  }
  return null;
}

function clonePipelineNode(node: PipelineNode): PipelineNode {
  return {
    ...node,
    graphObject: { ...node.graphObject },
    properties: node.properties.map((p) => ({
      ...p,
      value: Array.isArray(p.value) ? [...p.value] : p.value,
      ...(p.options ? { options: [...p.options] } : {}),
    })),
    links: node.links.map((l) => ({
      ...l,
      ...(l.targetIds ? { targetIds: [...l.targetIds] } : {}),
    })),
  };
}

function getPointerClientPosition(event: MouseEvent | TouchEvent): { x: number; y: number } {
  if ('touches' in event && event.changedTouches.length > 0) {
    return {
      x: event.changedTouches[0].clientX,
      y: event.changedTouches[0].clientY,
    };
  }
  const mouse = event as MouseEvent;
  return { x: mouse.clientX, y: mouse.clientY };
}

function isEditableTarget(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) return false;
  const tag = target.tagName.toLowerCase();
  if (tag === 'input' || tag === 'textarea' || tag === 'select') return true;
  if (target.isContentEditable) return true;
  return Boolean(target.closest('input, textarea, select, [contenteditable="true"]'));
}

const CATEGORY_ORDER = [
  'Routing',
  'Filtering',
  'Clients',
  'Security',
  'Resolvers',
  'Responses',
  'Core',
  'Custom',
];

function groupScriptsByCategory(items: ScriptDescriptor[]): { category: string; items: ScriptDescriptor[] }[] {
  const buckets = new Map<string, ScriptDescriptor[]>();
  for (const item of items) {
    const category = item.category?.trim() || 'Custom';
    const list = buckets.get(category) ?? [];
    list.push(item);
    buckets.set(category, list);
  }

  return Array.from(buckets.entries())
    .sort(([a], [b]) => {
      const ia = CATEGORY_ORDER.indexOf(a);
      const ib = CATEGORY_ORDER.indexOf(b);
      if (ia !== -1 && ib !== -1) return ia - ib;
      if (ia !== -1) return -1;
      if (ib !== -1) return 1;
      return a.localeCompare(b);
    })
    .map(([category, groupItems]) => ({
      category,
      items: [...groupItems].sort((a, b) =>
        (a.displayName ?? a.shortName).localeCompare(b.displayName ?? b.shortName),
      ),
    }));
}

interface PipelineCanvasProps {
  graph: PipelineGraphDetails | null;
  catalog: ScriptDescriptor[];
  settings: FrontendSettings;
  onApplied: (updated: PipelineGraphDetails) => void;
}

function PipelineCanvas({ graph, catalog, settings, onApplied }: PipelineCanvasProps) {
  const { screenToFlowPosition, fitView, getViewport, setViewport, setCenter } = useReactFlow();
  const updateNodeInternals = useUpdateNodeInternals();
  const canvasWrapperRef = useRef<HTMLDivElement>(null);
  const pinchSaveTimerRef = useRef<number | null>(null);
  const [initialViewport] = useState(() => loadPipelineViewport());
  const [rfNodes, setRfNodes, onNodesChange] = useNodesState<Node>([]);
  const [rfEdges, setRfEdges, onEdgesChange] = useEdgesState<Edge>([]);

  const [dirty, setDirty] = useState(false);
  const inlinePropRef = useRef<
    (nodeId: string, key: string, value: string | boolean, isLive: boolean) => void
  >(() => {});
  const stableOnUpdateInlineProperty = useCallback(
    (nodeId: string, key: string, value: string | boolean, isLive: boolean) => {
      inlinePropRef.current(nodeId, key, value, isLive);
    },
    [],
  );
  const nodeActionRef = useRef<(nodeId: string, action: string) => void>(() => {});
  const stableOnInvokeNodeAction = useCallback((nodeId: string, action: string) => {
    nodeActionRef.current(nodeId, action);
  }, []);
  const [draftRestored, setDraftRestored] = useState(false);
  const [savingDraft, setSavingDraft] = useState(false);
  const [applying, setApplying] = useState(false);
  const [versionNote, setVersionNote] = useState('');
  const [versions, setVersions] = useState<PipelineGraphVersionDto[]>([]);
  const [activeVersionId, setActiveVersionId] = useState<string | null>(null);
  const [historyOpen, setHistoryOpen] = useState(false);
  const [guideOpen, setGuideOpen] = useState(false);
  const [rollingBackId, setRollingBackId] = useState<string | null>(null);
  const catalogMap = useMemo(() => {
    const map = new Map<string, ScriptDescriptor>();
    for (const item of catalog) {
      map.set(item.fullName, item);
    }
    return map;
  }, [catalog]);
  const [applyStatus, setApplyStatus] = useState<{ ok: boolean; text: string } | null>(null);
  const skipNextGraphSyncRef = useRef(false);
  const [clipboardStatus, setClipboardStatus] = useState<{
    ok: boolean;
    text: string;
  } | null>(null);
  const [hasCopiedConfig, setHasCopiedConfig] = useState(() => hasStoredNodeConfig());
  const [hasCopiedNodes, setHasCopiedNodes] = useState(() => hasStoredGraphNodes());

  const [menu, setMenu] = useState<ContextMenuState | null>(null);
  const [submenuOpen, setSubmenuOpen] = useState(false);
  const [activeCategory, setActiveCategory] = useState<string | null>(null);
  const [search, setSearch] = useState('');
  const searchInputRef = useRef<HTMLInputElement>(null);
  const connectStartRef = useRef<OnConnectStartParams | null>(null);
  const lastPasteRef = useRef<{ signature: string; count: number } | null>(null);

  useEffect(() => {
    if (!clipboardStatus) return;
    const timer = window.setTimeout(() => setClipboardStatus(null), 2400);
    return () => window.clearTimeout(timer);
  }, [clipboardStatus]);

  const syncCollectionHandles = useCallback(
    (edgesSnapshot: Edge[]) => {
      const updatesByNode = new Map<string, Map<string, string[]>>();

      setRfNodes((nds) => {
        const nextNodes = nds.map((rfNode) => {
          const pNode = rfNode.data?.node as PipelineNode | undefined;
          if (!pNode || !pNode.links.some((l) => l.isCollection)) return rfNode;

          let changed = false;
          const linkTargets = new Map<string, string[]>();
          const nextLinks = pNode.links.map((link) => {
            if (!link.isCollection) return link;
            const matching = edgesSnapshot
              .filter(
                (e) =>
                  e.source === rfNode.id &&
                  (e.sourceHandle ?? '').startsWith(`${link.key}:`),
              )
              .sort(
                (a, b) =>
                  Number((a.sourceHandle ?? '').slice(link.key.length + 1)) -
                  Number((b.sourceHandle ?? '').slice(link.key.length + 1)),
              );
            const nextTargets = matching.map((e) => e.target);
            linkTargets.set(link.key, nextTargets);
            const prevTargets = link.targetIds ?? [];
            if (
              prevTargets.length !== nextTargets.length ||
              prevTargets.some((id, i) => id !== nextTargets[i])
            ) {
              changed = true;
              return { ...link, targetIds: nextTargets };
            }
            return link;
          });

          if (linkTargets.size > 0) {
            updatesByNode.set(rfNode.id, linkTargets);
          }

          return changed
            ? { ...rfNode, data: { ...rfNode.data, node: { ...pNode, links: nextLinks } } }
            : rfNode;
        });
        return nextNodes;
      });

      return edgesSnapshot.map((edge) => {
        const nodeTargets = updatesByNode.get(edge.source);
        if (!nodeTargets || !edge.sourceHandle) return edge;
        for (const [linkKey, targets] of nodeTargets.entries()) {
          const prefix = `${linkKey}:`;
          if (!edge.sourceHandle.startsWith(prefix)) continue;
          const newIdx = targets.indexOf(edge.target);
          if (newIdx >= 0) {
            const newHandle = `${linkKey}:${newIdx}`;
            return edge.sourceHandle === newHandle
              ? edge
              : {
                  ...edge,
                  id: `${edge.source}:${newHandle}->${edge.target}`,
                  sourceHandle: newHandle,
                };
          }
        }
        return edge;
      });
    },
    [setRfNodes],
  );

  const handleDeleteEdgeById = useCallback(
    (edgeId: string) => {
      setRfEdges((eds) => syncCollectionHandles(eds.filter((e) => e.id !== edgeId)));
      setDirty(true);
    },
    [setRfEdges, syncCollectionHandles],
  );

  const buildFlowStateFromGraph = useCallback(
    (sourceGraph: PipelineGraphDetails | null) => {
      if (!sourceGraph) {
        setRfNodes([]);
        setRfEdges([]);
        return;
      }

      const savedOrientations = loadNodeOrientations();

      const nextNodes: Node[] = sourceGraph.nodes.map((node, index) => {
        const cloned = clonePipelineNode(node);
        const orientation = savedOrientations[cloned.id] ?? 'horizontal';
        const pos =
          cloned.graphObject.x === 0 && cloned.graphObject.y === 0 && index > 0
            ? { x: 80 + index * 320, y: 140 }
            : { x: cloned.graphObject.x, y: cloned.graphObject.y };
        const rawMissing = (cloned as unknown as Record<string, unknown>)
          .missingScriptFullName;

        return {
          id: cloned.id,
          type: 'pipelineNode',
          position: pos,
          targetPosition: orientation === 'vertical' ? Position.Top : Position.Left,
          sourcePosition: orientation === 'vertical' ? Position.Bottom : Position.Right,
          deletable: !cloned.isEnter,
          data: {
            node: cloned,
            orientation,
            displayName: catalogMap.get(cloned.scriptFullName)?.displayName ?? undefined,
            onUpdateInlineProperty: stableOnUpdateInlineProperty,
            onInvokeNodeAction: stableOnInvokeNodeAction,
            ...(typeof rawMissing === 'string' && rawMissing.trim()
              ? { missingScriptFullName: rawMissing.trim() }
              : {}),
          },
        };
      });

      const nextEdges: Edge[] = [];
      for (const node of sourceGraph.nodes) {
        const hasMultiLinks =
          node.links.length > 1 || node.links.some((l) => Boolean(l.isCollection));
        for (const link of node.links) {
          if (link.isCollection) {
            const targets = link.targetIds ?? [];
            targets.forEach((targetId, idx) => {
              if (!targetId) return;
              const handleKey = `${link.key}:${idx}`;
              nextEdges.push({
                id: `${node.id}:${handleKey}->${targetId}`,
                source: node.id,
                sourceHandle: handleKey,
                target: targetId,
                type: 'pipeline',
                animated: settings.animatedEdges,
                markerEnd: {
                  type: MarkerType.ArrowClosed,
                  color: settings.edgeColor,
                  width: 18,
                  height: 18,
                },
                data: {
                  edgeKind: settings.edgeType,
                  edgeColor: settings.edgeColor,
                  linkLabel: `${link.label} #${idx + 1}`,
                  onDeleteEdge: handleDeleteEdgeById,
                },
              });
            });
            continue;
          }

          if (!link.targetId) continue;
          nextEdges.push({
            id: `${node.id}:${link.key}->${link.targetId}`,
            source: node.id,
            sourceHandle: link.key,
            target: link.targetId,
            type: 'pipeline',
            animated: settings.animatedEdges,
            markerEnd: {
              type: MarkerType.ArrowClosed,
              color: settings.edgeColor,
              width: 18,
              height: 18,
            },
            data: {
              edgeKind: settings.edgeType,
              edgeColor: settings.edgeColor,
              linkLabel: hasMultiLinks ? link.label : undefined,
              onDeleteEdge: handleDeleteEdgeById,
            },
          });
        }
      }

      setRfNodes(nextNodes);
      setRfEdges(nextEdges);
      setDirty(false);
    },
    [
      handleDeleteEdgeById,
      setRfEdges,
      setRfNodes,
      settings.animatedEdges,
      settings.edgeColor,
      settings.edgeType,
    ],
  );

  const graphName = graph?.name ?? 'dns';

  const refreshVersions = useCallback(async (name: string) => {
    try {
      const res = await api.getPipelineVersions(name);
      setVersions(res.versions);
      setActiveVersionId(res.activeVersionId ?? null);
    } catch {
      // Ignore version fetch errors when offline
    }
  }, []);

  useEffect(() => {
    if (!graph) {
      buildFlowStateFromGraph(null);
      return;
    }

    if (skipNextGraphSyncRef.current) {
      skipNextGraphSyncRef.current = false;
      void refreshVersions(graph.name);
      return;
    }

    const localDraft = loadPipelineDraft<PipelineGraphDetails>(graph.name);
    if (localDraft?.graph && Array.isArray(localDraft.graph.nodes) && localDraft.graph.nodes.length > 0) {
      buildFlowStateFromGraph(localDraft.graph);
      setDirty(true);
      setDraftRestored(true);
    } else {
      buildFlowStateFromGraph(graph);
      setDirty(false);
      setDraftRestored(false);
    }

    void refreshVersions(graph.name);
  }, [graph, buildFlowStateFromGraph, refreshVersions]);

  useEffect(() => {
    if (catalogMap.size === 0) return;
    setRfNodes((nds) => {
      let anyChanged = false;
      const next = nds.map((rfNode) => {
        const pNode = rfNode.data?.node as PipelineNode | undefined;
        if (!pNode) return rfNode;
        const expected = catalogMap.get(pNode.scriptFullName)?.displayName ?? undefined;
        const current = rfNode.data?.displayName as string | undefined;
        if (current === expected) return rfNode;
        anyChanged = true;
        return {
          ...rfNode,
          data: {
            ...rfNode.data,
            displayName: expected,
          },
        };
      });
      return anyChanged ? next : nds;
    });
  }, [catalogMap, setRfNodes]);

  useEffect(() => {
    setRfEdges((eds) =>
      eds.map((e) => ({
        ...e,
        animated: settings.animatedEdges,
        markerEnd: {
          type: MarkerType.ArrowClosed,
          color: settings.edgeColor,
          width: 18,
          height: 18,
        },
        data: {
          ...e.data,
          edgeKind: settings.edgeType,
          edgeColor: settings.edgeColor,
          onDeleteEdge: handleDeleteEdgeById,
        },
      })),
    );
  }, [
    settings.animatedEdges,
    settings.edgeColor,
    settings.edgeType,
    handleDeleteEdgeById,
    setRfEdges,
  ]);

  useEffect(() => {
    if (menu?.kind === 'pane' && (menu.directAddSubmenu || submenuOpen)) {
      setTimeout(() => searchInputRef.current?.focus(), 0);
    }
  }, [menu, submenuOpen]);

  const selectedRfNodes = useMemo(
    () => rfNodes.filter((n) => Boolean(n.selected)),
    [rfNodes],
  );

  const selectedCopyableNodes = useMemo(
    () =>
      selectedRfNodes.filter((n) => {
        const pNode = n.data?.node as PipelineNode | undefined;
        return Boolean(pNode && !isEnterPipelineNode(pNode));
      }),
    [selectedRfNodes],
  );

  const selectedNodeInfo = useMemo(() => {
    if (selectedRfNodes.length !== 1) return null;
    const rfNode = selectedRfNodes[0];
    const node = rfNode?.data?.node as PipelineNode | undefined;
    if (!node) return null;
    const orientation =
      (rfNode?.data?.orientation as NodeOrientation | undefined) ?? 'horizontal';
    const missingScriptFullName =
      typeof rfNode.data?.missingScriptFullName === 'string'
        ? rfNode.data.missingScriptFullName
        : undefined;
    return { node, orientation, missingScriptFullName };
  }, [selectedRfNodes]);

  const clearSelection = useCallback(() => {
    setRfNodes((nds) => nds.map((n) => (n.selected ? { ...n, selected: false } : n)));
  }, [setRfNodes]);

  const selectOnlyNode = useCallback(
    (nodeId: string) => {
      setRfNodes((nds) =>
        nds.map((n) =>
          n.id === nodeId
            ? n.selected
              ? n
              : { ...n, selected: true }
            : n.selected
              ? { ...n, selected: false }
              : n,
        ),
      );
    },
    [setRfNodes],
  );

  const handleChangeNodeOrientation = useCallback(
    (nodeId: string, orientation: NodeOrientation) => {
      saveNodeOrientation(nodeId, orientation);
      setRfNodes((nds) =>
        nds.map((n) =>
          n.id === nodeId
            ? {
                ...n,
                targetPosition: orientation === 'vertical' ? Position.Top : Position.Left,
                sourcePosition: orientation === 'vertical' ? Position.Bottom : Position.Right,
                data: { ...n.data, orientation },
              }
            : n,
        ),
      );
      window.requestAnimationFrame(() => {
        updateNodeInternals(nodeId);
      });
    },
    [setRfNodes, updateNodeInternals],
  );

  const handleUpdatePipelineNode = useCallback(
    (updatedNode: PipelineNode) => {
      setRfNodes((nds) =>
        nds.map((n) =>
          n.id === updatedNode.id
            ? {
                ...n,
                data: { ...n.data, node: updatedNode },
              }
            : n,
        ),
      );
      setDirty(true);
    },
    [setRfNodes],
  );

  const handleUpdateInlineProperty = useCallback(
    async (nodeId: string, key: string, value: string | boolean, isLive: boolean) => {
      setRfNodes((nds) =>
        nds.map((n) => {
          if (n.id !== nodeId) return n;
          const pNode = n.data?.node as PipelineNode | undefined;
          if (!pNode) return n;
          return {
            ...n,
            data: {
              ...n.data,
              node: {
                ...pNode,
                properties: pNode.properties.map((p) =>
                  p.key === key ? { ...p, value } : p,
                ),
              },
            },
          };
        }),
      );

      const liveExists = Boolean(graph?.nodes.some((n) => n.id === nodeId));
      if (isLive && !dirty && liveExists) {
        try {
          const updated = await api.updateLivePipelineProperty(
            nodeId,
            key,
            String(value),
            graphName,
          );
          skipNextGraphSyncRef.current = true;
          setApplyStatus({ ok: true, text: `${key} -> ${String(value)} (live)` });
          onApplied(updated);
          return;
        } catch (err) {
          setApplyStatus({
            ok: false,
            text: err instanceof Error ? err.message : 'Failed to update live property.',
          });
        }
      }

      setDirty(true);
    },
    [dirty, graph?.nodes, graphName, onApplied, setRfNodes],
  );

  inlinePropRef.current = (nodeId, key, value, isLive) => {
    void handleUpdateInlineProperty(nodeId, key, value, isLive);
  };

  nodeActionRef.current = (nodeId, action) => {
    void (async () => {
      try {
        const updated = await api.invokeNodeAction(nodeId, action, graphName);
        setApplyStatus({ ok: true, text: `Executed ${action}.` });
        onApplied(updated);
      } catch (err) {
        setApplyStatus({
          ok: false,
          text: err instanceof Error ? err.message : `Failed to run ${action}.`,
        });
      }
    })();
  };

  const handleDeleteNodeById = useCallback(
    (nodeId: string) => {
      setRfNodes((nds) =>
        nds.filter((n) => {
          const pNode = n.data?.node as PipelineNode | undefined;
          if (n.id === nodeId && pNode?.isEnter) return true;
          return n.id !== nodeId;
        }),
      );
      setRfEdges((eds) =>
        syncCollectionHandles(eds.filter((e) => e.source !== nodeId && e.target !== nodeId)),
      );
      setDirty(true);
    },
    [setRfEdges, setRfNodes, syncCollectionHandles],
  );

  const handleDeleteSelectedNodes = useCallback(() => {
    const deletableIds = new Set(selectedCopyableNodes.map((n) => n.id));
    if (deletableIds.size === 0) return;

    setRfNodes((nds) => nds.filter((n) => !deletableIds.has(n.id)));
    setRfEdges((eds) =>
      syncCollectionHandles(
        eds.filter((e) => !deletableIds.has(e.source) && !deletableIds.has(e.target)),
      ),
    );
    setDirty(true);
    setMenu(null);
  }, [selectedCopyableNodes, setRfEdges, setRfNodes, syncCollectionHandles]);

  const createEdgeObject = useCallback(
    (
      source: string,
      sourceHandle: string,
      target: string,
      sourceNodeOverride?: PipelineNode,
      targetHandle?: string | null,
    ): Edge => {
      const sourceRfNode = sourceNodeOverride
        ? undefined
        : rfNodes.find((n) => n.id === source);
      const sourcePNode =
        sourceNodeOverride ?? (sourceRfNode?.data?.node as PipelineNode | undefined);
      const collectionMatch = sourcePNode
        ? parseCollectionHandle(sourceHandle, sourcePNode.links)
        : null;
      const hasMultiLinks =
        (sourcePNode?.links.length ?? 0) > 1 ||
        Boolean(sourcePNode?.links.some((l) => l.isCollection));
      const matchedLink =
        collectionMatch?.link ?? sourcePNode?.links.find((l) => l.key === sourceHandle);
      const linkLabel = collectionMatch
        ? `${collectionMatch.link.label} #${collectionMatch.index + 1}`
        : hasMultiLinks
          ? (matchedLink?.label ?? sourceHandle)
          : undefined;

      return {
        id: `${source}:${sourceHandle}->${target}`,
        source,
        sourceHandle,
        target,
        ...(targetHandle ? { targetHandle } : {}),
        type: 'pipeline',
        animated: settings.animatedEdges,
        markerEnd: {
          type: MarkerType.ArrowClosed,
          color: settings.edgeColor,
          width: 18,
          height: 18,
        },
        data: {
          edgeKind: settings.edgeType,
          edgeColor: settings.edgeColor,
          linkLabel,
          onDeleteEdge: handleDeleteEdgeById,
        },
      };
    },
    [
      handleDeleteEdgeById,
      rfNodes,
      settings.animatedEdges,
      settings.edgeColor,
      settings.edgeType,
    ],
  );

  const handleCopyNodeConfig = useCallback(
    async (node: PipelineNode, orientation: NodeOrientation) => {
      const payload = buildCopiedNodeConfig(node, orientation);
      await saveCopiedNodeConfig(payload);
      setHasCopiedConfig(true);
      setClipboardStatus({ ok: true, text: 'Config copied' });
    },
    [],
  );

  const handlePasteNodeConfig = useCallback(
    async (node: PipelineNode): Promise<{ ok: boolean; message: string }> => {
      const config = await loadCopiedNodeConfig();
      if (!config) {
        setClipboardStatus({ ok: false, text: 'No copied config' });
        return { ok: false, message: 'No copied config' };
      }

      const { updatedNode, orientation, copiedPropCount } = applyCopiedNodeConfig(
        node,
        config,
        catalog,
      );
      handleChangeNodeOrientation(node.id, orientation);
      handleUpdatePipelineNode(updatedNode);
      const message =
        copiedPropCount > 0 ? `Config pasted (${copiedPropCount})` : 'Config pasted';
      setClipboardStatus({ ok: true, text: message });
      return { ok: true, message };
    },
    [catalog, handleChangeNodeOrientation, handleUpdatePipelineNode],
  );

  const handleCopyNodeById = useCallback(
    async (nodeId: string) => {
      const target = rfNodes.find((n) => n.id === nodeId);
      if (!target) return;

      const payload = buildCopiedGraphNodes([target], rfEdges);
      if (payload.nodes.length === 0) {
        setClipboardStatus({ ok: false, text: 'Enter node cannot be copied' });
        return;
      }

      const signature = await saveCopiedGraphNodes(payload);
      setHasCopiedNodes(true);
      lastPasteRef.current = { signature, count: 0 };
      setClipboardStatus({ ok: true, text: 'Copied 1 node' });
    },
    [rfEdges, rfNodes],
  );

  const handleCopySelection = useCallback(async () => {
    if (selectedRfNodes.length === 0) return;

    const payload = buildCopiedGraphNodes(selectedRfNodes, rfEdges);
    if (payload.nodes.length === 0) {
      setClipboardStatus({ ok: false, text: 'Enter node cannot be copied' });
      return;
    }

    const signature = await saveCopiedGraphNodes(payload);
    setHasCopiedNodes(true);
    lastPasteRef.current = { signature, count: 0 };
    setClipboardStatus({
      ok: true,
      text: `Copied ${payload.nodes.length} node${payload.nodes.length === 1 ? '' : 's'}`,
    });
  }, [rfEdges, selectedRfNodes]);

  const handleCopyGraph = useCallback(async () => {
    const payload = buildCopiedGraphNodes(rfNodes, rfEdges);
    if (payload.nodes.length === 0) {
      setClipboardStatus({ ok: false, text: 'No copyable nodes in graph' });
      return;
    }

    const signature = await saveCopiedGraphNodes(payload);
    setHasCopiedNodes(true);
    lastPasteRef.current = { signature, count: 0 };
    setClipboardStatus({
      ok: true,
      text: `Copied graph (${payload.nodes.length} node${payload.nodes.length === 1 ? '' : 's'})`,
    });
  }, [rfEdges, rfNodes]);

  const handlePasteNodes = useCallback(
    async (anchor?: { flowX: number; flowY: number }) => {
      const loaded = await loadCopiedGraphNodes();
      if (!loaded) {
        setClipboardStatus({ ok: false, text: 'Nothing to paste' });
        return;
      }

      let placement:
        | { mode: 'offset'; offsetX: number; offsetY: number }
        | { mode: 'anchor'; flowX: number; flowY: number };

      if (anchor) {
        placement = { mode: 'anchor', flowX: anchor.flowX, flowY: anchor.flowY };
      } else {
        const nextCount =
          lastPasteRef.current?.signature === loaded.signature
            ? lastPasteRef.current.count + 1
            : 1;
        lastPasteRef.current = { signature: loaded.signature, count: nextCount };
        placement = {
          mode: 'offset',
          offsetX: 40 * nextCount,
          offsetY: 40 * nextCount,
        };
      }

      const result = materializePastedGraph(loaded.payload, catalog, placement);
      if (result.nodes.length === 0) {
        setClipboardStatus({ ok: false, text: 'No pasteable nodes in clipboard' });
        return;
      }

      const nodeMap = new Map<string, PipelineNode>();
      const newRfNodes: Node[] = result.nodes.map((item) => {
        saveNodeOrientation(item.pipelineNode.id, item.orientation);
        nodeMap.set(item.pipelineNode.id, item.pipelineNode);
        return {
          id: item.pipelineNode.id,
          type: 'pipelineNode',
          position: {
            x: item.pipelineNode.graphObject.x,
            y: item.pipelineNode.graphObject.y,
          },
          selected: true,
          deletable: true,
          data: {
            node: item.pipelineNode,
            orientation: item.orientation,
            displayName:
              catalogMap.get(item.pipelineNode.scriptFullName)?.displayName ?? undefined,
            onUpdateInlineProperty: stableOnUpdateInlineProperty,
            onInvokeNodeAction: stableOnInvokeNodeAction,
            ...(item.missingScriptFullName
              ? { missingScriptFullName: item.missingScriptFullName }
              : {}),
          },
        };
      });

      const newRfEdges: Edge[] = result.edges.map((edge) =>
        createEdgeObject(
          edge.source,
          edge.sourceHandle,
          edge.target,
          nodeMap.get(edge.source),
          edge.targetHandle,
        ),
      );

      setRfNodes((nds) => [
        ...nds.map((n) => (n.selected ? { ...n, selected: false } : n)),
        ...newRfNodes,
      ]);
      setRfEdges((eds) => [
        ...eds.map((e) => (e.selected ? { ...e, selected: false } : e)),
        ...newRfEdges,
      ]);
      setHasCopiedNodes(true);
      setDirty(true);
      setClipboardStatus({
        ok: true,
        text: `Pasted ${newRfNodes.length} node${newRfNodes.length === 1 ? '' : 's'}`,
      });
    },
    [catalog, createEdgeObject, setRfEdges, setRfNodes],
  );

  const nodeLayoutSignature = useMemo(
    () => rfNodes.map((n) => `${n.id}:${String(n.data?.orientation ?? 'h')}`).join('|'),
    [rfNodes],
  );
  const nodeIdsRef = useRef<string[]>([]);
  nodeIdsRef.current = rfNodes.map((n) => n.id);

  useEffect(() => {
    const el = canvasWrapperRef.current;
    if (!el || !nodeLayoutSignature) return;

    const redrawAll = () => {
      const ids = nodeIdsRef.current;
      if (ids.length === 0) return;
      window.requestAnimationFrame(() => {
        updateNodeInternals(ids);
      });
    };

    redrawAll();

    const onVisibilityOrFocus = () => {
      if (document.visibilityState === 'visible') {
        redrawAll();
      }
    };

    let prevWidth = el.clientWidth;
    let prevHeight = el.clientHeight;
    const resizeObserver =
      typeof ResizeObserver !== 'undefined'
        ? new ResizeObserver((entries) => {
            const rect = entries[0]?.contentRect;
            if (!rect || rect.width === 0 || rect.height === 0) {
              prevWidth = rect?.width ?? 0;
              prevHeight = rect?.height ?? 0;
              return;
            }
            if (Math.abs(rect.width - prevWidth) > 1 || Math.abs(rect.height - prevHeight) > 1) {
              prevWidth = rect.width;
              prevHeight = rect.height;
              redrawAll();
            }
          })
        : null;

    resizeObserver?.observe(el);
    document.addEventListener('visibilitychange', onVisibilityOrFocus);
    window.addEventListener('focus', redrawAll);

    return () => {
      resizeObserver?.disconnect();
      document.removeEventListener('visibilitychange', onVisibilityOrFocus);
      window.removeEventListener('focus', redrawAll);
    };
  }, [nodeLayoutSignature, updateNodeInternals]);

  useEffect(() => {
    const el = canvasWrapperRef.current;
    if (!el) return;

    const onWheelCapture = (e: WheelEvent) => {
      if (!e.ctrlKey) return;

      e.preventDefault();
      e.stopPropagation();
      e.stopImmediatePropagation();

      const vp = getViewport();
      const rect = el.getBoundingClientRect();
      const px = e.clientX - rect.left;
      const py = e.clientY - rect.top;

      const clampedDelta = Math.max(-45, Math.min(45, e.deltaY));
      const factor = Math.exp(-clampedDelta * 0.024);
      const nextZoom = Math.min(3, Math.max(0.15, vp.zoom * factor));

      if (Math.abs(nextZoom - vp.zoom) < 0.0001) return;

      const fx = (px - vp.x) / vp.zoom;
      const fy = (py - vp.y) / vp.zoom;
      const nextViewport = {
        x: px - fx * nextZoom,
        y: py - fy * nextZoom,
        zoom: nextZoom,
      };

      void setViewport(nextViewport);

      if (pinchSaveTimerRef.current !== null) {
        window.clearTimeout(pinchSaveTimerRef.current);
      }
      pinchSaveTimerRef.current = window.setTimeout(() => {
        savePipelineViewport(nextViewport);
      }, 150);
    };

    el.addEventListener('wheel', onWheelCapture, { passive: false, capture: true });
    return () => {
      el.removeEventListener('wheel', onWheelCapture, { capture: true });
      if (pinchSaveTimerRef.current !== null) {
        window.clearTimeout(pinchSaveTimerRef.current);
      }
    };
  }, [getViewport, setViewport]);

  const navigateAndFocusNode = useCallback(
    (targetNode: Node) => {
      selectOnlyNode(targetNode.id);

      const el = canvasWrapperRef.current;
      const vp = getViewport();
      const nodeW = targetNode.measured?.width ?? 200;
      const nodeH = targetNode.measured?.height ?? 80;
      const cx = targetNode.position.x + nodeW / 2;
      const cy = targetNode.position.y + nodeH / 2;

      if (!el) return;
      const rect = el.getBoundingClientRect();
      const screenX = cx * vp.zoom + vp.x;
      const screenY = cy * vp.zoom + vp.y;
      const pad = 80;

      if (
        screenX < pad ||
        screenY < pad ||
        screenX > rect.width - pad ||
        screenY > rect.height - pad
      ) {
        void setCenter(cx, cy, { zoom: vp.zoom, duration: 160 });
      }
    },
    [getViewport, selectOnlyNode, setCenter],
  );

  useEffect(() => {
    const getNodeCenter = (n: Node) => ({
      x: n.position.x + (n.measured?.width ?? 200) / 2,
      y: n.position.y + (n.measured?.height ?? 80) / 2,
    });

    const buildTraversalOrder = (): Node[] => {
      if (rfNodes.length === 0) return [];
      const byId = new Map(rfNodes.map((n) => [n.id, n]));
      const enter = rfNodes.find((n) => isEnterPipelineNode(n.data?.node as PipelineNode));
      const visited = new Set<string>();
      const order: Node[] = [];

      const visit = (node: Node) => {
        if (visited.has(node.id)) return;
        visited.add(node.id);
        order.push(node);

        const pNode = node.data?.node as PipelineNode | undefined;
        const outgoing = rfEdges.filter((e) => e.source === node.id);
        const linkPriority = new Map<string, number>();
        pNode?.links.forEach((l, idx) => linkPriority.set(l.key, idx));

        outgoing.sort((a, b) => {
          const ah = (a.sourceHandle ?? 'Next').split(':')[0];
          const bh = (b.sourceHandle ?? 'Next').split(':')[0];
          const pa = linkPriority.get(ah) ?? 999;
          const pb = linkPriority.get(bh) ?? 999;
          if (pa !== pb) return pa - pb;
          return (a.sourceHandle ?? '').localeCompare(b.sourceHandle ?? '');
        });

        for (const edge of outgoing) {
          const target = byId.get(edge.target);
          if (target) visit(target);
        }
      };

      if (enter) visit(enter);

      const remaining = rfNodes
        .filter((n) => !visited.has(n.id))
        .sort((a, b) => (a.position.y - b.position.y) || (a.position.x - b.position.x));
      for (const n of remaining) visit(n);

      return order;
    };

    const pickSpatialNeighbor = (current: Node, direction: 'ArrowRight' | 'ArrowLeft' | 'ArrowUp' | 'ArrowDown'): Node | null => {
      const cur = getNodeCenter(current);
      let best: Node | null = null;
      let bestScore = Number.POSITIVE_INFINITY;

      for (const candidate of rfNodes) {
        if (candidate.id === current.id) continue;
        const c = getNodeCenter(candidate);
        const dx = c.x - cur.x;
        const dy = c.y - cur.y;

        const valid =
          (direction === 'ArrowRight' && dx > 12) ||
          (direction === 'ArrowLeft' && dx < -12) ||
          (direction === 'ArrowDown' && dy > 12) ||
          (direction === 'ArrowUp' && dy < -12);
        if (!valid) continue;

        const primaryDist =
          direction === 'ArrowRight' || direction === 'ArrowLeft' ? Math.abs(dx) : Math.abs(dy);
        const orthoDist =
          direction === 'ArrowRight' || direction === 'ArrowLeft' ? Math.abs(dy) : Math.abs(dx);
        const score = primaryDist + orthoDist * 1.8;
        if (score < bestScore) {
          bestScore = score;
          best = candidate;
        }
      }

      return best;
    };

    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        setMenu(null);
        setSubmenuOpen(false);
        return;
      }

      if (isEditableTarget(e.target)) return;
      const domSelection = window.getSelection()?.toString();
      if (domSelection && domSelection.trim().length > 0) return;

      if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey) {
        const lower = e.key.toLowerCase();
        if (lower === 'c') {
          if (selectedRfNodes.length > 0) {
            e.preventDefault();
            void handleCopySelection();
          }
        } else if (lower === 'v') {
          e.preventDefault();
          void handlePasteNodes();
        }
        return;
      }

      if (menu) return;

      if (e.key === 'Tab' && !e.ctrlKey && !e.metaKey && !e.altKey) {
        if (rfNodes.length === 0) return;
        e.preventDefault();
        e.stopPropagation();

        const order = buildTraversalOrder();
        const curId = selectedRfNodes[0]?.id;
        const curIdx = curId ? order.findIndex((n) => n.id === curId) : -1;
        const nextIdx =
          curIdx < 0
            ? (e.shiftKey ? order.length - 1 : 0)
            : (curIdx + (e.shiftKey ? -1 : 1) + order.length) % order.length;
        const nextNode = order[nextIdx];
        if (nextNode) navigateAndFocusNode(nextNode);
        return;
      }

      if (
        (e.key === 'ArrowRight' || e.key === 'ArrowLeft' || e.key === 'ArrowUp' || e.key === 'ArrowDown') &&
        !e.ctrlKey &&
        !e.metaKey &&
        !e.altKey &&
        !e.shiftKey
      ) {
        if (rfNodes.length === 0) return;
        e.preventDefault();
        e.stopPropagation();

        const current =
          selectedRfNodes[0] ??
          rfNodes.find((n) => isEnterPipelineNode(n.data?.node as PipelineNode)) ??
          rfNodes[0];

        if (!current) return;
        if (selectedRfNodes.length === 0) {
          navigateAndFocusNode(current);
          return;
        }

        const byId = new Map(rfNodes.map((n) => [n.id, n]));
        const curOrientation = (current.data?.orientation as NodeOrientation | undefined) ?? 'horizontal';
        const isVertical = curOrientation === 'vertical';

        const outgoingNodes = rfEdges
          .filter((ed) => ed.source === current.id)
          .map((ed) => byId.get(ed.target))
          .filter((n): n is Node => Boolean(n));
        const incomingNodes = rfEdges
          .filter((ed) => ed.target === current.id)
          .map((ed) => byId.get(ed.source))
          .filter((n): n is Node => Boolean(n));

        let nextTarget: Node | null = null;

        if ((e.key === 'ArrowRight' && !isVertical) || (e.key === 'ArrowDown' && isVertical)) {
          nextTarget = outgoingNodes[0] ?? pickSpatialNeighbor(current, e.key);
        } else if ((e.key === 'ArrowLeft' && !isVertical) || (e.key === 'ArrowUp' && isVertical)) {
          nextTarget = incomingNodes[0] ?? pickSpatialNeighbor(current, e.key);
        } else {
          // Up/Down in horizontal mode (or Left/Right in vertical mode): jump across sibling branches first, else spatial
          const parentEdge = rfEdges.find((ed) => ed.target === current.id);
          if (parentEdge) {
            const siblings = rfEdges
              .filter((ed) => ed.source === parentEdge.source)
              .map((ed) => byId.get(ed.target))
              .filter((n): n is Node => Boolean(n))
              .sort((a, b) => (isVertical ? a.position.x - b.position.x : a.position.y - b.position.y));
            const sibIdx = siblings.findIndex((s) => s.id === current.id);
            if (sibIdx >= 0 && siblings.length > 1) {
              const step = e.key === 'ArrowDown' || e.key === 'ArrowRight' ? 1 : -1;
              const cand = siblings[(sibIdx + step + siblings.length) % siblings.length];
              if (cand && cand.id !== current.id) {
                nextTarget = cand;
              }
            }
          }
          nextTarget ??= pickSpatialNeighbor(current, e.key);
        }

        if (nextTarget) {
          navigateAndFocusNode(nextTarget);
        }
      }
    };

    window.addEventListener('keydown', onKeyDown, { capture: true });
    return () => window.removeEventListener('keydown', onKeyDown, { capture: true });
  }, [
    handleCopySelection,
    handlePasteNodes,
    menu,
    navigateAndFocusNode,
    rfEdges,
    rfNodes,
    selectedRfNodes,
  ]);

  const handleConnect = useCallback(
    (connection: Connection) => {
      if (!connection.source || !connection.target) return;
      const sourceHandle = connection.sourceHandle ?? 'Next';
      const sourceRfNode = rfNodes.find((n) => n.id === connection.source);
      const sourcePNode = sourceRfNode?.data?.node as PipelineNode | undefined;
      const collectionMatch = sourcePNode
        ? parseCollectionHandle(sourceHandle, sourcePNode.links)
        : null;

      if (collectionMatch && sourcePNode) {
        const { link, index } = collectionMatch;
        const currentTargets = [...(link.targetIds ?? [])];
        if (index < currentTargets.length) {
          currentTargets[index] = connection.target;
        } else {
          currentTargets.push(connection.target);
        }
        const resolvedIdx = index < currentTargets.length - 1 ? index : currentTargets.length - 1;
        const resolvedHandle = `${link.key}:${resolvedIdx}`;

        setRfNodes((nds) =>
          nds.map((n) => {
            if (n.id !== connection.source) return n;
            const node = n.data?.node as PipelineNode;
            return {
              ...n,
              data: {
                ...n.data,
                node: {
                  ...node,
                  links: node.links.map((l) =>
                    l.key === link.key ? { ...l, targetIds: currentTargets } : l,
                  ),
                },
              },
            };
          }),
        );

        setRfEdges((eds) => {
          const filtered = eds.filter(
            (e) => !(e.source === connection.source && (e.sourceHandle ?? '') === resolvedHandle),
          );
          return [...filtered, createEdgeObject(connection.source!, resolvedHandle, connection.target!)];
        });
        setDirty(true);
        return;
      }

      setRfEdges((eds) => {
        const filtered = eds.filter(
          (e) => !(e.source === connection.source && (e.sourceHandle ?? 'Next') === sourceHandle),
        );
        return [...filtered, createEdgeObject(connection.source, sourceHandle, connection.target)];
      });
      setDirty(true);
    },
    [createEdgeObject, rfNodes, setRfEdges, setRfNodes],
  );

  const handleConnectStart = useCallback((_: unknown, params: OnConnectStartParams) => {
    connectStartRef.current = params;
  }, []);

  const handleConnectEnd = useCallback(
    (event: MouseEvent | TouchEvent, connectionState: FinalConnectionState) => {
      const start = connectStartRef.current;
      connectStartRef.current = null;

      if (
        connectionState.isValid ||
        !start ||
        start.handleType !== 'source' ||
        !start.nodeId
      ) {
        return;
      }

      const clientPos = getPointerClientPosition(event);
      const hitNodeEl = document
        .elementFromPoint(clientPos.x, clientPos.y)
        ?.closest('.react-flow__node');
      const hitNodeId = hitNodeEl?.getAttribute('data-id');

      if (hitNodeId) {
        const targetRfNode = rfNodes.find((n) => n.id === hitNodeId);
        const targetPNode = targetRfNode?.data?.node as PipelineNode | undefined;
        if (targetPNode && hitNodeId !== start.nodeId && !isEnterPipelineNode(targetPNode)) {
          handleConnect({
            source: start.nodeId,
            sourceHandle: start.handleId ?? 'Next',
            target: hitNodeId,
            targetHandle: null,
          });
        }
        return;
      }

      const flowPos = screenToFlowPosition(clientPos);

      setSearch('');
      setSubmenuOpen(true);
      setMenu({
        kind: 'pane',
        clientX: clientPos.x,
        clientY: clientPos.y,
        flowX: flowPos.x,
        flowY: flowPos.y,
        directAddSubmenu: true,
        pendingConnection: {
          source: start.nodeId,
          sourceHandle: start.handleId ?? 'Next',
        },
      });
    },
    [handleConnect, rfNodes, screenToFlowPosition],
  );

  const handlePaneContextMenu = useCallback(
    (event: MouseEvent | React.MouseEvent) => {
      event.preventDefault();
      const flowPos = screenToFlowPosition({
        x: event.clientX,
        y: event.clientY,
      });
      setSearch('');
      setSubmenuOpen(false);
      setActiveCategory(null);
      setMenu({
        kind: 'pane',
        clientX: event.clientX,
        clientY: event.clientY,
        flowX: flowPos.x,
        flowY: flowPos.y,
        directAddSubmenu: false,
      });
    },
    [screenToFlowPosition],
  );

  const handleNodeContextMenu = useCallback(
    (event: React.MouseEvent, node: Node) => {
      event.preventDefault();
      setSubmenuOpen(false);
      if (selectedRfNodes.length > 1 && node.selected) {
        setMenu({
          kind: 'selection',
          clientX: event.clientX,
          clientY: event.clientY,
        });
        return;
      }
      selectOnlyNode(node.id);
      setMenu({
        kind: 'node',
        clientX: event.clientX,
        clientY: event.clientY,
        nodeId: node.id,
      });
    },
    [selectOnlyNode, selectedRfNodes.length],
  );

  const handleSelectionContextMenu = useCallback(
    (event: React.MouseEvent, nodes: Node[]) => {
      event.preventDefault();
      setSubmenuOpen(false);
      if (nodes.length === 1) {
        setMenu({
          kind: 'node',
          clientX: event.clientX,
          clientY: event.clientY,
          nodeId: nodes[0].id,
        });
      } else if (nodes.length > 1) {
        setMenu({
          kind: 'selection',
          clientX: event.clientX,
          clientY: event.clientY,
        });
      }
    },
    [],
  );

  const handleAddScriptNode = (descriptor: ScriptDescriptor) => {
    if (!menu || menu.kind !== 'pane') return;

    const newId = crypto.randomUUID();
    const newPipelineNode: PipelineNode = {
      id: newId,
      scriptFullName: descriptor.fullName,
      isEnter: false,
      graphObject: {
        visibleName: null,
        description: null,
        x: Math.round(menu.flowX),
        y: Math.round(menu.flowY),
        color: getDefaultNodeColor(descriptor),
      },
      properties: descriptor.properties.map((p) => ({
        ...p,
        value: Array.isArray(p.value) ? [...p.value] : p.value,
        ...(p.options ? { options: [...p.options] } : {}),
      })),
      links: descriptor.links.map((l) => ({
        ...l,
        targetId: null,
        ...(l.isCollection ? { targetIds: [] } : {}),
      })),
    };

    const newRfNode: Node = {
      id: newId,
      type: 'pipelineNode',
      position: { x: Math.round(menu.flowX), y: Math.round(menu.flowY) },
      selected: true,
      deletable: true,
      data: {
        node: newPipelineNode,
        orientation: 'horizontal',
        displayName: descriptor.displayName ?? undefined,
        onUpdateInlineProperty: stableOnUpdateInlineProperty,
        onInvokeNodeAction: stableOnInvokeNodeAction,
      },
    };

    setRfNodes((nds) => [
      ...nds.map((n) => (n.selected ? { ...n, selected: false } : n)),
      newRfNode,
    ]);

    if (menu.pendingConnection) {
      const { source, sourceHandle } = menu.pendingConnection;
      const sourceRfNode = rfNodes.find((n) => n.id === source);
      const sourcePNode = sourceRfNode?.data?.node as PipelineNode | undefined;
      const collectionMatch = sourcePNode
        ? parseCollectionHandle(sourceHandle, sourcePNode.links)
        : null;

      if (collectionMatch && sourcePNode) {
        const { link, index } = collectionMatch;
        const currentTargets = [...(link.targetIds ?? [])];
        if (index < currentTargets.length) {
          currentTargets[index] = newId;
        } else {
          currentTargets.push(newId);
        }
        const resolvedIdx = index < currentTargets.length - 1 ? index : currentTargets.length - 1;
        const resolvedHandle = `${link.key}:${resolvedIdx}`;

        setRfNodes((nds) =>
          nds.map((n) => {
            if (n.id !== source) return n;
            const node = n.data?.node as PipelineNode;
            return {
              ...n,
              data: {
                ...n.data,
                node: {
                  ...node,
                  links: node.links.map((l) =>
                    l.key === link.key ? { ...l, targetIds: currentTargets } : l,
                  ),
                },
              },
            };
          }),
        );

        setRfEdges((eds) => {
          const filtered = eds.filter(
            (e) => !(e.source === source && (e.sourceHandle ?? '') === resolvedHandle),
          );
          return [...filtered, createEdgeObject(source, resolvedHandle, newId)];
        });
      } else {
        setRfEdges((eds) => {
          const filtered = eds.filter(
            (e) => !(e.source === source && (e.sourceHandle ?? 'Next') === sourceHandle),
          );
          return [...filtered, createEdgeObject(source, sourceHandle, newId)];
        });
      }
    }

    setDirty(true);
    setMenu(null);
    setSubmenuOpen(false);
  };

  const buildCurrentGraphDetailsSnapshot = useCallback((): PipelineGraphDetails => {
    const enterRfNode = rfNodes.find((n) => (n.data?.node as PipelineNode | undefined)?.isEnter);
    return {
      id: graph?.id ?? '',
      name: graphName,
      scriptType: graph?.scriptType ?? '',
      hash: graph?.hash ?? 'draft',
      enterId: enterRfNode?.id ?? graph?.enterId ?? null,
      nodes: rfNodes.map((rfNode) => {
        const pNode = rfNode.data.node as PipelineNode;
        const links = pNode.links.map((link) => {
          if (link.isCollection) {
            const targetIds = rfEdges
              .filter(
                (e) =>
                  e.source === rfNode.id &&
                  (e.sourceHandle ?? '').startsWith(`${link.key}:`),
              )
              .sort(
                (a, b) =>
                  Number((a.sourceHandle ?? '').slice(link.key.length + 1)) -
                  Number((b.sourceHandle ?? '').slice(link.key.length + 1)),
              )
              .map((e) => e.target);
            return {
              ...link,
              targetId: targetIds[0] ?? null,
              targetIds,
            };
          }
          const matchingEdge = rfEdges.find(
            (e) => e.source === rfNode.id && (e.sourceHandle ?? 'Next') === link.key,
          );
          return {
            ...link,
            targetId: matchingEdge?.target ?? null,
          };
        });
        return {
          ...pNode,
          graphObject: {
            visibleName: pNode.graphObject.visibleName?.trim() || null,
            description: pNode.graphObject.description?.trim() || null,
            x: Math.round(rfNode.position.x),
            y: Math.round(rfNode.position.y),
            color: pNode.graphObject.color || null,
          },
          properties: pNode.properties.map((p) => ({
            ...p,
            value: Array.isArray(p.value) ? [...p.value] : p.value,
          })),
          links,
        };
      }),
    };
  }, [graph?.enterId, graph?.hash, graph?.id, graph?.scriptType, graphName, rfEdges, rfNodes]);

  const buildSavePayload = useCallback((): SavePipelineGraphPayload => {
    const enterRfNode = rfNodes.find((n) => (n.data?.node as PipelineNode | undefined)?.isEnter);
    return {
      enterId: enterRfNode?.id ?? graph?.enterId ?? null,
      nodes: rfNodes.map((rfNode) => {
        const pNode = rfNode.data.node as PipelineNode;
        const properties: Record<string, unknown> = {};
        for (const prop of pNode.properties) {
          if (!prop.readOnly) {
            properties[prop.key] = prop.value ?? null;
          }
        }

        const links: Record<string, string | null> = {};
        const multiLinks: Record<string, string[]> = {};
        for (const link of pNode.links) {
          if (link.isCollection) {
            multiLinks[link.key] = rfEdges
              .filter(
                (e) =>
                  e.source === rfNode.id &&
                  (e.sourceHandle ?? '').startsWith(`${link.key}:`),
              )
              .sort(
                (a, b) =>
                  Number((a.sourceHandle ?? '').slice(link.key.length + 1)) -
                  Number((b.sourceHandle ?? '').slice(link.key.length + 1)),
              )
              .map((e) => e.target);
            continue;
          }
          const matchingEdge = rfEdges.find(
            (e) => e.source === rfNode.id && (e.sourceHandle ?? 'Next') === link.key,
          );
          links[link.key] = matchingEdge?.target ?? null;
        }

        return {
          id: pNode.id,
          scriptFullName: pNode.scriptFullName,
          graphObject: {
            visibleName: pNode.graphObject.visibleName?.trim() || null,
            description: pNode.graphObject.description?.trim() || null,
            x: Math.round(rfNode.position.x),
            y: Math.round(rfNode.position.y),
            color: pNode.graphObject.color || null,
          },
          properties,
          links,
          multiLinks,
        };
      }),
    };
  }, [graph?.enterId, rfEdges, rfNodes]);

  useEffect(() => {
    if (!dirty || rfNodes.length === 0) return;
    const timer = window.setTimeout(() => {
      savePipelineDraft(graphName, graph?.hash ?? '', buildCurrentGraphDetailsSnapshot());
    }, 150);
    return () => window.clearTimeout(timer);
  }, [buildCurrentGraphDetailsSnapshot, dirty, graph?.hash, graphName, rfEdges, rfNodes]);

  const handleSaveDraft = async () => {
    setSavingDraft(true);
    setApplyStatus(null);
    try {
      const payload = buildSavePayload();
      savePipelineDraft(graphName, graph?.hash ?? '', buildCurrentGraphDetailsSnapshot());
      await api.savePipelineDraft(payload, graphName);
      setApplyStatus({ ok: true, text: 'Draft saved' });
    } catch (err) {
      setApplyStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save draft.',
      });
    } finally {
      setSavingDraft(false);
    }
  };

  const handleApply = async () => {
    setApplying(true);
    setApplyStatus(null);
    try {
      const payload = buildSavePayload();
      const saved = await api.savePipeline(payload, graphName, versionNote);
      clearPipelineDraft(graphName);
      skipNextGraphSyncRef.current = true;
      setVersionNote('');
      setDraftRestored(false);
      setDirty(false);
      setApplyStatus({ ok: true, text: `Applied [${saved.hash}]` });
      onApplied(saved);
      void refreshVersions(graphName);
    } catch (err) {
      setApplyStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to apply pipeline.',
      });
    } finally {
      setApplying(false);
    }
  };

  const handleRollbackVersion = async (version: PipelineGraphVersionDto) => {
    setRollingBackId(version.id);
    setApplyStatus(null);
    try {
      const restored = await api.rollbackPipelineVersion(version.id, graphName);
      clearPipelineDraft(graphName);
      skipNextGraphSyncRef.current = true;
      buildFlowStateFromGraph(restored);
      setDirty(false);
      setDraftRestored(false);
      setApplyStatus({
        ok: true,
        text: `Rolled back to v${version.versionNumber} [${restored.hash}]`,
      });
      onApplied(restored);
      void refreshVersions(graphName);
    } catch (err) {
      setApplyStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to rollback version.',
      });
    } finally {
      setRollingBackId(null);
    }
  };

  const handleLoadVersionAsDraft = (version: PipelineGraphVersionDto) => {
    buildFlowStateFromGraph(version.snapshot);
    setDirty(true);
    setDraftRestored(false);
    setApplyStatus({
      ok: true,
      text: `Loaded v${version.versionNumber} as draft (click Apply to publish)`,
    });
  };

  const handleReset = () => {
    clearPipelineDraft(graphName);
    void api.clearPipelineDraft(graphName).catch(() => {});
    buildFlowStateFromGraph(graph);
    setDirty(false);
    setDraftRestored(false);
    setApplyStatus(null);
    setClipboardStatus(null);
    setMenu(null);
  };

  const filteredCatalog = useMemo(() => {
    const q = search.trim().toLowerCase();
    const available = catalog.filter(
      (item) => item.fullName !== 'Mendako.Scripts.Default.Dns.DnsEnter',
    );
    if (!q) return available;
    const tokens = q.split(/\s+/).filter(Boolean);
    return available.filter((s) => {
      const propText = (s.properties ?? [])
        .map((p) => `${p.label} ${p.key} ${p.description ?? ''} ${(p.options ?? []).join(' ')}`)
        .join(' ');
      const linkText = (s.links ?? [])
        .map((l) => `${l.label} ${l.key}`)
        .join(' ');
      const haystack = `${s.displayName ?? ''} ${s.category ?? ''} ${s.description ?? ''} ${s.shortName} ${s.fullName} ${propText} ${linkText}`.toLowerCase();
      return tokens.every((tok) => haystack.includes(tok));
    });
  }, [catalog, search]);

  const groupedCatalog = useMemo(
    () => groupScriptsByCategory(filteredCatalog),
    [filteredCatalog],
  );

  const groupedGuideCatalog = useMemo(
    () => groupScriptsByCategory(catalog),
    [catalog],
  );

  const contextMenuNodeInfo = useMemo(() => {
    if (!menu || menu.kind !== 'node') return null;
    const rfNode = rfNodes.find((n) => n.id === menu.nodeId);
    const node = rfNode?.data?.node as PipelineNode | undefined;
    if (!node) return null;
    const orientation =
      (rfNode?.data?.orientation as NodeOrientation | undefined) ?? 'horizontal';
    return { node, orientation };
  }, [menu, rfNodes]);

  const styledEdges = useMemo(() => {
    const activeHandlesByNode = new Map<string, string>();
    for (const rfNode of rfNodes) {
      const pNode = rfNode.data?.node as PipelineNode | undefined;
      if (!pNode) continue;
      const linkKeys = new Set(pNode.links.map((l) => l.key));
      for (const prop of pNode.properties) {
        if (!prop.showOnNode || prop.readOnly || prop.kind !== 'enum' || !prop.options?.length) {
          continue;
        }
        const routesLinks = prop.options.some(
          (opt) => linkKeys.has(opt) || (opt === 'Bypass' && linkKeys.has('Next')),
        );
        if (!routesLinks) continue;
        const val = String(prop.value ?? '').trim();
        activeHandlesByNode.set(rfNode.id, val === 'Bypass' ? 'Next' : val);
        break;
      }
    }

    if (activeHandlesByNode.size === 0) return rfEdges;

    return rfEdges.map((edge) => {
      const activeHandle = activeHandlesByNode.get(edge.source);
      if (!activeHandle) return edge;
      const handle = edge.sourceHandle ?? 'Next';
      const isActive = handle === activeHandle;
      return {
        ...edge,
        animated: isActive,
        data: {
          ...(edge.data ?? {}),
          activeHighlight: isActive,
          dimmed: !isActive,
        },
      };
    });
  }, [rfEdges, rfNodes]);

  return (
    <div className="flex min-h-0 flex-1 bg-[#1e1e1e]">
      <div ref={canvasWrapperRef} className="relative min-w-0 flex-1">
        <ReactFlow
          nodes={rfNodes}
          edges={styledEdges}
          nodeTypes={NODE_TYPES}
          edgeTypes={EDGE_TYPES}
          minZoom={0.15}
          maxZoom={3}
          deleteKeyCode={['Backspace', 'Delete']}
          panOnDrag={true}
          selectionKeyCode="Shift"
          multiSelectionKeyCode={['Control', 'Meta']}
          selectionMode={SelectionMode.Partial}
          onNodesChange={onNodesChange}
          onEdgesChange={onEdgesChange}
          onConnect={handleConnect}
          onConnectStart={handleConnectStart}
          onConnectEnd={handleConnectEnd}
          onNodeClick={() => {
            setMenu(null);
            setSubmenuOpen(false);
          }}
          onPaneClick={() => {
            setMenu(null);
            setSubmenuOpen(false);
          }}
          onPaneContextMenu={handlePaneContextMenu}
          onNodeContextMenu={handleNodeContextMenu}
          onSelectionContextMenu={handleSelectionContextMenu}
          onEdgesDelete={() => {
            setRfEdges((eds) => syncCollectionHandles(eds));
            setDirty(true);
          }}
          onNodesDelete={() => {
            setRfEdges((eds) => syncCollectionHandles(eds));
            setDirty(true);
          }}
          onMoveEnd={(_, viewport) => savePipelineViewport(viewport)}
          defaultViewport={initialViewport ?? undefined}
          fitView={!initialViewport}
        >
          <Background
            id="grid-minor"
            variant={BackgroundVariant.Lines}
            gap={20}
            color="#242424"
            lineWidth={1}
          />
          <Background
            id="grid-major"
            variant={BackgroundVariant.Lines}
            gap={100}
            color="#2f2f2f"
            lineWidth={1}
          />
          <Controls />

          <Panel position="top-left">
            <div className="flex flex-wrap items-center gap-2">
              {graph?.hash && (
                <div className="rounded border border-[#2b2b2b] bg-[#181818] px-2.5 py-1 font-mono text-[11px] text-zinc-400">
                  {graph.name} · #{graph.hash}
                </div>
              )}

              {draftRestored && dirty && (
                <div className="rounded border border-amber-500/50 bg-[#181818] px-2.5 py-1 font-mono text-[11px] text-amber-300">
                  Unsaved draft restored
                </div>
              )}

              {selectedRfNodes.length > 1 && (
                <div className="rounded border border-[#3c3c3c] bg-[#181818] px-2.5 py-1 font-mono text-[11px] text-white">
                  {selectedRfNodes.length} selected
                </div>
              )}

              {clipboardStatus && (
                <div
                  className={`rounded border px-2.5 py-1 font-mono text-[11px] ${
                    clipboardStatus.ok
                      ? 'border-[var(--accent)] bg-[#181818] text-white'
                      : 'border-[#3c3c3c] bg-[#181818] text-zinc-300'
                  }`}
                >
                  {clipboardStatus.text}
                </div>
              )}
            </div>
          </Panel>

          <Panel position="top-right">
            <div className="flex flex-wrap items-center justify-end gap-1.5">
              {applyStatus && (
                <div
                  className={`rounded border px-2.5 py-1.5 font-mono text-xs ${
                    applyStatus.ok
                      ? 'border-[#3c3c3c] bg-[#181818] text-white'
                      : 'border-zinc-500 bg-[#181818] text-zinc-300'
                  }`}
                >
                  {applyStatus.ok ? '[OK] ' : '[ERR] '}
                  {applyStatus.text}
                </div>
              )}

              <button
                type="button"
                disabled={selectedCopyableNodes.length === 0}
                onClick={() => void handleCopySelection()}
                title="Copy selected nodes (Ctrl+C). Hold Shift+Drag or Ctrl+Click to multi-select."
                className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#181818] px-2.5 py-1.5 text-xs text-zinc-300 transition hover:border-white hover:text-white disabled:cursor-not-allowed disabled:opacity-40 disabled:hover:border-[#3c3c3c] disabled:hover:text-zinc-300"
              >
                <Copy className="h-3.5 w-3.5" />
                {selectedCopyableNodes.length > 1
                  ? `Copy (${selectedCopyableNodes.length})`
                  : 'Copy'}
              </button>

              <button
                type="button"
                onClick={() => void handleCopyGraph()}
                title="Copy entire graph (excluding DnsEnter) to clipboard"
                className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#181818] px-2.5 py-1.5 text-xs text-zinc-300 transition hover:border-white hover:text-white"
              >
                <ClipboardCopy className="h-3.5 w-3.5" />
                Copy Graph
              </button>

              <button
                type="button"
                onClick={() => void handlePasteNodes()}
                title={
                  hasCopiedNodes
                    ? 'Paste copied nodes (Ctrl+V)'
                    : 'Paste nodes from clipboard (Ctrl+V)'
                }
                className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#181818] px-2.5 py-1.5 text-xs text-zinc-300 transition hover:border-white hover:text-white"
              >
                <ClipboardPaste className="h-3.5 w-3.5" />
                Paste
              </button>

              <button
                type="button"
                onClick={handleReset}
                title="Discard unsaved edits"
                className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#181818] px-2.5 py-1.5 text-xs text-zinc-300 transition hover:border-white hover:text-white"
              >
                <RotateCcw className="h-3.5 w-3.5" />
                Reset
              </button>

              <button
                type="button"
                disabled={savingDraft}
                onClick={() => void handleSaveDraft()}
                title="Save current graph as server draft without applying"
                className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#181818] px-2.5 py-1.5 text-xs text-zinc-300 transition hover:border-white hover:text-white disabled:opacity-50"
              >
                <Save className="h-3.5 w-3.5" />
                {savingDraft ? 'Saving...' : 'Save Draft'}
              </button>

              <button
                type="button"
                onClick={() => {
                  setGuideOpen((prev) => {
                    const next = !prev;
                    if (next) {
                      setHistoryOpen(false);
                      clearSelection();
                    }
                    return next;
                  });
                }}
                title="Nodes guide and pipeline wiring recipes"
                className={`inline-flex items-center gap-1.5 rounded border px-2.5 py-1.5 text-xs transition ${
                  guideOpen
                    ? 'border-[var(--accent)] bg-[#252526] text-white'
                    : 'border-[#3c3c3c] bg-[#181818] text-zinc-300 hover:border-white hover:text-white'
                }`}
              >
                <BookOpen className="h-3.5 w-3.5" />
                Guide
              </button>

              <button
                type="button"
                onClick={() => {
                  setHistoryOpen((prev) => {
                    const next = !prev;
                    if (next) setGuideOpen(false);
                    return next;
                  });
                }}
                className={`inline-flex items-center gap-1.5 rounded border px-2.5 py-1.5 text-xs transition ${
                  historyOpen
                    ? 'border-[var(--accent)] bg-[#252526] text-white'
                    : 'border-[#3c3c3c] bg-[#181818] text-zinc-300 hover:border-white hover:text-white'
                }`}
              >
                <History className="h-3.5 w-3.5" />
                Versions ({versions.length})
              </button>

              <input
                type="text"
                value={versionNote}
                onChange={(e) => setVersionNote(e.target.value)}
                placeholder="Version note"
                className="hidden w-28 rounded border border-[#3c3c3c] bg-[#181818] px-2 py-1.5 text-xs text-zinc-200 focus:border-[var(--accent)] focus:outline-none xl:block"
              />

              <button
                type="button"
                onClick={() => void handleApply()}
                disabled={applying}
                className={`inline-flex items-center gap-1.5 rounded px-3 py-1.5 text-xs font-semibold transition disabled:opacity-50 ${
                  dirty
                    ? 'bg-[var(--accent)] text-[var(--accent-fg)] hover:bg-[var(--accent-hover)]'
                    : 'border border-[#3c3c3c] bg-[#181818] text-white hover:border-white'
                }`}
              >
                <Check className="h-3.5 w-3.5" />
                {applying ? 'Applying...' : dirty ? 'Apply *' : 'Apply'}
              </button>
            </div>
          </Panel>
        </ReactFlow>

        {menu?.kind === 'pane' && (
          <div
            style={{
              left: Math.min(menu.clientX, Math.max(12, window.innerWidth - 360)),
              top: Math.min(menu.clientY, Math.max(12, window.innerHeight - 380)),
            }}
            className="fixed z-50 flex items-start"
          >
            {!menu.directAddSubmenu && (
              <div className="w-48 overflow-hidden rounded border border-[#3c3c3c] bg-[#181818] py-1 shadow-2xl">
                <button
                  type="button"
                  onMouseEnter={() => setSubmenuOpen(true)}
                  onClick={() => setSubmenuOpen(true)}
                  className={`flex w-full items-center justify-between px-3 py-2 text-left text-xs transition ${
                    submenuOpen
                      ? 'bg-[#2a2d2e] text-white'
                      : 'text-zinc-200 hover:bg-[#2a2d2e] hover:text-white'
                  }`}
                >
                  <span className="flex items-center gap-2">
                    <Plus className="h-3.5 w-3.5" />
                    Add Node
                  </span>
                  <ChevronRight className="h-3.5 w-3.5 text-zinc-400" />
                </button>

                <button
                  type="button"
                  onClick={() => {
                    const anchor = { flowX: menu.flowX, flowY: menu.flowY };
                    setMenu(null);
                    setSubmenuOpen(false);
                    void handlePasteNodes(anchor);
                  }}
                  className="flex w-full items-center justify-between px-3 py-2 text-left text-xs text-zinc-200 transition hover:bg-[#2a2d2e] hover:text-white"
                >
                  <span className="flex items-center gap-2">
                    <ClipboardPaste className="h-3.5 w-3.5" />
                    Paste
                  </span>
                  <span className="font-mono text-[10px] text-zinc-500">Ctrl+V</span>
                </button>

                <button
                  type="button"
                  onClick={() => {
                    void fitView({ duration: 200 });
                    setMenu(null);
                  }}
                  className="block w-full border-t border-[#2b2b2b] px-3 py-2 text-left text-xs text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white"
                >
                  Fit View
                </button>
              </div>
            )}

            {(menu.directAddSubmenu || submenuOpen) && (() => {
              const hasSearch = search.trim().length > 0;
              const selectedGroup =
                groupedCatalog.find((g) => g.category === activeCategory) ?? null;

              return (
                <div className={`${menu.directAddSubmenu ? '' : 'ml-1'} flex items-start gap-1`}>
                  <div className="w-72 overflow-hidden rounded border border-[#3c3c3c] bg-[#181818] shadow-2xl">
                    <div className="border-b border-[#2b2b2b] px-3 py-2 text-xs font-medium text-white">
                      {menu.pendingConnection ? 'Connect to New Node' : 'Add Node'}
                    </div>

                    <div className="border-b border-[#2b2b2b] p-2">
                      <div className="flex items-center gap-2 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5">
                        <Search className="h-3.5 w-3.5 shrink-0 text-zinc-400" />
                        <input
                          ref={searchInputRef}
                          type="text"
                          value={search}
                          onChange={(e) => setSearch(e.target.value)}
                          placeholder="Search name, description, property..."
                          className="w-full bg-transparent text-xs text-white placeholder-zinc-500 focus:outline-none"
                        />
                      </div>
                    </div>

                    <div className="max-h-80 overflow-y-auto py-1">
                      {groupedCatalog.length === 0 ? (
                        <div className="px-3 py-3 text-xs text-zinc-500">
                          No matching nodes
                        </div>
                      ) : hasSearch ? (
                        filteredCatalog.map((descriptor) => (
                          <button
                            key={descriptor.fullName}
                            type="button"
                            onClick={() => handleAddScriptNode(descriptor)}
                            className="block w-full border-b border-[#222] px-3 py-2 text-left transition last:border-b-0 hover:bg-[#2a2d2e]"
                          >
                            <div className="flex items-center justify-between gap-2">
                              <span className="truncate text-xs font-medium text-white">
                                {descriptor.displayName?.trim() || descriptor.shortName}
                              </span>
                              <span className="shrink-0 rounded bg-[#252525] px-1.5 py-0.5 text-[10px] text-zinc-400">
                                {descriptor.category || 'Custom'}
                              </span>
                            </div>
                            {descriptor.description && (
                              <div className="mt-0.5 line-clamp-2 text-[11px] leading-snug text-zinc-400">
                                {descriptor.description}
                              </div>
                            )}
                          </button>
                        ))
                      ) : (
                        groupedCatalog.map((group) => {
                          const isSelected = activeCategory === group.category;
                          return (
                            <button
                              key={group.category}
                              type="button"
                              onMouseEnter={() => setActiveCategory(group.category)}
                              onClick={() =>
                                setActiveCategory((prev) =>
                                  prev === group.category ? null : group.category,
                                )
                              }
                              className={`flex w-full items-center justify-between px-3 py-2 text-left text-xs transition ${
                                isSelected
                                  ? 'bg-[#2a2d2e] text-white'
                                  : 'text-zinc-200 hover:bg-[#2a2d2e] hover:text-white'
                              }`}
                            >
                              <span className="flex items-center gap-2">
                                <Folder className="h-3.5 w-3.5 text-[var(--accent)]" />
                                <span className="font-medium">{group.category}</span>
                              </span>
                              <span className="flex items-center gap-1.5 text-[10px] text-zinc-400">
                                <span>{group.items.length}</span>
                                <ChevronRight className="h-3.5 w-3.5" />
                              </span>
                            </button>
                          );
                        })
                      )}
                    </div>
                  </div>

                  {!hasSearch && selectedGroup && (
                    <div className="max-h-96 w-80 overflow-y-auto rounded border border-[#3c3c3c] bg-[#181818] py-1 shadow-2xl">
                      <div className="border-b border-[#2b2b2b] px-3 py-1.5 text-[11px] font-semibold uppercase tracking-wider text-zinc-400">
                        {selectedGroup.category}
                      </div>
                      {selectedGroup.items.map((descriptor) => (
                        <button
                          key={descriptor.fullName}
                          type="button"
                          onClick={() => handleAddScriptNode(descriptor)}
                          className="block w-full border-b border-[#222] px-3 py-2 text-left transition last:border-b-0 hover:bg-[#2a2d2e]"
                        >
                          <div className="flex items-baseline justify-between gap-2">
                            <span className="truncate text-xs font-medium text-white">
                              {descriptor.displayName?.trim() || descriptor.shortName}
                            </span>
                            <span className="shrink-0 font-mono text-[10px] text-zinc-500">
                              {descriptor.shortName}
                            </span>
                          </div>
                          {descriptor.description && (
                            <div className="mt-0.5 line-clamp-2 text-[11px] leading-snug text-zinc-400">
                              {descriptor.description}
                            </div>
                          )}
                        </button>
                      ))}
                    </div>
                  )}
                </div>
              );
            })()}
          </div>
        )}

        {menu?.kind === 'node' && contextMenuNodeInfo && (
          <div
            style={{ left: menu.clientX, top: menu.clientY }}
            className="fixed z-50 w-52 overflow-hidden rounded border border-[#3c3c3c] bg-[#181818] py-1 shadow-2xl"
          >
            {!isEnterPipelineNode(contextMenuNodeInfo.node) && (
              <button
                type="button"
                onClick={() => {
                  const id = contextMenuNodeInfo.node.id;
                  setMenu(null);
                  void handleCopyNodeById(id);
                }}
                className="flex w-full items-center justify-between px-3 py-2 text-left text-xs text-zinc-200 transition hover:bg-[#2a2d2e] hover:text-white"
              >
                <span className="flex items-center gap-2">
                  <Copy className="h-3.5 w-3.5" />
                  Copy Node
                </span>
                <span className="font-mono text-[10px] text-zinc-500">Ctrl+C</span>
              </button>
            )}

            <button
              type="button"
              onClick={() => {
                const { node, orientation } = contextMenuNodeInfo;
                setMenu(null);
                void handleCopyNodeConfig(node, orientation);
              }}
              className="flex w-full items-center gap-2 px-3 py-2 text-left text-xs text-zinc-200 transition hover:bg-[#2a2d2e] hover:text-white"
            >
              <ClipboardCopy className="h-3.5 w-3.5" />
              Copy Config
            </button>

            <button
              type="button"
              onClick={() => {
                const { node } = contextMenuNodeInfo;
                setMenu(null);
                void handlePasteNodeConfig(node);
              }}
              className="flex w-full items-center gap-2 px-3 py-2 text-left text-xs text-zinc-200 transition hover:bg-[#2a2d2e] hover:text-white"
            >
              <ClipboardPaste className="h-3.5 w-3.5" />
              Paste Config
            </button>

            {!isEnterPipelineNode(contextMenuNodeInfo.node) && (
              <button
                type="button"
                onClick={() => {
                  const id = contextMenuNodeInfo.node.id;
                  setMenu(null);
                  handleDeleteNodeById(id);
                }}
                className="flex w-full items-center justify-between border-t border-[#2b2b2b] px-3 py-2 text-left text-xs text-red-400 transition hover:bg-[#2a2d2e] hover:text-red-300"
              >
                <span className="flex items-center gap-2">
                  <Trash2 className="h-3.5 w-3.5" />
                  Delete Node
                </span>
                <span className="font-mono text-[10px] text-zinc-500">Del</span>
              </button>
            )}
          </div>
        )}

        {menu?.kind === 'selection' && (
          <div
            style={{ left: menu.clientX, top: menu.clientY }}
            className="fixed z-50 w-52 overflow-hidden rounded border border-[#3c3c3c] bg-[#181818] py-1 shadow-2xl"
          >
            <button
              type="button"
              disabled={selectedCopyableNodes.length === 0}
              onClick={() => {
                setMenu(null);
                void handleCopySelection();
              }}
              className="flex w-full items-center justify-between px-3 py-2 text-left text-xs text-zinc-200 transition hover:bg-[#2a2d2e] hover:text-white disabled:opacity-40"
            >
              <span className="flex items-center gap-2">
                <Copy className="h-3.5 w-3.5" />
                Copy Selection ({selectedCopyableNodes.length})
              </span>
              <span className="font-mono text-[10px] text-zinc-500">Ctrl+C</span>
            </button>

            {selectedCopyableNodes.length > 0 && (
              <button
                type="button"
                onClick={handleDeleteSelectedNodes}
                className="flex w-full items-center justify-between border-t border-[#2b2b2b] px-3 py-2 text-left text-xs text-zinc-300 transition hover:bg-[#2a2d2e] hover:text-white"
              >
                <span className="flex items-center gap-2">
                  <Trash2 className="h-3.5 w-3.5" />
                  Delete Selected ({selectedCopyableNodes.length})
                </span>
                <span className="font-mono text-[10px] text-zinc-500">Del</span>
              </button>
            )}
          </div>
        )}
      </div>

      {historyOpen && (
        <aside className="flex w-72 shrink-0 flex-col border-l border-[#2b2b2b] bg-[#181818]">
          <div className="flex items-center justify-between border-b border-[#2b2b2b] px-3 py-2">
            <span className="text-xs font-medium text-white">
              Graph Versions ({versions.length})
            </span>
            <button
              type="button"
              onClick={() => setHistoryOpen(false)}
              className="rounded p-0.5 text-zinc-400 hover:text-white"
            >
              <X className="h-3.5 w-3.5" />
            </button>
          </div>

          <div className="flex-1 space-y-2 overflow-y-auto p-3">
            {versions.length === 0 ? (
              <div className="text-xs text-zinc-500">
                No graph versions recorded yet. Click Apply to publish v1.
              </div>
            ) : (
              versions.map((ver) => {
                const isActive = activeVersionId === ver.id;
                return (
                  <div
                    key={ver.id}
                    className={`rounded border p-2.5 text-xs ${
                      isActive
                        ? 'border-[var(--accent)] bg-[#1e1e1e]'
                        : 'border-[#2b2b2b] bg-[#1e1e1e]'
                    }`}
                  >
                    <div className="flex items-center justify-between">
                      <span className="font-medium text-white">v{ver.versionNumber}</span>
                      {isActive && (
                        <span className="inline-flex items-center gap-1 text-[10px] text-[var(--accent)]">
                          <CheckCircle2 className="h-3 w-3" />
                          Active
                        </span>
                      )}
                    </div>
                    <div className="mt-1 font-mono text-[10px] text-zinc-500">
                      #{ver.graphHash} · {ver.snapshot.nodes.length} node(s) ·{' '}
                      {new Date(ver.createdAtUtc).toLocaleString()}
                    </div>
                    {ver.note && (
                      <div className="mt-1 text-[11px] text-zinc-300">{ver.note}</div>
                    )}
                    <div className="mt-2 flex gap-2">
                      <button
                        type="button"
                        onClick={() => handleLoadVersionAsDraft(ver)}
                        className="rounded border border-[#3c3c3c] px-2 py-0.5 text-[11px] text-zinc-300 hover:border-zinc-500"
                      >
                        Load Draft
                      </button>
                      {!isActive && (
                        <button
                          type="button"
                          disabled={rollingBackId === ver.id}
                          onClick={() => void handleRollbackVersion(ver)}
                          className="inline-flex items-center gap-1 rounded bg-[var(--accent)] px-2 py-0.5 text-[11px] font-medium text-[var(--accent-fg)] disabled:opacity-50"
                        >
                          <RotateCcw className="h-3 w-3" />
                          {rollingBackId === ver.id ? 'Switching...' : 'Rollback'}
                        </button>
                      )}
                    </div>
                  </div>
                );
              })
            )}
          </div>
        </aside>
      )}

      {guideOpen && !selectedNodeInfo && (
        <aside className="flex w-96 shrink-0 flex-col border-l border-[#2b2b2b] bg-[#181818]">
          <div className="flex items-center justify-between border-b border-[#2b2b2b] px-3 py-2.5">
            <span className="flex items-center gap-2 text-xs font-semibold text-white">
              <BookOpen className="h-3.5 w-3.5 text-[var(--accent)]" />
              Nodes Guide / Справочник нод
            </span>
            <button
              type="button"
              onClick={() => setGuideOpen(false)}
              className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
            >
              <X className="h-3.5 w-3.5" />
            </button>
          </div>

          <div className="flex-1 space-y-4 overflow-y-auto p-3 text-xs">
            <div className="rounded border border-[#2b2b2b] bg-[#141414] p-2.5 text-[11px] leading-relaxed text-zinc-300">
              <div className="mb-1 font-semibold text-white">Как работает граф</div>
              <div>
                Запрос стартует с <span className="font-mono text-zinc-200">DNS Entry</span>.
                Ноды фильтрации и роутинга не меняют ответ — они только направляют запрос в{' '}
                <span className="font-mono text-emerald-400">On Match</span> или{' '}
                <span className="font-mono text-zinc-200">Fallback</span>. Как только нода формирует
                DNS-ответ (блок, локальный IP, кэш или upstream), исполнение ветки завершается.
              </div>
            </div>

            <div className="space-y-1.5">
              <div className="text-[11px] font-semibold uppercase tracking-wider text-zinc-400">
                Типовые схемы
              </div>
              <div className="space-y-1.5 text-[11px]">
                <div className="rounded border border-[#2b2b2b] bg-[#1e1e1e] p-2">
                  <div className="font-medium text-white">1. Базовый AdBlock + кэш</div>
                  <div className="mt-0.5 text-zinc-400">
                    Entry → Domain List Match (список из <span className="text-zinc-200">Domain Lists</span>:{' '}
                    <span className="text-zinc-200">On Match</span> → Block / Static Response;{' '}
                    <span className="text-zinc-200">Fallback</span> → DNS Cache → Multi Upstream)
                  </div>
                </div>
                <div className="rounded border border-[#2b2b2b] bg-[#1e1e1e] p-2">
                  <div className="font-medium text-white">2. Allowlist перед блоклистом</div>
                  <div className="mt-0.5 text-zinc-400">
                    Либо добавь исключения прямо в сам список (<span className="text-zinc-200">Exceptions</span>),
                    либо поставь отдельный Domain List Match (Allowlist:{' '}
                    <span className="text-zinc-200">On Match</span> → DNS Cache;{' '}
                    <span className="text-zinc-200">Fallback</span> → Domain List Match Blocklist)
                  </div>
                </div>
                <div className="rounded border border-[#2b2b2b] bg-[#1e1e1e] p-2">
                  <div className="font-medium text-white">3. Несколько фильтров (Split &amp; Merge)</div>
                  <div className="mt-0.5 text-zinc-400">
                    Split &amp; Merge → Branches: фильтры с{' '}
                    <span className="text-zinc-200">On Match</span> → Mark Verdict (Blocked);{' '}
                    после merge: <span className="text-zinc-200">On Blocked</span> → Block / Static Response,{' '}
                    <span className="text-zinc-200">Next</span> → Multi Upstream
                  </div>
                </div>
                <div className="rounded border border-[#2b2b2b] bg-[#1e1e1e] p-2">
                  <div className="font-medium text-white">4. Локальный домен / DNS-01</div>
                  <div className="mt-0.5 text-zinc-400">
                    Authoritative DNS (Zones) или Route by Domain List → Interface / Manual IP (или Block
                    / Static Response с Custom IPs), далее <span className="text-zinc-200">Fallback</span> →
                    Multi Upstream
                  </div>
                </div>
              </div>
            </div>

            <div className="space-y-2">
              <div className="text-[11px] font-semibold uppercase tracking-wider text-zinc-400">
                Каталог нод ({catalog.length})
              </div>
              {groupedGuideCatalog.map((group) => (
                <div key={group.category} className="space-y-1.5">
                  <div className="text-[10px] font-semibold uppercase tracking-wider text-zinc-500">
                    {group.category}
                  </div>
                  {group.items.map((descriptor) => (
                    <div
                      key={descriptor.fullName}
                      className="rounded border border-[#2b2b2b] bg-[#1e1e1e] p-2"
                    >
                      <div className="flex items-baseline justify-between gap-2">
                        <span className="font-medium text-white">
                          {descriptor.displayName?.trim() || descriptor.shortName}
                        </span>
                        <span className="shrink-0 font-mono text-[10px] text-zinc-500">
                          {descriptor.shortName}
                        </span>
                      </div>
                      {descriptor.description && (
                        <div className="mt-1 text-[11px] leading-snug text-zinc-400">
                          {descriptor.description}
                        </div>
                      )}
                      {descriptor.links.length > 0 && (
                        <div className="mt-1.5 flex flex-wrap gap-1">
                          {descriptor.links.map((l) => (
                            <span
                              key={l.key}
                              className="rounded border border-[#3c3c3c] bg-[#141414] px-1.5 py-0.5 font-mono text-[10px] text-zinc-300"
                            >
                              {l.label}
                              {l.isCollection ? '[]' : ''}
                            </span>
                          ))}
                        </div>
                      )}
                    </div>
                  ))}
                </div>
              ))}
            </div>
          </div>
        </aside>
      )}

      {selectedNodeInfo && (
        <PipelineInspector
          node={selectedNodeInfo.node}
          descriptor={catalogMap.get(selectedNodeInfo.node.scriptFullName)}
          orientation={selectedNodeInfo.orientation}
          missingScriptFullName={selectedNodeInfo.missingScriptFullName}
          hasCopiedConfig={hasCopiedConfig}
          onChangeOrientation={(mode) =>
            handleChangeNodeOrientation(selectedNodeInfo.node.id, mode)
          }
          onClose={clearSelection}
          onUpdateNode={handleUpdatePipelineNode}
          onDeleteNode={handleDeleteNodeById}
          onCopyConfig={handleCopyNodeConfig}
          onPasteConfig={handlePasteNodeConfig}
        />
      )}
    </div>
  );
}

interface PipelineTabProps {
  graph: PipelineGraphDetails | null;
  catalog: ScriptDescriptor[];
  settings: FrontendSettings;
  onApplied: (updated: PipelineGraphDetails) => void;
}

export function PipelineTab({ graph, catalog, settings, onApplied }: PipelineTabProps) {
  return (
    <ReactFlowProvider>
      <PipelineCanvas
        graph={graph}
        catalog={catalog}
        settings={settings}
        onApplied={onApplied}
      />
    </ReactFlowProvider>
  );
}

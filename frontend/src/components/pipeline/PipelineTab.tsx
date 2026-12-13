import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  Background,
  Controls,
  MarkerType,
  Panel,
  ReactFlow,
  ReactFlowProvider,
  useEdgesState,
  useNodesState,
  useReactFlow,
  type Connection,
  type Edge,
  type FinalConnectionState,
  type Node,
  type OnConnectStartParams,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import { Check, ChevronRight, Plus, RotateCcw, Search } from 'lucide-react';
import {
  api,
  type PipelineGraphDetails,
  type PipelineNode,
  type SavePipelineGraphPayload,
  type ScriptDescriptor,
} from '../../api/client';
import {
  loadNodeOrientations,
  loadPipelineViewport,
  saveNodeOrientation,
  savePipelineViewport,
  type FrontendSettings,
  type NodeOrientation,
} from '../../settings/storage';
import { PipelineEdge } from './PipelineEdge';
import { PipelineInspector } from './PipelineInspector';
import { PipelineNodeCard } from './PipelineNodeCard';

interface PendingConnection {
  source: string;
  sourceHandle: string;
}

interface ContextMenuState {
  clientX: number;
  clientY: number;
  flowX: number;
  flowY: number;
  directAddSubmenu: boolean;
  pendingConnection?: PendingConnection;
}

const NODE_TYPES = {
  pipelineNode: PipelineNodeCard,
};

const EDGE_TYPES = {
  pipeline: PipelineEdge,
};

function clonePipelineNode(node: PipelineNode): PipelineNode {
  return {
    ...node,
    graphObject: { ...node.graphObject },
    properties: node.properties.map((p) => ({
      ...p,
      value: Array.isArray(p.value) ? [...p.value] : p.value,
    })),
    links: node.links.map((l) => ({ ...l })),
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

interface PipelineCanvasProps {
  graph: PipelineGraphDetails | null;
  catalog: ScriptDescriptor[];
  settings: FrontendSettings;
  onApplied: (updated: PipelineGraphDetails) => void;
}

function PipelineCanvas({ graph, catalog, settings, onApplied }: PipelineCanvasProps) {
  const { screenToFlowPosition, fitView } = useReactFlow();
  const [initialViewport] = useState(() => loadPipelineViewport());
  const [rfNodes, setRfNodes, onNodesChange] = useNodesState<Node>([]);
  const [rfEdges, setRfEdges, onEdgesChange] = useEdgesState<Edge>([]);

  const [selectedNodeId, setSelectedNodeId] = useState<string | null>(null);
  const [dirty, setDirty] = useState(false);
  const [applying, setApplying] = useState(false);
  const [applyStatus, setApplyStatus] = useState<{ ok: boolean; text: string } | null>(null);

  const [menu, setMenu] = useState<ContextMenuState | null>(null);
  const [submenuOpen, setSubmenuOpen] = useState(false);
  const [search, setSearch] = useState('');
  const searchInputRef = useRef<HTMLInputElement>(null);
  const connectStartRef = useRef<OnConnectStartParams | null>(null);

  const handleDeleteEdgeById = useCallback(
    (edgeId: string) => {
      setRfEdges((eds) => eds.filter((e) => e.id !== edgeId));
      setDirty(true);
    },
    [setRfEdges],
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
        const pos =
          cloned.graphObject.x === 0 && cloned.graphObject.y === 0 && index > 0
            ? { x: 80 + index * 320, y: 140 }
            : { x: cloned.graphObject.x, y: cloned.graphObject.y };

        return {
          id: cloned.id,
          type: 'pipelineNode',
          position: pos,
          deletable: !cloned.isEnter,
          data: {
            node: cloned,
            orientation: savedOrientations[cloned.id] ?? 'horizontal',
          },
        };
      });

      const nextEdges: Edge[] = [];
      for (const node of sourceGraph.nodes) {
        const hasMultiLinks = node.links.length > 1;
        for (const link of node.links) {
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

  useEffect(() => {
    buildFlowStateFromGraph(graph);
  }, [graph, buildFlowStateFromGraph]);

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
    if (menu && (menu.directAddSubmenu || submenuOpen)) {
      setTimeout(() => searchInputRef.current?.focus(), 0);
    }
  }, [menu, submenuOpen]);

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        setMenu(null);
        setSubmenuOpen(false);
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, []);

  const selectedNodeInfo = useMemo(() => {
    if (!selectedNodeId) return null;
    const rfNode = rfNodes.find((n) => n.id === selectedNodeId);
    const node = rfNode?.data?.node as PipelineNode | undefined;
    if (!node) return null;
    const orientation =
      (rfNode?.data?.orientation as NodeOrientation | undefined) ?? 'horizontal';
    return { node, orientation };
  }, [rfNodes, selectedNodeId]);

  const handleChangeNodeOrientation = useCallback(
    (nodeId: string, orientation: NodeOrientation) => {
      saveNodeOrientation(nodeId, orientation);
      setRfNodes((nds) =>
        nds.map((n) =>
          n.id === nodeId
            ? {
                ...n,
                data: { ...n.data, orientation },
              }
            : n,
        ),
      );
    },
    [setRfNodes],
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

  const handleDeleteNodeById = useCallback(
    (nodeId: string) => {
      setRfNodes((nds) =>
        nds.filter((n) => {
          const pNode = n.data?.node as PipelineNode | undefined;
          if (n.id === nodeId && pNode?.isEnter) return true;
          return n.id !== nodeId;
        }),
      );
      setRfEdges((eds) => eds.filter((e) => e.source !== nodeId && e.target !== nodeId));
      setSelectedNodeId((prev) => (prev === nodeId ? null : prev));
      setDirty(true);
    },
    [setRfEdges, setRfNodes],
  );

  const createEdgeObject = useCallback(
    (source: string, sourceHandle: string, target: string): Edge => {
      const sourceRfNode = rfNodes.find((n) => n.id === source);
      const sourcePNode = sourceRfNode?.data?.node as PipelineNode | undefined;
      const hasMultiLinks = (sourcePNode?.links.length ?? 0) > 1;
      const matchedLink = sourcePNode?.links.find((l) => l.key === sourceHandle);

      return {
        id: `${source}:${sourceHandle}->${target}`,
        source,
        sourceHandle,
        target,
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
          linkLabel: hasMultiLinks ? (matchedLink?.label ?? sourceHandle) : undefined,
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

  const handleConnect = useCallback(
    (connection: Connection) => {
      if (!connection.source || !connection.target) return;
      const sourceHandle = connection.sourceHandle ?? 'Next';
      setRfEdges((eds) => {
        const filtered = eds.filter(
          (e) => !(e.source === connection.source && (e.sourceHandle ?? 'Next') === sourceHandle),
        );
        return [...filtered, createEdgeObject(connection.source, sourceHandle, connection.target)];
      });
      setDirty(true);
    },
    [createEdgeObject, setRfEdges],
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
      const flowPos = screenToFlowPosition(clientPos);

      setSearch('');
      setSubmenuOpen(true);
      setMenu({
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
    [screenToFlowPosition],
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
      setMenu({
        clientX: event.clientX,
        clientY: event.clientY,
        flowX: flowPos.x,
        flowY: flowPos.y,
        directAddSubmenu: false,
      });
    },
    [screenToFlowPosition],
  );

  const handleAddScriptNode = (descriptor: ScriptDescriptor) => {
    if (!menu) return;

    const newId = crypto.randomUUID();
    const newPipelineNode: PipelineNode = {
      id: newId,
      scriptFullName: descriptor.fullName,
      isEnter: false,
      graphObject: {
        visibleName: null,
        x: Math.round(menu.flowX),
        y: Math.round(menu.flowY),
        color: null,
      },
      properties: descriptor.properties.map((p) => ({
        ...p,
        value: Array.isArray(p.value) ? [...p.value] : p.value,
      })),
      links: descriptor.links.map((l) => ({ ...l, targetId: null })),
    };

    const newRfNode: Node = {
      id: newId,
      type: 'pipelineNode',
      position: { x: Math.round(menu.flowX), y: Math.round(menu.flowY) },
      deletable: true,
      data: {
        node: newPipelineNode,
        orientation: 'horizontal',
      },
    };

    setRfNodes((nds) => [...nds, newRfNode]);

    if (menu.pendingConnection) {
      const { source, sourceHandle } = menu.pendingConnection;
      setRfEdges((eds) => {
        const filtered = eds.filter(
          (e) => !(e.source === source && (e.sourceHandle ?? 'Next') === sourceHandle),
        );
        return [...filtered, createEdgeObject(source, sourceHandle, newId)];
      });
    }

    setSelectedNodeId(newId);
    setDirty(true);
    setMenu(null);
    setSubmenuOpen(false);
  };

  const handleApply = async () => {
    setApplying(true);
    setApplyStatus(null);
    try {
      const enterRfNode = rfNodes.find((n) => (n.data?.node as PipelineNode | undefined)?.isEnter);
      const payload: SavePipelineGraphPayload = {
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
          for (const link of pNode.links) {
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
              x: Math.round(rfNode.position.x),
              y: Math.round(rfNode.position.y),
              color: pNode.graphObject.color || null,
            },
            properties,
            links,
          };
        }),
      };

      const saved = await api.savePipeline(payload, graph?.name ?? 'dns');
      setApplyStatus({ ok: true, text: `Applied [${saved.hash}]` });
      setDirty(false);
      onApplied(saved);
    } catch (err) {
      setApplyStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to apply pipeline.',
      });
    } finally {
      setApplying(false);
    }
  };

  const handleReset = () => {
    buildFlowStateFromGraph(graph);
    setSelectedNodeId(null);
    setApplyStatus(null);
    setMenu(null);
  };

  const filteredCatalog = useMemo(() => {
    const q = search.trim().toLowerCase();
    const available = catalog.filter(
      (item) => item.fullName !== 'Mendako.Scripts.Default.Dns.DnsEnter',
    );
    if (!q) return available;
    return available.filter(
      (s) =>
        s.shortName.toLowerCase().includes(q) || s.fullName.toLowerCase().includes(q),
    );
  }, [catalog, search]);

  return (
    <div className="flex min-h-0 flex-1 bg-[#1e1e1e]">
      <div className="relative min-w-0 flex-1">
        <ReactFlow
          nodes={rfNodes}
          edges={rfEdges}
          nodeTypes={NODE_TYPES}
          edgeTypes={EDGE_TYPES}
          deleteKeyCode={['Backspace', 'Delete']}
          onNodesChange={onNodesChange}
          onNodeDragStop={() => setDirty(true)}
          onEdgesChange={onEdgesChange}
          onConnect={handleConnect}
          onConnectStart={handleConnectStart}
          onConnectEnd={handleConnectEnd}
          onNodeClick={(_, node) => {
            setSelectedNodeId(node.id);
            setMenu(null);
          }}
          onPaneClick={() => {
            setSelectedNodeId(null);
            setMenu(null);
            setSubmenuOpen(false);
          }}
          onPaneContextMenu={handlePaneContextMenu}
          onEdgesDelete={() => setDirty(true)}
          onNodesDelete={(deleted) => {
            if (selectedNodeId && deleted.some((d) => d.id === selectedNodeId)) {
              setSelectedNodeId(null);
            }
            setDirty(true);
          }}
          onMoveEnd={(_, viewport) => savePipelineViewport(viewport)}
          defaultViewport={initialViewport ?? undefined}
          fitView={!initialViewport}
        >
          <Background color="#2b2b2b" gap={20} />
          <Controls />

          <Panel position="top-left">
            {graph?.hash && (
              <div className="rounded border border-[#2b2b2b] bg-[#181818] px-2.5 py-1 font-mono text-[11px] text-zinc-400">
                {graph.name} · #{graph.hash}
              </div>
            )}
          </Panel>

          <Panel position="top-right">
            <div className="flex items-center gap-2">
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
                onClick={handleReset}
                title="Discard unsaved edits"
                className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#181818] px-2.5 py-1.5 text-xs text-zinc-300 transition hover:border-white hover:text-white"
              >
                <RotateCcw className="h-3.5 w-3.5" />
                Reset
              </button>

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

        {menu && (
          <div
            style={{ left: menu.clientX, top: menu.clientY }}
            className="fixed z-50 flex items-start"
          >
            {!menu.directAddSubmenu && (
              <div className="w-44 overflow-hidden rounded border border-[#3c3c3c] bg-[#181818] py-1 shadow-2xl">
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
                    void fitView({ duration: 200 });
                    setMenu(null);
                  }}
                  className="block w-full px-3 py-2 text-left text-xs text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white"
                >
                  Fit View
                </button>
              </div>
            )}

            {(menu.directAddSubmenu || submenuOpen) && (
              <div
                className={`${
                  menu.directAddSubmenu ? '' : 'ml-1'
                } w-72 overflow-hidden rounded border border-[#3c3c3c] bg-[#181818] shadow-2xl`}
              >
                <div className="border-b border-[#2b2b2b] px-3 py-2 text-xs font-medium text-white">
                  {menu.pendingConnection ? 'Connect to New Node' : 'Select Script Node'}
                </div>

                <div className="border-b border-[#2b2b2b] p-2">
                  <div className="flex items-center gap-2 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5">
                    <Search className="h-3.5 w-3.5 shrink-0 text-zinc-400" />
                    <input
                      ref={searchInputRef}
                      type="text"
                      value={search}
                      onChange={(e) => setSearch(e.target.value)}
                      placeholder="Search scripts..."
                      className="w-full bg-transparent text-xs text-white placeholder-zinc-500 focus:outline-none"
                    />
                  </div>
                </div>

                <div className="max-h-60 overflow-y-auto py-1">
                  {filteredCatalog.length === 0 ? (
                    <div className="px-3 py-3 text-xs text-zinc-500">
                      No matching scripts
                    </div>
                  ) : (
                    filteredCatalog.map((descriptor) => (
                      <button
                        key={descriptor.fullName}
                        type="button"
                        onClick={() => handleAddScriptNode(descriptor)}
                        className="block w-full px-3 py-2 text-left transition hover:bg-[#2a2d2e]"
                      >
                        <div className="text-xs font-medium text-white">
                          {descriptor.shortName}
                        </div>
                        <div className="truncate text-[11px] text-zinc-500">
                          {descriptor.fullName}
                        </div>
                      </button>
                    ))
                  )}
                </div>
              </div>
            )}
          </div>
        )}
      </div>

      {selectedNodeInfo && (
        <PipelineInspector
          node={selectedNodeInfo.node}
          orientation={selectedNodeInfo.orientation}
          onChangeOrientation={(mode) =>
            handleChangeNodeOrientation(selectedNodeInfo.node.id, mode)
          }
          onClose={() => setSelectedNodeId(null)}
          onUpdateNode={handleUpdatePipelineNode}
          onDeleteNode={handleDeleteNodeById}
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

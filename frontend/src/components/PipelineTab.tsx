import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  addEdge,
  Background,
  Controls,
  Panel,
  ReactFlow,
  ReactFlowProvider,
  useEdgesState,
  useNodesState,
  useReactFlow,
  type Connection,
  type Edge,
  type Node,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import { RotateCcw, Search } from 'lucide-react';
import type { PipelineNode } from '../api/client';
import type { FrontendSettings } from '../settings/storage';

interface SavedLayout {
  positions: Record<string, { x: number; y: number }>;
  customNodes: Node[];
  edges: Edge[];
}

interface ContextMenuState {
  clientX: number;
  clientY: number;
  flowX: number;
  flowY: number;
}

const STORAGE_KEY = 'mendako.pipeline.layout.v1';

const NODE_STYLE = {
  background: '#181818',
  color: '#ffffff',
  border: '1px solid #3c3c3c',
  borderRadius: '6px',
  padding: '10px 14px',
  fontSize: '12px',
  whiteSpace: 'pre-line' as const,
  minWidth: '200px',
};

function loadLayout(): SavedLayout | null {
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    if (!raw) return null;
    return JSON.parse(raw) as SavedLayout;
  } catch {
    return null;
  }
}

function saveLayout(layout: SavedLayout) {
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(layout));
  } catch {
    // Ignore storage quota errors
  }
}

interface PipelineCanvasProps {
  pipeline: PipelineNode[];
  scripts: string[];
  settings: FrontendSettings;
}

function PipelineCanvas({ pipeline, scripts, settings }: PipelineCanvasProps) {
  const { screenToFlowPosition } = useReactFlow();
  const [rfNodes, setRfNodes, onNodesChange] = useNodesState<Node>([]);
  const [rfEdges, setRfEdges, onEdgesChange] = useEdgesState<Edge>([]);

  const [menu, setMenu] = useState<ContextMenuState | null>(null);
  const [search, setSearch] = useState('');
  const searchInputRef = useRef<HTMLInputElement>(null);

  useEffect(() => {
    if (menu) {
      setSearch('');
      setTimeout(() => searchInputRef.current?.focus(), 0);
    }
  }, [menu]);

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        setMenu(null);
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, []);

  useEffect(() => {
    const currentSaved = loadLayout();
    const positions = currentSaved?.positions ?? {};

    const apiNodes: Node[] = pipeline.map((node, index) => {
      const shortName = node.name.split('.').pop() ?? node.name;
      const propSummary = node.properties
        .filter((p) => p.key !== 'NextId')
        .map((p) => `${p.label}: ${p.value ?? 'null'}`)
        .join('\n');

      return {
        id: node.id,
        position: positions[node.id] ?? { x: 80 + index * 320, y: 140 },
        data: {
          label: propSummary ? `${shortName}\n${propSummary}` : shortName,
        },
        style: NODE_STYLE,
      };
    });

    const customNodes = (currentSaved?.customNodes ?? []).filter(
      (cn) => !apiNodes.some((an) => an.id === cn.id),
    );

    const defaultEdges: Edge[] = pipeline
      .filter((node) => node.nextId)
      .map((node) => ({
        id: `${node.id}->${node.nextId}`,
        source: node.id,
        target: node.nextId!,
        type: settings.edgeType,
        animated: settings.animatedEdges,
        style: { stroke: '#ffffff' },
      }));

    const mergedEdges = (
      currentSaved?.edges && currentSaved.edges.length > 0 ? currentSaved.edges : defaultEdges
    ).map((e) => ({
      ...e,
      type: settings.edgeType,
      animated: settings.animatedEdges,
    }));

    setRfNodes([...apiNodes, ...customNodes]);
    setRfEdges(mergedEdges);
  }, [pipeline, settings.edgeType, settings.animatedEdges, setRfEdges, setRfNodes]);

  const persistCurrent = useCallback(
    (nodes: Node[], edges: Edge[]) => {
      const positions: Record<string, { x: number; y: number }> = {};
      for (const n of nodes) {
        positions[n.id] = n.position;
      }
      const apiIds = new Set(pipeline.map((p) => p.id));
      const customNodes = nodes.filter((n) => !apiIds.has(n.id));

      saveLayout({
        positions,
        customNodes,
        edges,
      });
    },
    [pipeline],
  );

  const handleNodeDragStop = useCallback(() => {
    persistCurrent(rfNodes, rfEdges);
  }, [rfNodes, rfEdges, persistCurrent]);

  const handleConnect = useCallback(
    (connection: Connection) => {
      setRfEdges((eds) => {
        const nextEdges = addEdge(
          {
            ...connection,
            type: settings.edgeType,
            animated: settings.animatedEdges,
            style: { stroke: '#ffffff' },
          },
          eds,
        );
        persistCurrent(rfNodes, nextEdges);
        return nextEdges;
      });
    },
    [settings.edgeType, settings.animatedEdges, rfNodes, setRfEdges, persistCurrent],
  );

  const handlePaneContextMenu = useCallback(
    (event: MouseEvent | React.MouseEvent) => {
      event.preventDefault();
      const flowPos = screenToFlowPosition({
        x: event.clientX,
        y: event.clientY,
      });
      setMenu({
        clientX: event.clientX,
        clientY: event.clientY,
        flowX: flowPos.x,
        flowY: flowPos.y,
      });
    },
    [screenToFlowPosition],
  );

  const handleAddScriptNode = (fullScriptName: string) => {
    if (!menu) return;
    const shortName = fullScriptName.split('.').pop() ?? fullScriptName;
    const newNode: Node = {
      id: `custom-${crypto.randomUUID()}`,
      position: { x: menu.flowX, y: menu.flowY },
      data: { label: shortName },
      style: NODE_STYLE,
    };
    const nextNodes = [...rfNodes, newNode];
    setRfNodes(nextNodes);
    persistCurrent(nextNodes, rfEdges);
    setMenu(null);
  };

  const handleReset = () => {
    localStorage.removeItem(STORAGE_KEY);
    const resetNodes: Node[] = pipeline.map((node, index) => {
      const shortName = node.name.split('.').pop() ?? node.name;
      const propSummary = node.properties
        .filter((p) => p.key !== 'NextId')
        .map((p) => `${p.label}: ${p.value ?? 'null'}`)
        .join('\n');

      return {
        id: node.id,
        position: { x: 80 + index * 320, y: 140 },
        data: {
          label: propSummary ? `${shortName}\n${propSummary}` : shortName,
        },
        style: NODE_STYLE,
      };
    });
    const resetEdges: Edge[] = pipeline
      .filter((node) => node.nextId)
      .map((node) => ({
        id: `${node.id}->${node.nextId}`,
        source: node.id,
        target: node.nextId!,
        type: settings.edgeType,
        animated: settings.animatedEdges,
        style: { stroke: '#ffffff' },
      }));
    setRfNodes(resetNodes);
    setRfEdges(resetEdges);
    setMenu(null);
  };

  const filteredScripts = useMemo(() => {
    const q = search.trim().toLowerCase();
    if (!q) return scripts;
    return scripts.filter((s) => s.toLowerCase().includes(q));
  }, [scripts, search]);

  return (
    <div className="relative min-h-0 flex-1 bg-[#1e1e1e]">
      <ReactFlow
        nodes={rfNodes}
        edges={rfEdges}
        onNodesChange={onNodesChange}
        onEdgesChange={onEdgesChange}
        onNodeDragStop={handleNodeDragStop}
        onConnect={handleConnect}
        onPaneContextMenu={handlePaneContextMenu}
        onPaneClick={() => setMenu(null)}
        onEdgesDelete={(deleted) => {
          const deletedIds = new Set(deleted.map((d) => d.id));
          persistCurrent(
            rfNodes,
            rfEdges.filter((e) => !deletedIds.has(e.id)),
          );
        }}
        onNodesDelete={(deleted) => {
          const deletedIds = new Set(deleted.map((d) => d.id));
          persistCurrent(
            rfNodes.filter((n) => !deletedIds.has(n.id)),
            rfEdges,
          );
        }}
        fitView
      >
        <Background color="#2b2b2b" gap={20} />
        <Controls />

        <Panel position="top-right">
          <button
            type="button"
            onClick={handleReset}
            title="Reset layout"
            className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#181818] px-2.5 py-1.5 text-xs text-zinc-300 transition hover:border-white hover:text-white"
          >
            <RotateCcw className="h-3.5 w-3.5" />
            Reset
          </button>
        </Panel>
      </ReactFlow>

      {/* Right-click Add Node Menu */}
      {menu && (
        <div
          style={{ left: menu.clientX, top: menu.clientY }}
          className="fixed z-50 w-72 overflow-hidden rounded border border-[#3c3c3c] bg-[#181818] shadow-2xl"
        >
          <div className="border-b border-[#2b2b2b] px-3 py-2 text-xs font-medium text-white">
            Add Node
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
            {filteredScripts.length === 0 ? (
              <div className="px-3 py-3 text-xs text-zinc-500">No matching scripts</div>
            ) : (
              filteredScripts.map((script) => (
                <button
                  key={script}
                  type="button"
                  onClick={() => handleAddScriptNode(script)}
                  className="block w-full px-3 py-2 text-left transition hover:bg-[#2a2d2e]"
                >
                  <div className="text-xs font-medium text-white">
                    {script.split('.').pop()}
                  </div>
                  <div className="truncate text-[11px] text-zinc-500">{script}</div>
                </button>
              ))
            )}
          </div>
        </div>
      )}
    </div>
  );
}

interface PipelineTabProps {
  pipeline: PipelineNode[];
  scripts: string[];
  settings: FrontendSettings;
}

export function PipelineTab({ pipeline, scripts, settings }: PipelineTabProps) {
  return (
    <ReactFlowProvider>
      <PipelineCanvas pipeline={pipeline} scripts={scripts} settings={settings} />
    </ReactFlowProvider>
  );
}

import { useCallback, useEffect, useState } from 'react';
import {
  addEdge,
  Background,
  Controls,
  Panel,
  ReactFlow,
  useEdgesState,
  useNodesState,
  type Connection,
  type Edge,
  type Node,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import { Plus, RotateCcw } from 'lucide-react';
import type { PipelineNode } from '../api/client';

type EdgeKind = 'default' | 'smoothstep' | 'step' | 'straight';

interface SavedLayout {
  positions: Record<string, { x: number; y: number }>;
  customNodes: Node[];
  edges: Edge[];
  edgeType: EdgeKind;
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

interface PipelineTabProps {
  pipeline: PipelineNode[];
  scripts: string[];
}

export function PipelineTab({ pipeline, scripts }: PipelineTabProps) {
  const saved = loadLayout();
  const [edgeType, setEdgeType] = useState<EdgeKind>(saved?.edgeType ?? 'smoothstep');
  const [selectedScript, setSelectedScript] = useState<string>(scripts[0] ?? '');

  const [rfNodes, setRfNodes, onNodesChange] = useNodesState<Node>([]);
  const [rfEdges, setRfEdges, onEdgesChange] = useEdgesState<Edge>([]);

  useEffect(() => {
    if (!selectedScript && scripts.length > 0) {
      setSelectedScript(scripts[0]);
    }
  }, [scripts, selectedScript]);

  useEffect(() => {
    const currentSaved = loadLayout();
    const positions = currentSaved?.positions ?? {};
    const activeEdgeType = currentSaved?.edgeType ?? edgeType;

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

    const mergedNodes = [...apiNodes, ...customNodes];

    const defaultEdges: Edge[] = pipeline
      .filter((node) => node.nextId)
      .map((node) => ({
        id: `${node.id}->${node.nextId}`,
        source: node.id,
        target: node.nextId!,
        type: activeEdgeType,
        animated: true,
        style: { stroke: '#ffffff' },
      }));

    const mergedEdges =
      currentSaved?.edges && currentSaved.edges.length > 0
        ? currentSaved.edges.map((e) => ({ ...e, type: activeEdgeType }))
        : defaultEdges;

    setRfNodes(mergedNodes);
    setRfEdges(mergedEdges);
  }, [pipeline, edgeType, setRfEdges, setRfNodes]);

  const persistCurrent = useCallback(
    (nodes: Node[], edges: Edge[], nextEdgeType: EdgeKind) => {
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
        edgeType: nextEdgeType,
      });
    },
    [pipeline],
  );

  const handleNodeDragStop = useCallback(() => {
    persistCurrent(rfNodes, rfEdges, edgeType);
  }, [rfNodes, rfEdges, edgeType, persistCurrent]);

  const handleConnect = useCallback(
    (connection: Connection) => {
      setRfEdges((eds) => {
        const nextEdges = addEdge(
          { ...connection, type: edgeType, animated: true, style: { stroke: '#ffffff' } },
          eds,
        );
        persistCurrent(rfNodes, nextEdges, edgeType);
        return nextEdges;
      });
    },
    [edgeType, rfNodes, setRfEdges, persistCurrent],
  );

  const handleEdgeTypeChange = (nextType: EdgeKind) => {
    setEdgeType(nextType);
    setRfEdges((eds) => {
      const updated = eds.map((e) => ({ ...e, type: nextType }));
      persistCurrent(rfNodes, updated, nextType);
      return updated;
    });
  };

  const handleAddNode = () => {
    if (!selectedScript) return;
    const shortName = selectedScript.split('.').pop() ?? selectedScript;
    const newNode: Node = {
      id: `custom-${crypto.randomUUID()}`,
      position: { x: 120 + rfNodes.length * 40, y: 280 },
      data: { label: shortName },
      style: NODE_STYLE,
    };
    const nextNodes = [...rfNodes, newNode];
    setRfNodes(nextNodes);
    persistCurrent(nextNodes, rfEdges, edgeType);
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
        type: edgeType,
        animated: true,
        style: { stroke: '#ffffff' },
      }));
    setRfNodes(resetNodes);
    setRfEdges(resetEdges);
  };

  return (
    <div className="min-h-0 flex-1 bg-[#1e1e1e]">
      <ReactFlow
        nodes={rfNodes}
        edges={rfEdges}
        onNodesChange={onNodesChange}
        onEdgesChange={onEdgesChange}
        onNodeDragStop={handleNodeDragStop}
        onConnect={handleConnect}
        onEdgesDelete={(deleted) => {
          const deletedIds = new Set(deleted.map((d) => d.id));
          persistCurrent(
            rfNodes,
            rfEdges.filter((e) => !deletedIds.has(e.id)),
            edgeType,
          );
        }}
        onNodesDelete={(deleted) => {
          const deletedIds = new Set(deleted.map((d) => d.id));
          persistCurrent(
            rfNodes.filter((n) => !deletedIds.has(n.id)),
            rfEdges,
            edgeType,
          );
        }}
        fitView
      >
        <Background color="#2b2b2b" gap={20} />
        <Controls />

        <Panel position="top-left" className="flex flex-wrap items-center gap-2">
          <div className="flex items-center gap-1.5 rounded border border-[#2b2b2b] bg-[#181818] p-1.5">
            <select
              value={selectedScript}
              onChange={(e) => setSelectedScript(e.target.value)}
              className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-xs text-white focus:outline-none"
            >
              {scripts.length === 0 ? (
                <option value="">No scripts</option>
              ) : (
                scripts.map((s) => (
                  <option key={s} value={s}>
                    {s.split('.').pop()}
                  </option>
                ))
              )}
            </select>

            <button
              type="button"
              onClick={handleAddNode}
              disabled={!selectedScript}
              className="inline-flex items-center gap-1 rounded bg-white px-2.5 py-1 text-xs font-medium text-black transition hover:bg-zinc-200 disabled:opacity-50"
            >
              <Plus className="h-3.5 w-3.5" />
              Add Node
            </button>
          </div>

          <div className="flex items-center gap-1.5 rounded border border-[#2b2b2b] bg-[#181818] p-1.5">
            <span className="px-1 text-xs text-zinc-400">Edge:</span>
            <select
              value={edgeType}
              onChange={(e) => handleEdgeTypeChange(e.target.value as EdgeKind)}
              className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-xs text-white focus:outline-none"
            >
              <option value="smoothstep">Smoothstep</option>
              <option value="default">Bezier</option>
              <option value="step">Step</option>
              <option value="straight">Straight</option>
            </select>

            <button
              type="button"
              onClick={handleReset}
              title="Reset layout"
              className="inline-flex items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-xs text-zinc-300 hover:border-white hover:text-white"
            >
              <RotateCcw className="h-3 w-3" />
              Reset
            </button>
          </div>
        </Panel>
      </ReactFlow>
    </div>
  );
}

import { useEffect, useMemo, useState } from 'react';
import {
  Background,
  BackgroundVariant,
  Controls,
  MarkerType,
  ReactFlow,
  ReactFlowProvider,
  useReactFlow,
  type Edge,
  type Node,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import type { PipelineNode } from '../../api/client';
import type { FrontendSettings } from '../../settings/storage';
import { PipelineEdge, type PipelineEdgeData } from '../pipeline/PipelineEdge';
import { PipelineNodeCard, type PipelineNodeCardData } from '../pipeline/PipelineNodeCard';

const nodeTypes = {
  pipelineNode: PipelineNodeCard,
};

const edgeTypes = {
  pipelineEdge: PipelineEdge,
};

interface ReadOnlyGraphPreviewProps {
  title: string;
  subtitle?: string;
  nodes: PipelineNode[];
  settings?: FrontendSettings;
  heightClass?: string;
}

function ReadOnlyGraphCanvas({
  title,
  subtitle,
  nodes,
  settings,
  heightClass = 'h-[340px]',
}: ReadOnlyGraphPreviewProps) {
  const [selectedNodeId, setSelectedNodeId] = useState<string | null>(null);
  const { fitView } = useReactFlow();
  const edgeKind = settings?.edgeType ?? 'smoothstep';
  const animated = settings?.animatedEdges ?? true;
  const defaultEdgeColor = settings?.edgeColor ?? '#64748b';

  useEffect(() => {
    setSelectedNodeId(null);
    let cancelled = false;
    const rafId = requestAnimationFrame(() => {
      if (!cancelled) void fitView({ padding: 0.14, duration: 0 });
    });
    const timerId = window.setTimeout(() => {
      if (!cancelled) void fitView({ padding: 0.14, duration: 0 });
    }, 80);
    return () => {
      cancelled = true;
      cancelAnimationFrame(rafId);
      window.clearTimeout(timerId);
    };
  }, [nodes, fitView]);

  const flowNodes: Node<PipelineNodeCardData>[] = useMemo(
    () =>
      nodes.map((node) => ({
        id: node.id,
        type: 'pipelineNode',
        position: { x: node.graphObject.x, y: node.graphObject.y },
        data: {
          node,
          orientation: 'horizontal',
          displayName: node.graphObject.visibleName ?? undefined,
          scriptFullName: node.scriptFullName,
        },
        selected: node.id === selectedNodeId,
        draggable: false,
        connectable: false,
        selectable: true,
      })),
    [nodes, selectedNodeId],
  );

  const flowEdges: Edge<PipelineEdgeData>[] = useMemo(() => {
    const nodeIds = new Set(nodes.map((n) => n.id));
    const list: Edge<PipelineEdgeData>[] = [];

    for (const node of nodes) {
      const hasMultiLinks =
        node.links.length > 1 || node.links.some((l) => Boolean(l.isCollection));

      for (const link of node.links) {
        if (!link.isCollection) {
          if (link.targetId && nodeIds.has(link.targetId)) {
            const color =
              link.key === 'OnMatch' || link.key === 'OnLocal'
                ? '#22c55e'
                : link.key === 'Fallback' || link.key === 'OnBlocked' || link.key === 'OnUnidentified'
                  ? '#f59e0b'
                  : defaultEdgeColor;
            list.push({
              id: `${node.id}:${link.key}->${link.targetId}`,
              source: node.id,
              sourceHandle: link.key,
              target: link.targetId,
              type: 'pipelineEdge',
              animated,
              markerEnd: { type: MarkerType.ArrowClosed, color },
              data: {
                edgeKind,
                edgeColor: color,
                linkLabel: hasMultiLinks ? link.label : undefined,
              },
            });
          }
          continue;
        }

        const targets = link.targetIds ?? [];
        targets.forEach((targetId, idx) => {
          if (!targetId || !nodeIds.has(targetId)) return;
          const color = '#38bdf8';
          list.push({
            id: `${node.id}:${link.key}:${idx}->${targetId}`,
            source: node.id,
            sourceHandle: `${link.key}:${idx}`,
            target: targetId,
            type: 'pipelineEdge',
            animated,
            markerEnd: { type: MarkerType.ArrowClosed, color },
            data: {
              edgeKind,
              edgeColor: color,
              linkLabel: `${link.label} #${idx + 1}`,
            },
          });
        });
      }
    }

    return list;
  }, [nodes, edgeKind, animated, defaultEdgeColor]);

  const selectedNode = useMemo(
    () => nodes.find((n) => n.id === selectedNodeId) ?? null,
    [nodes, selectedNodeId],
  );

  return (
    <div className="overflow-hidden rounded border border-[#2f2f2f] bg-[#141414]">
      <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[#262626] bg-[#1a1a1a] px-3.5 py-2">
        <div>
          <div className="text-xs font-semibold text-white">{title}</div>
          {subtitle && <div className="text-[11px] text-zinc-400">{subtitle}</div>}
        </div>
        <span className="rounded border border-[#333] bg-[#222] px-2 py-0.5 text-[10px] font-medium uppercase tracking-wide text-zinc-400">
          Read-only preview · Click a node
        </span>
      </div>

      <div className={`w-full bg-[#1e1e1e] ${heightClass}`}>
        <ReactFlow
          nodes={flowNodes}
          edges={flowEdges}
          nodeTypes={nodeTypes}
          edgeTypes={edgeTypes}
          minZoom={0.15}
          maxZoom={3}
          nodesDraggable={false}
          nodesConnectable={false}
          edgesReconnectable={false}
          elementsSelectable={true}
          panOnDrag={true}
          onNodeClick={(_, n) => setSelectedNodeId((prev) => (prev === n.id ? null : n.id))}
          onPaneClick={() => setSelectedNodeId(null)}
          onInit={(instance) => {
            requestAnimationFrame(() => void instance.fitView({ padding: 0.14, duration: 0 }));
          }}
          fitView
          fitViewOptions={{ padding: 0.14 }}
          proOptions={{ hideAttribution: true }}
        >
          <Background
            id="wiki-grid-minor"
            variant={BackgroundVariant.Lines}
            gap={20}
            color="#242424"
            lineWidth={1}
          />
          <Background
            id="wiki-grid-major"
            variant={BackgroundVariant.Lines}
            gap={100}
            color="#2f2f2f"
            lineWidth={1}
          />
          <Controls showInteractive={false} position="bottom-right" />
        </ReactFlow>
      </div>

      {selectedNode && (
        <div className="border-t border-[#262626] bg-[#181818] px-3.5 py-2.5 text-xs">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <div>
              <span className="font-semibold text-white">
                {selectedNode.graphObject.visibleName || selectedNode.scriptFullName}
              </span>
              <span className="ml-2 font-mono text-[10px] text-zinc-500">
                {selectedNode.scriptFullName}
              </span>
            </div>
            {selectedNode.graphObject.description && (
              <span className="text-[11px] text-zinc-400">
                {selectedNode.graphObject.description}
              </span>
            )}
          </div>
          {selectedNode.properties.length > 0 && (
            <div className="mt-2 grid grid-cols-1 gap-1.5 sm:grid-cols-2 lg:grid-cols-3">
              {selectedNode.properties.map((prop) => (
                <div
                  key={prop.key}
                  className="rounded border border-[#2b2b2b] bg-[#141414] px-2.5 py-1.5 text-[11px]"
                >
                  <div className="text-zinc-500">{prop.label}</div>
                  <div className="mt-0.5 truncate font-mono text-zinc-200">
                    {Array.isArray(prop.value)
                      ? prop.value.join(', ') || '[]'
                      : String(prop.value ?? '')}
                  </div>
                </div>
              ))}
            </div>
          )}
        </div>
      )}
    </div>
  );
}

export function ReadOnlyGraphPreview(props: ReadOnlyGraphPreviewProps) {
  return (
    <ReactFlowProvider>
      <ReadOnlyGraphCanvas {...props} />
    </ReactFlowProvider>
  );
}

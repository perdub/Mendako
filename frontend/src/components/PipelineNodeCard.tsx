import {
  Handle,
  Position,
  useConnection,
  type NodeProps,
} from '@xyflow/react';
import type { PipelineNode } from '../api/client';

export interface PipelineNodeCardData {
  node: PipelineNode;
  [key: string]: unknown;
}

export function PipelineNodeCard({ id, data, selected }: NodeProps) {
  const { node } = data as PipelineNodeCardData;
  const shortName = node.scriptFullName.split('.').pop() ?? node.scriptFullName;
  const visibleName = node.graphObject.visibleName?.trim();
  const title = visibleName || shortName;
  const accentColor = node.graphObject.color;

  const isTargetable = useConnection(
    (c) => c.inProgress && !node.isEnter && c.fromNode?.id !== id,
  );

  const singleLink = node.links.length === 1 ? node.links[0] : null;
  const multiLinks = node.links.length > 1 ? node.links : [];

  return (
    <div
      style={{
        borderColor: selected ? '#ffffff' : (accentColor ?? '#3c3c3c'),
      }}
      className={`group relative min-w-[180px] max-w-[260px] rounded-md border bg-[#181818] text-xs text-white shadow-lg transition ${
        selected ? 'ring-1 ring-white' : ''
      } ${isTargetable ? 'ring-1 ring-white/50' : ''}`}
    >
      {accentColor && (
        <div
          className="h-1.5 w-full rounded-t-[5px]"
          style={{ backgroundColor: accentColor }}
        />
      )}

      {/* Full-node drop target active while dragging a wire from another node */}
      {!node.isEnter && (
        <Handle
          type="target"
          id="target"
          position={Position.Left}
          style={{
            position: 'absolute',
            inset: 0,
            width: '100%',
            height: '100%',
            transform: 'none',
            borderRadius: '6px',
            border: 'none',
            background: 'transparent',
            opacity: 0,
            pointerEvents: isTargetable ? 'all' : 'none',
            zIndex: 10,
          }}
        />
      )}

      <div className="px-4 py-2.5 text-center">
        <div className="truncate font-medium text-white">{title}</div>
        {visibleName && visibleName !== shortName && (
          <div className="mt-0.5 truncate text-[10px] text-zinc-400">{shortName}</div>
        )}
      </div>

      {/* Single-link nodes: allow dragging outgoing connection from any side */}
      {singleLink && (
        <>
          <Handle
            type="source"
            id={`${singleLink.key}|top`}
            position={Position.Top}
            isConnectableEnd={false}
            className="!h-2.5 !w-2.5 !border !border-[#181818] !bg-white !opacity-0 transition-opacity group-hover:!opacity-100"
          />
          <Handle
            type="source"
            id={`${singleLink.key}|right`}
            position={Position.Right}
            isConnectableEnd={false}
            className="!h-2.5 !w-2.5 !border !border-[#181818] !bg-white !opacity-0 transition-opacity group-hover:!opacity-100"
          />
          <Handle
            type="source"
            id={`${singleLink.key}|bottom`}
            position={Position.Bottom}
            isConnectableEnd={false}
            className="!h-2.5 !w-2.5 !border !border-[#181818] !bg-white !opacity-0 transition-opacity group-hover:!opacity-100"
          />
          <Handle
            type="source"
            id={`${singleLink.key}|left`}
            position={Position.Left}
            isConnectableEnd={false}
            className="!h-2.5 !w-2.5 !border !border-[#181818] !bg-white !opacity-0 transition-opacity group-hover:!opacity-100"
          />
        </>
      )}

      {/* Multi-link nodes: expose distinct labeled output ports */}
      {multiLinks.length > 0 && (
        <div className="divide-y divide-[#252526] border-t border-[#2b2b2b]">
          {multiLinks.map((link) => (
            <div
              key={link.key}
              className="relative flex items-center justify-end px-3 py-1.5 text-[11px] text-zinc-300"
            >
              <span className="mr-1.5 truncate">{link.label}</span>
              <Handle
                type="source"
                id={link.key}
                position={Position.Right}
                isConnectableEnd={false}
                className="!h-2.5 !w-2.5 !border !border-[#181818] !bg-white"
              />
            </div>
          ))}
        </div>
      )}
    </div>
  );
}

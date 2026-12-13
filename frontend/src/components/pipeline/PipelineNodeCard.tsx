import { useEffect } from 'react';
import {
  Handle,
  Position,
  useUpdateNodeInternals,
  type NodeProps,
} from '@xyflow/react';
import type { PipelineNode } from '../../api/client';
import type { NodeOrientation } from '../../settings/storage';

export interface PipelineNodeCardData {
  node: PipelineNode;
  orientation?: NodeOrientation;
  [key: string]: unknown;
}

export function PipelineNodeCard({ id, data, selected }: NodeProps) {
  const { node, orientation = 'horizontal' } = data as PipelineNodeCardData;
  const updateNodeInternals = useUpdateNodeInternals();

  const shortName = node.scriptFullName.split('.').pop() ?? node.scriptFullName;
  const visibleName = node.graphObject.visibleName?.trim();
  const title = visibleName || shortName;
  const accentColor = node.graphObject.color;
  const isVertical = orientation === 'vertical';
  const hasMultiLinks = node.links.length > 1;

  useEffect(() => {
    updateNodeInternals(id);
  }, [id, orientation, node.links.length, updateNodeInternals]);

  return (
    <div
      style={{
        borderColor: selected ? '#ffffff' : (accentColor ?? '#3c3c3c'),
      }}
      className={`relative min-w-[170px] max-w-[260px] rounded-md border bg-[#181818] text-xs text-white shadow-lg transition ${
        selected ? 'ring-1 ring-white' : ''
      }`}
    >
      {accentColor && (
        <div
          className="h-1.5 w-full rounded-t-[5px]"
          style={{ backgroundColor: accentColor }}
        />
      )}

      {!node.isEnter && (
        <Handle
          type="target"
          position={isVertical ? Position.Top : Position.Left}
          className="!h-2.5 !w-2.5 !border !border-[#181818] !bg-white"
        />
      )}

      <div className="px-4 py-2.5 text-center">
        <div className="truncate font-medium text-white">{title}</div>
        {visibleName && visibleName !== shortName && (
          <div className="mt-0.5 truncate text-[10px] text-zinc-400">{shortName}</div>
        )}
      </div>

      {isVertical ? (
        node.links.length > 0 && (
          <div className="flex items-center justify-around border-t border-[#2b2b2b] px-2 py-1.5">
            {node.links.map((link) => (
              <div
                key={link.key}
                className="relative flex flex-col items-center px-2"
              >
                {hasMultiLinks && (
                  <span className="mb-1 text-[10px] text-zinc-400">{link.label}</span>
                )}
                <Handle
                  type="source"
                  id={link.key}
                  position={Position.Bottom}
                  isConnectableEnd={false}
                  style={{ position: 'relative', left: 'auto', bottom: 'auto', transform: 'none' }}
                  className="!h-2.5 !w-2.5 !border !border-[#181818] !bg-white"
                />
              </div>
            ))}
          </div>
        )
      ) : (
        node.links.length > 0 && (
          <div className={hasMultiLinks ? 'divide-y divide-[#252526] border-t border-[#2b2b2b]' : ''}>
            {node.links.map((link) => (
              <div
                key={link.key}
                className={
                  hasMultiLinks
                    ? 'relative flex items-center justify-end px-3 py-1.5 text-[11px] text-zinc-300'
                    : 'static'
                }
              >
                {hasMultiLinks && (
                  <span className="mr-1.5 truncate">{link.label}</span>
                )}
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
        )
      )}
    </div>
  );
}

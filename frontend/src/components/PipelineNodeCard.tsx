import { Handle, Position, type NodeProps } from '@xyflow/react';
import type { PipelineNode } from '../api/client';

export interface PipelineNodeCardData {
  node: PipelineNode;
  [key: string]: unknown;
}

function formatPropPreview(value: unknown, kind: string): string {
  if (kind === 'array') {
    const arr = Array.isArray(value) ? value : [];
    return `[${arr.length} items]`;
  }
  if (value === null || value === undefined) return 'null';
  if (typeof value === 'boolean') return value ? 'true' : 'false';
  return String(value);
}

export function PipelineNodeCard({ data, selected }: NodeProps) {
  const { node } = data as PipelineNodeCardData;
  const shortName = node.scriptFullName.split('.').pop() ?? node.scriptFullName;
  const visibleName = node.graphObject.visibleName?.trim();
  const title = visibleName || shortName;
  const accentColor = node.graphObject.color;

  return (
    <div
      style={{
        borderColor: selected ? '#ffffff' : (accentColor ?? '#3c3c3c'),
      }}
      className={`min-w-[230px] max-w-[290px] overflow-hidden rounded-md border bg-[#181818] text-xs text-white shadow-lg transition ${
        selected ? 'ring-1 ring-white' : ''
      }`}
    >
      {accentColor && (
        <div className="h-1.5 w-full" style={{ backgroundColor: accentColor }} />
      )}

      {!node.isEnter && (
        <Handle
          type="target"
          position={Position.Left}
          className="!h-2.5 !w-2.5 !border !border-[#181818] !bg-white"
        />
      )}

      <div className="border-b border-[#2b2b2b] px-3 py-2">
        <div className="truncate font-semibold text-white">{title}</div>
        {visibleName && visibleName !== shortName && (
          <div className="truncate text-[10px] text-zinc-400">{shortName}</div>
        )}
      </div>

      {node.properties.length > 0 && (
        <div className="space-y-1 border-b border-[#2b2b2b] px-3 py-2">
          {node.properties.map((prop) => (
            <div key={prop.key} className="flex items-center justify-between gap-3 text-[11px]">
              <span className="truncate text-zinc-400">{prop.label}</span>
              <span className="max-w-[130px] truncate font-mono text-zinc-200">
                {formatPropPreview(prop.value, prop.kind)}
              </span>
            </div>
          ))}
        </div>
      )}

      {node.links.length > 0 && (
        <div className="divide-y divide-[#252526]">
          {node.links.map((link) => (
            <div
              key={link.key}
              className="relative flex items-center justify-end px-3 py-1.5 text-[11px] text-zinc-300"
            >
              <span className="mr-1.5 truncate">{link.label}</span>
              <Handle
                type="source"
                id={link.key}
                position={Position.Right}
                className="!h-2.5 !w-2.5 !border !border-[#181818] !bg-white"
              />
            </div>
          ))}
        </div>
      )}
    </div>
  );
}

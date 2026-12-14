import { useLayoutEffect } from 'react';
import {
  Handle,
  Position,
  useConnection,
  useUpdateNodeInternals,
  type NodeProps,
} from '@xyflow/react';
import { AlertTriangle } from 'lucide-react';
import type { PipelineNode } from '../../api/client';
import type { NodeOrientation } from '../../settings/storage';
import { getMissingScriptInfo } from './pipelineClipboard';

export interface PipelineNodeCardData {
  node: PipelineNode;
  orientation?: NodeOrientation;
  displayName?: string;
  scriptFullName?: string;
  missingScriptFullName?: string;
  [key: string]: unknown;
}

interface ExpandedHandlePort {
  id: string;
  label: string;
  isAddPort: boolean;
}

function expandLinkPorts(links: PipelineNode['links']): ExpandedHandlePort[] {
  const ports: ExpandedHandlePort[] = [];
  for (const link of links) {
    if (!link.isCollection) {
      ports.push({ id: link.key, label: link.label, isAddPort: false });
      continue;
    }

    const targets = link.targetIds ?? [];
    for (let idx = 0; idx < targets.length; idx++) {
      ports.push({
        id: `${link.key}:${idx}`,
        label: `${link.label} #${idx + 1}`,
        isAddPort: false,
      });
    }
    ports.push({
      id: `${link.key}:${targets.length}`,
      label: `+ ${link.label}`,
      isAddPort: true,
    });
  }
  return ports;
}

export function PipelineNodeCard({ id, data, selected }: NodeProps) {
  const { node, orientation = 'horizontal', displayName } = data as PipelineNodeCardData;
  const updateNodeInternals = useUpdateNodeInternals();

  const { isMissing, missingScriptFullName } = getMissingScriptInfo(
    data as Record<string, unknown>,
    node,
  );
  const shortName = node.scriptFullName.split('.').pop() ?? node.scriptFullName;
  const missingShortName = missingScriptFullName
    ? (missingScriptFullName.split('.').pop() ?? missingScriptFullName)
    : null;
  const visibleName = node.graphObject.visibleName?.trim();
  const title = visibleName || missingShortName || displayName?.trim() || shortName;
  const accentColor = node.graphObject.color;
  const isVertical = orientation === 'vertical';
  const ports = expandLinkPorts(node.links);
  const hasMultiLinks = ports.length > 1 || node.links.some((l) => Boolean(l.isCollection));
  const visibleDescription = node.graphObject.description?.trim();
  const isConnectionCandidate = useConnection(
    (connection) =>
      connection.inProgress &&
      connection.fromNode?.id !== id &&
      !node.isEnter,
  );

  useLayoutEffect(() => {
    updateNodeInternals(id);
    const frameId = window.requestAnimationFrame(() => {
      updateNodeInternals(id);
    });
    return () => window.cancelAnimationFrame(frameId);
  }, [id, orientation, ports.length, updateNodeInternals]);

  return (
    <div
      style={{
        borderColor: selected
          ? '#ffffff'
          : (accentColor ?? (isMissing ? '#d97706' : '#3c3c3c')),
      }}
      className={`relative min-w-[170px] max-w-[260px] rounded-md border bg-[#181818] text-xs text-white shadow-lg transition ${
        selected ? 'ring-1 ring-white' : ''
      } ${
        isConnectionCandidate
          ? 'hover:border-[var(--accent)] hover:ring-2 hover:ring-[var(--accent)]/60'
          : ''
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
          key={`${orientation}-target`}
          type="target"
          position={isVertical ? Position.Top : Position.Left}
          className={`!border-2 !border-[#181818] transition-colors hover:!scale-125 ${
            isConnectionCandidate
              ? '!h-5 !w-5 !bg-[var(--accent)] !ring-2 !ring-[var(--accent)]/40'
              : '!h-4 !w-4 !bg-white hover:!border-[var(--accent)]'
          }`}
        />
      )}

      <div className="px-4 py-2.5 text-center">
        {isMissing && (
          <div
            title={missingScriptFullName ?? node.scriptFullName}
            className="mb-1 inline-flex items-center gap-1 rounded border border-amber-500/40 bg-amber-500/15 px-1.5 py-0.5 text-[10px] font-medium text-amber-300"
          >
            <AlertTriangle className="h-2.5 w-2.5 shrink-0" />
            Missing Script
          </div>
        )}
        <div className="truncate font-medium text-white">{title}</div>
        {visibleDescription && (
          <div
            title={visibleDescription}
            className="mt-0.5 line-clamp-2 text-[10px] text-zinc-400"
          >
            {visibleDescription}
          </div>
        )}
        {visibleName && visibleName !== shortName && (
          <div className="mt-0.5 truncate text-[10px] text-zinc-400">
            {missingShortName ?? shortName}
          </div>
        )}
        {!visibleName && isMissing && missingScriptFullName && (
          <div
            title={missingScriptFullName}
            className="mt-0.5 truncate font-mono text-[10px] text-amber-300/75"
          >
            {missingScriptFullName}
          </div>
        )}
      </div>

      {isVertical ? (
        ports.length > 0 && (
          <div className="flex flex-wrap items-center justify-around gap-y-1 border-t border-[#2b2b2b] px-2 py-1.5">
            {ports.map((port) => (
              <div
                key={port.id}
                className="relative flex flex-col items-center px-2"
              >
                {hasMultiLinks && (
                  <span className={`mb-1 text-[10px] ${port.isAddPort ? 'text-zinc-500' : 'text-zinc-400'}`}>
                    {port.label}
                  </span>
                )}
                <Handle
                  key={`${orientation}-${port.id}`}
                  type="source"
                  id={port.id}
                  position={Position.Bottom}
                  isConnectableEnd={false}
                  style={{ position: 'relative', left: 'auto', bottom: 'auto', transform: 'none' }}
                  className={`!h-3.5 !w-3.5 !border-2 !border-[#181818] transition-transform hover:!scale-125 hover:!border-[var(--accent)] ${port.isAddPort ? '!bg-zinc-400' : '!bg-white'}`}
                />
              </div>
            ))}
          </div>
        )
      ) : (
        ports.length > 0 && (
          <div className={hasMultiLinks ? 'divide-y divide-[#252526] border-t border-[#2b2b2b]' : ''}>
            {ports.map((port) => (
              <div
                key={port.id}
                className={
                  hasMultiLinks
                    ? `relative flex items-center justify-end px-3 py-1.5 text-[11px] ${port.isAddPort ? 'text-zinc-500' : 'text-zinc-300'}`
                    : 'static'
                }
              >
                {hasMultiLinks && (
                  <span className="mr-1.5 truncate">{port.label}</span>
                )}
                <Handle
                  key={`${orientation}-${port.id}`}
                  type="source"
                  id={port.id}
                  position={Position.Right}
                  isConnectableEnd={false}
                  className={`!h-3.5 !w-3.5 !border-2 !border-[#181818] transition-transform hover:!scale-125 hover:!border-[var(--accent)] ${port.isAddPort ? '!bg-zinc-400' : '!bg-white'}`}
                />
              </div>
            ))}
          </div>
        )
      )}
    </div>
  );
}

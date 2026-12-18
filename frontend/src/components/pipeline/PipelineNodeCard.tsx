import { useLayoutEffect } from 'react';
import {
  Handle,
  Position,
  useConnection,
  useUpdateNodeInternals,
  type NodeProps,
} from '@xyflow/react';
import { AlertTriangle } from 'lucide-react';
import type { NodeProperty, PipelineNode } from '../../api/client';
import type { NodeOrientation } from '../../settings/storage';
import { getMissingScriptInfo } from './pipelineClipboard';

export interface PipelineNodeCardData {
  node: PipelineNode;
  orientation?: NodeOrientation;
  displayName?: string;
  scriptFullName?: string;
  missingScriptFullName?: string;
  onUpdateInlineProperty?: (
    nodeId: string,
    key: string,
    value: string | boolean,
    isLive: boolean,
  ) => void;
  onInvokeNodeAction?: (nodeId: string, action: string) => void;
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

function getInlineOptionLabel(node: PipelineNode, optionValue: string): string {
  // Optional convention: if a sibling `<Option>Label` string property exists, show it cleanly
  const labelProp = node.properties.find(
    (p) =>
      p.kind === 'string' &&
      p.key.toLowerCase() === `${optionValue.toLowerCase()}label`,
  );
  if (typeof labelProp?.value === 'string' && labelProp.value.trim()) {
    return labelProp.value.trim();
  }
  return optionValue;
}

function getActivePortIdForInlineProps(
  node: PipelineNode,
  inlineProps: NodeProperty[],
): string | null {
  const linkKeys = new Set(node.links.map((l) => l.key));
  for (const prop of inlineProps) {
    if (prop.kind !== 'enum' || !prop.options?.length) continue;
    const val = String(prop.value ?? '').trim();
    if (!val) continue;
    if (linkKeys.has(val)) return val;
    if (val === 'Bypass' && linkKeys.has('Next')) return 'Next';
  }
  return null;
}

function hasRoutingInlineSelector(
  node: PipelineNode,
  inlineProps: NodeProperty[],
): boolean {
  const linkKeys = new Set(node.links.map((l) => l.key));
  return inlineProps.some(
    (p) =>
      p.kind === 'enum' &&
      Boolean(
        p.options?.some((opt) => linkKeys.has(opt) || (opt === 'Bypass' && linkKeys.has('Next'))),
      ),
  );
}

export function PipelineNodeCard({ id, data, selected }: NodeProps) {
  const {
    node,
    orientation = 'horizontal',
    displayName,
    onUpdateInlineProperty,
    onInvokeNodeAction,
  } = data as PipelineNodeCardData;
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

  const inlineProps = node.properties.filter(
    (p) => p.showOnNode && !p.readOnly && (p.kind === 'enum' || p.kind === 'boolean'),
  );
  const readOnlyStatProps = node.properties.filter((p) => p.showOnNode && p.readOnly);
  const nodeActions = node.actions ?? [];
  const hasActiveRoutingSelector = hasRoutingInlineSelector(node, inlineProps);
  const activeRoutePortId = hasActiveRoutingSelector
    ? getActivePortIdForInlineProps(node, inlineProps)
    : null;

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
  }, [id, orientation, ports.length, inlineProps.length, readOnlyStatProps.length, nodeActions.length, updateNodeInternals]);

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

        {inlineProps.length > 0 && (
          <div
            className="nodrag nopan mt-2 space-y-1.5"
            onClick={(e) => e.stopPropagation()}
          >
            {inlineProps.map((prop) => {
              if (prop.kind === 'boolean') {
                const enabled = Boolean(prop.value);
                return (
                  <button
                    key={prop.key}
                    type="button"
                    role="switch"
                    aria-checked={enabled}
                    onClick={(e) => {
                      e.stopPropagation();
                      onUpdateInlineProperty?.(id, prop.key, !enabled, Boolean(prop.live));
                    }}
                    className={`flex w-full items-center justify-between rounded border px-2 py-1 text-[10px] font-medium transition ${
                      enabled
                        ? 'border-[var(--accent)]/70 bg-[var(--accent)]/15 text-white'
                        : 'border-[#333] bg-[#121212] text-zinc-400 hover:text-zinc-200'
                    }`}
                  >
                    <span className="truncate">{prop.label}</span>
                    <span className="ml-2 font-mono">{enabled ? 'ON' : 'OFF'}</span>
                  </button>
                );
              }

              const options = prop.options ?? [];
              const current = String(prop.value ?? options[0] ?? '');
              const useButtons =
                options.length <= 4 &&
                options.every((opt) => getInlineOptionLabel(node, opt).length <= 10);
              if (useButtons) {
                return (
                  <div
                    key={prop.key}
                    className="grid gap-1 rounded border border-[#2d2d2d] bg-[#121212] p-1"
                    style={{ gridTemplateColumns: `repeat(${Math.max(1, options.length)}, minmax(0, 1fr))` }}
                  >
                    {options.map((opt) => {
                      const isCurrent = current === opt;
                      const label = getInlineOptionLabel(node, opt);
                      return (
                        <button
                          key={opt}
                          type="button"
                          title={`${prop.label}: ${label} (${opt})`}
                          onClick={(e) => {
                            e.stopPropagation();
                            onUpdateInlineProperty?.(id, prop.key, opt, Boolean(prop.live));
                          }}
                          className={`truncate rounded px-1.5 py-1 font-mono text-[10px] font-semibold transition ${
                            isCurrent
                              ? 'bg-[var(--accent)] text-[var(--accent-fg)] shadow-sm'
                              : 'bg-[#1e1e1e] text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
                          }`}
                        >
                          {label}
                        </button>
                      );
                    })}
                  </div>
                );
              }

              return (
                <select
                  key={prop.key}
                  value={current}
                  onChange={(e) => {
                    e.stopPropagation();
                    onUpdateInlineProperty?.(id, prop.key, e.target.value, Boolean(prop.live));
                  }}
                  className="w-full rounded border border-[#333] bg-[#121212] px-2 py-1 font-mono text-[10px] text-white focus:border-[var(--accent)] focus:outline-none"
                >
                  {options.map((opt) => (
                    <option key={opt} value={opt}>
                      {getInlineOptionLabel(node, opt)}
                    </option>
                  ))}
                </select>
              );
            })}
          </div>
        )}
        {readOnlyStatProps.length > 0 && (
          <div className="nodrag nopan mt-1.5 space-y-0.5 rounded border border-[#2b2b2b] bg-[#141414] px-2 py-1 font-mono text-[10px]">
            {readOnlyStatProps.map((prop) => (
              <div key={prop.key} className="flex items-center justify-between gap-2" title={prop.description ?? undefined}>
                <span className="truncate text-zinc-400">{prop.label}</span>
                <span className="shrink-0 font-semibold text-zinc-100">
                  {prop.value === null || prop.value === undefined ? '-' : String(prop.value)}
                </span>
              </div>
            ))}
          </div>
        )}
        {nodeActions.length > 0 && (
          <div className="nodrag nopan mt-1.5 flex flex-wrap gap-1">
            {nodeActions.map((act) => (
              <button
                key={act.name}
                type="button"
                title={act.description ?? undefined}
                onClick={(e) => {
                  e.stopPropagation();
                  if (act.confirm && !window.confirm(`Run "${act.label}"?`)) return;
                  onInvokeNodeAction?.(id, act.name);
                }}
                className="flex-1 rounded border border-[#3a3a3a] bg-[#202020] px-2 py-1 font-mono text-[10px] font-medium text-zinc-200 transition hover:border-[var(--accent)] hover:bg-[#2a2a2a] hover:text-white"
              >
                {act.label}
              </button>
            ))}
          </div>
        )}
      </div>

      {isVertical ? (
        ports.length > 0 && (
          <div className="flex flex-wrap items-center justify-around gap-y-1 border-t border-[#2b2b2b] px-2 py-1.5">
            {ports.map((port) => {
              const isActivePort = hasActiveRoutingSelector && port.id === activeRoutePortId;
              const isInactivePort = hasActiveRoutingSelector && !isActivePort;
              const portDisplayLabel = hasActiveRoutingSelector
                ? getInlineOptionLabel(node, port.id === 'Next' ? 'Bypass' : port.id)
                : port.label;
              return (
                <div
                  key={port.id}
                  className="relative flex flex-col items-center px-2"
                >
                  {hasMultiLinks && (
                    <span
                      className={`mb-1 flex items-center gap-1 text-[10px] ${
                        port.isAddPort
                          ? 'text-zinc-500'
                          : isActivePort
                            ? 'font-semibold text-emerald-300'
                            : isInactivePort
                              ? 'text-zinc-500'
                              : 'text-zinc-400'
                      }`}
                    >
                      {isActivePort && <span className="h-1.5 w-1.5 rounded-full bg-emerald-400" />}
                      {port.id === 'Next' && hasActiveRoutingSelector ? 'Bypass' : portDisplayLabel}
                    </span>
                  )}
                  <Handle
                    key={`${orientation}-${port.id}`}
                    type="source"
                    id={port.id}
                    position={Position.Bottom}
                    isConnectableEnd={false}
                    style={{ position: 'relative', left: 'auto', bottom: 'auto', transform: 'none' }}
                    className={`!h-3.5 !w-3.5 !border-2 !border-[#181818] transition-transform hover:!scale-125 hover:!border-[var(--accent)] ${
                      port.isAddPort
                        ? '!bg-zinc-400'
                        : isActivePort
                          ? '!bg-emerald-400'
                          : isInactivePort
                            ? '!bg-zinc-600'
                            : '!bg-white'
                    }`}
                  />
                </div>
              );
            })}
          </div>
        )
      ) : (
        ports.length > 0 && (
          <div className={hasMultiLinks ? 'divide-y divide-[#252526] border-t border-[#2b2b2b]' : ''}>
            {ports.map((port) => {
              const isActivePort = hasActiveRoutingSelector && port.id === activeRoutePortId;
              const isInactivePort = hasActiveRoutingSelector && !isActivePort;
              const portDisplayLabel = hasActiveRoutingSelector
                ? (port.id === 'Next' ? 'Bypass' : getInlineOptionLabel(node, port.id))
                : port.label;
              return (
                <div
                  key={port.id}
                  className={
                    hasMultiLinks
                      ? `relative flex items-center justify-end gap-1.5 px-3 py-1.5 text-[11px] ${
                          port.isAddPort
                            ? 'text-zinc-500'
                            : isActivePort
                              ? 'bg-emerald-950/20 font-semibold text-emerald-300'
                              : isInactivePort
                                ? 'text-zinc-500'
                                : 'text-zinc-300'
                        }`
                      : 'static'
                  }
                >
                  {hasMultiLinks && (
                    <>
                      {isActivePort && <span className="h-1.5 w-1.5 rounded-full bg-emerald-400" />}
                      <span className="mr-1.5 truncate">{portDisplayLabel}</span>
                    </>
                  )}
                  <Handle
                    key={`${orientation}-${port.id}`}
                    type="source"
                    id={port.id}
                    position={Position.Right}
                    isConnectableEnd={false}
                    className={`!h-3.5 !w-3.5 !border-2 !border-[#181818] transition-transform hover:!scale-125 hover:!border-[var(--accent)] ${
                      port.isAddPort
                        ? '!bg-zinc-400'
                        : isActivePort
                          ? '!bg-emerald-400'
                          : isInactivePort
                            ? '!bg-zinc-600'
                            : '!bg-white'
                    }`}
                  />
                </div>
              );
            })}
          </div>
        )
      )}
    </div>
  );
}

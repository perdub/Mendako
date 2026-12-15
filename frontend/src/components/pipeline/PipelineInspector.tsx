import { useEffect, useState } from 'react';
import {
  AlertTriangle,
  ChevronDown,
  ChevronRight,
  ClipboardPaste,
  Copy,
  Minus,
  Plus,
  Trash2,
  X,
} from 'lucide-react';
import type { NodeProperty, PipelineNode, ScriptDescriptor } from '../../api/client';
import type { NodeOrientation } from '../../settings/storage';
import { ColorWheelPicker } from './ColorWheelPicker';
import { getMissingScriptInfo } from './pipelineClipboard';

interface ArrayPropertyEditorProps {
  prop: NodeProperty;
  onChange: (nextValue: unknown[]) => void;
}

function ArrayPropertyEditor({ prop, onChange }: ArrayPropertyEditorProps) {
  const [expanded, setExpanded] = useState(true);
  const items = Array.isArray(prop.value) ? (prop.value as unknown[]) : [];
  const elemKind = prop.elementKind ?? 'string';

  const enumOptions = prop.options ?? [];

  const handleAdd = () => {
    const defaultItem =
      elemKind === 'number'
        ? 0
        : elemKind === 'boolean'
          ? false
          : elemKind === 'enum'
            ? (enumOptions[0] ?? '')
            : '';
    onChange([...items, defaultItem]);
    setExpanded(true);
  };

  const handleUpdate = (index: number, raw: unknown) => {
    const next = [...items];
    next[index] = raw;
    onChange(next);
  };

  const handleRemove = (index: number) => {
    onChange(items.filter((_, idx) => idx !== index));
  };

  return (
    <div className="rounded border border-[#2b2b2b] bg-[#1e1e1e]">
      <div className="flex items-center justify-between px-2.5 py-1.5">
        <button
          type="button"
          onClick={() => setExpanded((v) => !v)}
          className="flex min-w-0 flex-1 items-center gap-1.5 text-left text-xs font-medium text-zinc-200"
        >
          {expanded ? (
            <ChevronDown className="h-3.5 w-3.5 shrink-0 text-zinc-400" />
          ) : (
            <ChevronRight className="h-3.5 w-3.5 shrink-0 text-zinc-400" />
          )}
          <span className="truncate">{prop.label}</span>
          <span className="ml-auto rounded bg-[#2a2d2e] px-1.5 py-0.5 font-mono text-[10px] text-zinc-300">
            {items.length}
          </span>
        </button>

        {!prop.readOnly && (
          <button
            type="button"
            onClick={handleAdd}
            title="Add element"
            className="ml-2 rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
          >
            <Plus className="h-3.5 w-3.5" />
          </button>
        )}
      </div>

      {prop.description && (
        <div className="border-t border-[#252526] px-2.5 py-1 text-[11px] text-zinc-500">
          {prop.description}
        </div>
      )}

      {expanded && (
        <div className="space-y-1.5 border-t border-[#2b2b2b] p-2">
          {items.length === 0 ? (
            <div className="py-1 text-center text-[11px] text-zinc-500">List is Empty</div>
          ) : (
            items.map((item, index) => (
              <div key={index} className="flex items-center gap-1.5">
                <span className="w-6 shrink-0 text-right font-mono text-[10px] tabular-nums text-zinc-500">
                  #{index + 1}
                </span>

                {elemKind === 'boolean' ? (
                  <button
                    type="button"
                    role="switch"
                    aria-checked={Boolean(item)}
                    disabled={prop.readOnly}
                    onClick={() => handleUpdate(index, !Boolean(item))}
                    className={`flex flex-1 items-center justify-between rounded border px-2 py-1 text-xs transition ${
                      item
                        ? 'border-[var(--accent)]/60 bg-[var(--accent)]/15 text-white'
                        : 'border-[#3c3c3c] bg-[#181818] text-zinc-400'
                    }`}
                  >
                    <span className="font-mono">{item ? 'true' : 'false'}</span>
                    <span
                      className={`h-2 w-2 rounded-full ${
                        item ? 'bg-[var(--accent)]' : 'bg-zinc-600'
                      }`}
                    />
                  </button>
                ) : elemKind === 'enum' ? (
                  <select
                    disabled={prop.readOnly}
                    value={item === null || item === undefined ? '' : String(item)}
                    onChange={(e) => handleUpdate(index, e.target.value)}
                    className="min-w-0 flex-1 rounded border border-[#3c3c3c] bg-[#181818] px-2 py-1 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none disabled:opacity-50"
                  >
                    {enumOptions.map((opt) => (
                      <option key={opt} value={opt}>
                        {opt}
                      </option>
                    ))}
                  </select>
                ) : (
                  <input
                    type={elemKind === 'number' ? 'number' : 'text'}
                    disabled={prop.readOnly}
                    value={item === null || item === undefined ? '' : String(item)}
                    onChange={(e) => {
                      if (elemKind === 'number') {
                        const parsed = e.target.value === '' ? 0 : Number(e.target.value);
                        handleUpdate(index, Number.isNaN(parsed) ? 0 : parsed);
                      } else {
                        handleUpdate(index, e.target.value);
                      }
                    }}
                    className="min-w-0 flex-1 rounded border border-[#3c3c3c] bg-[#181818] px-2 py-1 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none disabled:opacity-50"
                  />
                )}

                {!prop.readOnly && (
                  <button
                    type="button"
                    onClick={() => handleRemove(index)}
                    title="Remove element"
                    className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
                  >
                    <Minus className="h-3.5 w-3.5" />
                  </button>
                )}
              </div>
            ))
          )}
        </div>
      )}
    </div>
  );
}

interface PipelineInspectorProps {
  node: PipelineNode;
  descriptor?: ScriptDescriptor;
  orientation: NodeOrientation;
  missingScriptFullName?: string;
  hasCopiedConfig: boolean;
  onChangeOrientation: (orientation: NodeOrientation) => void;
  onClose: () => void;
  onUpdateNode: (updated: PipelineNode) => void;
  onDeleteNode: (nodeId: string) => void;
  onCopyConfig: (node: PipelineNode, orientation: NodeOrientation) => Promise<void>;
  onPasteConfig: (node: PipelineNode) => Promise<{ ok: boolean; message: string }>;
}

export function PipelineInspector({
  node,
  descriptor,
  orientation,
  missingScriptFullName: missingScriptProp,
  hasCopiedConfig,
  onChangeOrientation,
  onClose,
  onUpdateNode,
  onDeleteNode,
  onCopyConfig,
  onPasteConfig,
}: PipelineInspectorProps) {
  const { isMissing, missingScriptFullName } = getMissingScriptInfo(
    missingScriptProp ? { missingScriptFullName: missingScriptProp } : undefined,
    node,
  );
  const shortName = node.scriptFullName.split('.').pop() ?? node.scriptFullName;
  const [colorExpanded, setColorExpanded] = useState(Boolean(node.graphObject.color));
  const [configFeedback, setConfigFeedback] = useState<{
    ok: boolean;
    text: string;
  } | null>(null);

  useEffect(() => {
    setColorExpanded(Boolean(node.graphObject.color));
    setConfigFeedback(null);
  }, [node.id]);

  useEffect(() => {
    if (!configFeedback) return;
    const timer = window.setTimeout(() => setConfigFeedback(null), 2200);
    return () => window.clearTimeout(timer);
  }, [configFeedback]);

  const handleCopyConfigClick = async () => {
    await onCopyConfig(node, orientation);
    setConfigFeedback({ ok: true, text: 'Config copied' });
  };

  const handlePasteConfigClick = async () => {
    const result = await onPasteConfig(node);
    setConfigFeedback({ ok: result.ok, text: result.message });
    if (result.ok) {
      setColorExpanded(true);
    }
  };

  const updateGraphObject = (patch: Partial<PipelineNode['graphObject']>) => {
    onUpdateNode({
      ...node,
      graphObject: {
        ...node.graphObject,
        ...patch,
      },
    });
  };

  const updatePropertyValue = (key: string, nextValue: unknown) => {
    onUpdateNode({
      ...node,
      properties: node.properties.map((p) =>
        p.key === key ? { ...p, value: nextValue } : p,
      ),
    });
  };

  return (
    <aside className="flex w-80 shrink-0 flex-col border-l border-[#2b2b2b] bg-[#181818]">
      <div className="flex items-center justify-between border-b border-[#2b2b2b] px-3.5 py-2.5">
        <div className="min-w-0 flex items-center gap-2">
          <span
            className="h-2.5 w-2.5 shrink-0 rounded-sm border border-white/15"
            style={{ backgroundColor: node.graphObject.color ?? 'var(--accent)' }}
          />
          <div className="min-w-0">
            <div className="truncate text-xs font-semibold text-white">
              {node.graphObject.visibleName?.trim() || descriptor?.displayName?.trim() || shortName}
            </div>
            <div className="truncate text-[11px] text-zinc-400">
              {descriptor?.category ? `${descriptor.category} · ` : ''}
              <span className="font-mono">{shortName}</span>
            </div>
          </div>
        </div>

        <button
          type="button"
          onClick={onClose}
          title="Close inspector"
          className="rounded p-1 text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white"
        >
          <X className="h-3.5 w-3.5" />
        </button>
      </div>

      {descriptor?.description && (
        <div className="border-b border-[#2b2b2b] bg-[#141414] px-3 py-2 text-[11px] leading-relaxed text-zinc-400">
          {descriptor.description}
        </div>
      )}

      <div className="flex items-center gap-1.5 border-b border-[#2b2b2b] bg-[#1a1a1a] px-3 py-2">
        <button
          type="button"
          onClick={() => void handleCopyConfigClick()}
          title="Copy node config (color, layout, name, properties)"
          className="inline-flex items-center gap-1 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 text-[11px] font-medium text-zinc-200 transition hover:border-white hover:text-white"
        >
          <Copy className="h-3 w-3" />
          Copy Config
        </button>
        <button
          type="button"
          onClick={() => void handlePasteConfigClick()}
          title={
            hasCopiedConfig
              ? 'Paste copied node config onto this node'
              : 'Paste node config from clipboard or saved config'
          }
          className={`inline-flex items-center gap-1 rounded border px-2 py-1 text-[11px] font-medium transition ${
            hasCopiedConfig
              ? 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-200 hover:border-[var(--accent)] hover:text-white'
              : 'border-[#2b2b2b] bg-[#181818] text-zinc-500 hover:border-[#3c3c3c] hover:text-zinc-300'
          }`}
        >
          <ClipboardPaste className="h-3 w-3" />
          Paste Config
        </button>
        {configFeedback && (
          <span
            className={`ml-auto truncate font-mono text-[10px] ${
              configFeedback.ok ? 'text-[var(--accent)]' : 'text-zinc-400'
            }`}
          >
            {configFeedback.text}
          </span>
        )}
      </div>

      <div className="flex-1 space-y-4 overflow-y-auto p-3.5">
        {isMissing && (
          <div className="rounded border border-amber-500/40 bg-amber-500/10 px-2.5 py-2 text-[11px] text-amber-200">
            <div className="flex items-center gap-1.5 font-medium text-amber-300">
              <AlertTriangle className="h-3.5 w-3.5 shrink-0" />
              Missing Script Placeholder
            </div>
            {missingScriptFullName && (
              <div className="mt-1 break-all font-mono text-[10px] text-amber-200/80">
                {missingScriptFullName}
              </div>
            )}
            <div className="mt-1 text-[10px] text-zinc-400">
              Original script was not found. Node data and connections are preserved read-only.
            </div>
          </div>
        )}

        <div className="space-y-3 rounded border border-[#262626] bg-[#141414]/60 p-2.5">
          <div>
            <label className="block text-[11px] font-medium text-zinc-300">
              Visible Name
            </label>
            <input
              type="text"
              value={node.graphObject.visibleName ?? ''}
              onChange={(e) => updateGraphObject({ visibleName: e.target.value })}
              placeholder={shortName}
              className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-white placeholder-zinc-500 transition focus:border-[var(--accent)] focus:outline-none"
            />
          </div>

          <div>
            <label className="block text-[11px] font-medium text-zinc-300">
              Description
            </label>
            <textarea
              rows={2}
              value={node.graphObject.description ?? ''}
              onChange={(e) => updateGraphObject({ description: e.target.value })}
              placeholder="Optional node description..."
              className="mt-1 w-full resize-y rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-white placeholder-zinc-500 transition focus:border-[var(--accent)] focus:outline-none"
            />
          </div>

          <div>
            <label className="block text-[11px] font-medium text-zinc-300">
              Layout
            </label>
            <div className="mt-1 grid grid-cols-2 gap-1.5">
              {(['horizontal', 'vertical'] as const).map((mode) => {
                const active = orientation === mode;
                return (
                  <button
                    key={mode}
                    type="button"
                    onClick={() => onChangeOrientation(mode)}
                    className={`rounded border px-2.5 py-1.5 text-xs font-medium capitalize transition ${
                      active
                        ? 'border-[var(--accent)] bg-[var(--accent)] text-[var(--accent-fg)]'
                        : 'border-[#3c3c3c] bg-[#1e1e1e] text-zinc-300 hover:border-zinc-500 hover:text-white'
                    }`}
                  >
                    {mode}
                  </button>
                );
              })}
            </div>
          </div>

          <div>
            <button
              type="button"
              onClick={() => setColorExpanded((v) => !v)}
              className="flex w-full items-center justify-between py-0.5 text-[11px] font-medium text-zinc-300 transition hover:text-white"
            >
              <span className="flex items-center gap-1.5">
                {colorExpanded ? (
                  <ChevronDown className="h-3.5 w-3.5 text-zinc-400" />
                ) : (
                  <ChevronRight className="h-3.5 w-3.5 text-zinc-400" />
                )}
                Node Color
              </span>
              <span
                className="h-3.5 w-3.5 rounded-sm border border-white/15"
                style={{ backgroundColor: node.graphObject.color ?? '#181818' }}
              />
            </button>

            {colorExpanded && (
              <div className="mt-2">
                <ColorWheelPicker
                  value={node.graphObject.color}
                  onChange={(hex) => updateGraphObject({ color: hex })}
                />
              </div>
            )}
          </div>
        </div>

        <div className="border-t border-[#2b2b2b] pt-3">
          <div className="mb-2 text-[11px] font-medium text-zinc-400">
            Script Properties ({node.properties.length})
          </div>

          {node.properties.length === 0 ? (
            <div className="text-xs text-zinc-500">No configurable properties.</div>
          ) : (
            <div className="space-y-3">
              {node.properties.map((prop) => {
                const effectiveReadOnly = prop.readOnly || isMissing;

                if (prop.kind === 'array') {
                  return (
                    <ArrayPropertyEditor
                      key={prop.key}
                      prop={effectiveReadOnly ? { ...prop, readOnly: true } : prop}
                      onChange={(nextArr) => updatePropertyValue(prop.key, nextArr)}
                    />
                  );
                }

                if (prop.kind === 'boolean') {
                  const boolVal = Boolean(prop.value);
                  return (
                    <div
                      key={prop.key}
                      className="flex items-center justify-between gap-3 rounded border border-[#2b2b2b] bg-[#1e1e1e] px-2.5 py-2"
                    >
                      <div className="min-w-0">
                        <div className="truncate text-xs font-medium text-zinc-200">
                          {prop.label}
                        </div>
                        {prop.description && (
                          <div className="mt-0.5 text-[11px] leading-snug text-zinc-500">
                            {prop.description}
                          </div>
                        )}
                      </div>
                      <button
                        type="button"
                        role="switch"
                        aria-checked={boolVal}
                        disabled={effectiveReadOnly}
                        onClick={() => updatePropertyValue(prop.key, !boolVal)}
                        className={`relative inline-flex h-5 w-9 shrink-0 items-center rounded-full border transition-colors disabled:opacity-50 ${
                          boolVal
                            ? 'border-[var(--accent)] bg-[var(--accent)]'
                            : 'border-[#3c3c3c] bg-[#141414]'
                        }`}
                      >
                        <span
                          className={`inline-block h-3.5 w-3.5 transform rounded-full transition-transform ${
                            boolVal
                              ? 'translate-x-4 bg-[var(--accent-fg)]'
                              : 'translate-x-0.5 bg-zinc-400'
                          }`}
                        />
                      </button>
                    </div>
                  );
                }

                if (prop.kind === 'enum') {
                  const descriptorProp = descriptor?.properties.find((p) => p.key === prop.key);
                  const baseOptions =
                    descriptorProp?.options && descriptorProp.options.length > 0
                      ? descriptorProp.options
                      : (prop.options ?? []);
                  const currentValue =
                    prop.value === null || prop.value === undefined
                      ? ''
                      : String(prop.value);
                  const selectOptions =
                    currentValue && !baseOptions.includes(currentValue)
                      ? [currentValue, ...baseOptions]
                      : baseOptions;

                  return (
                    <div key={prop.key}>
                      <label className="block text-xs font-medium text-zinc-300">
                        {prop.label}
                      </label>
                      {prop.description && (
                        <div className="mt-0.5 text-[11px] text-zinc-500">
                          {prop.description}
                        </div>
                      )}
                      {selectOptions.length === 0 ? (
                        <div className="mt-1 rounded border border-[#3c3c3c] bg-[#141414] px-2.5 py-1.5 text-[11px] text-zinc-500">
                          No options configured yet.
                        </div>
                      ) : (
                        <select
                          disabled={effectiveReadOnly}
                          value={
                            prop.key === 'ListName'
                              ? currentValue
                              : (currentValue || selectOptions[0] || '')
                          }
                          onChange={(e) => updatePropertyValue(prop.key, e.target.value)}
                          className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none disabled:opacity-50"
                        >
                          {!currentValue && prop.key === 'ListName' && (
                            <option value="">-- Select Domain List --</option>
                          )}
                          {selectOptions.map((opt) => (
                            <option key={opt} value={opt}>
                              {opt}
                            </option>
                          ))}
                        </select>
                      )}
                    </div>
                  );
                }

                return (
                  <div key={prop.key}>
                    <label className="block text-xs font-medium text-zinc-300">
                      {prop.label}
                    </label>
                    {prop.description && (
                      <div className="mt-0.5 text-[11px] text-zinc-500">
                        {prop.description}
                      </div>
                    )}
                    <input
                      type={prop.kind === 'number' ? 'number' : 'text'}
                      disabled={effectiveReadOnly}
                      value={
                        prop.value === null || prop.value === undefined
                          ? ''
                          : String(prop.value)
                      }
                      onChange={(e) => {
                        if (prop.kind === 'number') {
                          const raw = e.target.value;
                          updatePropertyValue(
                            prop.key,
                            raw === '' ? null : Number(raw),
                          );
                        } else {
                          updatePropertyValue(prop.key, e.target.value);
                        }
                      }}
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs tabular-nums text-white transition focus:border-[var(--accent)] focus:outline-none disabled:opacity-50"
                    />
                  </div>
                );
              })}
            </div>
          )}
        </div>
      </div>

      {!node.isEnter && (
        <div className="border-t border-[#2b2b2b] p-3">
          <button
            type="button"
            onClick={() => onDeleteNode(node.id)}
            className="flex w-full items-center justify-center gap-1.5 rounded border border-red-900/50 bg-red-950/20 px-3 py-1.5 text-xs font-medium text-red-300 transition hover:border-red-500/60 hover:bg-red-950/40 hover:text-red-200"
          >
            <Trash2 className="h-3.5 w-3.5" />
            Delete Node
          </button>
        </div>
      )}
    </aside>
  );
}

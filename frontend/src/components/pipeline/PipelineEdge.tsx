import {
  BaseEdge,
  EdgeLabelRenderer,
  getBezierPath,
  getSmoothStepPath,
  getStraightPath,
  type EdgeProps,
} from '@xyflow/react';
import { X } from 'lucide-react';
import type { EdgeKind } from '../../settings/storage';

export interface PipelineEdgeData {
  edgeKind?: EdgeKind;
  edgeColor?: string;
  linkLabel?: string;
  dimmed?: boolean;
  activeHighlight?: boolean;
  onDeleteEdge?: (edgeId: string) => void;
  [key: string]: unknown;
}

export function PipelineEdge({
  id,
  sourceX,
  sourceY,
  targetX,
  targetY,
  sourcePosition,
  targetPosition,
  selected,
  markerEnd,
  data,
}: EdgeProps) {
  const edgeData = data as PipelineEdgeData | undefined;
  const edgeKind = edgeData?.edgeKind ?? 'smoothstep';

  const [edgePath, labelX, labelY] =
    edgeKind === 'straight'
      ? getStraightPath({ sourceX, sourceY, targetX, targetY })
      : edgeKind === 'default'
        ? getBezierPath({
            sourceX,
            sourceY,
            sourcePosition,
            targetX,
            targetY,
            targetPosition,
          })
        : getSmoothStepPath({
            sourceX,
            sourceY,
            sourcePosition,
            targetX,
            targetY,
            targetPosition,
            borderRadius: edgeKind === 'step' ? 0 : 8,
          });

  return (
    <>
      <BaseEdge
        id={id}
        path={edgePath}
        markerEnd={markerEnd}
        interactionWidth={22}
        style={{
          stroke: selected
            ? '#ffffff'
            : edgeData?.dimmed
              ? '#52525b'
              : (edgeData?.edgeColor ?? '#a1a1aa'),
          strokeWidth: selected ? 2.5 : edgeData?.activeHighlight ? 2.3 : 1.75,
          opacity: edgeData?.dimmed && !selected ? 0.32 : 1,
          strokeDasharray: edgeData?.dimmed && !selected ? '5 4' : undefined,
        }}
      />
      {(selected || edgeData?.linkLabel) && (
        <EdgeLabelRenderer>
          <div
            style={{
              transform: `translate(-50%, -50%) translate(${labelX}px, ${labelY}px)`,
              pointerEvents: selected ? 'all' : 'none',
              opacity: edgeData?.dimmed && !selected ? 0.45 : 1,
            }}
            className="nodrag nopan absolute z-20 flex items-center gap-1"
          >
            {edgeData?.linkLabel && (
              <span className="rounded border border-[#3c3c3c] bg-[#181818] px-1.5 py-0.5 text-[10px] text-zinc-300">
                {edgeData.linkLabel}
              </span>
            )}
            {selected && (
              <button
                type="button"
                onClick={(e) => {
                  e.stopPropagation();
                  edgeData?.onDeleteEdge?.(id);
                }}
                title="Delete link"
                className="flex h-5 w-5 items-center justify-center rounded-full border border-white bg-[#181818] text-white shadow transition hover:bg-white hover:text-black"
              >
                <X className="h-3 w-3" />
              </button>
            )}
          </div>
        </EdgeLabelRenderer>
      )}
    </>
  );
}

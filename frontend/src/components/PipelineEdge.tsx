import {
  BaseEdge,
  EdgeLabelRenderer,
  getBezierPath,
  getSmoothStepPath,
  getStraightPath,
  type EdgeProps,
} from '@xyflow/react';
import { X } from 'lucide-react';
import type { EdgeKind } from '../settings/storage';

export interface PipelineEdgeData {
  edgeKind?: EdgeKind;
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
        ? getBezierPath({ sourceX, sourceY, sourcePosition, targetX, targetY, targetPosition })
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
        interactionWidth={20}
        style={{
          stroke: selected ? '#ffffff' : '#a1a1aa',
          strokeWidth: selected ? 2.5 : 1.75,
        }}
      />
      {selected && (
        <EdgeLabelRenderer>
          <div
            style={{
              transform: `translate(-50%, -50%) translate(${labelX}px, ${labelY}px)`,
              pointerEvents: 'all',
            }}
            className="nodrag nopan absolute z-20"
          >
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
          </div>
        </EdgeLabelRenderer>
      )}
    </>
  );
}

import {
  BaseEdge,
  EdgeLabelRenderer,
  Position,
  getBezierPath,
  getSmoothStepPath,
  getStraightPath,
  useInternalNode,
  type EdgeProps,
  type InternalNode,
} from '@xyflow/react';
import { X } from 'lucide-react';
import type { EdgeKind } from '../settings/storage';

export interface PipelineEdgeData {
  edgeKind?: EdgeKind;
  useFloatingSource?: boolean;
  linkLabel?: string;
  onDeleteEdge?: (edgeId: string) => void;
  [key: string]: unknown;
}

function getNodeIntersection(
  intersectionNode: InternalNode,
  targetNode: InternalNode,
): { x: number; y: number } {
  const w = (intersectionNode.measured?.width ?? 180) / 2;
  const h = (intersectionNode.measured?.height ?? 44) / 2;
  const tw = (targetNode.measured?.width ?? 180) / 2;
  const th = (targetNode.measured?.height ?? 44) / 2;

  const x2 = intersectionNode.internals.positionAbsolute.x + w;
  const y2 = intersectionNode.internals.positionAbsolute.y + h;
  const tx = targetNode.internals.positionAbsolute.x + tw;
  const ty = targetNode.internals.positionAbsolute.y + th;

  const xx1 = (tx - x2) / (2 * w) - (ty - y2) / (2 * h);
  const yy1 = (tx - x2) / (2 * w) + (ty - y2) / (2 * h);
  const a = 1 / (Math.abs(xx1) + Math.abs(yy1) || 1);
  const xx3 = a * xx1;
  const yy3 = a * yy1;

  return {
    x: w * (xx3 + yy3) + x2,
    y: h * (-xx3 + yy3) + y2,
  };
}

function getEdgePosition(node: InternalNode, point: { x: number; y: number }): Position {
  const nx = Math.round(node.internals.positionAbsolute.x);
  const ny = Math.round(node.internals.positionAbsolute.y);
  const nw = node.measured?.width ?? 180;
  const nh = node.measured?.height ?? 44;
  const px = Math.round(point.x);
  const py = Math.round(point.y);

  if (px <= nx + 1) return Position.Left;
  if (px >= nx + nw - 1) return Position.Right;
  if (py <= ny + 1) return Position.Top;
  if (py >= ny + nh - 1) return Position.Bottom;
  return Position.Top;
}

export function PipelineEdge({
  id,
  source,
  target,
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
  const sourceNode = useInternalNode(source);
  const targetNode = useInternalNode(target);
  const edgeData = data as PipelineEdgeData | undefined;
  const edgeKind = edgeData?.edgeKind ?? 'smoothstep';

  let sx = sourceX;
  let sy = sourceY;
  let sPos = sourcePosition;
  let tx = targetX;
  let ty = targetY;
  let tPos = targetPosition;

  if (sourceNode && targetNode) {
    const targetIntersection = getNodeIntersection(targetNode, sourceNode);
    tx = targetIntersection.x;
    ty = targetIntersection.y;
    tPos = getEdgePosition(targetNode, targetIntersection);

    if (edgeData?.useFloatingSource !== false) {
      const sourceIntersection = getNodeIntersection(sourceNode, targetNode);
      sx = sourceIntersection.x;
      sy = sourceIntersection.y;
      sPos = getEdgePosition(sourceNode, sourceIntersection);
    }
  }

  const [edgePath, labelX, labelY] =
    edgeKind === 'straight'
      ? getStraightPath({ sourceX: sx, sourceY: sy, targetX: tx, targetY: ty })
      : edgeKind === 'default'
        ? getBezierPath({
            sourceX: sx,
            sourceY: sy,
            sourcePosition: sPos,
            targetX: tx,
            targetY: ty,
            targetPosition: tPos,
          })
        : getSmoothStepPath({
            sourceX: sx,
            sourceY: sy,
            sourcePosition: sPos,
            targetX: tx,
            targetY: ty,
            targetPosition: tPos,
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
          stroke: selected ? '#ffffff' : '#a1a1aa',
          strokeWidth: selected ? 2.5 : 1.75,
        }}
      />
      {(selected || edgeData?.linkLabel) && (
        <EdgeLabelRenderer>
          <div
            style={{
              transform: `translate(-50%, -50%) translate(${labelX}px, ${labelY}px)`,
              pointerEvents: selected ? 'all' : 'none',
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

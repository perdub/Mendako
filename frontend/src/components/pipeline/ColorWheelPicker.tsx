import { useEffect, useRef, useState } from 'react';
import { RotateCcw } from 'lucide-react';

interface ColorWheelPickerProps {
  value: string | null | undefined;
  onChange: (hex: string | null) => void;
}

const PRESET_SWATCHES = [
  '#68B67B',
  '#2DD4BF',
  '#38BDF8',
  '#818CF8',
  '#A78BFA',
  '#F59E0B',
  '#F43F5E',
  '#94A3B8',
] as const;

function clampByte(n: number): number {
  return Math.max(0, Math.min(255, Math.round(n)));
}

function rgbToHex(r: number, g: number, b: number): string {
  const toHex = (v: number) => clampByte(v).toString(16).padStart(2, '0').toUpperCase();
  return `#${toHex(r)}${toHex(g)}${toHex(b)}`;
}

function hexToRgb(hex: string | null | undefined): [number, number, number] | null {
  if (!hex) return null;
  const clean = hex.trim().replace(/^#/, '');
  if (!/^[0-9a-fA-F]{6}$/.test(clean)) return null;
  return [
    parseInt(clean.slice(0, 2), 16),
    parseInt(clean.slice(2, 4), 16),
    parseInt(clean.slice(4, 6), 16),
  ];
}

function hsvToRgb(h: number, s: number, v: number): [number, number, number] {
  const c = v * s;
  const x = c * (1 - Math.abs(((h / 60) % 2) - 1));
  const m = v - c;
  let r1 = 0;
  let g1 = 0;
  let b1 = 0;

  if (h < 60) {
    [r1, g1, b1] = [c, x, 0];
  } else if (h < 120) {
    [r1, g1, b1] = [x, c, 0];
  } else if (h < 180) {
    [r1, g1, b1] = [0, c, x];
  } else if (h < 240) {
    [r1, g1, b1] = [0, x, c];
  } else if (h < 300) {
    [r1, g1, b1] = [x, 0, c];
  } else {
    [r1, g1, b1] = [c, 0, x];
  }

  return [
    Math.round((r1 + m) * 255),
    Math.round((g1 + m) * 255),
    Math.round((b1 + m) * 255),
  ];
}

function rgbToHsv(r: number, g: number, b: number): [number, number, number] {
  const rf = r / 255;
  const gf = g / 255;
  const bf = b / 255;
  const max = Math.max(rf, gf, bf);
  const min = Math.min(rf, gf, bf);
  const d = max - min;

  let h = 0;
  if (d !== 0) {
    if (max === rf) {
      h = ((gf - bf) / d + (gf < bf ? 6 : 0)) * 60;
    } else if (max === gf) {
      h = ((bf - rf) / d + 2) * 60;
    } else {
      h = ((rf - gf) / d + 4) * 60;
    }
  }

  const s = max === 0 ? 0 : d / max;
  return [h, s, max];
}

const WHEEL_SIZE = 128;
const RADIUS = WHEEL_SIZE / 2;

export function ColorWheelPicker({ value, onChange }: ColorWheelPickerProps) {
  const canvasRef = useRef<HTMLCanvasElement>(null);
  const initialRgb = hexToRgb(value) ?? [104, 182, 123];
  const [hsv, setHsv] = useState<[number, number, number]>(() =>
    rgbToHsv(initialRgb[0], initialRgb[1], initialRgb[2]),
  );
  const [hexDraft, setHexDraft] = useState<string>(value ?? '');

  useEffect(() => {
    setHexDraft(value ?? '');
    const parsed = hexToRgb(value);
    if (parsed) {
      setHsv(rgbToHsv(parsed[0], parsed[1], parsed[2]));
    }
  }, [value]);

  const [hue, sat, val] = hsv;
  const [r, g, b] = hsvToRgb(hue, sat, val);
  const fullSatHex = rgbToHex(...hsvToRgb(hue, sat, 1));

  useEffect(() => {
    const canvas = canvasRef.current;
    if (!canvas) return;
    const ctx = canvas.getContext('2d');
    if (!ctx) return;

    const imageData = ctx.createImageData(WHEEL_SIZE, WHEEL_SIZE);
    const data = imageData.data;

    for (let y = 0; y < WHEEL_SIZE; y++) {
      for (let x = 0; x < WHEEL_SIZE; x++) {
        const dx = x - RADIUS;
        const dy = y - RADIUS;
        const dist = Math.hypot(dx, dy);
        const offset = (y * WHEEL_SIZE + x) * 4;

        if (dist <= RADIUS) {
          const angle = ((Math.atan2(dy, dx) * 180) / Math.PI + 360) % 360;
          const s = Math.min(1, dist / RADIUS);
          const [pr, pg, pb] = hsvToRgb(angle, s, val);
          data[offset] = pr;
          data[offset + 1] = pg;
          data[offset + 2] = pb;
          data[offset + 3] = dist > RADIUS - 1 ? Math.round((RADIUS - dist) * 255) : 255;
        } else {
          data[offset + 3] = 0;
        }
      }
    }

    ctx.putImageData(imageData, 0, 0);
  }, [val]);

  const commitHsv = (nextH: number, nextS: number, nextV: number) => {
    setHsv([nextH, nextS, nextV]);
    const [nr, ng, nb] = hsvToRgb(nextH, nextS, nextV);
    const nextHex = rgbToHex(nr, ng, nb);
    setHexDraft(nextHex);
    onChange(nextHex);
  };

  const pickFromPointer = (e: React.PointerEvent<HTMLCanvasElement>) => {
    const canvas = canvasRef.current;
    if (!canvas) return;
    const rect = canvas.getBoundingClientRect();
    const dx = e.clientX - rect.left - RADIUS;
    const dy = e.clientY - rect.top - RADIUS;
    const dist = Math.min(RADIUS, Math.hypot(dx, dy));
    const angle = ((Math.atan2(dy, dx) * 180) / Math.PI + 360) % 360;
    const nextSat = dist / RADIUS;
    commitHsv(angle, nextSat, val > 0.05 ? val : 1);
  };

  const cursorAngleRad = (hue * Math.PI) / 180;
  const cursorX = RADIUS + Math.cos(cursorAngleRad) * sat * (RADIUS - 2);
  const cursorY = RADIUS + Math.sin(cursorAngleRad) * sat * (RADIUS - 2);

  const handleRgbChange = (channel: 0 | 1 | 2, raw: string) => {
    const parsed = Number.parseInt(raw || '0', 10);
    if (Number.isNaN(parsed)) return;
    const next: [number, number, number] = [r, g, b];
    next[channel] = clampByte(parsed);
    const nextHsv = rgbToHsv(next[0], next[1], next[2]);
    setHsv(nextHsv);
    const nextHex = rgbToHex(next[0], next[1], next[2]);
    setHexDraft(nextHex);
    onChange(nextHex);
  };

  const handleHexInput = (raw: string) => {
    setHexDraft(raw);
    const parsed = hexToRgb(raw);
    if (parsed) {
      setHsv(rgbToHsv(parsed[0], parsed[1], parsed[2]));
      onChange(rgbToHex(parsed[0], parsed[1], parsed[2]));
    }
  };

  return (
    <div className="space-y-3 rounded border border-[#2b2b2b] bg-[#161616] p-2.5">
      {/* Header + Quick Swatches */}
      <div className="flex items-center justify-between gap-2">
        <div className="flex items-center gap-2">
          <span
            className="h-4 w-4 rounded-sm border border-white/15"
            style={{ backgroundColor: value ?? '#181818' }}
          />
          <span className="font-mono text-[11px] tabular-nums text-zinc-300">
            {value ?? 'Default'}
          </span>
        </div>

        {value && (
          <button
            type="button"
            onClick={() => onChange(null)}
            title="Reset node color"
            className="inline-flex items-center gap-1 rounded px-1.5 py-0.5 text-[11px] text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white"
          >
            <RotateCcw className="h-3 w-3" />
            Reset
          </button>
        )}
      </div>

      <div className="flex items-center justify-between gap-1">
        {PRESET_SWATCHES.map((swatch) => {
          const active = value?.toUpperCase() === swatch;
          return (
            <button
              key={swatch}
              type="button"
              onClick={() => onChange(swatch)}
              title={swatch}
              className={`h-5 w-5 rounded border transition ${
                active
                  ? 'scale-110 border-white ring-1 ring-white/40'
                  : 'border-white/15 hover:scale-105 hover:border-white/50'
              }`}
              style={{ backgroundColor: swatch }}
            />
          );
        })}
      </div>

      {/* Color wheel + Brightness */}
      <div className="flex items-center gap-3">
        <div className="relative shrink-0" style={{ width: WHEEL_SIZE, height: WHEEL_SIZE }}>
          <canvas
            ref={canvasRef}
            width={WHEEL_SIZE}
            height={WHEEL_SIZE}
            onPointerDown={(e) => {
              e.currentTarget.setPointerCapture(e.pointerId);
              pickFromPointer(e);
            }}
            onPointerMove={(e) => {
              if (e.buttons === 1) {
                pickFromPointer(e);
              }
            }}
            className="cursor-crosshair rounded-full ring-1 ring-white/10"
          />
          {value && (
            <div
              className="pointer-events-none absolute h-3 w-3 -translate-x-1/2 -translate-y-1/2 rounded-full border-2 border-white shadow"
              style={{ left: cursorX, top: cursorY, backgroundColor: value }}
            />
          )}
        </div>

        <div className="min-w-0 flex-1 space-y-2">
          <div>
            <div className="mb-1 flex justify-between text-[10px] text-zinc-400">
              <span>Brightness</span>
              <span className="font-mono tabular-nums">{Math.round(val * 100)}%</span>
            </div>
            <input
              type="range"
              min={0}
              max={100}
              value={Math.round(val * 100)}
              onChange={(e) => commitHsv(hue, sat, Number(e.target.value) / 100)}
              style={{
                background: `linear-gradient(to right, #000000, ${fullSatHex})`,
              }}
              className="h-2 w-full cursor-pointer appearance-none rounded border border-[#3c3c3c]"
            />
          </div>

          <div>
            <span className="block text-[10px] text-zinc-400">Hex</span>
            <input
              type="text"
              value={hexDraft}
              onChange={(e) => handleHexInput(e.target.value)}
              placeholder="#68B67B"
              className="mt-0.5 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white placeholder-zinc-500 transition focus:border-[var(--accent)] focus:outline-none"
            />
          </div>
        </div>
      </div>

      {/* RGB channels */}
      <div className="grid grid-cols-3 gap-1.5">
        {(['R', 'G', 'B'] as const).map((label, idx) => (
          <label key={label} className="block">
            <span className="block text-[10px] text-zinc-400">{label}</span>
            <input
              type="number"
              min={0}
              max={255}
              value={idx === 0 ? r : idx === 1 ? g : b}
              onChange={(e) => handleRgbChange(idx as 0 | 1 | 2, e.target.value)}
              className="mt-0.5 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 font-mono text-xs tabular-nums text-white transition focus:border-[var(--accent)] focus:outline-none"
            />
          </label>
        ))}
      </div>
    </div>
  );
}

export type EdgeKind = 'smoothstep' | 'default' | 'step' | 'straight';

export type AccentThemeId = 'green' | 'white' | 'blue' | 'amber' | 'violet' | 'rose';

export interface AccentThemeMeta {
  label: string;
  color: string;
  hover: string;
  foreground: string;
}

export const ACCENT_THEMES: Record<AccentThemeId, AccentThemeMeta> = {
  green: { label: 'Emerald Green', color: '#68b67b', hover: '#7bc48d', foreground: '#0f1711' },
  white: { label: 'Monochrome', color: '#ffffff', hover: '#e4e4e7', foreground: '#09090b' },
  blue: { label: 'Ocean Blue', color: '#3b82f6', hover: '#60a5fa', foreground: '#ffffff' },
  amber: { label: 'Warm Amber', color: '#f59e0b', hover: '#fbbf24', foreground: '#0f0c05' },
  violet: { label: 'Violet', color: '#a855f7', hover: '#c084fc', foreground: '#ffffff' },
  rose: { label: 'Crimson Rose', color: '#f43f5e', hover: '#fb7185', foreground: '#ffffff' },
};

export interface FrontendSettings {
  edgeType: EdgeKind;
  animatedEdges: boolean;
  edgeColor: string;
  accentTheme: AccentThemeId;
}

export interface PipelineViewport {
  x: number;
  y: number;
  zoom: number;
}

export type NodeOrientation = 'horizontal' | 'vertical';

const SETTINGS_KEY = 'mendako.settings.v1';
const VIEWPORT_KEY = 'mendako.pipeline.viewport.v1';
const NODE_ORIENTATIONS_KEY = 'mendako.pipeline.nodeOrientations.v1';

export const DEFAULT_SETTINGS: FrontendSettings = {
  edgeType: 'smoothstep',
  animatedEdges: true,
  edgeColor: '#a1a1aa',
  accentTheme: 'green',
};

export function loadSettings(): FrontendSettings {
  try {
    const raw = localStorage.getItem(SETTINGS_KEY);
    if (!raw) return DEFAULT_SETTINGS;
    const parsed = JSON.parse(raw) as Partial<FrontendSettings>;
    const accentTheme =
      parsed.accentTheme && parsed.accentTheme in ACCENT_THEMES
        ? parsed.accentTheme
        : DEFAULT_SETTINGS.accentTheme;
    const edgeColor =
      typeof parsed.edgeColor === 'string' && /^#[0-9a-fA-F]{6}$/.test(parsed.edgeColor)
        ? parsed.edgeColor
        : DEFAULT_SETTINGS.edgeColor;
    return {
      ...DEFAULT_SETTINGS,
      ...parsed,
      edgeColor,
      accentTheme,
    };
  } catch {
    return DEFAULT_SETTINGS;
  }
}

export function saveSettings(settings: FrontendSettings): void {
  try {
    localStorage.setItem(SETTINGS_KEY, JSON.stringify(settings));
  } catch {
    // Ignore storage quota errors
  }
}

export function applyAccentTheme(themeId: AccentThemeId): void {
  const theme = ACCENT_THEMES[themeId] ?? ACCENT_THEMES.green;
  const root = document.documentElement.style;
  root.setProperty('--accent', theme.color);
  root.setProperty('--accent-hover', theme.hover);
  root.setProperty('--accent-fg', theme.foreground);
}

export function loadPipelineViewport(): PipelineViewport | null {
  try {
    const raw = localStorage.getItem(VIEWPORT_KEY);
    if (!raw) return null;
    const parsed = JSON.parse(raw) as Partial<PipelineViewport>;
    if (
      typeof parsed.x === 'number' &&
      Number.isFinite(parsed.x) &&
      typeof parsed.y === 'number' &&
      Number.isFinite(parsed.y) &&
      typeof parsed.zoom === 'number' &&
      Number.isFinite(parsed.zoom)
    ) {
      return { x: parsed.x, y: parsed.y, zoom: parsed.zoom };
    }
    return null;
  } catch {
    return null;
  }
}

export function savePipelineViewport(viewport: PipelineViewport): void {
  try {
    localStorage.setItem(VIEWPORT_KEY, JSON.stringify(viewport));
  } catch {
    // Ignore storage quota errors
  }
}

export function loadNodeOrientations(): Record<string, NodeOrientation> {
  try {
    const raw = localStorage.getItem(NODE_ORIENTATIONS_KEY);
    if (!raw) return {};
    return JSON.parse(raw) as Record<string, NodeOrientation>;
  } catch {
    return {};
  }
}

export function saveNodeOrientation(nodeId: string, orientation: NodeOrientation): void {
  try {
    const current = loadNodeOrientations();
    current[nodeId] = orientation;
    localStorage.setItem(NODE_ORIENTATIONS_KEY, JSON.stringify(current));
  } catch {
    // Ignore storage quota errors
  }
}

const PIPELINE_DRAFT_KEY_PREFIX = 'mendako.pipeline.draft.v1.';

export function loadPipelineDraft<T>(graphName: string): {
  baseHash: string;
  savedAt: string;
  graph: T;
} | null {
  try {
    const raw = localStorage.getItem(`${PIPELINE_DRAFT_KEY_PREFIX}${graphName}`);
    if (!raw) return null;
    const parsed = JSON.parse(raw) as { baseHash?: string; savedAt?: string; graph?: T };
    if (!parsed || typeof parsed.graph !== 'object' || parsed.graph === null) {
      return null;
    }
    return {
      baseHash: parsed.baseHash ?? '',
      savedAt: parsed.savedAt ?? '',
      graph: parsed.graph,
    };
  } catch {
    return null;
  }
}

export function savePipelineDraft<T>(graphName: string, baseHash: string, graph: T): void {
  try {
    localStorage.setItem(
      `${PIPELINE_DRAFT_KEY_PREFIX}${graphName}`,
      JSON.stringify({
        baseHash,
        savedAt: new Date().toISOString(),
        graph,
      }),
    );
  } catch {
    // Ignore storage quota errors
  }
}

export function clearPipelineDraft(graphName: string): void {
  try {
    localStorage.removeItem(`${PIPELINE_DRAFT_KEY_PREFIX}${graphName}`);
  } catch {
    // Ignore storage errors
  }
}

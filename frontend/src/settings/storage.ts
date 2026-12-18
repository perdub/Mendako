export type EdgeKind = 'smoothstep' | 'default' | 'step' | 'straight';

export type AccentThemeId =
  | 'green'
  | 'white'
  | 'blue'
  | 'amber'
  | 'violet'
  | 'rose'
  | 'custom';

export interface AccentThemeMeta {
  label: string;
  color: string;
  hover: string;
  foreground: string;
}

export const ACCENT_THEMES: Record<Exclude<AccentThemeId, 'custom'>, AccentThemeMeta> = {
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
  customAccentColor: string;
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
  customAccentColor: '#3b82f6',
};

function computeCustomThemeMeta(hexColor: string): AccentThemeMeta {
  const validHex = /^#[0-9a-fA-F]{6}$/.test(hexColor) ? hexColor : '#3b82f6';
  const r = Number.parseInt(validHex.slice(1, 3), 16);
  const g = Number.parseInt(validHex.slice(3, 5), 16);
  const b = Number.parseInt(validHex.slice(5, 7), 16);
  const luminance = (0.299 * r + 0.587 * g + 0.114 * b) / 255;

  const mix = (channel: number, target: number, ratio: number) =>
    Math.round(channel + (target - channel) * ratio)
      .toString(16)
      .padStart(2, '0');
  const hoverTarget = luminance > 0.7 ? 0 : 255;
  const hover = `#${mix(r, hoverTarget, 0.16)}${mix(g, hoverTarget, 0.16)}${mix(b, hoverTarget, 0.16)}`;

  return {
    label: 'Custom',
    color: validHex,
    hover,
    foreground: luminance > 0.56 ? '#09090b' : '#ffffff',
  };
}

export function loadSettings(): FrontendSettings {
  try {
    const raw = localStorage.getItem(SETTINGS_KEY);
    if (!raw) return DEFAULT_SETTINGS;
    const parsed = JSON.parse(raw) as Partial<FrontendSettings>;
    const accentTheme =
      parsed.accentTheme &&
      (parsed.accentTheme === 'custom' || parsed.accentTheme in ACCENT_THEMES)
        ? parsed.accentTheme
        : DEFAULT_SETTINGS.accentTheme;
    const customAccentColor =
      typeof parsed.customAccentColor === 'string' &&
      /^#[0-9a-fA-F]{6}$/.test(parsed.customAccentColor)
        ? parsed.customAccentColor
        : DEFAULT_SETTINGS.customAccentColor;
    const edgeColor =
      typeof parsed.edgeColor === 'string' && /^#[0-9a-fA-F]{6}$/.test(parsed.edgeColor)
        ? parsed.edgeColor
        : DEFAULT_SETTINGS.edgeColor;
    return {
      ...DEFAULT_SETTINGS,
      ...parsed,
      edgeColor,
      accentTheme,
      customAccentColor,
    };
  } catch {
    return DEFAULT_SETTINGS;
  }
}

export interface FrontSettingsBundle {
  visual: FrontendSettings;
  viewport: PipelineViewport | null;
  nodeOrientations: Record<string, NodeOrientation>;
  logsPrefs: LogsPreferences;
}

export const FRONT_SETTINGS_SERVER_KEY = 'front_settings';

let syncCallback: ((bundle: FrontSettingsBundle) => void) | null = null;
let syncTimer: number | null = null;

export function configureFrontSettingsSync(cb: ((bundle: FrontSettingsBundle) => void) | null): void {
  syncCallback = cb;
}

export function buildFrontSettingsBundle(): FrontSettingsBundle {
  return {
    visual: loadSettings(),
    viewport: loadPipelineViewport(),
    nodeOrientations: loadNodeOrientations(),
    logsPrefs: loadLogsPreferences(),
  };
}

function scheduleFrontSettingsSync(): void {
  if (!syncCallback) return;
  if (syncTimer !== null) {
    window.clearTimeout(syncTimer);
  }
  syncTimer = window.setTimeout(() => {
    syncTimer = null;
    syncCallback?.(buildFrontSettingsBundle());
  }, 450);
}

export function saveSettings(settings: FrontendSettings, options?: { sync?: boolean }): void {
  try {
    localStorage.setItem(SETTINGS_KEY, JSON.stringify(settings));
  } catch {
    // Ignore storage quota errors
  }
  if (options?.sync !== false) {
    scheduleFrontSettingsSync();
  }
}

export function applyAccentTheme(themeId: AccentThemeId, customColor?: string): void {
  const theme =
    themeId === 'custom'
      ? computeCustomThemeMeta(customColor ?? DEFAULT_SETTINGS.customAccentColor)
      : (ACCENT_THEMES[themeId] ?? ACCENT_THEMES.green);
  const root = document.documentElement.style;
  root.setProperty('--accent', theme.color, 'important');
  root.setProperty('--accent-hover', theme.hover, 'important');
  root.setProperty('--accent-fg', theme.foreground, 'important');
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

export function savePipelineViewport(viewport: PipelineViewport, options?: { sync?: boolean }): void {
  try {
    localStorage.setItem(VIEWPORT_KEY, JSON.stringify(viewport));
  } catch {
    // Ignore storage quota errors
  }
  if (options?.sync !== false) {
    scheduleFrontSettingsSync();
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

export function saveNodeOrientation(
  nodeId: string,
  orientation: NodeOrientation,
  options?: { sync?: boolean },
): void {
  try {
    const current = loadNodeOrientations();
    current[nodeId] = orientation;
    localStorage.setItem(NODE_ORIENTATIONS_KEY, JSON.stringify(current));
  } catch {
    // Ignore storage quota errors
  }
  if (options?.sync !== false) {
    scheduleFrontSettingsSync();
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

export interface LogsPreferences {
  minLevel: string;
  search: string;
  live: boolean;
  autoScroll: boolean;
}

const LOGS_PREFS_KEY = 'mendako.logs.prefs.v1';

export const DEFAULT_LOGS_PREFS: LogsPreferences = {
  minLevel: 'Information',
  search: '',
  live: true,
  autoScroll: true,
};

export function loadLogsPreferences(): LogsPreferences {
  try {
    const raw = localStorage.getItem(LOGS_PREFS_KEY);
    if (!raw) return DEFAULT_LOGS_PREFS;
    const parsed = JSON.parse(raw) as Partial<LogsPreferences>;
    return {
      minLevel: typeof parsed.minLevel === 'string' && parsed.minLevel ? parsed.minLevel : 'Information',
      search: typeof parsed.search === 'string' ? parsed.search : '',
      live: typeof parsed.live === 'boolean' ? parsed.live : true,
      autoScroll: typeof parsed.autoScroll === 'boolean' ? parsed.autoScroll : true,
    };
  } catch {
    return DEFAULT_LOGS_PREFS;
  }
}

export function saveLogsPreferences(prefs: LogsPreferences, options?: { sync?: boolean }): void {
  try {
    localStorage.setItem(LOGS_PREFS_KEY, JSON.stringify(prefs));
  } catch {
    // Ignore storage quota errors
  }
  if (options?.sync !== false) {
    scheduleFrontSettingsSync();
  }
}

export function applyServerFrontSettings(rawJson: string): FrontendSettings | null {
  try {
    const parsed = JSON.parse(rawJson) as Partial<FrontSettingsBundle>;
    if (!parsed || typeof parsed !== 'object') return null;

    if (parsed.visual && typeof parsed.visual === 'object') {
      const v = parsed.visual as Partial<FrontendSettings>;
      const current = loadSettings();
      const accentTheme =
        v.accentTheme && (v.accentTheme === 'custom' || v.accentTheme in ACCENT_THEMES)
          ? v.accentTheme
          : current.accentTheme;
      const customAccentColor =
        typeof v.customAccentColor === 'string' && /^#[0-9a-fA-F]{6}$/.test(v.customAccentColor)
          ? v.customAccentColor
          : current.customAccentColor;
      const edgeColor =
        typeof v.edgeColor === 'string' && /^#[0-9a-fA-F]{6}$/.test(v.edgeColor)
          ? v.edgeColor
          : current.edgeColor;
      const merged: FrontendSettings = {
        ...current,
        ...v,
        accentTheme,
        customAccentColor,
        edgeColor,
      };
      saveSettings(merged, { sync: false });
    }

    if (
      parsed.viewport &&
      typeof parsed.viewport.x === 'number' &&
      Number.isFinite(parsed.viewport.x) &&
      typeof parsed.viewport.y === 'number' &&
      Number.isFinite(parsed.viewport.y) &&
      typeof parsed.viewport.zoom === 'number' &&
      Number.isFinite(parsed.viewport.zoom)
    ) {
      savePipelineViewport(parsed.viewport, { sync: false });
    }

    if (parsed.nodeOrientations && typeof parsed.nodeOrientations === 'object') {
      try {
        localStorage.setItem(NODE_ORIENTATIONS_KEY, JSON.stringify(parsed.nodeOrientations));
      } catch {
        // Ignore storage quota errors
      }
    }

    if (parsed.logsPrefs && typeof parsed.logsPrefs === 'object') {
      const lp = parsed.logsPrefs as Partial<LogsPreferences>;
      saveLogsPreferences(
        {
          minLevel: typeof lp.minLevel === 'string' && lp.minLevel ? lp.minLevel : DEFAULT_LOGS_PREFS.minLevel,
          search: typeof lp.search === 'string' ? lp.search : DEFAULT_LOGS_PREFS.search,
          live: typeof lp.live === 'boolean' ? lp.live : DEFAULT_LOGS_PREFS.live,
          autoScroll: typeof lp.autoScroll === 'boolean' ? lp.autoScroll : DEFAULT_LOGS_PREFS.autoScroll,
        },
        { sync: false },
      );
    }

    return loadSettings();
  } catch {
    return null;
  }
}

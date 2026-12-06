export type EdgeKind = 'smoothstep' | 'default' | 'step' | 'straight';

export interface FrontendSettings {
  edgeType: EdgeKind;
  animatedEdges: boolean;
}

const SETTINGS_KEY = 'mendako.settings.v1';

export const DEFAULT_SETTINGS: FrontendSettings = {
  edgeType: 'smoothstep',
  animatedEdges: true,
};

export function loadSettings(): FrontendSettings {
  try {
    const raw = localStorage.getItem(SETTINGS_KEY);
    if (!raw) return DEFAULT_SETTINGS;
    return { ...DEFAULT_SETTINGS, ...(JSON.parse(raw) as Partial<FrontendSettings>) };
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

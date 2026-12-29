import { Suspense, lazy, useCallback, useEffect, useState } from 'react';
import { Navigate, Route, Routes, useLocation, useNavigate } from 'react-router-dom';
import { Menu, RefreshCw } from 'lucide-react';
import {
  api,
  type AuthStatus,
  type DbTable,
  type PipelineGraphDetails,
  type ScriptDescriptor,
  type ServerSetting,
  type ServiceStatus,
} from './api/client';
import { Sidebar } from './components/Sidebar';
import { AuthPage } from './pages/AuthPage';
import { CertificatesPage } from './pages/CertificatesPage';
import { DatabasePage } from './pages/DatabasePage';
import { DnsQueryLogsPage } from './pages/DnsQueryLogsPage';
import { LogsPage } from './pages/LogsPage';
import { SingupPage } from './pages/SingupPage';

const DnsPipelinePage = lazy(() =>
  import('./pages/DnsPipelinePage').then((m) => ({ default: m.DnsPipelinePage })),
);
import { MainPage } from './pages/MainPage';
import { DnsZonesPage } from './pages/DnsZonesPage';
import { DomainListsPage } from './pages/DomainListsPage';
import { IpListsPage } from './pages/IpListsPage';
import { ScheduledJobsPage } from './pages/ScheduledJobsPage';
import { ClientsPage } from './pages/ClientsPage';
import { SniConnectionsPage } from './pages/SniConnectionsPage';
import { SniProxyPage } from './pages/SniProxyPage';
import { TunnelsPage } from './pages/TunnelsPage';
import { ProxyScriptsPage } from './pages/ProxyScriptsPage';
import { ScriptsPage } from './pages/ScriptsPage';
import { UnifiedScriptsPage } from './pages/UnifiedScriptsPage';
import { SettingsPage } from './pages/SettingsPage';
import { WikiPage } from './pages/WikiPage';
import {
  ACCENT_THEMES,
  FRONT_SETTINGS_SERVER_KEY,
  applyAccentTheme,
  applyServerFrontSettings,
  configureFrontSettingsSync,
  loadSettings,
  saveSettings,
  type AccentThemeId,
  type FrontendSettings,
} from './settings/storage';

const ROUTE_TITLES: Record<string, string> = {
  '/main': 'Main',
  '/dnspipeline': 'DNS Pipeline',
  '/dnszones': 'DNS Zones',
  '/domainlists': 'Domain Lists',
  '/iplists': 'IP Lists',
  '/jobs': 'Scheduled Jobs',
  '/clients': 'Clients',
  '/querylog': 'DNS Query Log',
  '/sniproxy': 'SNI Proxy',
  '/sniconnections': 'SNI Connections',
  '/tunnels': 'Tunnels',
  '/proxy-rules': 'Proxy Rules',
  '/js-assets': 'JS Assets',
  '/roto-scripts': 'Roto Scripts',
  '/live-connections': 'Live Connections',
  '/proxy-scripts': 'Proxy Scripts',
  '/script-studio': 'Script Studio',
  '/scripts': 'Scripts',
  '/certificates': 'Certificates',
  '/logs': 'Logs',
  '/settings': 'Settings',
  '/wiki': 'Wiki & Guides',
  '/singup': 'Sign In',
  '/init': 'Setup Wizard',
  '/database': 'Database',
};

export default function App() {
  const location = useLocation();
  const navigate = useNavigate();
  const [sidebarOpen, setSidebarOpen] = useState(true);
  const [mobileMenuOpen, setMobileMenuOpen] = useState(false);

  const [settings, setSettings] = useState<FrontendSettings>(() => loadSettings());
  const [authChecked, setAuthChecked] = useState(false);
  const [authLoadError, setAuthLoadError] = useState<string | null>(null);
  const [wizardActive, setWizardActive] = useState(false);
  const [authStatus, setAuthStatus] = useState<AuthStatus>({
    configured: false,
    authenticated: false,
  });
  const [isDebug, setIsDebug] = useState(false);
  const [status, setStatus] = useState<ServiceStatus | null>(null);
  const [statusClockOffsetMs, setStatusClockOffsetMs] = useState(0);
  const [pipelineGraph, setPipelineGraph] = useState<PipelineGraphDetails | null>(null);
  const [scripts, setScripts] = useState<string[]>([]);
  const [scriptCatalog, setScriptCatalog] = useState<ScriptDescriptor[]>([]);
  const [serverSettings, setServerSettings] = useState<ServerSetting[]>([]);
  const [dbTables, setDbTables] = useState<DbTable[]>([]);
  const [selectedTable, setSelectedTable] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);
  const [restartingBanner, setRestartingBanner] = useState<string | null>(null);

  useEffect(() => {
    applyAccentTheme(settings.accentTheme, settings.customAccentColor);
  }, [settings.accentTheme, settings.customAccentColor]);

  useEffect(() => {
    configureFrontSettingsSync((bundle) => {
      if (!authStatus.authenticated) return;
      void api.setServerSetting(FRONT_SETTINGS_SERVER_KEY, JSON.stringify(bundle)).catch(() => {
        // LocalStorage cache remains intact when offline
      });
    });
    return () => configureFrontSettingsSync(null);
  }, [authStatus.authenticated]);

  const handleSettingsChange = (next: FrontendSettings) => {
    setSettings(next);
    saveSettings(next);
    applyAccentTheme(next.accentTheme, next.customAccentColor);
  };

  const fetchStatus = useCallback(async () => {
    try {
      const statusData = await api.getStatus();
      const serverNowMs = Date.parse(statusData.utcTime);
      setStatusClockOffsetMs(Number.isNaN(serverNowMs) ? 0 : serverNowMs - Date.now());
      setStatus(statusData);
    } catch {
      // Ignore network errors when backend is offline
    }
  }, []);

  const fetchAll = useCallback(async () => {
    setLoading(true);
    try {
      void fetchStatus();

      const [
        pipelineData,
        scriptsData,
        catalogData,
        serverSettingsData,
        debugInfo,
      ] = await Promise.all([
        api.getPipeline(),
        api.getScripts(),
        api.getScriptCatalog(),
        api.getServerSettings(),
        api.getDebugInfo(),
      ]);

      setPipelineGraph(pipelineData);
      setScripts(scriptsData);
      setScriptCatalog(catalogData);
      setServerSettings(serverSettingsData);
      setIsDebug(debugInfo.isDebug);

      const frontSettingsRaw = serverSettingsData.find((s) => s.key === FRONT_SETTINGS_SERVER_KEY)?.value;
      if (frontSettingsRaw) {
        const hydrated = applyServerFrontSettings(frontSettingsRaw);
        if (hydrated) {
          setSettings(hydrated);
          applyAccentTheme(hydrated.accentTheme, hydrated.customAccentColor);
        }
      } else {
        const serverThemeRaw = serverSettingsData.find((s) => s.key === 'ui_accent_theme')?.value;
        const serverCustomRaw = serverSettingsData.find((s) => s.key === 'ui_accent_custom')?.value;
        if (
          serverThemeRaw &&
          (serverThemeRaw === 'custom' || serverThemeRaw in ACCENT_THEMES)
        ) {
          setSettings((prev) => {
            const nextCustom =
              serverCustomRaw && /^#[0-9a-fA-F]{6}$/.test(serverCustomRaw)
                ? serverCustomRaw
                : prev.customAccentColor;
            const next: FrontendSettings = {
              ...prev,
              accentTheme: serverThemeRaw as AccentThemeId,
              customAccentColor: nextCustom,
            };
            saveSettings(next, { sync: false });
            applyAccentTheme(next.accentTheme, next.customAccentColor);
            return next;
          });
        }
      }

      if (debugInfo.isDebug) {
        const dbData = await api.getDebugDb();
        setDbTables(dbData.tables);
        setSelectedTable((prev) =>
          prev && dbData.tables.some((t) => t.name === prev)
            ? prev
            : (dbData.tables[0]?.name ?? null),
        );
      }
    } catch {
      // Ignore network errors when backend is offline
    } finally {
      setLoading(false);
    }
  }, [fetchStatus]);

  const checkAuthAndLoad = useCallback(async () => {
    try {
      const [nextAuth, publicUi] = await Promise.all([
        api.getAuthStatus(),
        api.getPublicFrontendSettings().catch(() => null),
      ]);

      if (publicUi?.frontSettings) {
        const hydrated = applyServerFrontSettings(publicUi.frontSettings);
        if (hydrated) {
          setSettings(hydrated);
          applyAccentTheme(hydrated.accentTheme, hydrated.customAccentColor);
        }
      } else if (
        publicUi?.accentTheme &&
        (publicUi.accentTheme === 'custom' || publicUi.accentTheme in ACCENT_THEMES)
      ) {
        setSettings((prev) => {
          const nextCustom =
            publicUi.customAccentColor && /^#[0-9a-fA-F]{6}$/.test(publicUi.customAccentColor)
              ? publicUi.customAccentColor
              : prev.customAccentColor;
          const next: FrontendSettings = {
            ...prev,
            accentTheme: publicUi.accentTheme as AccentThemeId,
            customAccentColor: nextCustom,
          };
          saveSettings(next, { sync: false });
          applyAccentTheme(next.accentTheme, next.customAccentColor);
          return next;
        });
      }

      setAuthLoadError(null);
      setAuthStatus(nextAuth);
      setAuthChecked(true);
      if (nextAuth.configured && nextAuth.authenticated) {
        await fetchAll();
      }
    } catch (err) {
      setAuthLoadError(err instanceof Error ? err.message : 'Failed to reach /api/auth/status.');
      setAuthChecked(true);
    }
  }, [fetchAll]);

  useEffect(() => {
    void checkAuthAndLoad();
  }, [checkAuthAndLoad]);

  useEffect(() => {
    const handleUnauthorized = () => {
      setAuthStatus((prev) => ({ configured: prev.configured, authenticated: false }));
    };
    window.addEventListener('mendako:unauthorized', handleUnauthorized);
    return () => window.removeEventListener('mendako:unauthorized', handleUnauthorized);
  }, []);

  const handleLogout = useCallback(async () => {
    try {
      const next = await api.logout();
      setAuthStatus(next);
    } catch {
      setAuthStatus((prev) => ({ configured: prev.configured, authenticated: false }));
    }
  }, []);

  const waitForRestartAndReload = useCallback(
    async (bannerMessage: string) => {
      setStatus(null);
      setRestartingBanner(bannerMessage);
      navigate('/main', { replace: true });

      for (let attempt = 0; attempt < 30; attempt++) {
        await new Promise((resolve) => window.setTimeout(resolve, 1000));
        try {
          const nextAuth = await api.getAuthStatus();
          setRestartingBanner(null);
          setAuthStatus(nextAuth);
          setAuthChecked(true);
          if (nextAuth.configured && nextAuth.authenticated) {
            await fetchAll();
          }
          return;
        } catch {
          // Backend is still restarting
        }
      }

      setRestartingBanner('Application stopped. Start or refresh once it is back online.');
    },
    [fetchAll, navigate],
  );

  const handleRestartHost = useCallback(async () => {
    await api.restartHost();
    await waitForRestartAndReload('Restarting host application...');
  }, [waitForRestartAndReload]);

  const handleResetDatabase = useCallback(async () => {
    await api.resetDatabase();
    await waitForRestartAndReload('Database deleted. Waiting for application restart...');
  }, [waitForRestartAndReload]);

  const pageTitle = location.pathname.startsWith('/wiki')
    ? 'Wiki & Guides'
    : (ROUTE_TITLES[location.pathname] ?? 'Mendako');

  const isInitPath =
    location.pathname === '/init' ||
    location.pathname === '/setup' ||
    location.pathname === '/signup';

  const isSignInPath =
    location.pathname === '/singup' ||
    location.pathname === '/login';

  if (!authChecked) {
    return (
      <div className="flex min-h-screen items-center justify-center bg-[#1e1e1e] text-xs text-zinc-400">
        Checking session...
      </div>
    );
  }

  if (authLoadError) {
    return (
      <div className="flex min-h-screen flex-col items-center justify-center gap-3 bg-[#1e1e1e] p-6 text-center">
        <div className="text-sm font-medium text-white">Cannot verify server session</div>
        <div className="max-w-md rounded border border-red-700/60 bg-red-950/40 px-3.5 py-2 font-mono text-xs text-red-300">
          {authLoadError}
        </div>
        <button
          type="button"
          onClick={() => {
            setAuthChecked(false);
            setAuthLoadError(null);
            void checkAuthAndLoad();
          }}
          className="rounded bg-[var(--accent)] px-4 py-1.5 text-xs font-medium text-[var(--accent-fg)] hover:bg-[var(--accent-hover)]"
        >
          Retry
        </button>
      </div>
    );
  }

  if (!authStatus.configured && !isInitPath) {
    return <Navigate to="/init" replace />;
  }

  if (isInitPath) {
    if (authStatus.configured && !wizardActive) {
      return <Navigate to={authStatus.authenticated ? '/main' : '/singup'} replace />;
    }

    return (
      <SingupPage
        authStatus={authStatus}
        serviceStatus={status}
        serverSettings={serverSettings}
        onAuthenticated={(next) => {
          if (!authStatus.configured && next.configured) {
            setWizardActive(true);
          }
          setAuthStatus(next);
          if (next.configured && next.authenticated) {
            void fetchAll();
          }
        }}
        onRefreshAll={fetchAll}
      />
    );
  }

  if (!authStatus.authenticated) {
    if (!isSignInPath) {
      return <Navigate to="/singup" replace />;
    }
    return (
      <AuthPage
        configured={authStatus.configured}
        onAuthenticated={(next) => {
          setAuthStatus(next);
          if (next.configured && next.authenticated) {
            void fetchAll();
          }
          navigate('/main', { replace: true });
        }}
      />
    );
  }

  if (isSignInPath) {
    return <Navigate to="/main" replace />;
  }

  return (
    <div className="flex h-screen overflow-hidden bg-[#1e1e1e] text-[#cccccc]">
      <Sidebar
        sidebarOpen={sidebarOpen}
        onToggleSidebar={() => setSidebarOpen((v) => !v)}
        mobileMenuOpen={mobileMenuOpen}
        onCloseMobileMenu={() => setMobileMenuOpen(false)}
        isDebug={isDebug}
        onLogout={handleLogout}
      />

      <div className="flex min-w-0 flex-1 flex-col overflow-hidden">
        <header className="flex h-12 shrink-0 items-center justify-between border-b border-[#2b2b2b] bg-[#181818] px-4">
          <div className="flex items-center gap-3">
            <button
              type="button"
              onClick={() => setMobileMenuOpen(true)}
              aria-label="Open navigation menu"
              className="btn-icon lg:hidden"
            >
              <Menu className="h-4 w-4" aria-hidden="true" />
            </button>
            <h1 className="text-sm font-medium text-white">{pageTitle}</h1>
          </div>

          <button
            type="button"
            onClick={() => void fetchAll()}
            disabled={loading}
            className="btn-secondary"
          >
            <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} aria-hidden="true" />
            Refresh
          </button>
        </header>

        {restartingBanner && (
          <div className="border-b border-amber-700/50 bg-amber-950/40 px-4 py-2 text-xs text-amber-200">
            {restartingBanner}
          </div>
        )}

        <Routes>
          <Route path="/" element={<Navigate to="/main" replace />} />
          <Route path="/main" element={<MainPage status={status} clockOffsetMs={statusClockOffsetMs} />} />
          <Route
            path="/dnspipeline"
            element={
              <Suspense fallback={<div className="flex-1 bg-[#1e1e1e] p-6 text-xs text-zinc-500">Loading pipeline editor...</div>}>
                <DnsPipelinePage
                  graph={pipelineGraph}
                  catalog={scriptCatalog}
                  settings={settings}
                  onApplied={(updated) => {
                    setPipelineGraph(updated);
                    void fetchAll();
                  }}
                />
              </Suspense>
            }
          />
          <Route
            path="/scripts"
            element={<ScriptsPage scripts={scripts} onCompiled={fetchAll} />}
          />
          <Route
            path="/script-studio"
            element={<UnifiedScriptsPage onCompiled={fetchAll} />}
          />
          <Route path="/dnszones" element={<DnsZonesPage />} />
          <Route
            path="/domainlists"
            element={<DomainListsPage onListsChanged={fetchAll} />}
          />
          <Route
            path="/iplists"
            element={<IpListsPage onListsChanged={fetchAll} />}
          />
          <Route path="/jobs" element={<ScheduledJobsPage />} />
          <Route
            path="/clients"
            element={<ClientsPage onClientsChanged={fetchAll} />}
          />
          <Route path="/querylog" element={<DnsQueryLogsPage />} />
          <Route path="/sniproxy" element={<SniProxyPage serviceStatus={status} />} />
          <Route path="/sniconnections" element={<SniConnectionsPage />} />
          <Route path="/tunnels" element={<TunnelsPage serviceStatus={status} />} />
          <Route path="/proxy-rules" element={<ProxyScriptsPage fixedTab="rules" />} />
          <Route path="/js-assets" element={<ProxyScriptsPage fixedTab="js_assets" />} />
          <Route path="/roto-scripts" element={<ProxyScriptsPage fixedTab="roto_scripts" />} />
          <Route path="/live-connections" element={<ProxyScriptsPage fixedTab="connections" />} />
          <Route path="/proxy-scripts" element={<ProxyScriptsPage />} />
          <Route
            path="/certificates"
            element={<CertificatesPage onCertificatesChanged={fetchAll} />}
          />
          <Route path="/logs" element={<LogsPage />} />
          <Route
            path="/settings"
            element={
              <SettingsPage
                visualSettings={settings}
                onChangeVisual={handleSettingsChange}
                serverSettings={serverSettings}
                onServerSettingsChanged={fetchAll}
                onRestartHost={handleRestartHost}
                onResetDatabase={handleResetDatabase}
              />
            }
          />
          <Route path="/wiki" element={<Navigate to="/wiki/1" replace />} />
          <Route path="/wiki/:chapter" element={<WikiPage serviceStatus={status} settings={settings} />} />
          <Route path="/signup" element={<Navigate to="/init" replace />} />
          <Route path="/setup" element={<Navigate to="/init" replace />} />
          <Route path="/login" element={<Navigate to="/singup" replace />} />
          {isDebug && (
            <Route
              path="/database"
              element={
                <DatabasePage
                  tables={dbTables}
                  selectedTable={selectedTable}
                  onSelectTable={setSelectedTable}
                />
              }
            />
          )}
          <Route path="*" element={<Navigate to="/main" replace />} />
        </Routes>
      </div>
    </div>
  );
}

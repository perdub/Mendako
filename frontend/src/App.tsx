import { useCallback, useEffect, useState } from 'react';
import { Navigate, Route, Routes, useLocation } from 'react-router-dom';
import { Menu, RefreshCw } from 'lucide-react';
import {
  api,
  type DbTable,
  type PipelineGraphDetails,
  type ScriptDescriptor,
  type ServerSetting,
  type ServiceStatus,
} from './api/client';
import { Sidebar } from './components/Sidebar';
import { DatabasePage } from './pages/DatabasePage';
import { DnsPipelinePage } from './pages/DnsPipelinePage';
import { LogsPage } from './pages/LogsPage';
import { MainPage } from './pages/MainPage';
import { ScriptsPage } from './pages/ScriptsPage';
import { SettingsPage } from './pages/SettingsPage';
import {
  applyAccentTheme,
  loadSettings,
  saveSettings,
  type FrontendSettings,
} from './settings/storage';

const ROUTE_TITLES: Record<string, string> = {
  '/main': 'Main',
  '/dnspipeline': 'DNS Pipeline',
  '/scripts': 'Scripts',
  '/logs': 'Logs',
  '/settings': 'Settings',
  '/database': 'Database',
};

export default function App() {
  const location = useLocation();
  const [sidebarOpen, setSidebarOpen] = useState(true);
  const [mobileMenuOpen, setMobileMenuOpen] = useState(false);

  const [settings, setSettings] = useState<FrontendSettings>(() => loadSettings());
  const [isDebug, setIsDebug] = useState(false);
  const [status, setStatus] = useState<ServiceStatus | null>(null);
  const [pipelineGraph, setPipelineGraph] = useState<PipelineGraphDetails | null>(null);
  const [scripts, setScripts] = useState<string[]>([]);
  const [scriptCatalog, setScriptCatalog] = useState<ScriptDescriptor[]>([]);
  const [serverSettings, setServerSettings] = useState<ServerSetting[]>([]);
  const [dbTables, setDbTables] = useState<DbTable[]>([]);
  const [selectedTable, setSelectedTable] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);

  useEffect(() => {
    applyAccentTheme(settings.accentTheme);
  }, [settings.accentTheme]);

  const handleSettingsChange = (next: FrontendSettings) => {
    setSettings(next);
    saveSettings(next);
    applyAccentTheme(next.accentTheme);
  };

  const fetchAll = useCallback(async () => {
    setLoading(true);
    try {
      const [
        statusData,
        pipelineData,
        scriptsData,
        catalogData,
        serverSettingsData,
        debugInfo,
      ] = await Promise.all([
        api.getStatus(),
        api.getPipeline(),
        api.getScripts(),
        api.getScriptCatalog(),
        api.getServerSettings(),
        api.getDebugInfo(),
      ]);

      setStatus(statusData);
      setPipelineGraph(pipelineData);
      setScripts(scriptsData);
      setScriptCatalog(catalogData);
      setServerSettings(serverSettingsData);
      setIsDebug(debugInfo.isDebug);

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
  }, []);

  useEffect(() => {
    void fetchAll();
  }, [fetchAll]);

  const pageTitle = ROUTE_TITLES[location.pathname] ?? 'Mendako';

  return (
    <div className="flex h-screen overflow-hidden bg-[#1e1e1e] text-[#cccccc]">
      <Sidebar
        sidebarOpen={sidebarOpen}
        onToggleSidebar={() => setSidebarOpen((v) => !v)}
        mobileMenuOpen={mobileMenuOpen}
        onCloseMobileMenu={() => setMobileMenuOpen(false)}
        isDebug={isDebug}
      />

      <div className="flex min-w-0 flex-1 flex-col overflow-hidden">
        <header className="flex h-12 shrink-0 items-center justify-between border-b border-[#2b2b2b] bg-[#181818] px-4">
          <div className="flex items-center gap-3">
            <button
              type="button"
              onClick={() => setMobileMenuOpen(true)}
              className="rounded p-1.5 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white lg:hidden"
            >
              <Menu className="h-4 w-4" />
            </button>
            <h1 className="text-sm font-medium text-white">{pageTitle}</h1>
          </div>

          <button
            type="button"
            onClick={() => void fetchAll()}
            disabled={loading}
            className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1 text-xs font-medium text-white transition hover:border-[var(--accent)] disabled:opacity-50"
          >
            <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} />
            Refresh
          </button>
        </header>

        <Routes>
          <Route path="/" element={<Navigate to="/main" replace />} />
          <Route path="/main" element={<MainPage status={status} />} />
          <Route
            path="/dnspipeline"
            element={
              <DnsPipelinePage
                graph={pipelineGraph}
                catalog={scriptCatalog}
                settings={settings}
                onApplied={(updated) => {
                  setPipelineGraph(updated);
                  void fetchAll();
                }}
              />
            }
          />
          <Route
            path="/scripts"
            element={<ScriptsPage scripts={scripts} onCompiled={fetchAll} />}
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
              />
            }
          />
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

import { useCallback, useEffect, useState } from 'react';
import { Menu, RefreshCw } from 'lucide-react';
import { api, type DbTable, type PipelineNode } from './api/client';
import { DatabaseTab } from './components/DatabaseTab';
import { PipelineTab } from './components/PipelineTab';
import { ScriptsTab } from './components/ScriptsTab';
import { SettingsTab } from './components/SettingsTab';
import { Sidebar, type TabId } from './components/Sidebar';
import { loadSettings, saveSettings, type FrontendSettings } from './settings/storage';

const TAB_TITLE: Record<TabId, string> = {
  home: 'Home',
  pipeline: 'Pipeline',
  scripts: 'Scripts',
  settings: 'Settings',
  database: 'Database',
};

export default function App() {
  const [activeTab, setActiveTab] = useState<TabId>('home');
  const [sidebarOpen, setSidebarOpen] = useState(true);
  const [mobileMenuOpen, setMobileMenuOpen] = useState(false);

  const [settings, setSettings] = useState<FrontendSettings>(() => loadSettings());
  const [isDebug, setIsDebug] = useState(false);
  const [pipeline, setPipeline] = useState<PipelineNode[]>([]);
  const [scripts, setScripts] = useState<string[]>([]);
  const [dbTables, setDbTables] = useState<DbTable[]>([]);
  const [selectedTable, setSelectedTable] = useState<string | null>(null);
  const [loading, setLoading] = useState(false);

  const handleSettingsChange = (next: FrontendSettings) => {
    setSettings(next);
    saveSettings(next);
  };

  const fetchAll = useCallback(async () => {
    setLoading(true);
    try {
      const [pipelineData, scriptsData, debugInfo] = await Promise.all([
        api.getPipeline(),
        api.getScripts(),
        api.getDebugInfo(),
      ]);

      setPipeline(pipelineData);
      setScripts(scriptsData);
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

  return (
    <div className="flex h-screen overflow-hidden bg-[#1e1e1e] text-[#cccccc]">
      <Sidebar
        activeTab={activeTab}
        onSelectTab={setActiveTab}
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
            <h1 className="text-sm font-medium text-white">{TAB_TITLE[activeTab]}</h1>
          </div>

          <button
            type="button"
            onClick={() => void fetchAll()}
            disabled={loading}
            className="inline-flex items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1 text-xs font-medium text-white transition hover:border-white disabled:opacity-50"
          >
            <RefreshCw className={`h-3 w-3 ${loading ? 'animate-spin' : ''}`} />
            Refresh
          </button>
        </header>

        {activeTab === 'home' && <main className="flex-1 bg-[#1e1e1e]" />}
        {activeTab === 'pipeline' && (
          <PipelineTab pipeline={pipeline} scripts={scripts} settings={settings} />
        )}
        {activeTab === 'scripts' && <ScriptsTab scripts={scripts} onCompiled={fetchAll} />}
        {activeTab === 'settings' && (
          <SettingsTab settings={settings} onChange={handleSettingsChange} />
        )}
        {activeTab === 'database' && isDebug && (
          <DatabaseTab
            tables={dbTables}
            selectedTable={selectedTable}
            onSelectTable={setSelectedTable}
          />
        )}
      </div>
    </div>
  );
}

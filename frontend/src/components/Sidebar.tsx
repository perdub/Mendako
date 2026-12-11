import { useState } from 'react';
import {
  ChevronDown,
  ChevronRight,
  Code2,
  Database,
  Home,
  Layers,
  PanelLeftClose,
  PanelLeftOpen,
  Server,
  Settings,
  SlidersHorizontal,
} from 'lucide-react';

export type TabId = 'home' | 'pipeline' | 'scripts' | 'settings' | 'serverSettings' | 'database';

interface SidebarProps {
  activeTab: TabId;
  onSelectTab: (tab: TabId) => void;
  sidebarOpen: boolean;
  onToggleSidebar: () => void;
  mobileMenuOpen: boolean;
  onCloseMobileMenu: () => void;
  isDebug: boolean;
}

export function Sidebar({
  activeTab,
  onSelectTab,
  sidebarOpen,
  onToggleSidebar,
  mobileMenuOpen,
  onCloseMobileMenu,
  isDebug,
}: SidebarProps) {
  const [dnsGroupOpen, setDnsGroupOpen] = useState(true);

  const handleSelect = (tab: TabId) => {
    onSelectTab(tab);
    onCloseMobileMenu();
  };

  return (
    <>
      {mobileMenuOpen && (
        <div
          className="fixed inset-0 z-30 bg-black/75 lg:hidden"
          onClick={onCloseMobileMenu}
        />
      )}

      <aside
        className={`fixed inset-y-0 left-0 z-40 flex flex-col border-r border-[#2b2b2b] bg-[#181818] transition-all duration-150 lg:static ${
          mobileMenuOpen ? 'translate-x-0' : '-translate-x-full lg:translate-x-0'
        } ${sidebarOpen ? 'w-60' : 'w-14'}`}
      >
        <div className="flex h-12 items-center justify-between border-b border-[#2b2b2b] px-3">
          {sidebarOpen && (
            <div className="flex items-center gap-2.5">
              <div className="flex h-6 w-6 items-center justify-center rounded bg-white text-black">
                <Server className="h-3.5 w-3.5" />
              </div>
              <span className="text-sm font-semibold text-white">Mendako</span>
            </div>
          )}
          <button
            type="button"
            onClick={onToggleSidebar}
            className="hidden rounded p-1.5 text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white lg:inline-flex"
            title={sidebarOpen ? 'Collapse menu' : 'Expand menu'}
          >
            {sidebarOpen ? (
              <PanelLeftClose className="h-4 w-4" />
            ) : (
              <PanelLeftOpen className="h-4 w-4" />
            )}
          </button>
        </div>

        <nav className="flex-1 space-y-1 overflow-y-auto p-2">
          <button
            type="button"
            onClick={() => handleSelect('home')}
            className={`flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
              activeTab === 'home'
                ? 'bg-white text-black'
                : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
            }`}
          >
            <Home className="h-4 w-4 shrink-0" />
            {sidebarOpen && <span>Home</span>}
          </button>

          <div className="pt-2">
            {sidebarOpen ? (
              <button
                type="button"
                onClick={() => setDnsGroupOpen((v) => !v)}
                className="flex w-full items-center justify-between px-2.5 py-1.5 text-xs font-medium text-zinc-500 hover:text-zinc-300"
              >
                <span>DNS Engine</span>
                {dnsGroupOpen ? (
                  <ChevronDown className="h-3.5 w-3.5" />
                ) : (
                  <ChevronRight className="h-3.5 w-3.5" />
                )}
              </button>
            ) : (
              <div className="my-2 border-t border-[#2b2b2b]" />
            )}

            {(dnsGroupOpen || !sidebarOpen) && (
              <div className="mt-0.5 space-y-1">
                <button
                  type="button"
                  onClick={() => handleSelect('pipeline')}
                  className={`flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
                    activeTab === 'pipeline'
                      ? 'bg-white text-black'
                      : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
                  }`}
                >
                  <Layers className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>Pipeline</span>}
                </button>

                <button
                  type="button"
                  onClick={() => handleSelect('scripts')}
                  className={`flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
                    activeTab === 'scripts'
                      ? 'bg-white text-black'
                      : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
                  }`}
                >
                  <Code2 className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>Scripts</span>}
                </button>
              </div>
            )}
          </div>

          <div className="pt-2">
            <div className="my-2 border-t border-[#2b2b2b]" />
            <button
              type="button"
              onClick={() => handleSelect('settings')}
              className={`flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
                activeTab === 'settings'
                  ? 'bg-white text-black'
                  : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
              }`}
            >
              <Settings className="h-4 w-4 shrink-0" />
              {sidebarOpen && <span>Settings</span>}
            </button>

            <button
              type="button"
              onClick={() => handleSelect('serverSettings')}
              className={`mt-1 flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
                activeTab === 'serverSettings'
                  ? 'bg-white text-black'
                  : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
              }`}
            >
              <SlidersHorizontal className="h-4 w-4 shrink-0" />
              {sidebarOpen && <span>Server Settings</span>}
            </button>

            {isDebug && (
              <button
                type="button"
                onClick={() => handleSelect('database')}
                className={`mt-1 flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
                  activeTab === 'database'
                    ? 'bg-white text-black'
                    : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
                }`}
              >
                <Database className="h-4 w-4 shrink-0" />
                {sidebarOpen && <span>Database</span>}
              </button>
            )}
          </div>
        </nav>
      </aside>
    </>
  );
}

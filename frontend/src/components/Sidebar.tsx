import { useEffect, useState } from 'react';
import { NavLink } from 'react-router-dom';
import {
  Activity,
  ArrowLeftRight,
  BookOpen,
  ChevronDown,
  ChevronRight,
  Code2,
  Database,
  Download,
  Globe,
  Home,
  Clock,
  ListFilter,
  Network,
  LogOut,
  PanelLeftClose,
  PanelLeftOpen,
  ScrollText,
  Settings,
  Shield,
  ShieldCheck,
  Users,
  Workflow,
} from 'lucide-react';

interface BeforeInstallPromptEvent extends Event {
  prompt: () => Promise<void>;
  userChoice: Promise<{ outcome: 'accepted' | 'dismissed'; platform: string }>;
}

interface SidebarProps {
  sidebarOpen: boolean;
  onToggleSidebar: () => void;
  mobileMenuOpen: boolean;
  onCloseMobileMenu: () => void;
  isDebug: boolean;
  onLogout: () => Promise<void>;
}

export function Sidebar({
  sidebarOpen,
  onToggleSidebar,
  mobileMenuOpen,
  onCloseMobileMenu,
  isDebug,
  onLogout,
}: SidebarProps) {
  const [dnsGroupOpen, setDnsGroupOpen] = useState(true);
  const [ingressGroupOpen, setIngressGroupOpen] = useState(true);
  const [installPrompt, setInstallPrompt] = useState<BeforeInstallPromptEvent | null>(null);

  useEffect(() => {
    const onBeforeInstall = (event: Event) => {
      event.preventDefault();
      setInstallPrompt(event as BeforeInstallPromptEvent);
    };
    const onAppInstalled = () => {
      setInstallPrompt(null);
    };
    window.addEventListener('beforeinstallprompt', onBeforeInstall);
    window.addEventListener('appinstalled', onAppInstalled);
    return () => {
      window.removeEventListener('beforeinstallprompt', onBeforeInstall);
      window.removeEventListener('appinstalled', onAppInstalled);
    };
  }, []);

  const handleInstallPwa = async () => {
    if (!installPrompt) return;
    await installPrompt.prompt();
    await installPrompt.userChoice;
    setInstallPrompt(null);
  };

  const linkClass = ({ isActive }: { isActive: boolean }) =>
    `flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium transition ${
      isActive
        ? 'bg-[var(--accent)] text-[var(--accent-fg)]'
        : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
    }`;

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
              <img src="/icon.png" alt="Mendako" className="h-6 w-6 shrink-0 object-contain" />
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
          <NavLink to="/main" onClick={onCloseMobileMenu} className={linkClass}>
            <Home className="h-4 w-4 shrink-0" />
            {sidebarOpen && <span>Main</span>}
          </NavLink>

          <div className="pt-2">
            {sidebarOpen ? (
              <button
                type="button"
                onClick={() => setDnsGroupOpen((v) => !v)}
                className="flex w-full items-center justify-between px-2.5 py-1.5 text-xs font-medium text-zinc-500 hover:text-zinc-300"
              >
                <span>Dns</span>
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
                <NavLink
                  to="/dnspipeline"
                  onClick={onCloseMobileMenu}
                  className={linkClass}
                >
                  <Workflow className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>DNS Pipeline</span>}
                </NavLink>

                <NavLink
                  to="/scripts"
                  onClick={onCloseMobileMenu}
                  className={linkClass}
                >
                  <Code2 className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>Scripts</span>}
                </NavLink>

                <NavLink
                  to="/dnszones"
                  onClick={onCloseMobileMenu}
                  className={linkClass}
                >
                  <Globe className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>DNS Zones</span>}
                </NavLink>

                <NavLink
                  to="/domainlists"
                  onClick={onCloseMobileMenu}
                  className={linkClass}
                >
                  <ListFilter className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>Domain Lists</span>}
                </NavLink>

                <NavLink
                  to="/iplists"
                  onClick={onCloseMobileMenu}
                  className={linkClass}
                >
                  <Network className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>IP Lists</span>}
                </NavLink>

                <NavLink
                  to="/jobs"
                  onClick={onCloseMobileMenu}
                  className={linkClass}
                >
                  <Clock className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>Scheduled Jobs</span>}
                </NavLink>

                <NavLink
                  to="/clients"
                  onClick={onCloseMobileMenu}
                  className={linkClass}
                >
                  <Users className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>Clients</span>}
                </NavLink>

                <NavLink
                  to="/querylog"
                  onClick={onCloseMobileMenu}
                  className={linkClass}
                >
                  <Activity className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>Query Log</span>}
                </NavLink>
              </div>
            )}
          </div>

          <div className="pt-2">
            {sidebarOpen ? (
              <button
                type="button"
                onClick={() => setIngressGroupOpen((v) => !v)}
                className="flex w-full items-center justify-between px-2.5 py-1.5 text-xs font-medium text-zinc-500 hover:text-zinc-300"
              >
                <span>Ingress</span>
                {ingressGroupOpen ? (
                  <ChevronDown className="h-3.5 w-3.5" />
                ) : (
                  <ChevronRight className="h-3.5 w-3.5" />
                )}
              </button>
            ) : (
              <div className="my-2 border-t border-[#2b2b2b]" />
            )}

            {(ingressGroupOpen || !sidebarOpen) && (
              <div className="mt-0.5 space-y-1">
                <NavLink
                  to="/sniproxy"
                  onClick={onCloseMobileMenu}
                  className={linkClass}
                >
                  <Shield className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>SNI Proxy</span>}
                </NavLink>

                <NavLink
                  to="/sniconnections"
                  onClick={onCloseMobileMenu}
                  className={linkClass}
                >
                  <Activity className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>SNI Connections</span>}
                </NavLink>

                <NavLink
                  to="/tunnels"
                  onClick={onCloseMobileMenu}
                  className={linkClass}
                >
                  <ArrowLeftRight className="h-4 w-4 shrink-0" />
                  {sidebarOpen && <span>Tunnels</span>}
                </NavLink>
              </div>
            )}
          </div>

          <div className="pt-2">
            <div className="my-2 border-t border-[#2b2b2b]" />
            <NavLink to="/certificates" onClick={onCloseMobileMenu} className={linkClass}>
              <ShieldCheck className="h-4 w-4 shrink-0" />
              {sidebarOpen && <span>Certificates</span>}
            </NavLink>

            <NavLink
              to="/logs"
              onClick={onCloseMobileMenu}
              className={({ isActive }) => `mt-1 ${linkClass({ isActive })}`}
            >
              <ScrollText className="h-4 w-4 shrink-0" />
              {sidebarOpen && <span>Logs</span>}
            </NavLink>

            <NavLink
              to="/settings"
              onClick={onCloseMobileMenu}
              className={({ isActive }) => `mt-1 ${linkClass({ isActive })}`}
            >
              <Settings className="h-4 w-4 shrink-0" />
              {sidebarOpen && <span>Settings</span>}
            </NavLink>

            <NavLink
              to="/wiki"
              onClick={onCloseMobileMenu}
              className={({ isActive }) => `mt-1 ${linkClass({ isActive })}`}
            >
              <BookOpen className="h-4 w-4 shrink-0" />
              {sidebarOpen && <span>Wiki</span>}
            </NavLink>

            {isDebug && (
              <NavLink
                to="/database"
                onClick={onCloseMobileMenu}
                className={({ isActive }) => `mt-1 ${linkClass({ isActive })}`}
              >
                <Database className="h-4 w-4 shrink-0" />
                {sidebarOpen && <span>Database</span>}
              </NavLink>
            )}
          </div>
        </nav>

        <div className="space-y-1 border-t border-[#2b2b2b] p-2">
          {installPrompt && (
            <button
              type="button"
              onClick={() => void handleInstallPwa()}
              className="flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium text-sky-400 transition hover:bg-[#2a2d2e] hover:text-sky-300"
              title="Install Mendako App"
            >
              <Download className="h-4 w-4 shrink-0" />
              {sidebarOpen && <span>Install app</span>}
            </button>
          )}
          <button
            type="button"
            onClick={() => void onLogout()}
            className="flex w-full items-center gap-2.5 rounded px-2.5 py-2 text-left text-xs font-medium text-zinc-400 transition hover:bg-[#2a2d2e] hover:text-white"
            title="Sign out"
          >
            <LogOut className="h-4 w-4 shrink-0" />
            {sidebarOpen && <span>Sign out</span>}
          </button>
        </div>
      </aside>
    </>
  );
}

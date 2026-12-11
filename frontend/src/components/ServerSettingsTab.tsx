import { useEffect, useState } from 'react';
import { Check, Download, KeyRound, Plus } from 'lucide-react';
import { api, type ServerSetting } from '../api/client';

interface ServerSettingsTabProps {
  settingsList: ServerSetting[];
  onChanged: () => Promise<void>;
}

export function ServerSettingsTab({ settingsList, onChanged }: ServerSettingsTabProps) {
  const [keyInput, setKeyInput] = useState('');
  const [valueInput, setValueInput] = useState('');
  const [updatedAtUtc, setUpdatedAtUtc] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [statusMessage, setStatusMessage] = useState<{ ok: boolean; text: string } | null>(null);

  useEffect(() => {
    if (!keyInput && settingsList.length > 0) {
      const first = settingsList[0];
      setKeyInput(first.key);
      setValueInput(first.value ?? '');
      setUpdatedAtUtc(first.updatedAtUtc ?? null);
    }
  }, [settingsList, keyInput]);

  const handleNew = () => {
    setKeyInput('');
    setValueInput('');
    setUpdatedAtUtc(null);
    setStatusMessage(null);
  };

  const handleRead = async (targetKey: string) => {
    const trimmed = targetKey.trim();
    if (!trimmed) {
      setStatusMessage({ ok: false, text: 'Enter a setting key to read.' });
      return;
    }

    setBusy(true);
    setStatusMessage(null);
    try {
      const entry = await api.getServerSetting(trimmed);
      setKeyInput(entry.key);
      setValueInput(entry.value ?? '');
      setUpdatedAtUtc(entry.updatedAtUtc ?? null);
      setStatusMessage({ ok: true, text: `Loaded '${entry.key}'.` });
    } catch (err) {
      setStatusMessage({
        ok: false,
        text: err instanceof Error ? err.message : `Failed to read '${trimmed}'.`,
      });
    } finally {
      setBusy(false);
    }
  };

  const handleSave = async () => {
    const trimmed = keyInput.trim();
    if (!trimmed) {
      setStatusMessage({ ok: false, text: 'Setting key cannot be empty.' });
      return;
    }

    setBusy(true);
    setStatusMessage(null);
    try {
      const saved = await api.setServerSetting(trimmed, valueInput);
      setKeyInput(saved.key);
      setValueInput(saved.value ?? '');
      setUpdatedAtUtc(saved.updatedAtUtc ?? null);
      setStatusMessage({ ok: true, text: `Saved & applied '${saved.key}'.` });
      await onChanged();
    } catch (err) {
      setStatusMessage({
        ok: false,
        text: err instanceof Error ? err.message : `Failed to save '${trimmed}'.`,
      });
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="flex min-h-0 flex-1 bg-[#1e1e1e]">
      <div className="hidden w-64 shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818] md:flex">
        <div className="flex items-center justify-between border-b border-[#2b2b2b] px-3 py-2">
          <span className="text-xs font-medium text-zinc-400">
            Keys ({settingsList.length})
          </span>
          <button
            type="button"
            onClick={handleNew}
            title="New setting"
            className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
          >
            <Plus className="h-3.5 w-3.5" />
          </button>
        </div>

        <div className="flex-1 overflow-y-auto py-1">
          {settingsList.length === 0 ? (
            <div className="px-3 py-3 text-xs text-zinc-500">No settings in database</div>
          ) : (
            settingsList.map((item) => {
              const active = keyInput === item.key;
              return (
                <button
                  key={item.key}
                  type="button"
                  onClick={() => void handleRead(item.key)}
                  className={`flex w-full items-center gap-2 px-3 py-1.5 text-left text-xs transition ${
                    active
                      ? 'bg-white font-medium text-black'
                      : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
                  }`}
                >
                  <KeyRound className="h-3.5 w-3.5 shrink-0 opacity-70" />
                  <span className="truncate">{item.key}</span>
                </button>
              );
            })
          )}
        </div>
      </div>

      <main className="min-w-0 flex-1 overflow-y-auto p-6">
        <div className="max-w-2xl space-y-5">
          <div className="rounded border border-[#2b2b2b] bg-[#181818] p-5">
            <div className="text-sm font-medium text-white">Server Setting</div>
            <p className="mt-1 text-xs text-zinc-400">
              Read and update key-value settings stored in the backend database.
            </p>

            <div className="mt-5 space-y-4">
              <div>
                <label className="block text-xs font-medium text-zinc-300">Key</label>
                <div className="mt-1.5 flex gap-2">
                  <input
                    type="text"
                    value={keyInput}
                    onChange={(e) => setKeyInput(e.target.value)}
                    placeholder="e.g. admin_tls_pfx"
                    className="w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3 py-1.5 font-mono text-xs text-white placeholder-zinc-500 focus:border-white focus:outline-none"
                  />
                  <button
                    type="button"
                    onClick={() => void handleRead(keyInput)}
                    disabled={busy || !keyInput.trim()}
                    className="inline-flex shrink-0 items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-3 py-1.5 text-xs font-medium text-white transition hover:border-white disabled:opacity-50"
                  >
                    <Download className="h-3.5 w-3.5" />
                    Read
                  </button>
                </div>
              </div>

              <div>
                <div className="flex items-center justify-between">
                  <label className="block text-xs font-medium text-zinc-300">Value</label>
                  {updatedAtUtc && (
                    <span className="font-mono text-[11px] text-zinc-500">
                      Updated: {new Date(updatedAtUtc).toLocaleString()}
                    </span>
                  )}
                </div>
                <textarea
                  rows={8}
                  value={valueInput}
                  onChange={(e) => setValueInput(e.target.value)}
                  placeholder="Setting value..."
                  className="mt-1.5 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] p-3 font-mono text-xs text-white placeholder-zinc-500 focus:border-white focus:outline-none"
                />
              </div>

              <div className="flex justify-end border-t border-[#2b2b2b] pt-4">
                <button
                  type="button"
                  onClick={() => void handleSave()}
                  disabled={busy || !keyInput.trim()}
                  className="inline-flex items-center gap-1.5 rounded bg-white px-4 py-1.5 text-xs font-semibold text-black transition hover:bg-zinc-200 disabled:opacity-50"
                >
                  <Check className="h-3.5 w-3.5" />
                  Save &amp; Apply
                </button>
              </div>
            </div>
          </div>

          {statusMessage && (
            <div
              className={`rounded border px-3 py-2 font-mono text-xs ${
                statusMessage.ok
                  ? 'border-[#3c3c3c] bg-[#181818] text-white'
                  : 'border-zinc-500 bg-[#181818] text-zinc-300'
              }`}
            >
              {statusMessage.ok ? '[OK] ' : '[ERR] '}
              {statusMessage.text}
            </div>
          )}
        </div>
      </main>
    </div>
  );
}

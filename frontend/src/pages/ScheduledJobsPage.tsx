import { useCallback, useEffect, useState } from 'react';
import {
  Clock,
  Loader2,
  Play,
  Plus,
  RefreshCw,
  Save,
  Trash2,
} from 'lucide-react';
import {
  api,
  type ScheduledJobDto,
  type ScheduledScriptDescriptorDto,
} from '../api/client';

function formatDateTime(value?: string | null): string {
  if (!value) return '—';
  const d = new Date(value);
  return Number.isNaN(d.getTime()) ? '—' : d.toLocaleString();
}

const CRON_PRESETS = [
  { label: 'Every 15m', value: '*/15 * * * *' },
  { label: 'Hourly', value: '0 * * * *' },
  { label: 'Every 6h', value: '0 */6 * * *' },
  { label: 'Daily 03:00', value: '0 3 * * *' },
  { label: 'Weekly Sun', value: '0 4 * * 0' },
];

export function ScheduledJobsPage() {
  const [jobs, setJobs] = useState<ScheduledJobDto[]>([]);
  const [scripts, setScripts] = useState<ScheduledScriptDescriptorDto[]>([]);
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [success, setSuccess] = useState<string | null>(null);

  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [isNew, setIsNew] = useState(false);

  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [scriptName, setScriptName] = useState('');
  const [cronExpression, setCronExpression] = useState('0 */6 * * *');
  const [enabled, setEnabled] = useState(true);
  const [timeoutSeconds, setTimeoutSeconds] = useState(120);

  const syncForm = useCallback((job: ScheduledJobDto | null, availableScripts: ScheduledScriptDescriptorDto[]) => {
    if (!job) {
      setName('');
      setDescription('');
      setScriptName(availableScripts[0]?.fullName ?? '');
      setCronExpression('0 */6 * * *');
      setEnabled(true);
      setTimeoutSeconds(120);
      return;
    }
    setName(job.name);
    setDescription(job.description ?? '');
    setScriptName(job.scriptName);
    setCronExpression(job.cronExpression);
    setEnabled(job.enabled);
    setTimeoutSeconds(job.timeoutSeconds);
  }, []);

  const loadAll = useCallback(async (keepId?: string | null) => {
    setLoading(true);
    setError(null);
    try {
      const [jobData, scriptData] = await Promise.all([api.getJobs(), api.getJobScripts()]);
      setJobs(jobData);
      setScripts(scriptData);

      const targetId = keepId !== undefined ? keepId : selectedId;
      const found = targetId ? jobData.find((j) => j.id === targetId) ?? null : null;
      if (found) {
        setIsNew(false);
        setSelectedId(found.id);
        syncForm(found, scriptData);
      } else if (jobData.length > 0 && !isNew) {
        setSelectedId(jobData[0].id);
        syncForm(jobData[0], scriptData);
      } else if (!isNew) {
        setSelectedId(null);
        syncForm(null, scriptData);
      }
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to load scheduled jobs.');
    } finally {
      setLoading(false);
    }
  }, [isNew, selectedId, syncForm]);

  useEffect(() => {
    void loadAll(null);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const selectedJob = !isNew ? jobs.find((j) => j.id === selectedId) ?? null : null;

  const handleStartNew = () => {
    setIsNew(true);
    setSelectedId(null);
    setError(null);
    setSuccess(null);
    syncForm(null, scripts);
  };

  const handleSelect = (job: ScheduledJobDto) => {
    setIsNew(false);
    setSelectedId(job.id);
    setError(null);
    setSuccess(null);
    syncForm(job, scripts);
  };

  const handleSave = async (e: React.FormEvent) => {
    e.preventDefault();
    setSaving(true);
    setError(null);
    setSuccess(null);
    try {
      const payload = {
        name: name.trim(),
        description: description.trim(),
        scriptName: scriptName.trim(),
        cronExpression: cronExpression.trim(),
        enabled,
        timeoutSeconds: Math.max(5, Math.min(3600, Number(timeoutSeconds) || 120)),
      };
      const saved = isNew || !selectedJob
        ? await api.createJob(payload)
        : await api.updateJob(selectedJob.id, payload);
      setIsNew(false);
      await loadAll(saved.id);
      setSuccess(`Saved job "${saved.name}".`);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to save job.');
    } finally {
      setSaving(false);
    }
  };

  const handleDelete = async () => {
    if (!selectedJob) return;
    setError(null);
    setSuccess(null);
    try {
      await api.deleteJob(selectedJob.id);
      await loadAll(null);
      setSuccess(`Deleted job "${selectedJob.name}".`);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to delete job.');
    }
  };

  const handleToggleEnabled = async (job: ScheduledJobDto) => {
    setError(null);
    try {
      const updated = await api.updateJob(job.id, {
        name: job.name,
        description: job.description,
        scriptName: job.scriptName,
        cronExpression: job.cronExpression,
        enabled: !job.enabled,
        timeoutSeconds: job.timeoutSeconds,
      });
      setJobs((prev) => prev.map((j) => (j.id === updated.id ? updated : j)));
      if (selectedId === updated.id) {
        setEnabled(updated.enabled);
      }
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to toggle job.');
    }
  };

  const handleRunNow = async (job: ScheduledJobDto) => {
    setError(null);
    setSuccess(null);
    try {
      await api.runJobNow(job.id);
      setSuccess(`Triggered "${job.name}".`);
      setTimeout(() => void loadAll(job.id), 1200);
    } catch (err) {
      setError(err instanceof Error ? err.message : 'Failed to run job.');
    }
  };

  return (
    <div className="flex h-full min-h-0 flex-col bg-[#121212] text-zinc-100 md:flex-row">
      {/* Job list sidebar */}
      <aside className="flex w-full shrink-0 flex-col border-b border-[#262626] bg-[#151515] md:w-72 md:border-b-0 md:border-r">
        <div className="flex items-center justify-between border-b border-[#262626] p-3">
          <div className="flex items-center gap-2 text-xs font-semibold uppercase tracking-wider text-zinc-400">
            <Clock className="h-3.5 w-3.5 text-accent" />
            <span>Scheduled Jobs</span>
          </div>
          <div className="flex items-center gap-1">
            <button
              type="button"
              onClick={() => void loadAll(selectedId)}
              title="Refresh"
              className="rounded p-1 text-zinc-400 hover:bg-[#242424] hover:text-white"
            >
              <RefreshCw className={`h-3.5 w-3.5 ${loading ? 'animate-spin' : ''}`} />
            </button>
            <button
              type="button"
              onClick={handleStartNew}
              title="New job"
              className="inline-flex items-center gap-1 rounded bg-accent px-2 py-1 text-xs font-medium text-white hover:brightness-110"
            >
              <Plus className="h-3.5 w-3.5" />
            </button>
          </div>
        </div>

        <div className="min-h-0 flex-1 divide-y divide-[#222222] overflow-y-auto">
          {loading ? (
            <div className="flex items-center justify-center p-6 text-xs text-zinc-500">
              <Loader2 className="mr-2 h-3.5 w-3.5 animate-spin" /> Loading...
            </div>
          ) : jobs.length === 0 ? (
            <div className="p-4 text-xs text-zinc-500">
              No scheduled jobs yet. Click <span className="text-zinc-300">+</span> to create one.
            </div>
          ) : (
            jobs.map((job) => {
              const active = !isNew && job.id === selectedId;
              return (
                <div
                  key={job.id}
                  onClick={() => handleSelect(job)}
                  className={`flex cursor-pointer flex-col gap-1 px-3 py-2.5 transition-colors ${
                    active ? 'bg-[#222222] text-white' : 'text-zinc-300 hover:bg-[#1c1c1c]'
                  }`}
                >
                  <div className="flex items-center justify-between gap-2">
                    <span className="truncate text-xs font-medium">{job.name}</span>
                    <input
                      type="checkbox"
                      checked={job.enabled}
                      onClick={(e) => e.stopPropagation()}
                      onChange={() => void handleToggleEnabled(job)}
                      className="accent-accent"
                      title={job.enabled ? 'Disable job' : 'Enable job'}
                    />
                  </div>
                  <div className="flex items-center justify-between gap-2 text-[10px]">
                    <span className="font-mono text-zinc-500">{job.cronExpression}</span>
                    <span
                      className={
                        job.isRunning
                          ? 'text-sky-400'
                          : job.lastStatus === 'Error' || job.lastStatus === 'Timeout'
                            ? 'text-rose-400'
                            : job.lastStatus === 'OK'
                              ? 'text-emerald-400'
                              : 'text-zinc-500'
                      }
                    >
                      {job.isRunning ? 'Running...' : job.lastStatus ?? 'Idle'}
                    </span>
                  </div>
                </div>
              );
            })
          )}
        </div>
      </aside>

      {/* Main editor */}
      <main className="flex min-h-0 flex-1 flex-col overflow-y-auto p-6">
        {!isNew && !selectedJob ? (
          <div className="rounded border border-[#2b2b2b] bg-[#181818] p-6 text-xs text-zinc-400">
            <div className="text-sm font-semibold text-white">Scheduled C# Scripts (Cron Jobs)</div>
            <p className="mt-2">
              Write custom scripts inheriting <code className="text-zinc-200">ScheduledScript</code> in the{' '}
              <strong className="text-zinc-200">Scripts</strong> editor. They automatically receive{' '}
              <code className="text-sky-300">GetHttpClient()</code>,{' '}
              <code className="text-sky-300">ListManager</code>,{' '}
              <code className="text-cyan-300">IpLists</code>, and{' '}
              <code className="text-amber-300">IpIntel</code> — including atomic{' '}
              <code className="text-zinc-200">ReplaceAllAsync(...)</code> for updating whole lists in one pass.
            </p>
            <button
              type="button"
              onClick={handleStartNew}
              className="mt-4 inline-flex items-center gap-1.5 rounded bg-accent px-3 py-1.5 text-xs font-medium text-white hover:brightness-110"
            >
              <Plus className="h-3.5 w-3.5" /> Create Scheduled Job
            </button>
          </div>
        ) : (
          <form onSubmit={handleSave} className="max-w-3xl space-y-4">
            {error && (
              <div className="rounded border border-rose-500/40 bg-rose-500/10 px-3 py-2 text-xs text-rose-300">
                {error}
              </div>
            )}
            {success && (
              <div className="rounded border border-emerald-500/40 bg-emerald-500/10 px-3 py-2 text-xs text-emerald-300">
                {success}
              </div>
            )}

            <section className="space-y-4 rounded border border-[#2b2b2b] bg-[#181818] p-4">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <h2 className="text-sm font-semibold text-white">
                  {isNew ? 'New Scheduled Job' : selectedJob?.name}
                </h2>
                <div className="flex items-center gap-2">
                  {!isNew && selectedJob && (
                    <button
                      type="button"
                      onClick={() => void handleRunNow(selectedJob)}
                      disabled={selectedJob.isRunning}
                      className="inline-flex items-center gap-1.5 rounded border border-[#333333] bg-[#202020] px-2.5 py-1.5 text-xs text-zinc-200 hover:bg-[#2a2a2a] disabled:opacity-50"
                    >
                      <Play className="h-3.5 w-3.5" /> Run now
                    </button>
                  )}
                  <button
                    type="submit"
                    disabled={saving}
                    className="inline-flex items-center gap-1.5 rounded bg-accent px-3 py-1.5 text-xs font-medium text-white hover:brightness-110 disabled:opacity-50"
                  >
                    {saving ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Save className="h-3.5 w-3.5" />}
                    Save
                  </button>
                  {!isNew && selectedJob && (
                    <button
                      type="button"
                      onClick={() => void handleDelete()}
                      className="inline-flex items-center rounded border border-rose-500/40 bg-rose-500/10 px-2.5 py-1.5 text-xs text-rose-300 hover:bg-rose-500/20"
                    >
                      <Trash2 className="h-3.5 w-3.5" />
                    </button>
                  )}
                </div>
              </div>

              <div className="grid gap-3 sm:grid-cols-2">
                <label className="space-y-1">
                  <span className="text-[11px] text-zinc-400">Name</span>
                  <input
                    type="text"
                    required
                    value={name}
                    onChange={(e) => setName(e.target.value)}
                    placeholder="Refresh custom blocklist"
                    className="w-full rounded border border-[#2b2b2b] bg-[#111111] px-2.5 py-1.5 text-xs text-white focus:border-accent focus:outline-none"
                  />
                </label>

                <label className="space-y-1">
                  <span className="text-[11px] text-zinc-400">Script (ScheduledScript)</span>
                  {scripts.length > 0 ? (
                    <select
                      value={scriptName}
                      onChange={(e) => setScriptName(e.target.value)}
                      className="w-full rounded border border-[#2b2b2b] bg-[#111111] px-2.5 py-1.5 text-xs text-white focus:border-accent focus:outline-none"
                    >
                      {scripts.map((s) => (
                        <option key={s.fullName} value={s.fullName}>
                          {s.displayName} ({s.fullName})
                        </option>
                      ))}
                    </select>
                  ) : (
                    <input
                      type="text"
                      required
                      value={scriptName}
                      onChange={(e) => setScriptName(e.target.value)}
                      placeholder="Compile a class inheriting ScheduledScript first"
                      className="w-full rounded border border-[#2b2b2b] bg-[#111111] px-2.5 py-1.5 text-xs text-white focus:border-accent focus:outline-none"
                    />
                  )}
                </label>
              </div>

              <label className="block space-y-1">
                <span className="text-[11px] text-zinc-400">Description</span>
                <input
                  type="text"
                  value={description}
                  onChange={(e) => setDescription(e.target.value)}
                  className="w-full rounded border border-[#2b2b2b] bg-[#111111] px-2.5 py-1.5 text-xs text-white focus:border-accent focus:outline-none"
                />
              </label>

              <div className="grid gap-3 sm:grid-cols-3">
                <label className="space-y-1 sm:col-span-2">
                  <span className="text-[11px] text-zinc-400">Cron Expression (UTC, 5 fields)</span>
                  <input
                    type="text"
                    required
                    value={cronExpression}
                    onChange={(e) => setCronExpression(e.target.value)}
                    placeholder="0 */6 * * *"
                    className="w-full rounded border border-[#2b2b2b] bg-[#111111] px-2.5 py-1.5 font-mono text-xs text-white focus:border-accent focus:outline-none"
                  />
                  <div className="flex flex-wrap gap-1.5 pt-1">
                    {CRON_PRESETS.map((preset) => (
                      <button
                        key={preset.value}
                        type="button"
                        onClick={() => setCronExpression(preset.value)}
                        className="rounded border border-[#2b2b2b] bg-[#141414] px-2 py-0.5 font-mono text-[10px] text-zinc-400 hover:border-zinc-500 hover:text-zinc-200"
                      >
                        {preset.label}
                      </button>
                    ))}
                  </div>
                </label>

                <label className="space-y-1">
                  <span className="text-[11px] text-zinc-400">Timeout (seconds)</span>
                  <input
                    type="number"
                    min={5}
                    max={3600}
                    value={timeoutSeconds}
                    onChange={(e) => setTimeoutSeconds(Number(e.target.value) || 120)}
                    className="w-full rounded border border-[#2b2b2b] bg-[#111111] px-2.5 py-1.5 text-xs text-white focus:border-accent focus:outline-none"
                  />
                </label>
              </div>

              <label className="inline-flex items-center gap-2 text-xs text-zinc-300">
                <input
                  type="checkbox"
                  checked={enabled}
                  onChange={(e) => setEnabled(e.target.checked)}
                  className="accent-accent"
                />
                Enabled
              </label>
            </section>

            {selectedJob && (
              <section className="grid gap-3 rounded border border-[#2b2b2b] bg-[#181818] p-4 text-xs sm:grid-cols-2">
                <div>
                  <div className="text-[10px] uppercase tracking-wider text-zinc-500">Last Run (UTC)</div>
                  <div className="mt-0.5 text-zinc-200">{formatDateTime(selectedJob.lastRunAtUtc)}</div>
                </div>
                <div>
                  <div className="text-[10px] uppercase tracking-wider text-zinc-500">Next Run (UTC)</div>
                  <div className="mt-0.5 text-zinc-200">{formatDateTime(selectedJob.nextRunAtUtc)}</div>
                </div>
                <div>
                  <div className="text-[10px] uppercase tracking-wider text-zinc-500">Last Status / Duration</div>
                  <div className="mt-0.5 text-zinc-200">
                    {selectedJob.isRunning
                      ? 'Running...'
                      : `${selectedJob.lastStatus ?? 'Never'} ${selectedJob.lastDurationMs != null ? `(${selectedJob.lastDurationMs} ms)` : ''}`}
                  </div>
                </div>
                <div>
                  <div className="text-[10px] uppercase tracking-wider text-zinc-500">Total Runs</div>
                  <div className="mt-0.5 text-zinc-200">{selectedJob.runCount}</div>
                </div>
                {selectedJob.lastError && (
                  <div className="rounded bg-rose-500/10 p-2 font-mono text-[11px] text-rose-300 sm:col-span-2">
                    {selectedJob.lastError}
                  </div>
                )}
              </section>
            )}
          </form>
        )}
      </main>
    </div>
  );
}

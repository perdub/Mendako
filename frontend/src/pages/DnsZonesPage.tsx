import { useCallback, useEffect, useMemo, useState } from 'react';
import { ChevronDown, ChevronRight, Globe, Pencil, Plus, RefreshCw, Save, Trash2, X } from 'lucide-react';
import {
  api,
  type DnsRecordDto,
  type DnsRecordKind,
  type DnsZoneDto,
} from '../api/client';

const RECORD_KINDS: DnsRecordKind[] = [
  'A',
  'Aaaa',
  'CName',
  'Txt',
  'Mx',
  'Ns',
  'Ptr',
  'Srv',
  'Caa',
  'InterfaceA',
  'InterfaceAAAA',
  'Svcb',
];

const DEFAULT_RECORD_VALUE: Record<DnsRecordKind, string> = {
  A: '127.0.0.1',
  Aaaa: '::1',
  CName: 'target.example.com',
  Txt: 'hello',
  Mx: 'mail.example.com',
  Ns: 'ns1.example.com',
  Ptr: 'host.example.com',
  Srv: 'service.example.com',
  Caa: 'issue "letsencrypt.org"',
  InterfaceA: 'auto',
  InterfaceAAAA: 'auto',
  Svcb: '. alpn=dot port=853',
};

export function DnsZonesPage() {
  const [zones, setZones] = useState<DnsZoneDto[]>([]);
  const [selectedZoneId, setSelectedZoneId] = useState<string | null>(null);
  const [mobileZonesOpen, setMobileZonesOpen] = useState(false);
  const [loading, setLoading] = useState(false);
  const [status, setStatus] = useState<{ ok: boolean; text: string } | null>(null);

  // Create zone state
  const [newZoneName, setNewZoneName] = useState('');
  const [newZoneNs, setNewZoneNs] = useState('');
  const [newZoneEmail, setNewZoneEmail] = useState('');

  // Zone SOA edit state
  const [editingZone, setEditingZone] = useState(false);
  const [zonePrimaryNs, setZonePrimaryNs] = useState('');
  const [zoneAdminEmail, setZoneAdminEmail] = useState('');
  const [zoneMinTtl, setZoneMinTtl] = useState(60);
  const [zoneEnabled, setZoneEnabled] = useState(true);

  // Record add/edit state
  const [editingRecordId, setEditingRecordId] = useState<string | null>(null);
  const [recName, setRecName] = useState('@');
  const [recType, setRecType] = useState<DnsRecordKind>('InterfaceA');
  const [recValue, setRecValue] = useState('auto');
  const [recTtl, setRecTtl] = useState(60);
  const [recPriority, setRecPriority] = useState(10);
  const [recWeight, setRecWeight] = useState(0);
  const [recPort, setRecPort] = useState(443);
  const [recEnabled, setRecEnabled] = useState(true);

  const loadZones = useCallback(async () => {
    setLoading(true);
    try {
      const list = await api.getDnsZones();
      setZones(list);
      setSelectedZoneId((prev) =>
        prev && list.some((z) => z.id === prev) ? prev : (list[0]?.id ?? null),
      );
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to load DNS zones.',
      });
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void loadZones();
  }, [loadZones]);

  const selectedZone = useMemo(
    () => zones.find((z) => z.id === selectedZoneId) ?? null,
    [zones, selectedZoneId],
  );

  useEffect(() => {
    if (!selectedZone) return;
    setZonePrimaryNs(selectedZone.primaryNs);
    setZoneAdminEmail(selectedZone.adminEmail);
    setZoneMinTtl(selectedZone.minimumTtl);
    setZoneEnabled(selectedZone.enabled);
    setEditingZone(false);
    resetRecordForm();
  }, [selectedZone?.id]);

  const resetRecordForm = () => {
    setEditingRecordId(null);
    setRecName('@');
    setRecType('InterfaceA');
    setRecValue('auto');
    setRecTtl(60);
    setRecPriority(10);
    setRecWeight(0);
    setRecPort(443);
    setRecEnabled(true);
  };

  const handleCreateZone = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!newZoneName.trim()) return;
    setStatus(null);
    try {
      const created = await api.createDnsZone({
        name: newZoneName.trim(),
        primaryNs: newZoneNs.trim() || null,
        adminEmail: newZoneEmail.trim() || null,
        enabled: true,
      });
      setNewZoneName('');
      setNewZoneNs('');
      setNewZoneEmail('');
      await loadZones();
      setSelectedZoneId(created.id);
      setStatus({ ok: true, text: `Zone '${created.name}' created.` });
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to create zone.',
      });
    }
  };

  const handleSaveZoneSettings = async () => {
    if (!selectedZone) return;
    setStatus(null);
    try {
      await api.updateDnsZone(selectedZone.id, {
        name: selectedZone.name,
        primaryNs: zonePrimaryNs.trim() || null,
        adminEmail: zoneAdminEmail.trim() || null,
        minimumTtl: zoneMinTtl,
        enabled: zoneEnabled,
      });
      setEditingZone(false);
      await loadZones();
      setStatus({ ok: true, text: `Updated zone '${selectedZone.name}'.` });
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to update zone.',
      });
    }
  };

  const handleDeleteZone = async (zone: DnsZoneDto) => {
    setStatus(null);
    try {
      await api.deleteDnsZone(zone.id);
      await loadZones();
      setStatus({ ok: true, text: `Deleted zone '${zone.name}'.` });
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to delete zone.',
      });
    }
  };

  const handleSubmitRecord = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!selectedZone) return;
    setStatus(null);
    try {
      const payload = {
        name: recName.trim() || '@',
        type: recType,
        value: recValue.trim() || (recType.startsWith('Interface') ? 'auto' : ''),
        ttl: Number.isFinite(recTtl) ? Math.max(0, recTtl) : 60,
        priority: recPriority,
        weight: recWeight,
        port: recPort,
        enabled: recEnabled,
      };

      if (editingRecordId) {
        await api.updateDnsRecord(selectedZone.id, editingRecordId, payload);
        setStatus({ ok: true, text: 'Record updated.' });
      } else {
        await api.addDnsRecord(selectedZone.id, payload);
        setStatus({ ok: true, text: 'Record added.' });
      }
      resetRecordForm();
      await loadZones();
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to save record.',
      });
    }
  };

  const handleEditRecord = (record: DnsRecordDto) => {
    setEditingRecordId(record.id);
    setRecName(record.name);
    setRecType(record.type);
    setRecValue(record.value);
    setRecTtl(record.ttl);
    setRecPriority(record.priority);
    setRecWeight(record.weight);
    setRecPort(record.port);
    setRecEnabled(record.enabled);
  };

  const handleDeleteRecord = async (record: DnsRecordDto) => {
    if (!selectedZone) return;
    setStatus(null);
    try {
      await api.deleteDnsRecord(selectedZone.id, record.id);
      if (editingRecordId === record.id) {
        resetRecordForm();
      }
      await loadZones();
      setStatus({ ok: true, text: `Deleted ${record.type} record '${record.name}'.` });
    } catch (err) {
      setStatus({
        ok: false,
        text: err instanceof Error ? err.message : 'Failed to delete record.',
      });
    }
  };

  return (
    <div className="flex min-h-0 flex-1 flex-col overflow-hidden bg-[#1e1e1e] text-zinc-200 md:flex-row">
      {/* Mobile collapsible header for zones list */}
      <div className="flex shrink-0 items-center justify-between border-b border-[#2b2b2b] bg-[#181818] px-3 py-2 md:hidden">
        <button
          type="button"
          onClick={() => setMobileZonesOpen((v) => !v)}
          className="flex items-center gap-2 text-xs font-semibold text-white"
        >
          {mobileZonesOpen ? <ChevronDown className="h-3.5 w-3.5" /> : <ChevronRight className="h-3.5 w-3.5" />}
          <Globe className="h-3.5 w-3.5 text-[var(--accent)]" />
          <span>{selectedZone ? selectedZone.name : `Zones (${zones.length})`}</span>
        </button>
        <button
          type="button"
          onClick={() => void loadZones()}
          disabled={loading}
          className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
          title="Reload zones"
        >
          <RefreshCw className={`h-3.5 w-3.5 ${loading ? 'animate-spin' : ''}`} />
        </button>
      </div>

      {/* Left sidebar: zones list */}
      <aside className={`${mobileZonesOpen ? 'flex max-h-80 border-b' : 'hidden'} w-full shrink-0 flex-col border-r border-[#2b2b2b] bg-[#181818] md:flex md:max-h-none md:w-72 md:border-b-0`}>
        <div className="flex items-center justify-between border-b border-[#2b2b2b] px-3 py-2.5">
          <div className="flex items-center gap-2 text-xs font-semibold text-white">
            <Globe className="h-4 w-4 text-[var(--accent)]" />
            Authoritative Zones ({zones.length})
          </div>
          <button
            type="button"
            onClick={() => void loadZones()}
            disabled={loading}
            className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
            title="Reload zones"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${loading ? 'animate-spin' : ''}`} />
          </button>
        </div>

        <form onSubmit={(e) => void handleCreateZone(e)} className="space-y-2 border-b border-[#2b2b2b] p-3">
          <input
            type="text"
            value={newZoneName}
            onChange={(e) => setNewZoneName(e.target.value)}
            placeholder="dns.example.com"
            className="w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
          />
          <div className="grid grid-cols-2 gap-1.5">
            <input
              type="text"
              value={newZoneNs}
              onChange={(e) => setNewZoneNs(e.target.value)}
              placeholder="ns1 (optional)"
              className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 font-mono text-[11px] text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
            />
            <input
              type="text"
              value={newZoneEmail}
              onChange={(e) => setNewZoneEmail(e.target.value)}
              placeholder="hostmaster"
              className="rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 font-mono text-[11px] text-white placeholder-zinc-500 focus:border-[var(--accent)] focus:outline-none"
            />
          </div>
          <button
            type="submit"
            disabled={!newZoneName.trim()}
            className="flex w-full items-center justify-center gap-1.5 rounded bg-[var(--accent)] px-2.5 py-1.5 text-xs font-medium text-[var(--accent-fg)] transition hover:opacity-90 disabled:opacity-40"
          >
            <Plus className="h-3.5 w-3.5" />
            Add Zone
          </button>
        </form>

        <div className="flex-1 overflow-y-auto p-2 space-y-1">
          {zones.length === 0 ? (
            <div className="p-4 text-center text-xs text-zinc-500">
              No DNS zones yet. Add a delegated zone like <span className="font-mono text-zinc-300">dns.example.com</span>.
            </div>
          ) : (
            zones.map((zone) => {
              const active = zone.id === selectedZoneId;
              return (
                  <button
                  key={zone.id}
                  type="button"
                  onClick={() => {
                    setSelectedZoneId(zone.id);
                    setMobileZonesOpen(false);
                  }}
                  className={`flex w-full items-center justify-between rounded border px-2.5 py-2 text-left text-xs transition ${
                    active
                      ? 'border-[var(--accent)] bg-[#232629] text-white'
                      : 'border-transparent bg-[#1e1e1e] text-zinc-300 hover:border-[#3c3c3c]'
                  } ${!zone.enabled ? 'opacity-50' : ''}`}
                >
                  <div className="min-w-0">
                    <div className="truncate font-mono font-medium">{zone.name}</div>
                    <div className="text-[10px] text-zinc-500">
                      {zone.records.length} record{zone.records.length === 1 ? '' : 's'}
                    </div>
                  </div>
                </button>
              );
            })
          )}
        </div>
      </aside>

      {/* Main area: zone SOA details & records */}
      <div className="flex min-w-0 flex-1 flex-col overflow-y-auto p-5">
        {status && (
          <div
            className={`mb-4 rounded border px-3 py-2 font-mono text-xs ${
              status.ok
                ? 'border-[var(--accent)] bg-[#181818] text-white'
                : 'border-red-500/50 bg-red-950/30 text-red-200'
            }`}
          >
            {status.text}
          </div>
        )}

        {!selectedZone ? (
          <div className="flex flex-1 items-center justify-center text-xs text-zinc-500">
            Select or create an authoritative DNS zone to manage records (including wildcard <span className="mx-1 font-mono text-zinc-300">*</span> and dynamic <span className="mx-1 font-mono text-zinc-300">InterfaceA / InterfaceAAAA</span> records).
          </div>
        ) : (
          <div className="space-y-5">
            {/* Zone header + SOA */}
            <section className="rounded border border-[#2b2b2b] bg-[#181818] p-4">
              <div className="flex flex-wrap items-center justify-between gap-3">
                <div>
                  <div className="flex items-center gap-2">
                    <h2 className="font-mono text-base font-semibold text-white">{selectedZone.name}</h2>
                    <span className="rounded bg-[#252526] px-2 py-0.5 font-mono text-[10px] tabular-nums text-zinc-400">
                      SOA Serial {selectedZone.serial}
                    </span>
                  </div>
                  <div className="mt-1 font-mono text-[11px] text-zinc-500">
                    NS: {selectedZone.primaryNs} · RNAME: {selectedZone.adminEmail} · MinTTL: {selectedZone.minimumTtl}s
                  </div>
                </div>

                <div className="flex items-center gap-2">
                  <button
                    type="button"
                    onClick={() => setEditingZone((v) => !v)}
                    className="btn-secondary"
                  >
                    <Pencil className="h-3.5 w-3.5" aria-hidden="true" />
                    Zone SOA
                  </button>
                  <button
                    type="button"
                    onClick={() => void handleDeleteZone(selectedZone)}
                    className="inline-flex items-center gap-1 rounded border border-red-900/50 bg-red-950/20 px-2.5 py-1.5 text-xs text-red-300 transition hover:border-red-500/60 hover:bg-red-950/40"
                  >
                    <Trash2 className="h-3.5 w-3.5" />
                    Delete Zone
                  </button>
                </div>
              </div>

              {editingZone && (
                <div className="mt-4 grid gap-3 border-t border-[#2b2b2b] pt-4 sm:grid-cols-4">
                  <div>
                    <label className="block text-[11px] text-zinc-400">Primary NS</label>
                    <input
                      type="text"
                      value={zonePrimaryNs}
                      onChange={(e) => setZonePrimaryNs(e.target.value)}
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Admin Email / RNAME</label>
                    <input
                      type="text"
                      value={zoneAdminEmail}
                      onChange={(e) => setZoneAdminEmail(e.target.value)}
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                  <div>
                    <label className="block text-[11px] text-zinc-400">Minimum TTL (s)</label>
                    <input
                      type="number"
                      value={zoneMinTtl}
                      onChange={(e) => setZoneMinTtl(Number(e.target.value))}
                      className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs tabular-nums text-white transition focus:border-[var(--accent)] focus:outline-none"
                    />
                  </div>
                  <div className="flex items-end gap-3">
                    <label className="inline-flex cursor-pointer items-center gap-2 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 text-xs text-zinc-200">
                      <input
                        type="checkbox"
                        checked={zoneEnabled}
                        onChange={(e) => setZoneEnabled(e.target.checked)}
                        className="h-3.5 w-3.5 accent-[var(--accent)]"
                      />
                      <span>Active</span>
                    </label>
                    <button
                      type="button"
                      onClick={() => void handleSaveZoneSettings()}
                      className="inline-flex items-center gap-1 rounded bg-[var(--accent)] px-3 py-1.5 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)]"
                    >
                      <Save className="h-3.5 w-3.5" />
                      Save
                    </button>
                  </div>
                </div>
              )}
            </section>

            {/* Add / Edit Record Form */}
            <section className="rounded border border-[#2b2b2b] bg-[#181818] p-4">
              <div className="mb-3 flex items-center justify-between">
                <h3 className="text-xs font-semibold text-white">
                  {editingRecordId ? 'Edit DNS Record' : 'Add DNS Record'}
                </h3>
                {editingRecordId && (
                  <button
                    type="button"
                    onClick={resetRecordForm}
                    className="inline-flex items-center gap-1 text-[11px] text-zinc-400 hover:text-white"
                  >
                    <X className="h-3 w-3" />
                    Cancel edit
                  </button>
                )}
              </div>

              <form onSubmit={(e) => void handleSubmitRecord(e)} className="grid gap-3 md:grid-cols-12">
                <div className="md:col-span-2">
                  <label className="block text-[11px] text-zinc-400">Name (@, *, sub)</label>
                  <input
                    type="text"
                    value={recName}
                    onChange={(e) => setRecName(e.target.value)}
                    placeholder="@"
                    className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>

                <div className="md:col-span-2">
                  <label className="block text-[11px] text-zinc-400">Type</label>
                  <select
                    value={recType}
                    onChange={(e) => {
                      const nextType = e.target.value as DnsRecordKind;
                      setRecType(nextType);
                      if (!editingRecordId) {
                        setRecValue(DEFAULT_RECORD_VALUE[nextType]);
                      }
                    }}
                    className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
                  >
                    {RECORD_KINDS.map((k) => (
                      <option key={k} value={k}>
                        {k}
                      </option>
                    ))}
                  </select>
                </div>

                <div className="md:col-span-4">
                  <label className="block text-[11px] text-zinc-400">
                    {recType === 'InterfaceA' || recType === 'InterfaceAAAA'
                      ? 'Interface (auto, public, or nic name e.g. ens3)'
                      : recType === 'Caa'
                        ? 'Tag + Value (e.g. issue "letsencrypt.org")'
                        : recType === 'Txt'
                          ? 'Value (UTF-8; >255 bytes or "a" "b" auto-chunked)'
                          : 'Value'}
                  </label>
                  <input
                    type="text"
                    value={recValue}
                    onChange={(e) => setRecValue(e.target.value)}
                    placeholder={DEFAULT_RECORD_VALUE[recType]}
                    className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs text-white transition focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>

                <div className="md:col-span-2">
                  <label className="block text-[11px] text-zinc-400">TTL (s)</label>
                  <input
                    type="number"
                    value={recTtl}
                    onChange={(e) => setRecTtl(Number(e.target.value))}
                    className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2.5 py-1.5 font-mono text-xs tabular-nums text-white transition focus:border-[var(--accent)] focus:outline-none"
                  />
                </div>

                <div className="flex items-end gap-2 md:col-span-2">
                  <label className="inline-flex cursor-pointer items-center gap-1.5 rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1.5 text-xs text-zinc-200">
                    <input
                      type="checkbox"
                      checked={recEnabled}
                      onChange={(e) => setRecEnabled(e.target.checked)}
                      className="h-3.5 w-3.5 accent-[var(--accent)]"
                    />
                    <span>Active</span>
                  </label>
                  <button
                    type="submit"
                    className="flex-1 rounded bg-[var(--accent)] px-3 py-1.5 text-xs font-semibold text-[var(--accent-fg)] transition hover:bg-[var(--accent-hover)]"
                  >
                    {editingRecordId ? 'Update' : 'Add'}
                  </button>
                </div>

                {(recType === 'Mx' || recType === 'Srv' || recType === 'Caa' || recType === 'Svcb') && (
                  <div className="md:col-span-12 grid gap-3 sm:grid-cols-3 border-t border-[#2b2b2b] pt-3">
                    <div>
                      <label className="block text-[11px] text-zinc-400">
                        {recType === 'Caa' ? 'Flags (0 or 128)' : 'Priority'}
                      </label>
                      <input
                        type="number"
                        value={recPriority}
                        onChange={(e) => setRecPriority(Number(e.target.value))}
                        className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white"
                      />
                    </div>
                    {recType === 'Srv' && (
                      <>
                        <div>
                          <label className="block text-[11px] text-zinc-400">Weight</label>
                          <input
                            type="number"
                            value={recWeight}
                            onChange={(e) => setRecWeight(Number(e.target.value))}
                            className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white"
                          />
                        </div>
                        <div>
                          <label className="block text-[11px] text-zinc-400">Port</label>
                          <input
                            type="number"
                            value={recPort}
                            onChange={(e) => setRecPort(Number(e.target.value))}
                            className="mt-1 w-full rounded border border-[#3c3c3c] bg-[#1e1e1e] px-2 py-1 font-mono text-xs text-white"
                          />
                        </div>
                      </>
                    )}
                  </div>
                )}
              </form>
            </section>

            {/* Records Table */}
            <section className="overflow-hidden rounded border border-[#2b2b2b] bg-[#181818]">
              <table className="w-full text-left font-mono text-xs">
                <thead className="border-b border-[#2b2b2b] bg-[#141414] text-[11px] text-zinc-400">
                  <tr>
                    <th className="px-3 py-2">Name</th>
                    <th className="px-3 py-2">Type</th>
                    <th className="px-3 py-2">Value</th>
                    <th className="px-3 py-2">TTL</th>
                    <th className="px-3 py-2">Status</th>
                    <th className="px-3 py-2 text-right">Actions</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-[#252526]">
                  {selectedZone.records.length === 0 ? (
                    <tr>
                      <td colSpan={6} className="px-3 py-6 text-center text-zinc-500">
                        No records in this zone yet. Apex SOA/NS are synthesized automatically.
                      </td>
                    </tr>
                  ) : (
                    selectedZone.records.map((rec) => (
                      <tr key={rec.id} className={!rec.enabled ? 'opacity-50 hover:bg-[#1f1f1f]' : 'hover:bg-[#1f1f1f]'}>
                        <td className="px-3 py-2 text-white">
                          <span>{rec.name}</span>
                          {rec.isSystemManaged && (
                            <span className="ml-1.5 rounded bg-amber-500/15 px-1.5 py-0.5 text-[10px] text-amber-300">
                              ACME
                            </span>
                          )}
                        </td>
                        <td className="px-3 py-2 text-[var(--accent)]">{rec.type}</td>
                        <td className="max-w-md truncate px-3 py-2 text-zinc-300" title={rec.value}>
                          {rec.type === 'Mx' ? `${rec.priority} ${rec.value}` : rec.type === 'Srv' ? `${rec.priority} ${rec.weight} ${rec.port} ${rec.value}` : rec.value}
                        </td>
                        <td className="px-3 py-2 tabular-nums text-zinc-400">{rec.ttl}s</td>
                        <td className="px-3 py-2">
                          <span
                            className={`inline-block h-2 w-2 rounded-full ${
                              rec.enabled ? 'bg-emerald-400' : 'bg-zinc-600'
                            }`}
                            title={rec.enabled ? 'Active' : 'Inactive'}
                          />
                        </td>
                        <td className="px-3 py-2 text-right">
                          <div className="inline-flex items-center gap-1">
                            <button
                              type="button"
                              onClick={() => handleEditRecord(rec)}
                              className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-white"
                              title="Edit record"
                            >
                              <Pencil className="h-3.5 w-3.5" />
                            </button>
                            <button
                              type="button"
                              onClick={() => void handleDeleteRecord(rec)}
                              className="rounded p-1 text-zinc-400 hover:bg-[#2a2d2e] hover:text-red-300"
                              title="Delete record"
                            >
                              <Trash2 className="h-3.5 w-3.5" />
                            </button>
                          </div>
                        </td>
                      </tr>
                    ))
                  )}
                </tbody>
              </table>
            </section>
          </div>
        )}
      </div>
    </div>
  );
}

import type { DbTable } from '../api/client';

interface DatabasePageProps {
  tables: DbTable[];
  selectedTable: string | null;
  onSelectTable: (name: string) => void;
}

export function DatabasePage({
  tables,
  selectedTable,
  onSelectTable,
}: DatabasePageProps) {
  const activeDbTable = tables.find((t) => t.name === selectedTable) ?? null;

  return (
    <div className="flex min-h-0 flex-1 bg-[#1e1e1e]">
      <div className="w-56 shrink-0 border-r border-[#2b2b2b] bg-[#181818] p-2">
        <div className="px-2 py-1.5 text-xs font-medium text-zinc-400">
          Tables ({tables.length})
        </div>
        <div className="mt-1 space-y-1">
          {tables.map((t) => (
            <button
              key={t.name}
              type="button"
              onClick={() => onSelectTable(t.name)}
              className={`flex w-full items-center justify-between rounded px-2.5 py-1.5 text-left text-xs transition ${
                selectedTable === t.name
                  ? 'bg-[var(--accent)] font-medium text-[var(--accent-fg)]'
                  : 'text-zinc-400 hover:bg-[#2a2d2e] hover:text-white'
              }`}
            >
              <span className="truncate">{t.name}</span>
              <span className="text-[11px] opacity-70">{t.rows.length}</span>
            </button>
          ))}
        </div>
      </div>

      <div className="min-w-0 flex-1 overflow-auto p-4">
        {!activeDbTable ? (
          <div className="text-xs text-zinc-500">Select a table to inspect rows.</div>
        ) : (
          <div className="overflow-x-auto rounded border border-[#2b2b2b]">
            <table className="w-full border-collapse text-left text-xs">
              <thead className="border-b border-[#2b2b2b] bg-[#181818] text-zinc-300">
                <tr>
                  {activeDbTable.columns.map((col) => (
                    <th key={col} className="px-3 py-2 font-medium">
                      {col}
                    </th>
                  ))}
                </tr>
              </thead>
              <tbody className="divide-y divide-[#2b2b2b]">
                {activeDbTable.rows.length === 0 ? (
                  <tr>
                    <td
                      colSpan={Math.max(activeDbTable.columns.length, 1)}
                      className="px-3 py-4 text-center text-zinc-500"
                    >
                      No rows
                    </td>
                  </tr>
                ) : (
                  activeDbTable.rows.map((row, idx) => (
                    <tr key={idx} className="hover:bg-[#252526]">
                      {activeDbTable.columns.map((col) => (
                        <td key={col} className="px-3 py-2 font-mono text-zinc-200">
                          {row[col] === null || row[col] === undefined
                            ? 'null'
                            : String(row[col])}
                        </td>
                      ))}
                    </tr>
                  ))
                )}
              </tbody>
            </table>
          </div>
        )}
      </div>
    </div>
  );
}

import type { DbTable } from '../api/client';
import { DatabaseTab } from '../components/DatabaseTab';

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
  return (
    <DatabaseTab
      tables={tables}
      selectedTable={selectedTable}
      onSelectTable={onSelectTable}
    />
  );
}

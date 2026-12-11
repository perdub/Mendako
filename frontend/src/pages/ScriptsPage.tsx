import { ScriptsTab } from '../components/ScriptsTab';

interface ScriptsPageProps {
  scripts: string[];
  onCompiled: () => Promise<void>;
}

export function ScriptsPage({ scripts, onCompiled }: ScriptsPageProps) {
  return <ScriptsTab scripts={scripts} onCompiled={onCompiled} />;
}

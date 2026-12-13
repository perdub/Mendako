import type { PipelineGraphDetails, ScriptDescriptor } from '../api/client';
import { PipelineTab } from '../components/pipeline/PipelineTab';
import type { FrontendSettings } from '../settings/storage';

interface DnsPipelinePageProps {
  graph: PipelineGraphDetails | null;
  catalog: ScriptDescriptor[];
  settings: FrontendSettings;
  onApplied: (updated: PipelineGraphDetails) => void;
}

export function DnsPipelinePage({
  graph,
  catalog,
  settings,
  onApplied,
}: DnsPipelinePageProps) {
  return (
    <PipelineTab
      graph={graph}
      catalog={catalog}
      settings={settings}
      onApplied={onApplied}
    />
  );
}

import type { GmScriptMetadata } from './types';

const HEADER_START = '// ==UserScript==';
const HEADER_END = '// ==/UserScript==';

export function createDefaultMetadata(name = 'Mendako Userscript'): GmScriptMetadata {
  return {
    name,
    namespace: 'https://mendako.local/',
    version: '1.0.0',
    description: '',
    author: '',
    match: [],
    include: [],
    exclude: [],
    grant: [],
    require: [],
    runAt: 'document-end',
    rawHeader: '',
  };
}

export function parseUserScriptMetadata(source: string): GmScriptMetadata {
  const meta = createDefaultMetadata('Unnamed Userscript');
  if (!source) return meta;

  const startIdx = source.indexOf(HEADER_START);
  const endIdx = source.indexOf(HEADER_END);
  if (startIdx < 0 || endIdx <= startIdx) return meta;

  const block = source.slice(startIdx, endIdx + HEADER_END.length);
  meta.rawHeader = block;

  const lines = block.split(/\r?\n/);
  for (const line of lines) {
    const m = line.match(/^\s*\/\/\s*@([a-zA-Z-]+)\s+(.+?)\s*$/);
    if (!m) continue;
    const key = m[1].toLowerCase();
    const val = m[2].trim();
    switch (key) {
      case 'name':
        meta.name = val;
        break;
      case 'namespace':
        meta.namespace = val;
        break;
      case 'version':
        meta.version = val;
        break;
      case 'description':
        meta.description = val;
        break;
      case 'author':
        meta.author = val;
        break;
      case 'run-at':
        meta.runAt = val;
        break;
      case 'match':
        meta.match.push(val);
        break;
      case 'include':
        meta.include.push(val);
        break;
      case 'exclude':
        meta.exclude.push(val);
        break;
      case 'grant':
        meta.grant.push(val);
        break;
      case 'require':
        meta.require.push(val);
        break;
      default:
        break;
    }
  }

  return meta;
}

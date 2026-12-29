import { createRequire } from 'node:module';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const require = createRequire(import.meta.url);
const esbuild = require(path.resolve(__dirname, '../node_modules/esbuild'));

const entry = path.resolve(__dirname, 'src/index.ts');
const outfile = path.resolve(__dirname, '../public/vendor/mendako-gm-shim.js');

await esbuild.build({
  entryPoints: [entry],
  bundle: true,
  minify: true,
  format: 'iife',
  platform: 'browser',
  target: ['es2020'],
  outfile,
  banner: {
    js: '/*! Mendako GM_* / GM.* Userscript Shim (compiled from frontend/gm-shim/src) */',
  },
});

console.log(`Built ${outfile}`);

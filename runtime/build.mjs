// Minifies the browser runtime into runtime/dist for Lyn F# (they are in the repository ready-made; Node is for working on Lyn only).
import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { minify } from 'terser';

const here = dirname(fileURLToPath(import.meta.url));
const dist = join(here, 'dist');
const FILES = ['lyn', 'nav', 'hmr', 'blocks', 'fsharp', 'components', 'context', 'live', 'call', 'server'];
const SERVED = new Set(['lyn', 'nav', 'hmr']);
const OPTIONS = { ecma: 2020, compress: { passes: 2 }, mangle: true, format: { comments: false } };

const banner = (name) => `/*! Lyn F# runtime${name === 'lyn' ? '' : ': ' + name} | MIT | (source: runtime/${name}.js) */\n`;

async function min(code, what) {
  try {
    return (await minify(code, OPTIONS)).code;
  } catch (err) {
    throw new Error(`${what}: ${err.message} (line ${err.line}, col ${err.col})`);
  }
}

mkdirSync(dist, { recursive: true });
const manifest = { version: '0.4.0', sources: {} };
const report = [];
for (const name of FILES) {
  const source = readFileSync(join(here, name + '.js'), 'utf8');
  manifest.sources[name + '.js'] = createHash('sha256').update(source).digest('hex');
  const code = (SERVED.has(name) ? banner(name) : '') + (await min(source, name + '.js')) + '\n';
  writeFileSync(join(dist, name + '.js'), code);
  report.push(`${name}.js ${source.length} -> ${code.length} bytes`);
}
manifest.version = createHash('sha256').update(JSON.stringify(manifest.sources)).digest('hex').slice(0, 10);
writeFileSync(join(dist, 'manifest.json'), JSON.stringify(manifest, null, 2) + '\n');
console.log(report.join('\n') + '\nversion ' + manifest.version);

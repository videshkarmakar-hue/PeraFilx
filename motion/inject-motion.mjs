// PeraFlix motion injector
// Usage: node motion/inject-motion.mjs
// Reads motion/perafilx-motion.css and motion/perafilx-motion.js and inlines
// them into every perafilx_*.html screen so each screen still works standalone.

import { readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const root = process.cwd();
const files = readdirSync(root).filter((f) => /^perafilx_.*\.html$/.test(f)).sort();

const css = readFileSync(join(here, 'perafilx-motion.css'), 'utf8').trim();
const js = readFileSync(join(here, 'perafilx-motion.js'), 'utf8').trim();

const styleTag = `<style id="perafilx-motion">\n${css}\n</style>`;
const scriptTag = `<script id="perafilx-motion-script">\n${js}\n</script>`;

let changed = 0;
for (const file of files) {
  let html = readFileSync(file, 'utf8');
  html = html.replace(/<style id="perafilx-motion">[\s\S]*?<\/style>\s*/g, '');
  html = html.replace(/<script id="perafilx-motion-script">[\s\S]*?<\/script>\s*/g, '');
  if (!/<\/head>/i.test(html) || !/<\/body>/i.test(html)) {
    console.warn('SKIP (missing head/body):', file);
    continue;
  }
  html = html.replace(/<\/head>/i, `${styleTag}\n</head>`);
  const lastBody = html.lastIndexOf('</body>');
  html = html.slice(0, lastBody) + `${scriptTag}\n` + html.slice(lastBody);
  writeFileSync(file, html, 'utf8');
  changed += 1;
  console.log('updated', file);
}
console.log(`Done. ${changed}/${files.length} files updated.`);

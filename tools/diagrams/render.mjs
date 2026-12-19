#!/usr/bin/env node
// Renders a BPMN diagram to a high-DPI PNG, optionally painting an execution trace on it.
//
//   node render.mjs <file.bpmn> <out.png> [--trace trace.json] [--title "..."] [--subtitle "..."] [--no-legend]
//
// Trace JSON (written by the .NET integration tests from BpmEngine.GetHistoryAsync):
//   { "useCase", "scenario", "title", "completedElementIds": [], "activeElementIds": [],
//     "takenSequenceFlows": [{ "id"?, "from", "to" }], "incidentElementIds": [] }
import { readFileSync, mkdirSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { parseArgs } from 'node:util';
import { chromium } from 'playwright';

const require = createRequire(import.meta.url);
const here = dirname(fileURLToPath(import.meta.url));
const bpmnJsDist = join(dirname(require.resolve('bpmn-js/package.json')), 'dist');

/** Starts one browser that can render many diagrams. Call close() when done. */
export async function createRenderer({ scale = 2 } = {}) {
  const browser = await chromium.launch();
  const context = await browser.newContext({ deviceScaleFactor: scale, viewport: { width: 1600, height: 1000 } });

  async function render({ bpmnPath, outPath, trace, title, subtitle, legend = true }) {
    const page = await context.newPage();
    try {
      await page.goto(pathToFileURL(join(here, 'page', 'page.html')).href);
      await page.addStyleTag({ path: join(bpmnJsDist, 'assets', 'diagram-js.css') });
      await page.addStyleTag({ path: join(bpmnJsDist, 'assets', 'bpmn-js.css') });
      await page.addScriptTag({ path: join(bpmnJsDist, 'bpmn-viewer.production.min.js') });
      await page.addScriptTag({ path: join(here, 'page', 'render-page.js') });
      const xml = readFileSync(bpmnPath, 'utf8');
      const result = await page.evaluate((args) => window.renderDiagram(args), { xml, trace, title, subtitle, legend });
      if (result.warnings.length) console.warn(`${bpmnPath}: ${result.warnings.join('; ')}`);
      mkdirSync(dirname(resolve(outPath)), { recursive: true });
      await page.locator('#card').screenshot({ path: outPath, omitBackground: true, animations: 'disabled' });
      return result;
    } finally {
      await page.close();
    }
  }

  return { render, close: () => browser.close() };
}

async function main() {
  const { values, positionals } = parseArgs({
    allowPositionals: true,
    options: {
      trace: { type: 'string' },
      title: { type: 'string' },
      subtitle: { type: 'string' },
      'no-legend': { type: 'boolean', default: false },
      scale: { type: 'string', default: '2' },
    },
  });
  if (positionals.length !== 2) {
    console.error('usage: node render.mjs <file.bpmn> <out.png> [--trace trace.json] [--title "..."] [--subtitle "..."] [--no-legend]');
    process.exit(2);
  }
  const [bpmnPath, outPath] = positionals;
  const trace = values.trace ? JSON.parse(readFileSync(values.trace, 'utf8')) : undefined;
  const renderer = await createRenderer({ scale: Number(values.scale) });
  try {
    const r = await renderer.render({ bpmnPath, outPath, trace, title: values.title, subtitle: values.subtitle, legend: !values['no-legend'] });
    console.log(`${outPath} (${r.width}x${r.height} @${values.scale}x)`);
  } finally {
    await renderer.close();
  }
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) {
  main().catch((err) => {
    console.error(err);
    process.exit(1);
  });
}

#!/usr/bin/env node
// Renders every use case (usecases/<id>/<id>.bpmn -> docs/images/<id>.png) and every
// trace in artifacts/traces/*.json (-> docs/images/<useCase>-<scenario>.png).
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRenderer } from './render.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
const usecases = join(root, 'usecases');
const traces = join(root, 'artifacts', 'traces');
const images = join(root, 'docs', 'images');

const renderer = await createRenderer();
let count = 0;
try {
  const ids = readdirSync(usecases, { withFileTypes: true })
    .filter((d) => d.isDirectory() && existsSync(join(usecases, d.name, `${d.name}.bpmn`)))
    .map((d) => d.name)
    .sort();
  for (const id of ids) {
    const out = join(images, `${id}.png`);
    await renderer.render({ bpmnPath: join(usecases, id, `${id}.bpmn`), outPath: out });
    console.log(`rendered ${out}`);
    count++;
  }
  const traceFiles = existsSync(traces) ? readdirSync(traces).filter((f) => f.endsWith('.json')).sort() : [];
  if (!traceFiles.length) console.log(`no traces in ${traces} (run the .NET integration tests or "npm run traces" in tools/validate)`);
  for (const file of traceFiles) {
    const trace = JSON.parse(readFileSync(join(traces, file), 'utf8'));
    const bpmnPath = join(usecases, trace.useCase, `${trace.useCase}.bpmn`);
    if (!existsSync(bpmnPath)) {
      console.warn(`skipping ${file}: no model ${bpmnPath}`);
      continue;
    }
    const out = join(images, `${trace.useCase}-${trace.scenario}.png`);
    await renderer.render({ bpmnPath, outPath: out, trace });
    console.log(`rendered ${out}`);
    count++;
  }
} finally {
  await renderer.close();
}
console.log(`${count} images in ${images}`);

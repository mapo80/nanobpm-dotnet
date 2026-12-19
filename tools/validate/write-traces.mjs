// Runs every scenario and writes its execution trace to artifacts/traces/<useCase>-<scenario>.json,
// in the format the .NET integration tests produce from BpmEngine.GetHistoryAsync. The diagram
// renderer (tools/diagrams) turns each trace into docs/images/<useCase>-<scenario>.png.
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { repoRoot } from './lib/harness.mjs';
import { scenarios, harnessFor } from './scenarios.mjs';

const outDir = process.argv[2] ?? join(repoRoot, 'artifacts', 'traces');
mkdirSync(outDir, { recursive: true });

let written = 0;
for (const s of scenarios) {
  const h = harnessFor(s);
  s.run(h);
  h.capture(s.useCase, s.id, s.title);
  for (const trace of h.captures) {
    const file = join(outDir, `${trace.useCase}-${trace.scenario}.json`);
    writeFileSync(file, JSON.stringify(trace, null, 2) + '\n');
    written++;
  }
}
console.log(`wrote ${written} traces to ${outDir}`);

import { test, describe } from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync, readFileSync, existsSync } from 'node:fs';
import { join } from 'node:path';
import { Harness, usecasesDir, engineBuild } from '../lib/harness.mjs';
import { scenarios, harnessFor } from '../scenarios.mjs';

const useCases = readdirSync(usecasesDir, { withFileTypes: true })
  .filter((d) => d.isDirectory() && existsSync(join(usecasesDir, d.name, `${d.name}.bpmn`)))
  .map((d) => d.name)
  .sort();

describe(`use cases on @nanobpm/engine-wasm ${engineBuild.version} (${engineBuild.commit.slice(0, 8)})`, () => {
  test('every use case folder has at least one scenario', () => {
    assert.ok(useCases.length >= 6, `expected at least 6 use cases, found ${useCases.length}`);
    for (const id of useCases) {
      assert.ok(scenarios.some((s) => s.useCase === id), `${id} has no scenario`);
    }
  });

  for (const id of useCases) {
    describe(id, () => {
      test('deploys', () => {
        new Harness().deployUseCase(id);
      });

      test('has BPMN DI for every flow node and sequence flow', () => {
        const xml = readFileSync(join(usecasesDir, id, `${id}.bpmn`), 'utf8');
        const process = xml.slice(xml.indexOf('<bpmn:process'), xml.indexOf('</bpmn:process>'));
        const ids = [...process.matchAll(/<bpmn:(?!process|documentation|extensionElements|incoming|outgoing|conditionExpression|timeCycle|timeDuration|multiInstance)\w+ id="([^"]+)"/g)]
          .map((m) => m[1])
          .filter((x) => !x.endsWith('_def'));
        for (const elementId of ids) {
          assert.ok(xml.includes(`bpmnElement="${elementId}"`), `${elementId} has no DI`);
        }
      });

      for (const s of scenarios.filter((x) => x.useCase === id)) {
        test(`scenario: ${s.id} - ${s.title}`, () => {
          s.run(harnessFor(s));
        });
      }
    });
  }

  describe('signature-level decision table', () => {
    const cases = [
      [{ documentType: 'notarial-deed', amount: 0 }, 'QUALIFIED'],
      [{ documentType: 'contract', amount: 10000 }, 'QUALIFIED'],
      [{ documentType: 'contract', amount: 9999.99 }, 'ADVANCED'],
      [{ documentType: 'invoice', amount: 1000000 }, 'ADVANCED'],
    ];
    for (const [input, expected] of cases) {
      test(`${JSON.stringify(input)} -> ${expected}`, () => {
        const h = new Harness();
        h.deployUseCase('signature-level');
        const out = JSON.parse(h.engine.evaluateDecision('signature-level', JSON.stringify(input)));
        assert.equal(out.output, expected, JSON.stringify(out));
      });
    }
  });
});

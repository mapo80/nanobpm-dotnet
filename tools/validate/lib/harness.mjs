// A small test harness over @nanobpm/engine-wasm (the nano-bpm engine compiled to
// WebAssembly). It drives one process instance at a time and derives the same
// `history` view the native worker returns (docs/protocol.md, section 4.5).
import { readFileSync, existsSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';

const require = createRequire(import.meta.url);
const pkgDir = dirname(require.resolve('@nanobpm/engine-wasm/build-info'));
const wasm = await import(join(pkgDir, 'lean', 'nanobpmn_engine.js'));
wasm.initSync({ module: readFileSync(join(pkgDir, 'lean', 'nanobpmn_engine_bg.wasm')) });

export const engineBuild = JSON.parse(readFileSync(join(pkgDir, 'build-info.json'), 'utf8'));
export const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..', '..');
export const usecasesDir = join(repoRoot, 'usecases');

export const MINUTE = 60_000;
export const HOUR = 60 * MINUTE;
export const DAY = 24 * HOUR;

const json = (v) => JSON.stringify(v ?? {});

export class Harness {
  constructor() {
    this.engine = new wasm.TestEngine();
    this.instanceKey = null;
    this.captures = [];
  }

  /** Deploys usecases/<id>/<id>.bpmn and, when present, usecases/<id>/<id>.dmn. */
  deployUseCase(id) {
    const dmn = join(usecasesDir, id, `${id}.dmn`);
    if (existsSync(dmn)) this.engine.deploy(readFileSync(dmn, 'utf8'));
    const result = JSON.parse(this.engine.deploy(readFileSync(join(usecasesDir, id, `${id}.bpmn`), 'utf8')));
    assert.deepEqual(result.processIds, [id], `deploying ${id} should yield the process id ${id}`);
    return result;
  }

  start(processId, variables) {
    const snap = JSON.parse(this.engine.createInstance(processId, json(variables)));
    this.instanceKey = snap.created;
    assert.ok(this.instanceKey, 'createInstance returned no instance key');
    return this.instanceKey;
  }

  snapshot() {
    return JSON.parse(this.engine.snapshot());
  }

  instance() {
    return this.snapshot().instances.find((i) => i.key === this.instanceKey);
  }

  variables() {
    return this.instance().variables;
  }

  /** Activates every open job of `type` of the current instance. */
  activate(type, { worker = 'validator', timeoutMs = 5 * MINUTE, max = 50 } = {}) {
    const jobs = JSON.parse(this.engine.activateJobs(type, max, timeoutMs, worker));
    return jobs.filter((j) => j.instanceKey === this.instanceKey);
  }

  /** Activates exactly one job of `type` and returns it. */
  activateOne(type, opts) {
    const jobs = this.activate(type, opts);
    assert.equal(jobs.length, 1, `expected exactly one '${type}' job, got ${jobs.length}`);
    return jobs[0];
  }

  /** Activates the single job of `type` and completes it with `variables`. */
  completeJob(type, variables) {
    const job = this.activateOne(type);
    this.engine.completeJob(job.key, json(variables));
    return job;
  }

  failJob(job, retries, message, retryBackOffMs) {
    this.engine.failJob(job.key, retries, message, null, retryBackOffMs ?? null);
  }

  throwError(job, errorCode, message = '', variables) {
    this.engine.throwError(job.key, errorCode, message, null, variables ? json(variables) : null);
  }

  updateRetries(jobKey, retries) {
    this.engine.updateRetries(jobKey, retries);
  }

  resolveIncident(incidentKey) {
    this.engine.resolveIncident(incidentKey);
  }

  /** Open incidents of the current instance, with the job key taken from the event log. */
  incidents() {
    const raised = new Map(
      JSON.parse(this.engine.events())
        .filter((e) => e.type === 'IncidentRaised')
        .map((e) => [String(e.incident_key), e.job_key == null ? null : String(e.job_key)]),
    );
    return this.snapshot()
      .incidents.filter((i) => String(i.instanceKey) === this.instanceKey)
      .map((i) => ({ ...i, jobKey: raised.get(i.key) ?? null }));
  }

  jobs() {
    return this.snapshot().jobs.filter((j) => j.instanceKey === this.instanceKey);
  }

  /** Open user tasks of the current instance (the wasm snapshot also lists finished ones). */
  userTasks(elementId) {
    return this.snapshot().userTasks.filter(
      (t) => t.instanceKey === this.instanceKey && (!elementId || t.elementId === elementId)
        && t.state !== 'Completed' && t.state !== 'Canceled',
    );
  }

  /** Completes the single open user task on `elementId`. */
  completeUserTask(elementId, variables, { assignee, candidateGroup } = {}) {
    const tasks = this.userTasks(elementId);
    assert.equal(tasks.length, 1, `expected exactly one open '${elementId}' user task, got ${tasks.length}`);
    const [task] = tasks;
    if (assignee !== undefined) assert.equal(task.assignee, assignee, `${elementId} assignee`);
    if (candidateGroup !== undefined) assert.ok(task.candidateGroups.includes(candidateGroup), `${elementId} candidate group ${candidateGroup}`);
    this.engine.completeUserTask(task.key, json(variables));
    return task;
  }

  publishMessage(name, correlationKey, variables, ttlMs = 0) {
    this.engine.publishMessage(name, correlationKey, json(variables), ttlMs, null);
  }

  advance(ms) {
    this.engine.advanceTime(ms);
  }

  timers() {
    return this.snapshot().timers.filter((t) => t.instanceKey === this.instanceKey);
  }

  messageSubscriptions() {
    return this.snapshot().messageSubscriptions.filter((s) => s.instanceKey === this.instanceKey);
  }

  /** The instance history, folded from the event log like the native worker does. */
  history() {
    const key = Number(this.instanceKey);
    const active = new Map();
    const completed = [];
    const flows = [];
    const seen = new Set();
    const incidents = new Map();
    for (const ev of JSON.parse(this.engine.events())) {
      if (ev.instance_key !== key) continue;
      switch (ev.type) {
        case 'ElementActivating':
        case 'ElementActivated':
          if (ev.element_instance_key !== key) active.set(ev.element_instance_key, ev.element_id);
          break;
        case 'ElementCompleted':
          if (ev.element_instance_key !== key) {
            active.delete(ev.element_instance_key);
            completed.push(ev.element_id);
          }
          break;
        case 'ElementTerminated':
          active.delete(ev.element_instance_key);
          break;
        case 'SequenceFlowTaken': {
          const sig = `${ev.flow_id}|${ev.from}|${ev.to}`;
          if (!seen.has(sig)) {
            seen.add(sig);
            flows.push(ev.flow_id ? { id: ev.flow_id, from: ev.from, to: ev.to } : { from: ev.from, to: ev.to });
          }
          break;
        }
        case 'IncidentRaised':
          incidents.set(ev.incident_key, ev.element_id);
          break;
        case 'IncidentResolved':
          incidents.delete(ev.incident_key);
          break;
        case 'ProcessInstanceCompleted':
        case 'ProcessInstanceTerminated':
          active.clear();
          incidents.clear();
          break;
        default:
      }
    }
    return {
      completedElementIds: completed,
      activeElementIds: [...active].sort((a, b) => a[0] - b[0]).map(([, id]) => id),
      takenSequenceFlows: flows,
      incidentElementIds: [...new Set(incidents.values())],
    };
  }

  /** Records the current history as a named trace (written by write-traces.mjs). */
  capture(useCase, scenario, title) {
    this.captures.push({ useCase, scenario, title, ...this.history() });
  }

  // ----- assertions ---------------------------------------------------------

  assertCompletedAt(endEventId) {
    const inst = this.instance();
    assert.equal(inst.state, 'Completed', `instance should be completed, is ${inst.state}`);
    const h = this.history();
    assert.ok(h.completedElementIds.includes(endEventId), `end event ${endEventId} should be completed; completed: ${h.completedElementIds}`);
    assert.deepEqual(h.activeElementIds, []);
    return h;
  }

  assertActive(...elementIds) {
    const inst = this.instance();
    assert.equal(inst.state, 'Active', `instance should be active, is ${inst.state}`);
    assert.deepEqual([...new Set(inst.activeElements.map((e) => e.elementId))].sort(), [...elementIds].sort());
  }

  assertNotCompleted(elementId) {
    assert.ok(!this.history().completedElementIds.includes(elementId), `${elementId} should not have completed`);
  }
}

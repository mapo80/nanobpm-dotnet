/* global BpmnJS */
// Runs inside Chromium. Renders one BPMN diagram with bpmn-js and, optionally,
// paints an execution trace on it. Called by render.mjs through page.evaluate.

const NS = {
  bpmn: 'http://www.omg.org/spec/BPMN/20100524/MODEL',
  bpmndi: 'http://www.omg.org/spec/BPMN/20100524/DI',
  bioc: 'http://bpmn.io/schema/bpmn/biocolor/1.0',
  color: 'http://www.omg.org/spec/BPMN/non-normative/color/1.0',
  xmlns: 'http://www.w3.org/2000/xmlns/',
};

const PALETTE = {
  plain: { stroke: '#1e293b', fill: '#ffffff', taskFill: '#f8fafc' },
  completed: { stroke: '#15803d', fill: '#dcfce7' },
  active: { stroke: '#1d4ed8', fill: '#dbeafe' },
  incident: { stroke: '#b91c1c', fill: '#fee2e2' },
  canceled: { stroke: '#64748b', fill: '#e2e8f0' },
  untouched: { stroke: '#c3cad5', fill: '#ffffff' },
  flowTaken: '#16a34a',
  flowIdle: '#c3cad5',
};

const TASK_TYPES = new Set(['task', 'serviceTask', 'userTask', 'businessRuleTask', 'scriptTask', 'sendTask', 'receiveTask', 'manualTask', 'callActivity', 'subProcess']);

function parseModel(xml) {
  const doc = new DOMParser().parseFromString(xml, 'application/xml');
  const err = doc.querySelector('parsererror');
  if (err) throw new Error('Invalid BPMN XML: ' + err.textContent);
  const nodes = new Map(); // id -> { type, multiInstance, name }
  const flows = new Map(); // id -> { from, to }
  let processName = null;
  let processId = null;
  for (const proc of doc.getElementsByTagNameNS(NS.bpmn, 'process')) {
    processId ??= proc.getAttribute('id');
    processName ??= proc.getAttribute('name');
    for (const el of proc.getElementsByTagNameNS(NS.bpmn, '*')) {
      const id = el.getAttribute('id');
      if (!id) continue;
      if (el.localName === 'sequenceFlow') {
        flows.set(id, { from: el.getAttribute('sourceRef'), to: el.getAttribute('targetRef') });
      } else if (el.parentNode === proc || el.parentNode.localName === 'subProcess') {
        nodes.set(id, {
          type: el.localName,
          multiInstance: el.getElementsByTagNameNS(NS.bpmn, 'multiInstanceLoopCharacteristics').length > 0,
        });
      }
    }
  }
  return { doc, nodes, flows, processName, processId };
}

function computeStates(model, trace) {
  const states = new Map(); // element id -> completed | active | incident
  const counts = new Map();
  for (const id of trace.completedElementIds ?? []) {
    states.set(id, 'completed');
    counts.set(id, (counts.get(id) ?? 0) + 1);
  }
  for (const id of trace.activeElementIds ?? []) states.set(id, 'active');
  for (const id of trace.incidentElementIds ?? []) states.set(id, 'incident');

  const taken = new Set();
  for (const f of trace.takenSequenceFlows ?? []) {
    if (f.id && model.flows.has(f.id)) {
      taken.add(f.id);
      continue;
    }
    for (const [id, def] of model.flows) {
      if (def.from === f.from && def.to === f.to) {
        taken.add(id);
        break;
      }
    }
  }
  // The engine records no SequenceFlowTaken for the flow from an event-based gateway to
  // the event that won the race: infer it from the gateway and the event having run.
  for (const [id, def] of model.flows) {
    if (model.nodes.get(def.from)?.type === 'eventBasedGateway' && states.has(def.from) && states.has(def.to)) taken.add(id);
  }
  // Reached (a taken flow leads to it) but neither completed, active nor in incident:
  // the element was canceled, e.g. by an interrupting boundary event.
  // A joining gateway that holds some of its tokens has not been activated yet: show it waiting.
  for (const id of taken) {
    const to = model.flows.get(id).to;
    if (states.has(to)) continue;
    const type = model.nodes.get(to)?.type;
    states.set(to, type === 'parallelGateway' || type === 'inclusiveGateway' ? 'active' : 'canceled');
  }
  // A multi-instance activity completes once per instance plus once for its body.
  for (const [id, n] of counts) {
    const node = model.nodes.get(id);
    if (node?.multiInstance && states.get(id) === 'completed') counts.set(id, n - 1);
  }
  return { states, counts, taken, present: new Set(states.values()) };
}

function paint(model, view) {
  const { doc } = model;
  doc.documentElement.setAttributeNS(NS.xmlns, 'xmlns:bioc', NS.bioc);
  doc.documentElement.setAttributeNS(NS.xmlns, 'xmlns:color', NS.color);
  for (const shape of doc.getElementsByTagNameNS(NS.bpmndi, 'BPMNShape')) {
    const id = shape.getAttribute('bpmnElement');
    const node = model.nodes.get(id);
    if (!node) continue;
    let colors;
    if (!view) {
      colors = { stroke: PALETTE.plain.stroke, fill: TASK_TYPES.has(node.type) ? PALETTE.plain.taskFill : PALETTE.plain.fill };
    } else {
      colors = PALETTE[view.states.get(id) ?? 'untouched'];
    }
    shape.setAttributeNS(NS.bioc, 'bioc:stroke', colors.stroke);
    shape.setAttributeNS(NS.bioc, 'bioc:fill', colors.fill);
  }
  for (const edge of doc.getElementsByTagNameNS(NS.bpmndi, 'BPMNEdge')) {
    const id = edge.getAttribute('bpmnElement');
    if (!model.flows.has(id)) continue;
    const stroke = !view ? PALETTE.plain.stroke : view.taken.has(id) ? PALETTE.flowTaken : PALETTE.flowIdle;
    edge.setAttributeNS(NS.bioc, 'bioc:stroke', stroke);
  }
  return new XMLSerializer().serializeToString(doc);
}

function halo(gfx, element) {
  const svgNS = 'http://www.w3.org/2000/svg';
  const off = 7;
  let shape;
  const t = element.type.replace('bpmn:', '');
  if (t.endsWith('Event')) {
    shape = document.createElementNS(svgNS, 'circle');
    shape.setAttribute('cx', element.width / 2);
    shape.setAttribute('cy', element.height / 2);
    shape.setAttribute('r', element.width / 2 + off - 1);
  } else if (t.endsWith('Gateway')) {
    shape = document.createElementNS(svgNS, 'polygon');
    const w = element.width, h = element.height, o = off + 2;
    shape.setAttribute('points', `${w / 2},${-o} ${w + o},${h / 2} ${w / 2},${h + o} ${-o},${h / 2}`);
  } else {
    shape = document.createElementNS(svgNS, 'rect');
    shape.setAttribute('x', -off);
    shape.setAttribute('y', -off);
    shape.setAttribute('width', element.width + off * 2);
    shape.setAttribute('height', element.height + off * 2);
    shape.setAttribute('rx', 14);
  }
  shape.setAttribute('class', 'nb-halo');
  gfx.insertBefore(shape, gfx.firstChild);
}

window.renderDiagram = async function renderDiagram({ xml, trace, title, subtitle, legend }) {
  const model = parseModel(xml);
  const view = trace ? computeStates(model, trace) : null;
  const painted = paint(model, view);

  const esc = (v) => String(v).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);
  const name = model.processName || model.processId;
  document.getElementById('title').textContent = title || (trace && trace.title) || name;
  document.getElementById('subtitle').innerHTML = subtitle != null ? esc(subtitle)
    : trace ? `${esc(name)} &middot; scenario <code>${esc(trace.scenario ?? 'trace')}</code>`
    : `BPMN process <code>${esc(model.processId)}</code>`;
  document.getElementById('legend').style.display = legend && view ? 'flex' : 'none';
  for (const item of document.querySelectorAll('#legend [data-optional]')) {
    item.style.display = view && view.present.has(item.dataset.optional) ? '' : 'none';
  }
  document.getElementById('card').classList.toggle('with-trace', !!view);

  const container = document.getElementById('canvas');
  const viewer = new BpmnJS({
    container,
    bpmnRenderer: { defaultStrokeColor: PALETTE.plain.stroke, defaultFillColor: '#ffffff' },
    textRenderer: {
      defaultStyle: { fontFamily: '"Helvetica Neue", Helvetica, Arial, sans-serif', fontSize: 12, lineHeight: 1.2 },
      externalStyle: { fontSize: 11.5, lineHeight: 1.2 },
    },
  });
  const { warnings } = await viewer.importXML(painted);
  const canvas = viewer.get('canvas');
  const registry = viewer.get('elementRegistry');
  const overlays = viewer.get('overlays');

  if (view) {
    for (const el of registry.getAll()) {
      if (el.type === 'label' || el.type === 'bpmn:Process') continue;
      const id = el.id;
      if (el.waypoints) {
        canvas.addMarker(id, view.taken.has(id) ? 'nb-flow-taken' : 'nb-flow-idle');
        if (el.label) canvas.addMarker(el.label, view.taken.has(id) ? 'nb-label' : 'nb-label-idle');
        continue;
      }
      const state = view.states.get(id) ?? 'untouched';
      canvas.addMarker(id, 'nb-' + state);
      if (el.label) canvas.addMarker(el.label, state === 'untouched' ? 'nb-label-idle' : 'nb-label');
      if (state === 'active' || state === 'incident') halo(canvas.getGraphics(id), el);
      const small = el.type.endsWith('Event') || el.type.endsWith('Gateway');
      const pos = small ? { top: -12, right: 6 } : { top: -11, right: 14 };
      if (state === 'incident') {
        overlays.add(id, { position: { top: -12, right: 12 }, html: '<div class="nb-badge nb-badge-incident">!</div>' });
      } else if (state === 'canceled') {
        overlays.add(id, { position: small ? pos : { bottom: -9, left: -10 }, html: '<div class="nb-badge nb-badge-canceled">canceled</div>' });
      } else {
        const n = view.counts.get(id) ?? 0;
        const multi = model.nodes.get(id)?.multiInstance;
        if (state === 'active' && multi && n > 0) {
          overlays.add(id, { position: pos, html: `<div class="nb-badge nb-badge-count">${n} done</div>` });
        } else if (n > 1) {
          overlays.add(id, { position: pos, html: `<div class="nb-badge nb-badge-count">&times;${n}</div>` });
        }
      }
    }
  }

  // Crop to the diagram: size the canvas to the drawing plus padding at zoom 1.
  const pad = 30;
  const bbox = canvas.getActiveLayer().getBBox();
  const width = Math.ceil(bbox.width + pad * 2);
  const height = Math.ceil(bbox.height + pad * 2);
  container.style.width = width + 'px';
  container.style.height = height + 'px';
  canvas.resized();
  canvas.viewbox({ x: bbox.x - pad, y: bbox.y - pad, width, height });

  return { warnings: warnings.map((w) => String(w.message ?? w)), width, height };
};

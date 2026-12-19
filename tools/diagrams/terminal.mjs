#!/usr/bin/env node
// terminal.mjs: renders captured console output as a terminal-window PNG (for the README).
//
// Usage:
//   node terminal.mjs <output.txt> <image.png> [--command "dotnet run ..."] [--title "..."] [--scale 2]
//
// Example (from the repository root):
//   dotnet run --project samples/SignatureRoom > /tmp/sample.txt
//   node tools/diagrams/terminal.mjs /tmp/sample.txt docs/images/sample-output.png \
//     --command "dotnet run --project samples/SignatureRoom"
//
// Lines shaped like the SignatureRoom log ("  123 ms  source  message") get a coloured source
// column; "== title ==" lines become section headings. Anything else is printed as is.
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { chromium } from 'playwright';

function parseArgs(argv) {
  const positional = [];
  const options = { command: '', title: 'Terminal', scale: 2 };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--command') options.command = argv[++i] ?? '';
    else if (a === '--title') options.title = argv[++i] ?? '';
    else if (a === '--scale') options.scale = Number(argv[++i] ?? 2);
    else positional.push(a);
  }
  if (positional.length !== 2) {
    console.error('usage: node terminal.mjs <output.txt> <image.png> [--command "..."] [--title "..."] [--scale 2]');
    process.exit(1);
  }
  return { input: resolve(positional[0]), output: resolve(positional[1]), ...options };
}

const escape = (s) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');

// Source column colours (GitHub dark palette).
const SOURCE_COLOURS = {
  app: '#8b949e',
  engine: '#58a6ff',
  worker: '#d2a8ff',
  inbox: '#e3b341',
  user: '#3fb950',
  crash: '#f85149',
};

function renderLine(line) {
  const heading = /^== (.*) ==$/.exec(line);
  if (heading) return `<div class="heading">${escape(heading[1])}</div>`;
  const log = /^(\s*\d+ ms)(\s+)(\S+)(\s+)(.*)$/.exec(line);
  if (log) {
    const [, time, gap1, source, gap2, message] = log;
    const colour = SOURCE_COLOURS[source] ?? '#c9d1d9';
    const msg = escape(message)
      .replace(/\b(Completed|True)\b/g, '<span class="ok">$1</span>')
      .replace(/(&gt;)/g, '<span class="dim">$1</span>');
    return `<div><span class="dim">${escape(time)}</span>${gap1}<span style="color:${colour};font-weight:600">${escape(source)}</span>${gap2}${msg}</div>`;
  }
  return `<div>${escape(line) || '&nbsp;'}</div>`;
}

function page(text, command, title) {
  const lines = text.replace(/\r\n/g, '\n').replace(/\n+$/, '').split('\n');
  const body = lines.map(renderLine).join(''); // no text between the line <div>s: this is a <pre>
  const prompt = command
    ? `<div><span class="prompt">$</span> <span class="cmd">${escape(command)}</span></div>`
    : '';
  return `<!DOCTYPE html>
<html><head><meta charset="utf-8"><style>
  html, body { margin: 0; padding: 0; background: transparent; }
  body { padding: 24px; display: inline-block; }
  .window { background: #0d1117; border: 1px solid #30363d; border-radius: 12px; overflow: hidden;
            box-shadow: 0 12px 32px rgba(1, 4, 9, 0.35); display: inline-block; }
  .bar { background: #161b22; border-bottom: 1px solid #30363d; height: 38px; display: flex;
         align-items: center; padding: 0 14px; position: relative; }
  .dot { width: 12px; height: 12px; border-radius: 50%; margin-right: 8px; }
  .title { position: absolute; left: 0; right: 0; text-align: center; color: #8b949e;
           font: 500 13px -apple-system, BlinkMacSystemFont, "Segoe UI", Helvetica, Arial, sans-serif; }
  pre { margin: 0; padding: 18px 22px 22px; color: #c9d1d9; white-space: pre;
        font: 13.5px/1.6 "SF Mono", Menlo, Consolas, "Liberation Mono", monospace; }
  .dim { color: #6e7681; }
  .ok { color: #3fb950; font-weight: 600; }
  .heading { color: #79c0ff; font-weight: 700; margin-top: 6px; }
  .prompt { color: #3fb950; font-weight: 700; }
  .cmd { color: #e6edf3; }
</style></head>
<body><div class="window" id="window">
  <div class="bar">
    <span class="dot" style="background:#ff5f57"></span>
    <span class="dot" style="background:#febc2e"></span>
    <span class="dot" style="background:#28c840"></span>
    <span class="title">${escape(title)}</span>
  </div>
  <pre>${prompt}${body}</pre>
</div></body></html>`;
}

const args = parseArgs(process.argv.slice(2));
const html = page(readFileSync(args.input, 'utf8'), args.command, args.title);
const browser = await chromium.launch();
try {
  const context = await browser.newContext({ deviceScaleFactor: args.scale, viewport: { width: 2400, height: 1200 } });
  const p = await context.newPage();
  await p.setContent(html, { waitUntil: 'load' });
  await p.locator('#window').screenshot({ path: args.output, omitBackground: true });
  console.log(`wrote ${args.output}`);
} finally {
  await browser.close();
}

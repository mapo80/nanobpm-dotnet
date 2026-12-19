# Worker protocol (v1)

`nanobpm_worker` is a native executable built from `native/` on top of the
nano-bpm `engine-core` crate. The .NET library starts **one** worker process per
`BpmEngine` and talks to it over the process's standard streams. This document is
the contract between the two sides: both implementations and both test suites
are written against it.

## 1. Transport

- **stdin**: requests from the host (the .NET library) to the worker.
- **stdout**: responses from the worker to the host. Nothing else is ever written
  to stdout.
- **stderr**: free-form diagnostic text (logs, panics). The host keeps the last
  64 KiB for error messages and never parses it.

Every message is a **frame**: a 4-byte little-endian unsigned length followed by
that many bytes of UTF-8 JSON (one JSON object per frame). The largest frame
either side accepts is 256 MiB (`268435456`); a larger length is a protocol
error.

The host sends one request and waits for its response before sending the next
(the engine is a single-writer state machine, so there is nothing to pipeline).
The worker processes requests strictly in order.

End of input (stdin closed) means "shut down": the worker exits with code 0.

## 2. Envelopes

Request:

```json
{ "id": 7, "op": "createInstance", "now": 1766150000000, "args": { ... } }
```

| Field | Type | Meaning |
|---|---|---|
| `id` | integer | Chosen by the host, echoed in the response. Increasing. |
| `op` | string | Operation name (section 4). |
| `now` | integer, optional | Host wall clock, Unix epoch **milliseconds**. When present the worker first advances its clock to `max(clock, now)` (the clock never moves backwards), then runs the operation. Omitted: the clock is unchanged. |
| `args` | object, optional | Operation arguments. Omitted = `{}`. |

Success response:

```json
{ "id": 7, "ok": true, "result": { ... }, "records": [ "<journal line>", ... ] }
```

Failure response:

```json
{ "id": 7, "ok": false, "error": { "code": "REJECTED", "message": "..." } }
```

| Field | Meaning |
|---|---|
| `result` | Operation-specific payload (section 4). Always an object (possibly `{}`). |
| `records` | The journal records produced by this request, in order, each a journal line as defined in section 3. Omitted or empty when the request produced no events. **Only present on success.** |
| `error.code` | One of the codes in section 5. |
| `error.message` | Human-readable detail. |

`id` must be an integer and `now` a non-negative integer (otherwise
`BAD_REQUEST`). When the frame is not JSON or its `id` cannot be read, the
failure response carries `"id": null`.

A failed request produces **no** events: the worker applies an engine command
and, if the engine rejects it, the engine state is unchanged. When one request
applies several engine commands (for example `tick` = `TriggerTimers` +
`ExpireJobs`), the records of the commands that succeeded are still returned in
`records` even if a later command fails, and the response is then
`ok: true` with `result.warnings` listing the failures. A request that fails
before applying anything returns `ok: false`.

All entity keys (instance, job, user task, incident, timer, …) are sent as
**decimal strings** in both directions, never as JSON numbers.

Variables are always a JSON **object** (`{ "name": value }`); `null`/omitted
means `{}`.

## 3. Journal records and sequence numbers

The worker numbers every event it emits with a sequence number `seq`, starting
at 1 and increasing by 1, and stamps it with the clock `now` at which it was
applied. Each record is one JSON object on a single line (no trailing newline):

```json
{"seq":42,"now":1766150000000,"event":{"JobCompleted":{"job_key":14,"instance_key":9,...}}}
```

`event` is exactly the text engine-core's
`nanobpmn_engine_core::encode_record_json(&event, None)` returns (the engine's own
journal encoding of the event); on `restore` the worker decodes it with
`decode_record_json`. (engine-core's encoder takes only the event and an
optional operation reference, so `seq` and `now` live in this envelope.) The
host treats records as **opaque strings** plus the `seq` it reads from them
(`JSON field "seq"`), and persists them in a journal in `seq` order.

The journal is the source of truth. On start, the host feeds the whole journal
back with `restore` (section 4.2); the worker rebuilds the engine with
`Engine::replay` and continues numbering from the last `seq`.

## 4. Operations

`args` and `result` field names are camelCase. "Snapshot entities" (4.6) are
shared shapes.

### 4.1 `hello`

First request after start. No args.

```json
{ "protocol": 1, "workerVersion": "0.1.0", "engineRevision": "e757be72a59c…", "seq": 0, "clock": 0 }
```

`seq` is the last sequence number (0 for a fresh engine), `clock` the worker clock.

### 4.2 `restore`

Rebuild the engine from journal records. Valid only while the engine has
emitted no events and no previous `restore` finished (otherwise `INVALID_STATE`).
Large journals are sent in several requests:

args: `{ "records": ["<line>", ...], "final": false }` … then a last request with
`"final": true` (its `records` may be empty).

The worker buffers the records; on `final: true` it checks that the `seq` values
are exactly `1..n` in order (`INVALID_ARGUMENT` otherwise), decodes them with
`decode_record_json` (`INVALID_ARGUMENT` on a bad line), runs `Engine::replay`,
lifts the fan-out bounds as `Engine::new_unbounded_fanout` does, sets its clock to
the `now` of the last record (or keeps a later clock, e.g. one set by the
request's own `now`: the clock never moves backwards) and its `seq` to `n`. A
failed final `restore` discards the buffered records and may be retried.

result (non-final): `{ "buffered": <count so far> }`;
result (final): `{ "seq": n, "clock": <ms> }`. `restore` itself returns no `records`.

### 4.3 Deployment

**`deploy`** args `{ "xml": "<bpmn or dmn xml>", "name": "order.bpmn" }` (`name` optional, used only in messages).

BPMN is parsed with `bpmn::parse_bpmn` and deployed with
`Command::DeployResources`; a document without a BPMN process falls back to the
DMN parser (`dmn::parse_dmn` + `Command::DeployDecisionRequirements`). Parse
failure: `PARSE_ERROR`.

result:

```json
{ "processes": [ { "bpmnProcessId": "signing", "version": 1, "processDefinitionKey": "2251799813685249" } ],
  "decisions": [ { "decisionId": "risk", "version": 1, "decisionKey": "…" } ] }
```

### 4.4 Commands

| op | args | result |
|---|---|---|
| `createInstance` | `bpmnProcessId`, `variables?`, `version?` (int), `businessId?`, `tags?` (string[]) | `{ "instanceKey", "bpmnProcessId", "version", "processDefinitionKey" }` |
| `cancelInstance` | `instanceKey` | `{}` |
| `activateJobs` | `type`, `worker`, `maxJobs` (int ≥ 1), `timeoutMs` (int > 0) | `{ "jobs": [ActivatedJob…] }` — only the jobs activated by this request |
| `completeJob` | `jobKey`, `variables?` | `{}` |
| `failJob` | `jobKey`, `retries` (int), `errorMessage`, `retryBackOffMs?` (int), `variables?` | `{}` |
| `throwError` | `jobKey`, `errorCode`, `errorMessage?`, `variables?` | `{}` |
| `updateJobRetries` | `jobKey`, `retries` | `{}` |
| `completeUserTask` | `userTaskKey`, `variables?` | `{}` |
| `assignUserTask` | `userTaskKey`, `assignee`, `allowOverride` (bool, default false) | `{}` |
| `unassignUserTask` | `userTaskKey` | `{}` |
| `publishMessage` | `name`, `correlationKey` (string, may be ""), `variables?`, `timeToLiveMs?` (int, default 0 = no buffering), `messageId?` | `{}` |
| `broadcastSignal` | `name`, `variables?` | `{}` |
| `setVariables` | `scopeKey` (instance or element-instance key), `variables`, `local` (bool, default false) | `{}` |
| `resolveIncident` | `incidentKey` | `{}` |
| `evaluateDecision` | `decisionId`, `variables?` | `{ "decisionId", "decisionKey", "output": <json>, "failure": string \| null }` — see below |
| `tick` | — | `{ "warnings": [string…] }` — applies `TriggerTimers { now: clock }` then `ExpireJobs { now: clock }` |

`evaluateDecision`: the engine records every evaluation, a failed one too (for
example a `UNIQUE` hit policy with two matching rules), as a journal event.
A failed evaluation is therefore **not** an error response: it is `ok: true`
with `records`, `"output": null` and `failure` carrying the engine's message
(`failure` is `null` on success). The host journals the records and then
reports the failure to its caller. An unknown `decisionId` is `NOT_FOUND`
(nothing is recorded).

`failJob` `variables` are set **locally** on the task's element instance
(Zeebe semantics): the instance does not see them, the job's next activation
does.

`completeJob`, `failJob` and `throwError` act on a job that is **activated**
(`activateJobs`). A job that is not activated is rejected by the engine
(`REJECTED`); the worker does not activate it implicitly. Lease tokens are not
used (`with_lease = false`).

`ActivatedJob`:

```json
{ "key": "…", "type": "sign-document", "instanceKey": "…", "elementInstanceKey": "…",
  "elementId": "SignTask", "bpmnProcessId": "signing", "processDefinitionKey": "…",
  "processDefinitionVersion": 1, "worker": "w1", "retries": 3, "deadline": 1766150030000,
  "customHeaders": { "k": "v" }, "variables": { … }, "businessId": null, "tags": [] }
```

### 4.5 Queries (no events)

| op | args | result |
|---|---|---|
| `snapshot` | — | `Snapshot` (4.6) |
| `getInstance` | `instanceKey` | `{ "instance": Instance \| null }` |
| `history` | `instanceKey` | `{ "completedElementIds": [..], "activeElementIds": [..], "takenSequenceFlows": [{ "id"?, "from", "to" }], "incidentElementIds": [..] }` — derived from the worker's in-memory event log (including replayed records) for that instance and its child scopes; see below. Unknown instance: `NOT_FOUND` |
| `stats` | — | `{ "seq", "clock", "instances", "activeInstances", "jobs", "userTasks", "timers", "incidents" }` |

`history` details: the worker folds every applied or replayed event into a
per-instance history, so a restored worker answers exactly like the one that
ran the instance. Embedded sub-processes and multi-instance bodies belong to
their process instance and are included; a call activity's child process
instance has its own history. `completedElementIds` lists flow elements in
completion order and may repeat an id (loops, multi-instance: each inner
instance and the body itself complete). `activeElementIds` are the elements
holding a live token, without duplicates. `takenSequenceFlows` lists each
distinct flow once, in first-taken order; `id` is the BPMN `sequenceFlow` id.
`id` is omitted when the engine does not record it: the flow from an
event-based gateway to the catch event that fired (the engine activates that
catch directly, with no flow event) and a model flow without an id. `incidentElementIds`
are the elements with an **open** incident (resolved ones are dropped). The
process element itself never appears.

### 4.6 Snapshot entities

```json
{
  "clock": 1766150000000, "seq": 42,
  "instances":   [ { "key", "bpmnProcessId", "version", "processDefinitionKey",
                     "state": "ACTIVE|COMPLETED|CANCELED|INCIDENT", "businessId", "tags": [..],
                     "parentInstanceKey", "createdAt", "activeElementIds": [..], "variables": { … } } ],
  "jobs":        [ { "key", "type", "instanceKey", "elementInstanceKey", "elementId",
                     "state": "CREATED|ACTIVATED|FAILED|ERROR_THROWN", "retries", "worker", "deadline", "errorMessage" } ],
  "userTasks":   [ { "key", "instanceKey", "elementInstanceKey", "elementId", "bpmnProcessId", "name",
                     "state": "CREATED", "assignee", "candidateGroups": [..], "candidateUsers": [..],
                     "dueDate", "followUpDate", "priority", "formKey", "createdAt", "variables": { … } } ],
  "incidents":   [ { "key", "instanceKey", "elementInstanceKey", "elementId", "jobKey", "type", "message", "createdAt" } ],
  "timers":      [ { "key", "instanceKey", "elementInstanceKey", "elementId", "dueAt" } ],
  "messageSubscriptions": [ { "key", "instanceKey", "elementInstanceKey", "elementId", "messageName", "correlationKey" } ],
  "signalSubscriptions":  [ { "key", "instanceKey", "elementInstanceKey", "elementId", "signalName" } ]
}
```

Optional string fields that have no value are `null` (not omitted). The snapshot
lists live entities only: completed or canceled instances appear in `instances`
with their final `state` (the engine keeps completed instances until it evicts
them); completed jobs and user tasks are not listed. `userTasks[].variables` are
the variables visible from the task's scope.

Field notes (all entities are ordered by key):

- `instances[].state`: an active instance with an open incident is `INCIDENT`.
  Two more values exist in the engine but cannot be reached through this
  protocol: `CANCELING` (cancel waiting on user-task listeners) and
  `SUSPENDED`. `activeElementIds` has no duplicates. `variables` are the root
  scope variables; the engine drops the variables of a finished instance, so
  for `COMPLETED`/`CANCELED` instances the worker reports the last root
  variables derived from the event log. `parentInstanceKey` is the calling
  instance for a call-activity child, else `null`. `createdAt` is the clock at
  creation (ms). `getInstance` returns the same shape.
- `jobs[].state`: `CREATED` (activatable, possibly waiting for a retry
  back-off), `ACTIVATED`, `FAILED` (no retries left, an incident is open),
  `ERROR_THROWN` (an uncaught `throwError`, an incident is open).
  `deadline` is the lock expiry (ms) or `null`; `errorMessage` the last
  failure message or `null`.
- `userTasks[].name` is the BPMN element's `name` attribute (`null` when
  absent); `formKey` the linked deployed form or `null`. Only `CREATED` tasks
  are listed.
- `incidents[].type` uses Zeebe's error types: `JOB_NO_RETRIES`,
  `CONDITION_ERROR` (no outgoing flow matched), `EXTRACT_VALUE_ERROR`
  (expression failure), `UNHANDLED_ERROR_EVENT`, `DECISION_EVALUATION_ERROR`,
  `CALLED_ELEMENT_ERROR`, `IO_MAPPING_ERROR`, plus the nano-specific
  `VARIABLES_LOST` and `STEP_BUDGET_EXCEEDED`. Only open incidents are listed.
- `timers[].elementId`, `messageSubscriptions[].elementId` and
  `signalSubscriptions[].elementId` name the **event** element (the boundary
  event for a boundary timer/message, the catch event otherwise);
  `elementInstanceKey` is the element instance the token waits on (for a
  boundary event, the activity it is attached to).

### 4.7 `shutdown`

No args, result `{}`. The worker answers, then exits with code 0.

## 5. Error codes

| code | When |
|---|---|
| `BAD_REQUEST` | Frame is not a JSON object, `op` missing, unknown `op`, missing/invalid argument type. |
| `INVALID_ARGUMENT` | Well-formed but invalid value (bad key string, variables not an object, bad restore journal). |
| `PARSE_ERROR` | BPMN/DMN XML could not be parsed. |
| `NOT_FOUND` | The engine reports an unknown key / process id / decision id. |
| `REJECTED` | The engine rejected the command for any other reason (wrong state, already completed…). `message` carries the engine's text. |
| `INVALID_STATE` | Operation not allowed now (e.g. `restore` after events). |
| `INTERNAL` | Unexpected failure (a caught panic). The worker stays alive; the host should treat engine state as suspect and restart it. |

The worker maps `EngineError` variants to `NOT_FOUND` / `REJECTED` as closely as
the engine's error type allows; when unsure it uses `REJECTED`. Concretely,
`NOT_FOUND` is every variant engine-core classifies as not found (unknown
job, user task, incident, instance, decision, …) plus `ProcessNotFound`
(unknown `bpmnProcessId` or `version` in `createInstance`) and `ScopeNotFound`
(unknown `scopeKey` in `setVariables`). Note that the engine reports an
instance that already finished as not found for `cancelInstance`.

## 6. Worker exit codes and flags

- `0`: clean shutdown (stdin EOF or `shutdown`).
- `2`: protocol violation it cannot recover from (truncated frame, frame too large).
- `101`: Rust panic outside a request (should not happen).

Command line: `nanobpm_worker [--version]`. `--version` prints
`nanobpm_worker <workerVersion> (engine <engineRevision>)` and exits 0. No
other flags; configuration travels in requests.

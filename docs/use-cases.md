# Use cases

Seven real-world BPMN models from a document e-signature platform (a
"signature room"). They are the fixtures of the .NET integration tests and the
pictures of the README. Each model lives in `usecases/<id>/<id>.bpmn` (plus
`<id>.dmn` for `signature-level`), carries full BPMN DI, and opens in Camunda
Modeler (Camunda 8 / Zeebe extension elements).

This document is the **specification of the integration tests**: every id,
job type, variable, error code, message, correlation key and timer below is
exact. Every scenario has already been run end to end against the real engine
(nano-bpm compiled to WebAssembly, `@nanobpm/engine-wasm` 0.25.0) by
`tools/validate` (`npm test`), so a C# test that follows the steps must pass.

| # | Use case | Process id | Highlights |
|---|---|---|---|
| 1 | [Document signing](#1-document-signing) | `document-signing` | service + user tasks, candidate group, assignee expression, exclusive gateway, task headers |
| 2 | [Parallel approval](#2-parallel-approval) | `parallel-approval` | parallel split and join, condition on two variables |
| 3 | [Signing deadline](#3-signing-deadline) | `signing-deadline` | non-interrupting timer cycle, interrupting timer duration |
| 4 | [Identity-card callback](#4-identity-card-callback) | `cie-callback` | event-based gateway, message catch with correlation key, timer catch |
| 5 | [Multiple signers](#5-multiple-signers) | `multi-signer` | parallel multi-instance user task, output collection |
| 6 | [Certificate validation](#6-certificate-validation) | `certificate-validation` | error boundary event, loop back, job retries, incident and its resolution |
| 7 | [Signature level](#7-signature-level) | `signature-level` | business rule task with a DMN decision table, decision incident |

## Conventions

- **Job types** are shared across models: the same worker can serve
  `prepare-document`, `seal-document` and `notify-rejection` in every process.
  Every service task has `retries="3"`.
- **User tasks** are Camunda native user tasks (`<zeebe:userTask />`) and are
  completed with `CompleteUserTaskAsync`. "Assignee" and "candidate group" are
  what `GetUserTasksAsync` must report.
- **Timers** are relative to the instance's start. Tests use a
  `FakeTimeProvider`: advance it, then call `TickAsync()`.
- **Messages** are published with `timeToLive` 0 (no buffering), so they must be
  published while the subscription is open.
- **Variables** written by a job or a user task are merged into the process
  instance (no output mappings anywhere).
- **Element ids** are PascalCase; sequence flows are `Flow_<source>_<target>`
  except the named ones listed per model.
- "Expected path" lists `completedElementIds` in order as reported by
  `GetHistoryAsync` (the start event first, the end event last).

## Traces and images

After each scenario the test writes the instance history to
`artifacts/traces/<useCase>-<scenario>.json`:

```json
{
  "useCase": "document-signing",
  "scenario": "approved",
  "title": "Approved, signed and sealed",
  "completedElementIds": ["RequestReceived", "PrepareDocument", "..."],
  "activeElementIds": [],
  "takenSequenceFlows": [{ "id": "Flow_Approved", "from": "ApprovedGateway", "to": "SignDocument" }],
  "incidentElementIds": []
}
```

`useCase`, `scenario` and `title` are the values in the scenario tables below;
the four lists are `GetHistoryAsync(instanceKey)` as is. Scenarios marked
**capture** also write a trace in the middle of the run, under the given name,
at the point the step list says.

Then `npm run render:all` in `tools/diagrams` renders every model to
`docs/images/<id>.png` and every trace to `docs/images/<useCase>-<scenario>.png`
(completed elements green, active ones blue with a dashed halo, incidents red,
taken flows thick green, the rest grey). One file by hand:

```sh
cd tools/diagrams && npm ci
node render.mjs ../../usecases/document-signing/document-signing.bpmn out.png \
  --trace ../../artifacts/traces/document-signing-approved.json --title "Approved"
```

Without the .NET tests, `npm run traces` in `tools/validate` writes the same
traces from the WebAssembly engine.

---

## 1. Document signing

![Document signing](images/document-signing.png)

**Story.** HR uploads an employment contract for signature. The platform
prepares the PDF, someone from the *reviewers* group checks it, and if it is
approved the employee named in the request signs it; the platform then applies
an electronic seal and a qualified timestamp. A rejected document goes back to
the requester with the reviewer's comment.

**BPMN elements.** none start event, service tasks with a task header, user task
with a candidate group, user task with an assignee expression, exclusive
gateway with a condition and a default flow, two none end events.

| Element id | Type | Details |
|---|---|---|
| `RequestReceived` | start event | "Signature requested" |
| `PrepareDocument` | service task | job type `prepare-document` |
| `ReviewDocument` | user task | candidate group `reviewers` |
| `ApprovedGateway` | exclusive gateway | "Approved?"; `Flow_Approved` condition `=approved = true`; default `Flow_Rejected` |
| `SignDocument` | user task | assignee `=signerId` |
| `SealDocument` | service task | job type `seal-document`, custom header `sealProfile` = `qualified-timestamp` |
| `DocumentSigned` | end event | "Document signed" |
| `NotifyRejection` | service task | job type `notify-rejection` |
| `DocumentRejected` | end event | "Document rejected" |

**Variables.** In: `documentName` (string), `requesterId` (string),
`signerId` (string). Set along the way: `documentId` (by `prepare-document`),
`approved` (bool) and `reviewComment` (string) by `ReviewDocument`, `signedAt`
(string) by `SignDocument`, `sealed` (bool) by `seal-document`.

Start variables used by the tests:
`{ "documentName": "Employment contract.pdf", "requesterId": "hr.office", "signerId": "mario.rossi" }`.

| Scenario | Title | Steps | Expected |
|---|---|---|---|
| `approved` | Approved, signed and sealed | 1. complete `prepare-document` with `{documentId: "DOC-2026-0042"}` (the job sees `documentName`) 2. complete `ReviewDocument` (candidate group `reviewers`) with `{approved: true, reviewComment: "Looks good"}` 3. complete `SignDocument` (assignee `mario.rossi`) with `{signedAt: "2026-12-19T10:15:00Z"}` 4. activate `seal-document`: custom header `sealProfile` is `qualified-timestamp`, variables include `documentId` and `signedAt`; complete with `{sealed: true}` | Completed at `DocumentSigned`; `NotifyRejection` never completed. Path: `RequestReceived, PrepareDocument, ReviewDocument, ApprovedGateway, SignDocument, SealDocument, DocumentSigned` |
| `rejected` | Rejected by the reviewer | 1. complete `prepare-document` 2. complete `ReviewDocument` with `{approved: false, reviewComment: "Wrong salary"}` 3. complete `notify-rejection` (its job sees `reviewComment`) | Completed at `DocumentRejected`; `SignDocument` never completed; flow `Flow_Rejected` taken |

![approved](images/document-signing-approved.png)
![rejected](images/document-signing-rejected.png)

---

## 2. Parallel approval

![Parallel approval](images/parallel-approval.png)

**Story.** A supplier contract needs the approval of both the legal and the
finance department. The two reviews run at the same time, in any order; the
contract is archived only when both approve, otherwise it is returned to the
requester.

**BPMN elements.** parallel gateway split and join, two user tasks with
candidate groups, exclusive gateway with an `and` condition, service tasks.

| Element id | Type | Details |
|---|---|---|
| `ContractSubmitted` | start event | |
| `SplitApprovals` | parallel gateway (split) | |
| `LegalApproval` | user task | candidate group `legal` |
| `FinanceApproval` | user task | candidate group `finance` |
| `JoinApprovals` | parallel gateway (join) | |
| `BothApprovedGateway` | exclusive gateway | `Flow_BothApproved` condition `=legalApproved = true and financeApproved = true`; default `Flow_NotApproved` |
| `ArchiveContract` | service task | job type `archive-contract` |
| `ContractArchived` | end event | |
| `ReturnContract` | service task | job type `notify-rejection` |
| `ContractReturned` | end event | |

**Variables.** In: `contractId`, `amount`. Set by the tasks: `legalApproved`,
`financeApproved` (bool); `archiveId` by `archive-contract`.

Start variables: `{ "contractId": "CTR-7781", "amount": 25000 }`.

| Scenario | Title | Steps | Expected |
|---|---|---|---|
| `both-approved` | Both departments approve | 1. both `LegalApproval` and `FinanceApproval` are open 2. complete `FinanceApproval` with `{financeApproved: true}` **capture** `waiting-for-legal` ("Finance approved, waiting for legal") 3. complete `LegalApproval` with `{legalApproved: true}` 4. complete `archive-contract` with `{archiveId: "ARC-1"}` | Completed at `ContractArchived` |
| `finance-rejects` | Finance rejects the contract | 1. complete `LegalApproval` with `{legalApproved: true}` 2. complete `FinanceApproval` with `{financeApproved: false}` 3. complete `notify-rejection` | Completed at `ContractReturned`; `ArchiveContract` never completed |

After step 2 of `both-approved` the instance (`GetInstanceAsync`) lists
`LegalApproval` **and** `JoinApprovals` as active (the join holds the finance
token), whereas `GetHistoryAsync().ActiveElementIds` lists only
`LegalApproval`: the join is not activated until both tokens arrive.

![waiting for legal](images/parallel-approval-waiting-for-legal.png)
![both approved](images/parallel-approval-both-approved.png)
![finance rejects](images/parallel-approval-finance-rejects.png)

---

## 3. Signing deadline

![Signing deadline](images/signing-deadline.png)

**Story.** A signer who does not sign gets a reminder e-mail every day, at most
twice. If the document is still unsigned after seven days, the request expires:
the signing task is withdrawn and the requester is told.

**BPMN elements.** user task with two timer boundary events: a
**non-interrupting** timer cycle (`R2/P1D`) and an **interrupting** timer
duration (`P7D`).

| Element id | Type | Details |
|---|---|---|
| `SignatureRequested` | start event | |
| `SignDocument` | user task | assignee `=signerId` |
| `ReminderTimer` | timer boundary, non-interrupting, on `SignDocument` | `timeCycle` `R2/P1D` (fires at +1 day and +2 days) |
| `SendReminder` | service task | job type `send-reminder` |
| `ReminderSent` | end event | ends only the reminder branch |
| `DeadlineTimer` | timer boundary, interrupting, on `SignDocument` | `timeDuration` `P7D` |
| `ExpireRequest` | service task | job type `expire-request` |
| `RequestExpired` | end event | "Expired" |
| `SealDocument` | service task | job type `seal-document` |
| `DocumentSigned` | end event | |

**Variables.** In: `documentId`, `signerId`, `signerEmail`. Set:
`remindersSent` (number) by `send-reminder`.

Start variables: `{ "documentId": "DOC-9", "signerId": "anna.bianchi", "signerEmail": "anna@example.com" }`.
Right after the start two timers are armed (snapshot `timers`).

| Scenario | Title | Steps | Expected |
|---|---|---|---|
| `signed-in-time` | Signed before any reminder | 1. advance 1 day minus 1 minute, tick 2. complete `SignDocument` (assignee `anna.bianchi`): both timers disappear 3. complete `seal-document` | Completed at `DocumentSigned`; `SendReminder` never completed |
| `reminded-then-signed` | One reminder, then signed | 1. advance 1 day, tick: active elements are `SignDocument` and `SendReminder` 2. complete `send-reminder` with `{remindersSent: 1}` (its job sees `signerEmail`) 3. advance 12 hours, tick 4. complete `SignDocument` 5. complete `seal-document` | Completed at `DocumentSigned`; `ReminderSent` completed exactly once |
| `expired` | Two reminders, then expired after 7 days | 1. advance 1 day, tick, complete `send-reminder` with `{remindersSent: 1}` 2. advance 1 day, tick, complete `send-reminder` with `{remindersSent: 2}` 3. advance 1 day, tick: **no** third reminder job 4. advance 4 days (day 7), tick: `ExpireRequest` is active and the `SignDocument` user task is gone 5. complete `expire-request` | Completed at `RequestExpired`; `SendReminder` completed twice; `SignDocument` never completed (it was terminated) |

![reminded then signed](images/signing-deadline-reminded-then-signed.png)
![expired](images/signing-deadline-expired.png)

---

## 4. Identity-card callback

![Identity-card callback](images/cie-callback.png)

**Story.** The signer signs with an electronic identity card (for example the
Italian *Carta d'Identità Elettronica*, CIE) through an external identity
provider. The platform opens a session with the provider and waits: the
provider calls back with the outcome (signed or refused by the holder), and if
no callback arrives within ten minutes the session is cancelled.

**BPMN elements.** event-based gateway, message intermediate catch event with a
correlation key, timer intermediate catch event, exclusive gateway on a message
variable.

| Element id | Type | Details |
|---|---|---|
| `SigningStarted` | start event | |
| `StartIdentitySession` | service task | job type `start-identity-session`, must return `sessionId` |
| `WaitForCallback` | event-based gateway | |
| `SignatureCompleted` | message catch event | message name `SignatureCompleted`, correlation key `=sessionId` |
| `SessionTimeout` | timer catch event | `timeDuration` `PT10M` |
| `OutcomeGateway` | exclusive gateway | `Flow_Signed` condition `=outcome = "SIGNED"`; default `Flow_Refused` |
| `StoreSignedDocument` | service task | job type `store-signed-document` |
| `Signed` | end event | |
| `NotifyRefusal` | service task | job type `notify-rejection` |
| `Refused` | end event | |
| `CancelIdentitySession` | service task | job type `cancel-identity-session` |
| `TimedOut` | end event | "Timed out" |

**Variables.** In: `documentId`, `signerId`. Set: `sessionId` by
`start-identity-session`; `outcome` (`"SIGNED"` or `"REFUSED"`) and optionally
`signedDocumentId` by the message.

Common start: create with `{ "documentId": "DOC-77", "signerId": "luca.verdi" }`,
complete `start-identity-session` with `{ "sessionId": "sess-4711" }`. Then the
only active element is `WaitForCallback` (the catch events are not active
while the gateway waits), there is one timer, and one message subscription
`SignatureCompleted` with correlation key `sess-4711`.

| Scenario | Title | Steps | Expected |
|---|---|---|---|
| `signed` | Callback received: signed | **capture** `waiting-for-callback` ("Waiting for the signature callback") right after the common start 1. advance 3 minutes, tick 2. publish `SignatureCompleted` with correlation key `some-other-session`: nothing happens 3. publish `SignatureCompleted`, key `sess-4711`, variables `{outcome: "SIGNED", signedDocumentId: "DOC-77-signed"}` 4. complete `store-signed-document` | Completed at `Signed`; `SessionTimeout` never completed; no timer left |
| `refused` | Callback received: refused by the holder | 1. publish `SignatureCompleted`, key `sess-4711`, `{outcome: "REFUSED"}` 2. complete `notify-rejection` | Completed at `Refused` |
| `timed-out` | No callback within 10 minutes | 1. advance 10 minutes, tick: `CancelIdentitySession` is active, no message subscription left 2. complete `cancel-identity-session` (its job sees `sessionId` = `sess-4711`) | Completed at `TimedOut`; `SignatureCompleted` never completed |

![waiting for callback](images/cie-callback-waiting-for-callback.png)
![signed](images/cie-callback-signed.png)
![timed out](images/cie-callback-timed-out.png)

---

## 5. Multiple signers

![Multiple signers](images/multi-signer.png)

**Story.** A contract with several parties (the envelope) must be signed by
everyone on the `signers` list. Each signer gets their own task at the same
time and signs whenever they like; the document is sealed once the last
signature is in, and the seal job receives the list of signatures in the order
of the `signers` list.

**BPMN elements.** parallel multi-instance user task driven by
`zeebe:loopCharacteristics` (`inputCollection`, `inputElement`,
`outputCollection`, `outputElement`), assignee from the input element.

| Element id | Type | Details |
|---|---|---|
| `EnvelopeCreated` | start event | |
| `PrepareDocument` | service task | job type `prepare-document` |
| `SignDocument` | user task, parallel multi-instance | `inputCollection="=signers"`, `inputElement="signer"`, assignee `=signer`, `outputCollection="signatures"`, `outputElement="={signer: signer, signedAt: signedAt}"` |
| `SealDocument` | service task | job type `seal-document` |
| `AllSigned` | end event | |

**Variables.** In: `documentId`, `signers` (array of user ids). Each
`SignDocument` instance is completed with `signedAt` (string). Out:
`signatures` = array of `{signer, signedAt}` in `signers` order.

| Scenario | Title | Steps | Expected |
|---|---|---|---|
| `all-sign` | Three signers sign in parallel | 1. create with `{documentId: "DOC-5", signers: ["alice", "bob", "carol"]}` 2. complete `prepare-document` 3. three `SignDocument` tasks are open, assignees `alice`, `bob`, `carol` 4. complete carol's task with `{signedAt: "2026-12-19T10:00:00Z"}`, then alice's with `{signedAt: "2026-12-19T10:01:00Z"}` **capture** `waiting-for-bob` ("Two of three signed") 5. complete bob's with `{signedAt: "2026-12-19T11:00:00Z"}` 6. activate `seal-document`: `signatures` has 3 entries, `signatures[*].signer` = `["alice","bob","carol"]`, bob's `signedAt` = `2026-12-19T11:00:00Z`; complete it | Completed at `AllSigned` |
| `no-signers` | Empty signers list skips signing | 1. create with `{documentId: "DOC-6", signers: []}` 2. complete `prepare-document`: no `SignDocument` task is created 3. complete `seal-document` | Completed at `AllSigned` |

In the history, `SignDocument` appears in `completedElementIds` once per signer
plus once for the multi-instance body.

![waiting for bob](images/multi-signer-waiting-for-bob.png)
![all sign](images/multi-signer-all-sign.png)

---

## 6. Certificate validation

![Certificate validation](images/certificate-validation.png)

**Story.** Before a signer can use a remote signing certificate, the platform
validates it (chain, expiry, revocation). An invalid certificate is a business
outcome: the holder is asked to upload a new one and validation runs again. A
technical failure (the revocation service is down) is not: the job fails, is
retried, and when the retries run out an incident is raised for an operator,
who fixes the cause and resolves it.

**BPMN elements.** error boundary event with an error code, loop back through a
merging exclusive gateway, job failure with retries, incident, retry update and
incident resolution.

| Element id | Type | Details |
|---|---|---|
| `CertificateSubmitted` | start event | |
| `MergeAttempts` | exclusive gateway (merge) | |
| `ValidateCertificate` | service task | job type `validate-certificate`, `retries="3"` |
| `InvalidCertificate` | error boundary, interrupting, on `ValidateCertificate` | error `Error_InvalidCertificate`, error code **`INVALID_CERTIFICATE`** |
| `UploadNewCertificate` | user task | assignee `=holderId` |
| `Flow_RetryValidation` | sequence flow | `UploadNewCertificate` -> `MergeAttempts` ("Retry") |
| `RegisterCertificate` | service task | job type `register-certificate` |
| `CertificateRegistered` | end event | |

**Variables.** In: `holderId`, `certificateSerial`. Set:
`certificateValid` (bool) and `issuer` by `validate-certificate`;
`rejectionReason` by the error's variables; a new `certificateSerial` by
`UploadNewCertificate`.

Start variables: `{ "holderId": "giulia.neri", "certificateSerial": "0A:1B:2C" }`.

| Scenario | Title | Steps | Expected |
|---|---|---|---|
| `valid` | Valid certificate | 1. complete `validate-certificate` with `{certificateValid: true, issuer: "Example Qualified CA"}` 2. complete `register-certificate` | Completed at `CertificateRegistered`; `UploadNewCertificate` never completed |
| `invalid-then-replaced` | Invalid certificate replaced by the holder | 1. activate `validate-certificate`, `ThrowErrorAsync(jobKey, "INVALID_CERTIFICATE", "Certificate expired on 2026-01-31", {rejectionReason: "EXPIRED"})` 2. `UploadNewCertificate` is active (assignee `giulia.neri`); variable `rejectionReason` = `EXPIRED` 3. complete it with `{certificateSerial: "0A:1B:2D"}` 4. activate `validate-certificate` again: its variables have the new serial; complete with `{certificateValid: true}` 5. complete `register-certificate` | Completed at `CertificateRegistered`; `MergeAttempts` completed twice |
| `incident-resolved` | Technical failure raises an incident, resolved by an operator | 1. three times: activate `validate-certificate` and `FailJobAsync(jobKey, retries, "OCSP responder unreachable")` with retries 2, then 1, then 0 2. one open incident on `ValidateCertificate` with the job's key; history `incidentElementIds` = `["ValidateCertificate"]`; activating `validate-certificate` returns nothing **capture** `incident-open` ("Incident: the validation job ran out of retries") 3. `UpdateJobRetriesAsync(incident.JobKey, 1)`, then `ResolveIncidentAsync(incident.Key)`: no incident left 4. complete `validate-certificate` with `{certificateValid: true}` 5. complete `register-certificate` | Completed at `CertificateRegistered` |

![invalid then replaced](images/certificate-validation-invalid-then-replaced.png)
![incident open](images/certificate-validation-incident-open.png)

---

## 7. Signature level

![Signature level](images/signature-level.png)

**Story.** The level of electronic signature a document needs is a business
rule, kept in a DMN decision table that legal can change without touching the
process. Using the eIDAS levels: notarial deeds and contracts of 10,000 or more
need a **qualified** electronic signature, everything else an **advanced** one.
The process routes the signer to the matching signing method.

**BPMN elements.** business rule task with `zeebe:calledDecision`, DMN decision
table (hit policy `UNIQUE`), exclusive split and merge, decision incident.

| Element id | Type | Details |
|---|---|---|
| `DocumentUploaded` | start event | |
| `DetermineSignatureLevel` | business rule task | `decisionId="signature-level"`, `resultVariable="signatureLevel"` (evaluated in the engine, no job) |
| `LevelGateway` | exclusive gateway | `Flow_Qualified` condition `=signatureLevel = "QUALIFIED"`; default `Flow_Advanced` |
| `SignWithQualifiedCertificate` | user task | assignee `=signerId` |
| `SignWithAdvancedSignature` | user task | assignee `=signerId` |
| `MergeLevels` | exclusive gateway (merge) | |
| `SealDocument` | service task | job type `seal-document` |
| `DocumentSigned` | end event | |

**Decision** `signature-level` (`usecases/signature-level/signature-level.dmn`),
inputs `documentType` (string) and `amount` (number), output `signatureLevel`:

| `documentType` | `amount` | `signatureLevel` |
|---|---|---|
| `"notarial-deed"` | - | `"QUALIFIED"` |
| `"contract"` | `>= 10000` | `"QUALIFIED"` |
| `"contract"` | `< 10000` | `"ADVANCED"` |
| `not("notarial-deed", "contract")` | - | `"ADVANCED"` |

`EvaluateDecisionAsync("signature-level", { documentType: "contract", amount: 10000 })`
returns `"QUALIFIED"` (the protocol's `output`); `9999.99` -> `"ADVANCED"`;
`{ documentType: "invoice", amount: 1000000 }` -> `"ADVANCED"`.

Deploy the DMN **before** starting instances (deploying it first is simplest).
Start variables always include `"signerId": "paolo.galli"`.

| Scenario | Title | Steps | Expected |
|---|---|---|---|
| `qualified` | Large contract needs a qualified signature | 1. create with `{documentType: "contract", amount: 25000}`: `signatureLevel` = `QUALIFIED`, `SignWithQualifiedCertificate` active 2. complete it with `{signedAt: "2026-12-19T09:00:00Z"}` 3. complete `seal-document` | Completed at `DocumentSigned`; `SignWithAdvancedSignature` never completed |
| `advanced` | Small contract needs an advanced signature | as above with `{documentType: "contract", amount: 900}`, task `SignWithAdvancedSignature` | Completed at `DocumentSigned`; `SignWithQualifiedCertificate` never completed |
| `notarial-deed` | Notarial deed always needs a qualified signature | as above with `{documentType: "notarial-deed", amount: 0}`, task `SignWithQualifiedCertificate` | Completed at `DocumentSigned` |
| `missing-decision` | Decision not deployed: incident, then resolved | deploy **only** the BPMN 1. create with `{documentType: "notarial-deed", amount: 0}` 2. one incident on `DetermineSignatureLevel`, with no job key **capture** `missing-decision-incident` ("Incident: the decision is not deployed") 3. deploy the DMN, `ResolveIncidentAsync(incident.Key)`: the task is evaluated again, `signatureLevel` = `QUALIFIED` 4. complete `SignWithQualifiedCertificate`, then `seal-document` | Completed at `DocumentSigned` |

![qualified](images/signature-level-qualified.png)
![missing decision](images/signature-level-missing-decision-incident.png)

---

## Engine behaviour worth knowing

Observed while validating the models on the engine (nano-bpm compiled to
WebAssembly, `@nanobpm/engine-wasm` 0.25.0, build `b957789e`; the native worker
pins `e757be72`). None of them blocked a use case.

1. **No `SequenceFlowTaken` for the flow out of an event-based gateway.** When
   the timer or the message wins, the engine completes `WaitForCallback` and
   activates the winning event directly, without recording the flow between
   them. In the wasm build `takenSequenceFlows` therefore misses
   `Flow_WaitForCallback_SignatureCompleted` / `Flow_WaitForCallback_SessionTimeout`
   (the renderer infers it); the native worker's `history` adds the flow with
   `from`/`to` only and no `id` (docs/protocol.md §4.5).
2. **A waiting parallel join is active in the snapshot but not in the history.**
   `JoinApprovals` is listed in the instance's active elements while it holds a
   token, but it emits no activation event until all tokens arrive, so the
   event-derived history does not list it. The renderer shows it as active.
3. **The event-based gateway itself is the active element** while it waits; the
   catch events are not active until one of them fires (Zeebe semantics).
4. **Interrupted elements are terminated, not completed.** `SignDocument` in
   `signing-deadline/expired` and the first `ValidateCertificate` in
   `certificate-validation/invalid-then-replaced` do not appear in
   `completedElementIds`. The renderer marks a reached but unfinished element
   as "canceled".
5. **Variables of a completed instance.** The WebAssembly snapshot returns an
   empty `variables` object for a completed instance, so the scenarios check
   variables on the last job (for example `seal-document`) instead of after the
   end. The .NET tests should do the same.
6. **A missing decision is a recoverable incident.** A business rule task whose
   decision is not deployed raises an incident of kind `decisionEvaluation`
   (no job key); deploying the decision and resolving the incident continues
   the instance.
7. **`timeCycle` `R2/P1D` fires exactly twice**, at +1 day and +2 days, then the
   boundary is exhausted; the interrupting `P7D` timer still fires at +7 days.

## Validating the models

```sh
cd tools/validate && npm ci && npm test      # every scenario on the WebAssembly engine
npm run traces                               # write artifacts/traces/*.json from the same runs
cd ../diagrams && npm ci && npm run render:all
```

`tools/validate/scenarios.mjs` is the executable version of this document.

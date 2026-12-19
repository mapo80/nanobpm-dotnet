// Every use-case scenario, driven end to end against the real engine.
// Each scenario: { useCase, id, title, run(h) } where `h` is a fresh Harness with
// the use case already deployed. docs/use-cases.md is the prose version of this file.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { DAY, MINUTE, Harness, usecasesDir } from './lib/harness.mjs';

export const scenarios = [];
const scenario = (useCase, id, title, run, options = {}) => scenarios.push({ useCase, id, title, run, ...options });

/** A fresh engine with the scenario's use case deployed (all of it unless the scenario says otherwise). */
export function harnessFor(s) {
  const h = new Harness();
  if (s.deployBpmnOnly) h.engine.deploy(readFileSync(join(usecasesDir, s.useCase, `${s.useCase}.bpmn`), 'utf8'));
  else h.deployUseCase(s.useCase);
  return h;
}

// ---------------------------------------------------------------------------
// 1. document-signing
// ---------------------------------------------------------------------------
const signingRequest = { documentName: 'Employment contract.pdf', requesterId: 'hr.office', signerId: 'mario.rossi' };

function prepareAndReview(h, approved) {
  h.start('document-signing', signingRequest);
  h.assertActive('PrepareDocument');
  const job = h.completeJob('prepare-document', { documentId: 'DOC-2026-0042' });
  assert.equal(job.variables.documentName, 'Employment contract.pdf');
  h.assertActive('ReviewDocument');
  h.completeUserTask('ReviewDocument', { approved, reviewComment: approved ? 'Looks good' : 'Wrong salary' }, { candidateGroup: 'reviewers' });
}

scenario('document-signing', 'approved', 'Approved, signed and sealed', (h) => {
  prepareAndReview(h, true);
  h.assertActive('SignDocument');
  h.completeUserTask('SignDocument', { signedAt: '2026-12-19T10:15:00Z' }, { assignee: 'mario.rossi' });
  const seal = h.completeJob('seal-document', { sealed: true });
  assert.equal(seal.customHeaders.sealProfile, 'qualified-timestamp');
  assert.equal(seal.variables.documentId, 'DOC-2026-0042');
  assert.equal(seal.variables.signedAt, '2026-12-19T10:15:00Z');
  h.assertCompletedAt('DocumentSigned');
  h.assertNotCompleted('NotifyRejection');
});

scenario('document-signing', 'rejected', 'Rejected by the reviewer', (h) => {
  prepareAndReview(h, false);
  h.assertActive('NotifyRejection');
  const job = h.completeJob('notify-rejection');
  assert.equal(job.variables.reviewComment, 'Wrong salary');
  h.assertCompletedAt('DocumentRejected');
  h.assertNotCompleted('SignDocument');
});

// ---------------------------------------------------------------------------
// 2. parallel-approval
// ---------------------------------------------------------------------------
function startContract(h) {
  h.start('parallel-approval', { contractId: 'CTR-7781', amount: 25000 });
  h.assertActive('LegalApproval', 'FinanceApproval');
}

scenario('parallel-approval', 'both-approved', 'Both departments approve', (h) => {
  startContract(h);
  h.completeUserTask('FinanceApproval', { financeApproved: true }, { candidateGroup: 'finance' });
  h.assertActive('LegalApproval', 'JoinApprovals'); // the join holds the finance token until legal arrives
  h.capture('parallel-approval', 'waiting-for-legal', 'Finance approved, waiting for legal');
  h.completeUserTask('LegalApproval', { legalApproved: true }, { candidateGroup: 'legal' });
  h.completeJob('archive-contract', { archiveId: 'ARC-1' });
  h.assertCompletedAt('ContractArchived');
});

scenario('parallel-approval', 'finance-rejects', 'Finance rejects the contract', (h) => {
  startContract(h);
  h.completeUserTask('LegalApproval', { legalApproved: true }, { candidateGroup: 'legal' });
  h.completeUserTask('FinanceApproval', { financeApproved: false }, { candidateGroup: 'finance' });
  h.completeJob('notify-rejection');
  h.assertCompletedAt('ContractReturned');
  h.assertNotCompleted('ArchiveContract');
});

// ---------------------------------------------------------------------------
// 3. signing-deadline
// ---------------------------------------------------------------------------
function startDeadline(h) {
  h.start('signing-deadline', { documentId: 'DOC-9', signerId: 'anna.bianchi', signerEmail: 'anna@example.com' });
  h.assertActive('SignDocument');
  assert.equal(h.timers().length, 2, 'reminder and deadline timers armed');
}

scenario('signing-deadline', 'signed-in-time', 'Signed before any reminder', (h) => {
  startDeadline(h);
  h.advance(DAY - MINUTE);
  h.completeUserTask('SignDocument', {}, { assignee: 'anna.bianchi' });
  assert.equal(h.timers().length, 0, 'timers are canceled when the task completes');
  h.completeJob('seal-document');
  h.assertCompletedAt('DocumentSigned');
  h.assertNotCompleted('SendReminder');
});

scenario('signing-deadline', 'reminded-then-signed', 'One reminder, then signed', (h) => {
  startDeadline(h);
  h.advance(DAY);
  h.assertActive('SignDocument', 'SendReminder');
  const reminder = h.completeJob('send-reminder', { remindersSent: 1 });
  assert.equal(reminder.variables.signerEmail, 'anna@example.com');
  h.advance(DAY / 2);
  h.completeUserTask('SignDocument', {}, { assignee: 'anna.bianchi' });
  h.completeJob('seal-document');
  h.assertCompletedAt('DocumentSigned');
  const completed = h.history().completedElementIds;
  assert.equal(completed.filter((id) => id === 'ReminderSent').length, 1);
});

scenario('signing-deadline', 'expired', 'Two reminders, then expired after 7 days', (h) => {
  startDeadline(h);
  for (let day = 1; day <= 2; day++) {
    h.advance(DAY);
    h.completeJob('send-reminder', { remindersSent: day });
  }
  h.advance(DAY); // day 3: the cycle is exhausted (R2), no third reminder
  assert.equal(h.jobs().length, 0, 'no third reminder');
  h.advance(4 * DAY); // day 7
  h.assertActive('ExpireRequest');
  assert.equal(h.userTasks('SignDocument').length, 0, 'the signing task is canceled');
  h.completeJob('expire-request');
  h.assertCompletedAt('RequestExpired');
  const completed = h.history().completedElementIds;
  assert.equal(completed.filter((id) => id === 'SendReminder').length, 2);
  h.assertNotCompleted('SignDocument');
});

// ---------------------------------------------------------------------------
// 4. cie-callback
// ---------------------------------------------------------------------------
function startSession(h) {
  h.start('cie-callback', { documentId: 'DOC-77', signerId: 'luca.verdi' });
  h.completeJob('start-identity-session', { sessionId: 'sess-4711' });
  h.assertActive('WaitForCallback'); // the event-based gateway waits; its events are not active yet
  assert.equal(h.timers().length, 1, 'the 10-minute timer is armed');
  const [sub] = h.messageSubscriptions();
  assert.equal(sub.messageName, 'SignatureCompleted');
  assert.equal(sub.correlationKey, 'sess-4711');
}

scenario('cie-callback', 'signed', 'Callback received: signed', (h) => {
  startSession(h);
  h.capture('cie-callback', 'waiting-for-callback', 'Waiting for the signature callback');
  h.advance(3 * MINUTE);
  h.publishMessage('SignatureCompleted', 'some-other-session', { outcome: 'SIGNED' }); // not ours
  h.assertActive('WaitForCallback');
  h.publishMessage('SignatureCompleted', 'sess-4711', { outcome: 'SIGNED', signedDocumentId: 'DOC-77-signed' });
  h.completeJob('store-signed-document');
  h.assertCompletedAt('Signed');
  h.assertNotCompleted('SessionTimeout');
  assert.equal(h.timers().length, 0);
});

scenario('cie-callback', 'refused', 'Callback received: refused by the holder', (h) => {
  startSession(h);
  h.publishMessage('SignatureCompleted', 'sess-4711', { outcome: 'REFUSED' });
  h.completeJob('notify-rejection');
  h.assertCompletedAt('Refused');
});

scenario('cie-callback', 'timed-out', 'No callback within 10 minutes', (h) => {
  startSession(h);
  h.advance(10 * MINUTE);
  h.assertActive('CancelIdentitySession');
  assert.equal(h.messageSubscriptions().length, 0, 'the message subscription is closed');
  const job = h.completeJob('cancel-identity-session');
  assert.equal(job.variables.sessionId, 'sess-4711');
  h.assertCompletedAt('TimedOut');
  h.assertNotCompleted('SignatureCompleted');
});

// ---------------------------------------------------------------------------
// 5. multi-signer
// ---------------------------------------------------------------------------
scenario('multi-signer', 'all-sign', 'Three signers sign in parallel', (h) => {
  const signers = ['alice', 'bob', 'carol'];
  h.start('multi-signer', { documentId: 'DOC-5', signers });
  h.completeJob('prepare-document');
  const tasks = h.userTasks('SignDocument');
  assert.deepEqual(tasks.map((t) => t.assignee).sort(), signers);
  // sign in a different order than the list
  for (const [i, who] of ['carol', 'alice'].entries()) {
    const task = h.userTasks('SignDocument').find((t) => t.assignee === who);
    h.engine.completeUserTask(task.key, JSON.stringify({ signedAt: `2026-12-19T10:0${i}:00Z` }));
  }
  assert.equal(h.userTasks('SignDocument').length, 1, 'bob still has to sign');
  h.capture('multi-signer', 'waiting-for-bob', 'Two of three signed');
  const bob = h.userTasks('SignDocument')[0];
  assert.equal(bob.assignee, 'bob');
  h.engine.completeUserTask(bob.key, JSON.stringify({ signedAt: '2026-12-19T11:00:00Z' }));
  const seal = h.completeJob('seal-document');
  const signatures = seal.variables.signatures;
  assert.equal(signatures.length, 3);
  assert.deepEqual(signatures.map((s) => s.signer), signers, 'outputCollection keeps the input order');
  assert.equal(signatures.find((s) => s.signer === 'bob').signedAt, '2026-12-19T11:00:00Z');
  h.assertCompletedAt('AllSigned');
});

scenario('multi-signer', 'no-signers', 'Empty signers list skips signing', (h) => {
  h.start('multi-signer', { documentId: 'DOC-6', signers: [] });
  h.completeJob('prepare-document');
  assert.equal(h.userTasks('SignDocument').length, 0);
  h.completeJob('seal-document');
  h.assertCompletedAt('AllSigned');
});

// ---------------------------------------------------------------------------
// 6. certificate-validation
// ---------------------------------------------------------------------------
function startCertificate(h) {
  h.start('certificate-validation', { holderId: 'giulia.neri', certificateSerial: '0A:1B:2C' });
}

scenario('certificate-validation', 'valid', 'Valid certificate', (h) => {
  startCertificate(h);
  h.completeJob('validate-certificate', { certificateValid: true, issuer: 'Example Qualified CA' });
  h.completeJob('register-certificate');
  h.assertCompletedAt('CertificateRegistered');
  h.assertNotCompleted('UploadNewCertificate');
});

scenario('certificate-validation', 'invalid-then-replaced', 'Invalid certificate replaced by the holder', (h) => {
  startCertificate(h);
  const job = h.activateOne('validate-certificate');
  h.throwError(job, 'INVALID_CERTIFICATE', 'Certificate expired on 2026-01-31', { rejectionReason: 'EXPIRED' });
  h.assertActive('UploadNewCertificate');
  assert.equal(h.variables().rejectionReason, 'EXPIRED');
  h.completeUserTask('UploadNewCertificate', { certificateSerial: '0A:1B:2D' }, { assignee: 'giulia.neri' });
  const retry = h.activateOne('validate-certificate');
  assert.equal(retry.variables.certificateSerial, '0A:1B:2D');
  h.engine.completeJob(retry.key, JSON.stringify({ certificateValid: true }));
  h.completeJob('register-certificate');
  h.assertCompletedAt('CertificateRegistered');
  const completed = h.history().completedElementIds;
  assert.equal(completed.filter((id) => id === 'MergeAttempts').length, 2, 'the validation ran twice');
});

scenario('certificate-validation', 'incident-resolved', 'Technical failure raises an incident, resolved by an operator', (h) => {
  startCertificate(h);
  // The worker fails three times (retries 3 -> 2 -> 1 -> 0): the last failure raises an incident.
  for (let left = 2; left >= 0; left--) {
    const job = h.activateOne('validate-certificate');
    h.failJob(job, left, 'OCSP responder unreachable');
  }
  const [incident] = h.incidents();
  assert.ok(incident, 'an incident is open');
  assert.equal(incident.elementId, 'ValidateCertificate');
  assert.deepEqual(h.history().incidentElementIds, ['ValidateCertificate']);
  assert.equal(h.activate('validate-certificate').length, 0, 'a job with no retries is not activatable');
  h.capture('certificate-validation', 'incident-open', 'Incident: the validation job ran out of retries');
  // The operator fixes the cause, gives the job retries back and resolves the incident.
  h.updateRetries(incident.jobKey, 1);
  h.resolveIncident(incident.key);
  assert.equal(h.incidents().length, 0);
  h.completeJob('validate-certificate', { certificateValid: true });
  h.completeJob('register-certificate');
  h.assertCompletedAt('CertificateRegistered');
});

// ---------------------------------------------------------------------------
// 7. signature-level (DMN)
// ---------------------------------------------------------------------------
function runLevel(h, variables, expectedLevel, signTask, endScenarioCheck) {
  h.start('signature-level', { signerId: 'paolo.galli', ...variables });
  assert.equal(h.variables().signatureLevel, expectedLevel);
  h.assertActive(signTask);
  h.completeUserTask(signTask, { signedAt: '2026-12-19T09:00:00Z' }, { assignee: 'paolo.galli' });
  h.completeJob('seal-document');
  h.assertCompletedAt('DocumentSigned');
  endScenarioCheck?.();
}

scenario('signature-level', 'qualified', 'Large contract needs a qualified signature', (h) => {
  runLevel(h, { documentType: 'contract', amount: 25000 }, 'QUALIFIED', 'SignWithQualifiedCertificate', () => h.assertNotCompleted('SignWithAdvancedSignature'));
});

scenario('signature-level', 'advanced', 'Small contract needs an advanced signature', (h) => {
  runLevel(h, { documentType: 'contract', amount: 900 }, 'ADVANCED', 'SignWithAdvancedSignature', () => h.assertNotCompleted('SignWithQualifiedCertificate'));
});

scenario('signature-level', 'notarial-deed', 'Notarial deed always needs a qualified signature', (h) => {
  runLevel(h, { documentType: 'notarial-deed', amount: 0 }, 'QUALIFIED', 'SignWithQualifiedCertificate');
});

scenario('signature-level', 'missing-decision', 'Decision not deployed: incident, then resolved', (h) => {
  // Only the BPMN is deployed: the business rule task cannot find its decision and raises an incident.
  h.start('signature-level', { signerId: 'paolo.galli', documentType: 'notarial-deed', amount: 0 });
  const [incident] = h.incidents();
  assert.ok(incident, 'an incident is open');
  assert.equal(incident.elementId, 'DetermineSignatureLevel');
  assert.equal(incident.jobKey, null, 'a decision incident has no job');
  assert.deepEqual(h.history().incidentElementIds, ['DetermineSignatureLevel']);
  h.capture('signature-level', 'missing-decision-incident', 'Incident: the decision is not deployed');
  // The operator deploys the decision and resolves the incident: the task is evaluated again.
  h.engine.deploy(readFileSync(join(usecasesDir, 'signature-level', 'signature-level.dmn'), 'utf8'));
  h.resolveIncident(incident.key);
  assert.equal(h.incidents().length, 0);
  assert.equal(h.variables().signatureLevel, 'QUALIFIED');
  h.completeUserTask('SignWithQualifiedCertificate', {}, { assignee: 'paolo.galli' });
  h.completeJob('seal-document');
  h.assertCompletedAt('DocumentSigned');
}, { deployBpmnOnly: true });

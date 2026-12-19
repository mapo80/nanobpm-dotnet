# Samples

## SignatureRoom

A console app (`net10.0`) that drives the [document-signing](../docs/use-cases.md#1-document-signing)
use case end to end against the real `nanobpm_worker`:

1. **Run 1.** Start an engine persisted in a `FileJournal` (in a temporary folder), deploy
   [`document-signing.bpmn`](../usecases/document-signing/document-signing.bpmn) and start job
   workers for `prepare-document`, `seal-document` and `notify-rejection`. Contract `HR-1001` is
   reviewed, approved, signed and sealed. Contract `HR-1002` is left waiting for a reviewer, and
   then the engine is disposed.
2. **Run 2.** Start a **new** engine on the same journal: the completed contract and the open
   review task are still there. The sample then kills the worker process to simulate a crash.
   The next call restores a fresh worker from the journal without the caller noticing. The
   reviewer rejects `HR-1002` and the requester is notified.

```bash
# from the repository root
scripts/build-native.sh                     # once: builds output/<rid>/bin/nanobpm_worker
dotnet run --project samples/SignatureRoom
```

The worker is found automatically under `output/<rid>/bin/` (the library searches the parents of
the application directory), or set `NANOBPM_WORKER_PATH` to use another build. The sample
references the library project; a real application would reference the `NanoBpm.DotNet` and
`NanoBpm.DotNet.NativeAssets.<OS>` packages instead.

![SignatureRoom output](../docs/images/sample-output.png)

To refresh the screenshot after changing the sample:

```bash
dotnet run --project samples/SignatureRoom > /tmp/signature-room.txt
cd tools/diagrams && node terminal.mjs /tmp/signature-room.txt ../../docs/images/sample-output.png \
  --command "dotnet run --project samples/SignatureRoom" --title "samples/SignatureRoom"
```

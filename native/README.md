# nanobpm_worker

`nanobpm_worker` is the native half of NanoBpm.DotNet. It embeds the
[nano-bpm](https://github.com/nanobpm/nano-bpm) BPMN engine (`engine-core`,
Apache-2.0, pinned to the revision in [`../NANOBPM_VERSION`](../NANOBPM_VERSION))
and serves it to the .NET library over its standard streams:

- **stdin**: request frames from the host,
- **stdout**: one response frame per request, nothing else,
- **stderr**: diagnostics only.

A frame is a 4-byte little-endian length followed by that many bytes of UTF-8
JSON. The complete contract (envelopes, operations, journal records, error
codes, exit codes) is [`../docs/protocol.md`](../docs/protocol.md).

```text
 .NET host (BpmEngine)                         nanobpm_worker
 ---------------------                         --------------
  request  {"id":7,"op":"completeJob",...} --> stdin   decode, apply to engine-core
  response {"id":7,"ok":true,"records":[]} <-- stdout  one frame per request
  journal  <- append every record (seq, now, event)
  restart  -> restore(records...)          --> Engine::replay, continue at seq n+1
```

## How it works

- **One engine, one writer.** The worker owns a single `Engine`
  (`Engine::new_unbounded_fanout()`, the same single-node mode the nano-bpm
  in-browser simulator uses) and handles requests strictly in order.
- **The host owns time.** A request may carry `now` (Unix ms); the worker
  clock moves to `max(clock, now)` and never backwards. `tick` fires due
  timers and expires job locks at that clock.
- **The journal is the source of truth.** Every engine event becomes a record
  `{"seq":N,"now":T,"event":E}` returned to the host, which persists it. A new
  worker is rebuilt from the journal with `restore` (engine-core's
  `Engine::replay`), so a crash or restart loses nothing that was journaled.
- **History survives restarts.** The worker folds every applied or replayed
  event into a per-instance history (completed and active elements, taken
  sequence flows, open incidents, last root variables) that backs the
  `history` operation and the variables of finished instances.
- **A bad request cannot kill it.** Each request runs under `catch_unwind`; a
  panic becomes an `INTERNAL` error response and the worker keeps serving.

## Source layout

| File | Purpose |
|---|---|
| `src/main.rs` | Process entry point, `--version`, buffered stdin/stdout |
| `src/lib.rs` | The serve loop (`serve`) and exit codes |
| `src/framing.rs` | Length-prefixed frames, 256 MiB limit |
| `src/worker.rs` | Request dispatch, every operation, restore |
| `src/args.rs` | Typed argument access (`BAD_REQUEST` / `INVALID_ARGUMENT`) |
| `src/journal.rs` | Journal record encoding and decoding |
| `src/history.rs` | Per-instance history folded from events |
| `src/views.rs` | JSON views: snapshot entities, activated jobs |
| `src/error.rs` | Error codes and the engine error mapping |
| `src/models.rs` | Small Zeebe-flavoured BPMN/DMN models used by tests and examples |
| `tests/protocol.rs` | End-to-end tests against the built binary |
| `examples/throughput.rs` | Throughput sanity check |
| `license-inventory/` | Tiny separate package that writes the third-party license inventory from `cargo metadata` (used by the build script) |

## Build

The Rust toolchain is pinned by [`../rust-toolchain.toml`](../rust-toolchain.toml)
(the same as nano-bpm's). From the repository root:

```bash
scripts/build-native.sh                                  # host target
scripts/build-native.sh --target x86_64-apple-darwin     # another Rust target
scripts/build-native.sh --print-rid                      # e.g. osx-arm64
```

The script builds the release profile (`opt-level 3`, LTO, one codegen unit,
stripped, `panic = "unwind"`) and writes:

```text
output/<rid>/bin/nanobpm_worker[.exe]
output/<rid>/licenses/nano-bpm/LICENSE, NOTICE      # Apache-2.0 attribution
output/<rid>/licenses/THIRD-PARTY.txt               # every crate, from cargo metadata
output/<rid>/licenses/third-party/<crate>-<version>/
```

`<rid>` is one of `osx-arm64`, `osx-x64`, `linux-x64`, `linux-arm64`,
`win-x64`, `win-arm64`.

## Test

```bash
cd native
cargo test                                  # unit + end-to-end tests
cargo clippy --all-targets -- -D warnings
cargo fmt --check
cargo llvm-cov --summary-only               # coverage, if cargo-llvm-cov is installed
```

The unit tests drive every operation through the same dispatcher the binary
uses, on small models with Zeebe extensions (`zeebe:taskDefinition`,
`zeebe:taskHeaders`, `zeebe:userTask` with assignment and input mappings,
message catch with `zeebe:subscription`, timer and error boundary events,
parallel gateway, multi-instance with output collection, embedded
sub-process, exclusive gateway incidents, DMN and business rule tasks). The
restore tests run a mixed workload, restore its journal into a fresh worker
and check that snapshots, histories and every later record are identical.
`tests/protocol.rs` does the same against the real binary over pipes.

## Throughput

```bash
cargo build --release
cargo run --release --example throughput -- 10000
```

The example runs 10,000 instances of a one-service-task process. Each
instance is three operations: `createInstance`, `activateJobs` (`maxJobs` 1)
and `completeJob`, one at a time (no batching, no pipelining), producing 20
journal records per instance. It reports three layers:

| Layer | What is measured | Instances/s | Operations/s |
|---|---|---|---|
| engine | engine-core commands applied directly, no JSON | 60,100 | 180,000 |
| in-process | `Worker::handle_request`: JSON requests and responses, journal records, history | 18,700 | 56,100 |
| pipe | a real `nanobpm_worker` process over stdin/stdout, framed JSON, one request in flight | 4,200 | 12,700 |

Measured once on an Apple M2 Pro (10 cores, 32 GB, macOS 26.3), release
build, **while the machine was loaded by unrelated jobs** (load average about
20–25), so treat the figures as conservative lower bounds, not a benchmark.
They exclude the .NET side (see the root README for the end-to-end figures) and journal persistence (the host's
fsync policy will usually dominate). The point they make: the worker adds a
fraction of a millisecond per operation, so it is not the bottleneck of a
typical host.

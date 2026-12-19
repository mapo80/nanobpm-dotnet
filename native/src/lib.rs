//! `nanobpm_worker`: the nano-bpm `engine-core` BPMN engine served over
//! length-prefixed JSON frames on stdin/stdout. The wire contract is
//! `docs/protocol.md` at the repository root.

pub mod args;
pub mod error;
pub mod framing;
pub mod history;
pub mod journal;
pub mod views;
pub mod worker;

use std::io::{Read, Write};

use framing::{read_frame, write_frame, FrameError};
pub use worker::{Worker, ENGINE_REVISION, PROTOCOL_VERSION, WORKER_VERSION};

/// Exit code for a clean shutdown.
pub const EXIT_OK: i32 = 0;
/// Exit code for an unrecoverable protocol violation.
pub const EXIT_PROTOCOL: i32 = 2;

/// Serves requests from `input` until end of input, a `shutdown` request or a
/// protocol violation, writing one response frame per request to `output`
/// (flushed after each). Returns the process exit code. Diagnostics go to
/// `diagnostics` (stderr in the real worker).
pub fn serve<R: Read, W: Write, D: Write>(
    input: &mut R,
    output: &mut W,
    diagnostics: &mut D,
) -> i32 {
    let mut worker = Worker::new();
    loop {
        let frame = match read_frame(input) {
            Ok(frame) => frame,
            Err(FrameError::Eof) => return EXIT_OK,
            Err(e) => {
                let _ = writeln!(diagnostics, "nanobpm_worker: {e}");
                return EXIT_PROTOCOL;
            }
        };
        let outcome = worker.handle_frame(&frame);
        let written = write_frame(output, &outcome.response).and_then(|()| output.flush());
        if let Err(e) = written {
            let _ = writeln!(diagnostics, "nanobpm_worker: cannot write response: {e}");
            return EXIT_PROTOCOL;
        }
        if outcome.shutdown {
            return EXIT_OK;
        }
    }
}

/// The `--version` line.
pub fn version_line() -> String {
    format!("nanobpm_worker {WORKER_VERSION} (engine {ENGINE_REVISION})")
}

#[doc(hidden)]
pub mod models;

#[cfg(test)]
mod tests;

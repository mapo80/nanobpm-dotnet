//! End-to-end tests: spawn the built `nanobpm_worker` binary and speak the
//! framed protocol of `docs/protocol.md` over its stdin/stdout.

use std::io::{Read, Write};
use std::process::{Child, ChildStdin, ChildStdout, Command, ExitStatus, Stdio};

use nanobpm_worker::models;
use serde_json::{json, Value as Json};

const WORKER: &str = env!("CARGO_BIN_EXE_nanobpm_worker");

/// A running worker process.
struct Client {
    child: Child,
    stdin: Option<ChildStdin>,
    stdout: ChildStdout,
    next_id: u64,
    journal: Vec<String>,
}

impl Client {
    fn start() -> Self {
        let mut child = Command::new(WORKER)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .expect("spawn worker");
        let stdin = child.stdin.take();
        let stdout = child.stdout.take().unwrap();
        Self {
            child,
            stdin,
            stdout,
            next_id: 0,
            journal: Vec::new(),
        }
    }

    fn write_raw(&mut self, bytes: &[u8]) {
        let stdin = self.stdin.as_mut().unwrap();
        stdin.write_all(bytes).unwrap();
        stdin.flush().unwrap();
    }

    fn send_frame(&mut self, payload: &[u8]) {
        let mut frame = (payload.len() as u32).to_le_bytes().to_vec();
        frame.extend_from_slice(payload);
        self.write_raw(&frame);
    }

    fn read_frame(&mut self) -> Option<Json> {
        let mut header = [0u8; 4];
        self.stdout.read_exact(&mut header).ok()?;
        let mut payload = vec![0u8; u32::from_le_bytes(header) as usize];
        self.stdout.read_exact(&mut payload).unwrap();
        Some(serde_json::from_slice(&payload).unwrap())
    }

    fn request(&mut self, op: &str, now: Option<u64>, args: Json) -> Json {
        self.next_id += 1;
        let mut request = json!({ "id": self.next_id, "op": op, "args": args });
        if let Some(now) = now {
            request["now"] = json!(now);
        }
        self.send_frame(&serde_json::to_vec(&request).unwrap());
        let response = self.read_frame().expect("a response");
        assert_eq!(response["id"], self.next_id);
        if let Some(records) = response.get("records").and_then(Json::as_array) {
            for record in records {
                let line = record.as_str().unwrap().to_string();
                let parsed: Json = serde_json::from_str(&line).unwrap();
                assert_eq!(parsed["seq"], self.journal.len() as u64 + 1);
                self.journal.push(line);
            }
        }
        response
    }

    fn ok(&mut self, op: &str, args: Json) -> Json {
        self.ok_at(None, op, args)
    }

    fn ok_at(&mut self, now: Option<u64>, op: &str, args: Json) -> Json {
        let response = self.request(op, now, args);
        assert_eq!(response["ok"], true, "{op}: {response}");
        response["result"].clone()
    }

    fn close_stdin(&mut self) {
        self.stdin.take();
    }

    fn wait(mut self) -> (ExitStatus, String) {
        self.stdin.take();
        let status = self.child.wait().unwrap();
        let mut stderr = String::new();
        if let Some(mut err) = self.child.stderr.take() {
            err.read_to_string(&mut stderr).unwrap();
        }
        (status, stderr)
    }
}

#[test]
fn prints_its_version() {
    let output = Command::new(WORKER).arg("--version").output().unwrap();
    assert!(output.status.success());
    let text = String::from_utf8(output.stdout).unwrap();
    assert_eq!(text.trim(), nanobpm_worker::version_line());
    assert!(text.starts_with("nanobpm_worker 0.1.0 (engine "));

    let bad = Command::new(WORKER).arg("--nope").output().unwrap();
    assert_eq!(bad.status.code(), Some(2));
    assert!(String::from_utf8(bad.stderr).unwrap().contains("usage"));
}

#[test]
fn serves_a_session_and_shuts_down() {
    let mut client = Client::start();
    let hello = client.ok("hello", json!(null));
    assert_eq!(hello["protocol"], 1);
    assert_eq!(hello["engineRevision"], nanobpm_worker::ENGINE_REVISION);

    let deployed = client.ok(
        "deploy",
        json!({ "xml": models::ONE_TASK, "name": "order.bpmn" }),
    );
    assert_eq!(deployed["processes"][0]["bpmnProcessId"], "order");
    let created = client.ok_at(
        Some(1_766_150_000_000),
        "createInstance",
        json!({ "bpmnProcessId": "order", "variables": { "amount": 5 } }),
    );
    let instance = created["instanceKey"].as_str().unwrap().to_string();
    let jobs = client.ok(
        "activateJobs",
        json!({ "type": "charge", "worker": "it", "maxJobs": 5, "timeoutMs": 60_000 }),
    );
    let job = &jobs["jobs"][0];
    assert_eq!(job["deadline"], 1_766_150_060_000u64);
    assert_eq!(job["variables"]["amount"], 5);
    client.ok(
        "completeJob",
        json!({ "jobKey": job["key"], "variables": { "ok": true } }),
    );
    let fetched = client.ok("getInstance", json!({ "instanceKey": instance }));
    assert_eq!(fetched["instance"]["state"], "COMPLETED");
    assert_eq!(fetched["instance"]["variables"]["ok"], true);

    let error = client.request("nope", None, json!({}));
    assert_eq!(error["ok"], false);
    assert_eq!(error["error"]["code"], "BAD_REQUEST");
    let error = client.request("completeJob", None, json!({ "jobKey": "1x" }));
    assert_eq!(error["error"]["code"], "INVALID_ARGUMENT");

    let stats = client.ok("stats", json!({}));
    assert_eq!(stats["seq"], client.journal.len() as u64);

    assert_eq!(client.ok("shutdown", json!({})), json!({}));
    assert!(client.read_frame().is_none(), "nothing after shutdown");
    let (status, stderr) = client.wait();
    assert_eq!(status.code(), Some(0));
    assert!(stderr.is_empty(), "unexpected stderr: {stderr}");
}

#[test]
fn exits_cleanly_at_end_of_input() {
    let mut client = Client::start();
    client.ok("hello", json!({}));
    client.close_stdin();
    let (status, _) = client.wait();
    assert_eq!(status.code(), Some(0));
}

#[test]
fn exits_with_2_on_a_truncated_frame() {
    let mut client = Client::start();
    client.ok("hello", json!({}));
    let mut partial = 50u32.to_le_bytes().to_vec();
    partial.extend_from_slice(b"{\"id\":");
    client.write_raw(&partial);
    let (status, stderr) = client.wait();
    assert_eq!(status.code(), Some(2));
    assert!(stderr.contains("truncated"), "{stderr}");
}

#[test]
fn exits_with_2_on_an_oversized_frame() {
    let mut client = Client::start();
    client.write_raw(&(256u32 * 1024 * 1024 + 1).to_le_bytes());
    let (status, stderr) = client.wait();
    assert_eq!(status.code(), Some(2));
    assert!(stderr.contains("exceeds"), "{stderr}");
}

#[test]
fn answers_garbage_frames_with_bad_request() {
    let mut client = Client::start();
    client.send_frame(b"\xff\xfe not json");
    let response = client.read_frame().unwrap();
    assert_eq!(response["ok"], false);
    assert_eq!(response["id"], Json::Null);
    assert_eq!(response["error"]["code"], "BAD_REQUEST");
    // Still serving.
    client.ok("hello", json!({}));
}

/// The first half of a workload: leaves a user task, a timer, a message wait
/// and a parallel branch in flight.
fn first_half(client: &mut Client) -> Vec<String> {
    for model in [
        models::PARALLEL,
        models::USER_TASK,
        models::TIMER_BOUNDARY,
        models::MESSAGE_CATCH,
    ] {
        client.ok_at(Some(1_000), "deploy", json!({ "xml": model }));
    }
    let mut keys = Vec::new();
    for (process, vars) in [
        ("parallel", json!({})),
        ("approval", json!({ "amount": 2 })),
        ("deadline", json!({})),
        ("payment", json!({ "orderId": "X" })),
    ] {
        let created = client.ok(
            "createInstance",
            json!({ "bpmnProcessId": process, "variables": vars }),
        );
        keys.push(created["instanceKey"].as_str().unwrap().to_string());
    }
    let jobs = client.ok(
        "activateJobs",
        json!({ "type": "a", "worker": "it", "maxJobs": 1, "timeoutMs": 1_000 }),
    );
    client.ok("completeJob", json!({ "jobKey": jobs["jobs"][0]["key"] }));
    keys
}

/// The second half: finishes every instance.
fn second_half(client: &mut Client) {
    let jobs = client.ok(
        "activateJobs",
        json!({ "type": "b", "worker": "it", "maxJobs": 1, "timeoutMs": 1_000 }),
    );
    client.ok("completeJob", json!({ "jobKey": jobs["jobs"][0]["key"] }));
    let snapshot = client.ok("snapshot", json!({}));
    let task = snapshot["userTasks"][0]["key"].clone();
    client.ok(
        "completeUserTask",
        json!({ "userTaskKey": task, "variables": { "approved": true } }),
    );
    client.ok(
        "publishMessage",
        json!({ "name": "payment-received", "correlationKey": "X" }),
    );
    client.ok_at(Some(1_000 + 60_000), "tick", json!({}));
}

#[test]
fn restores_a_journal_in_a_new_process_and_continues() {
    // Reference: one uninterrupted process.
    let mut reference = Client::start();
    let keys = first_half(&mut reference);
    second_half(&mut reference);
    let reference_histories: Vec<Json> = keys
        .iter()
        .map(|k| reference.ok("history", json!({ "instanceKey": k })))
        .collect();
    let reference_snapshot = reference.ok("snapshot", json!({}));
    let reference_journal = reference.journal.clone();
    reference.wait();

    // First worker runs half the workload, then goes away.
    let mut first = Client::start();
    let first_keys = first_half(&mut first);
    assert_eq!(first_keys, keys);
    let journal = first.journal.clone();
    first.close_stdin();
    assert_eq!(first.wait().0.code(), Some(0));

    // Second worker restores the journal in chunks and finishes the work.
    let mut second = Client::start();
    for chunk in journal.chunks(10) {
        let result = second.ok("restore", json!({ "records": chunk, "final": false }));
        assert!(result["buffered"].as_u64().unwrap() > 0);
    }
    let restored = second.ok("restore", json!({ "records": [], "final": true }));
    assert_eq!(restored["seq"], journal.len() as u64);
    assert_eq!(restored["clock"], 1_000);
    let hello = second.ok("hello", json!({}));
    assert_eq!(hello["seq"], journal.len() as u64);
    second.journal = journal;
    second_half(&mut second);

    for (key, expected) in keys.iter().zip(&reference_histories) {
        let history = second.ok("history", json!({ "instanceKey": key }));
        assert_eq!(&history, expected, "history of {key}");
        let instance = second.ok("getInstance", json!({ "instanceKey": key }));
        assert_eq!(instance["instance"]["state"], "COMPLETED");
    }
    assert_eq!(second.ok("snapshot", json!({})), reference_snapshot);
    assert_eq!(second.journal, reference_journal);
    let (status, stderr) = second.wait();
    assert_eq!(status.code(), Some(0));
    assert!(stderr.is_empty(), "{stderr}");
}

#[test]
fn rejects_restore_after_events() {
    let mut client = Client::start();
    client.ok("deploy", json!({ "xml": models::ONE_TASK }));
    let response = client.request("restore", None, json!({ "records": [], "final": true }));
    assert_eq!(response["error"]["code"], "INVALID_STATE");
}

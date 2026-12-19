//! Worker-level tests: every operation, driven through `Worker::handle_request`
//! exactly as the main loop does (minus the framing, covered in `serve_*`).

use std::io::Cursor;

use serde_json::{json, Value as Json};

use crate::framing::{read_frame, write_frame};
use crate::models;
use crate::worker::Worker;

/// A test driver: numbers requests, checks responses and keeps the journal.
struct Driver {
    worker: Worker,
    id: u64,
    journal: Vec<String>,
}

impl Driver {
    fn new() -> Self {
        Self {
            worker: Worker::new(),
            id: 0,
            journal: Vec::new(),
        }
    }

    fn send(&mut self, request: Json) -> Json {
        let out = self.worker.handle_request(&request);
        serde_json::from_slice(&out.response).unwrap()
    }

    fn call_at(&mut self, now: Option<u64>, op: &str, args: Json) -> Json {
        self.id += 1;
        let mut request = json!({ "id": self.id, "op": op, "args": args });
        if let Some(now) = now {
            request["now"] = json!(now);
        }
        let response = self.send(request);
        assert_eq!(response["id"], self.id);
        if response["ok"] == true {
            if let Some(records) = response.get("records") {
                let records = records.as_array().unwrap();
                assert!(!records.is_empty(), "records present but empty");
                for record in records {
                    let line = record.as_str().unwrap().to_string();
                    let parsed: Json = serde_json::from_str(&line).unwrap();
                    assert_eq!(parsed["seq"], self.journal.len() as u64 + 1, "seq gap");
                    self.journal.push(line);
                }
            }
        } else {
            assert!(response.get("records").is_none());
            assert!(response.get("result").is_none());
        }
        response
    }

    fn ok_at(&mut self, now: u64, op: &str, args: Json) -> Json {
        let response = self.call_at(Some(now), op, args);
        assert_eq!(response["ok"], true, "{op} failed: {response}");
        response["result"].clone()
    }

    fn ok(&mut self, op: &str, args: Json) -> Json {
        let response = self.call_at(None, op, args);
        assert_eq!(response["ok"], true, "{op} failed: {response}");
        response["result"].clone()
    }

    /// Calls `op` expecting a failure; returns the error code.
    fn err(&mut self, op: &str, args: Json) -> String {
        let seq_before = self.worker.seq();
        let response = self.call_at(None, op, args);
        assert_eq!(
            response["ok"], false,
            "{op} unexpectedly succeeded: {response}"
        );
        assert_eq!(
            self.worker.seq(),
            seq_before,
            "a failed request emitted events"
        );
        assert!(response["error"]["message"].as_str().is_some());
        response["error"]["code"].as_str().unwrap().to_string()
    }

    fn deploy(&mut self, xml: &str) -> Json {
        self.ok("deploy", json!({ "xml": xml }))
    }

    fn create(&mut self, process: &str, variables: Json) -> String {
        let result = self.ok(
            "createInstance",
            json!({ "bpmnProcessId": process, "variables": variables }),
        );
        result["instanceKey"].as_str().unwrap().to_string()
    }

    fn activate(&mut self, job_type: &str, max: u64) -> Vec<Json> {
        let result = self.ok(
            "activateJobs",
            json!({ "type": job_type, "worker": "test", "maxJobs": max, "timeoutMs": 30_000 }),
        );
        result["jobs"].as_array().unwrap().clone()
    }

    fn complete(&mut self, job: &Json, variables: Json) {
        self.ok(
            "completeJob",
            json!({ "jobKey": job["key"], "variables": variables }),
        );
    }

    fn instance(&mut self, key: &str) -> Json {
        self.ok("getInstance", json!({ "instanceKey": key }))["instance"].clone()
    }

    fn state_of(&mut self, key: &str) -> String {
        self.instance(key)["state"].as_str().unwrap().to_string()
    }

    fn history(&mut self, key: &str) -> Json {
        self.ok("history", json!({ "instanceKey": key }))
    }

    fn snapshot(&mut self) -> Json {
        self.ok("snapshot", json!({}))
    }
}

fn ids(value: &Json) -> Vec<String> {
    value
        .as_array()
        .unwrap()
        .iter()
        .map(|v| v.as_str().unwrap().to_string())
        .collect()
}

fn flows(history: &Json) -> Vec<String> {
    history["takenSequenceFlows"]
        .as_array()
        .unwrap()
        .iter()
        .map(|f| f["id"].as_str().unwrap().to_string())
        .collect()
}

// ---------------------------------------------------------------- envelope

#[test]
fn hello_reports_versions_and_a_fresh_state() {
    let mut d = Driver::new();
    let hello = d.ok("hello", json!(null));
    assert_eq!(hello["protocol"], 1);
    assert_eq!(hello["workerVersion"], env!("CARGO_PKG_VERSION"));
    assert_eq!(hello["engineRevision"], crate::ENGINE_REVISION);
    assert_eq!(hello["seq"], 0);
    assert_eq!(hello["clock"], 0);
}

#[test]
fn engine_revision_matches_the_cargo_dependency() {
    let manifest = include_str!("../Cargo.toml");
    assert_eq!(crate::ENGINE_REVISION.len(), 40);
    assert!(
        manifest.contains(&format!("rev = \"{}\"", crate::ENGINE_REVISION)),
        "Cargo.toml must pin engine-core to NANOBPM_VERSION"
    );
    assert_eq!(
        crate::version_line(),
        format!(
            "nanobpm_worker {} (engine {})",
            env!("CARGO_PKG_VERSION"),
            crate::ENGINE_REVISION
        )
    );
}

#[test]
fn rejects_malformed_envelopes() {
    let mut d = Driver::new();
    let not_json = d.worker.handle_frame(b"{nope");
    let not_json: Json = serde_json::from_slice(&not_json.response).unwrap();
    assert_eq!(not_json["ok"], false);
    assert_eq!(not_json["id"], Json::Null);
    assert_eq!(not_json["error"]["code"], "BAD_REQUEST");

    let cases = [
        json!([1, 2]),
        json!({ "op": "hello" }),
        json!({ "id": "1", "op": "hello" }),
        json!({ "id": 1 }),
        json!({ "id": 1, "op": 5 }),
        json!({ "id": 1, "op": "nope" }),
        json!({ "id": 1, "op": "hello", "args": [] }),
        json!({ "id": 1, "op": "hello", "now": -5 }),
        json!({ "id": 1, "op": "hello", "now": "5" }),
    ];
    for case in cases {
        let response = d.send(case.clone());
        assert_eq!(response["ok"], false, "{case}");
        assert_eq!(response["error"]["code"], "BAD_REQUEST", "{case}");
    }
    // The id is echoed whenever it could be read.
    let response = d.send(json!({ "id": 77, "op": "nope" }));
    assert_eq!(response["id"], 77);
    assert!(response["error"]["message"]
        .as_str()
        .unwrap()
        .contains("nope"));
    // A valid frame through handle_frame.
    let ok = d.worker.handle_frame(br#"{"id":5,"op":"stats"}"#);
    let ok: Json = serde_json::from_slice(&ok.response).unwrap();
    assert_eq!(ok["ok"], true);
    assert_eq!(ok["id"], 5);
    assert!(ok.get("records").is_none());
}

#[test]
fn clock_advances_and_never_moves_backwards() {
    let mut d = Driver::new();
    assert_eq!(d.ok_at(1_000, "stats", json!({}))["clock"], 1_000);
    assert_eq!(d.ok_at(500, "stats", json!({}))["clock"], 1_000);
    assert_eq!(d.ok("stats", json!({}))["clock"], 1_000);
    assert_eq!(d.ok_at(2_000, "hello", json!({}))["clock"], 2_000);
    assert_eq!(d.worker.clock(), 2_000);

    d.deploy(models::ONE_TASK);
    d.ok_at(1_500, "createInstance", json!({ "bpmnProcessId": "order" }));
    let last: Json = serde_json::from_str(d.journal.last().unwrap()).unwrap();
    assert_eq!(last["now"], 2_000, "records are stamped with the clock");
    let jobs = d.ok_at(
        3_000,
        "activateJobs",
        json!({ "type": "charge", "worker": "w", "maxJobs": 1, "timeoutMs": 10 }),
    );
    assert_eq!(jobs["jobs"][0]["deadline"], 3_010);
}

#[test]
fn a_panic_becomes_an_internal_error_and_the_worker_survives() {
    let mut d = Driver::new();
    assert_eq!(d.err("panic", json!({})), "INTERNAL");
    assert_eq!(d.ok("hello", json!({}))["protocol"], 1);
}

#[test]
fn shutdown_answers_then_asks_to_exit() {
    let mut worker = Worker::new();
    let outcome = worker.handle_request(&json!({ "id": 1, "op": "shutdown" }));
    assert!(outcome.shutdown);
    let response: Json = serde_json::from_slice(&outcome.response).unwrap();
    assert_eq!(response, json!({ "id": 1, "ok": true, "result": {} }));
    let other = worker.handle_request(&json!({ "id": 2, "op": "hello" }));
    assert!(!other.shutdown);
}

// ---------------------------------------------------------------- serve loop

fn frames(requests: &[Json]) -> Vec<u8> {
    let mut input = Vec::new();
    for request in requests {
        write_frame(&mut input, &serde_json::to_vec(request).unwrap()).unwrap();
    }
    input
}

fn responses(output: Vec<u8>) -> Vec<Json> {
    let mut cursor = Cursor::new(output);
    let mut out = Vec::new();
    while let Ok(frame) = read_frame(&mut cursor) {
        out.push(serde_json::from_slice(&frame).unwrap());
    }
    out
}

#[test]
fn serve_answers_until_end_of_input() {
    let input = frames(&[
        json!({ "id": 1, "op": "hello" }),
        json!({ "id": 2, "op": "deploy", "args": { "xml": models::ONE_TASK } }),
    ]);
    let mut output = Vec::new();
    let mut diagnostics = Vec::new();
    let code = crate::serve(&mut Cursor::new(input), &mut output, &mut diagnostics);
    assert_eq!(code, crate::EXIT_OK);
    let responses = responses(output);
    assert_eq!(responses.len(), 2);
    assert_eq!(responses[1]["records"].as_array().unwrap().len(), 2);
    assert!(diagnostics.is_empty());
}

#[test]
fn serve_stops_after_shutdown() {
    let input = frames(&[
        json!({ "id": 1, "op": "shutdown" }),
        json!({ "id": 2, "op": "hello" }),
    ]);
    let mut output = Vec::new();
    let code = crate::serve(&mut Cursor::new(input), &mut output, &mut Vec::new());
    assert_eq!(code, crate::EXIT_OK);
    assert_eq!(responses(output).len(), 1);
}

#[test]
fn serve_exits_with_2_on_a_truncated_or_oversized_frame() {
    let mut input = frames(&[json!({ "id": 1, "op": "hello" })]);
    input.extend_from_slice(&100u32.to_le_bytes());
    input.extend_from_slice(b"{}");
    let mut output = Vec::new();
    let mut diagnostics = Vec::new();
    let code = crate::serve(&mut Cursor::new(input), &mut output, &mut diagnostics);
    assert_eq!(code, crate::EXIT_PROTOCOL);
    assert_eq!(responses(output).len(), 1);
    assert!(String::from_utf8(diagnostics)
        .unwrap()
        .contains("truncated"));

    let input = (crate::framing::MAX_FRAME_LEN + 1).to_le_bytes().to_vec();
    let code = crate::serve(&mut Cursor::new(input), &mut Vec::new(), &mut Vec::new());
    assert_eq!(code, crate::EXIT_PROTOCOL);
}

struct FailingWriter;

impl std::io::Write for FailingWriter {
    fn write(&mut self, _buf: &[u8]) -> std::io::Result<usize> {
        Err(std::io::Error::new(
            std::io::ErrorKind::BrokenPipe,
            "closed",
        ))
    }
    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

#[test]
fn serve_exits_with_2_when_stdout_is_gone() {
    let input = frames(&[json!({ "id": 1, "op": "hello" })]);
    let mut diagnostics = Vec::new();
    let code = crate::serve(
        &mut Cursor::new(input),
        &mut FailingWriter,
        &mut diagnostics,
    );
    assert_eq!(code, crate::EXIT_PROTOCOL);
    assert!(String::from_utf8(diagnostics).unwrap().contains("closed"));
}

// ---------------------------------------------------------------- deploy

#[test]
fn deploys_bpmn_and_versions_changes() {
    let mut d = Driver::new();
    let first = d.deploy(models::ONE_TASK);
    assert_eq!(first["decisions"], json!([]));
    let process = &first["processes"][0];
    assert_eq!(process["bpmnProcessId"], "order");
    assert_eq!(process["version"], 1);
    assert!(process["processDefinitionKey"]
        .as_str()
        .unwrap()
        .parse::<u64>()
        .is_ok());

    // Redeploying the identical model keeps the version.
    let same = d.deploy(models::ONE_TASK);
    assert_eq!(same["processes"][0]["version"], 1);
    assert_eq!(
        same["processes"][0]["processDefinitionKey"],
        process["processDefinitionKey"]
    );

    // A changed model is a new version.
    let changed = models::ONE_TASK.replace("Charge card", "Charge the card");
    let second = d.deploy(&changed);
    assert_eq!(second["processes"][0]["version"], 2);

    // Instances start on the latest version unless one is requested.
    let latest = d.ok("createInstance", json!({ "bpmnProcessId": "order" }));
    assert_eq!(latest["version"], 2);
    let pinned = d.ok(
        "createInstance",
        json!({ "bpmnProcessId": "order", "version": 1 }),
    );
    assert_eq!(pinned["version"], 1);
    assert_eq!(
        pinned["processDefinitionKey"],
        process["processDefinitionKey"]
    );
    assert_eq!(pinned["bpmnProcessId"], "order");
}

#[test]
fn deploys_dmn_and_reports_parse_errors() {
    let mut d = Driver::new();
    let deployed = d.ok(
        "deploy",
        json!({ "xml": models::RISK_DMN, "name": "risk.dmn" }),
    );
    assert_eq!(deployed["processes"], json!([]));
    assert_eq!(deployed["decisions"][0]["decisionId"], "risk");
    assert_eq!(deployed["decisions"][0]["version"], 1);
    assert!(deployed["decisions"][0]["decisionKey"].is_string());

    assert_eq!(
        d.err("deploy", json!({ "xml": "<not-xml", "name": "x.bpmn" })),
        "PARSE_ERROR"
    );
    assert_eq!(
        d.err("deploy", json!({ "xml": "<definitions xmlns=\"https://www.omg.org/spec/DMN/20191111/MODEL/\"><decision/>" })),
        "PARSE_ERROR"
    );
    let empty = crate::bpmn_definitions!("");
    assert_eq!(d.err("deploy", json!({ "xml": empty })), "PARSE_ERROR");
    assert_eq!(d.err("deploy", json!({})), "BAD_REQUEST");
    assert_eq!(d.err("deploy", json!({ "xml": 5 })), "BAD_REQUEST");
}

// ---------------------------------------------------------------- instances

#[test]
fn creates_instances_with_metadata() {
    let mut d = Driver::new();
    d.deploy(models::ONE_TASK);
    let result = d.ok(
        "createInstance",
        json!({
            "bpmnProcessId": "order",
            "variables": { "amount": 12.5, "customer": { "id": 7 } },
            "businessId": "order-42",
            "tags": ["vip"]
        }),
    );
    let key = result["instanceKey"].as_str().unwrap().to_string();
    let instance = d.instance(&key);
    assert_eq!(instance["state"], "ACTIVE");
    assert_eq!(instance["bpmnProcessId"], "order");
    assert_eq!(instance["businessId"], "order-42");
    assert_eq!(instance["tags"], json!(["vip"]));
    assert_eq!(instance["activeElementIds"], json!(["charge"]));
    assert_eq!(
        instance["variables"],
        json!({ "amount": 12.5, "customer": { "id": 7 } })
    );

    let job = &d.activate("charge", 1)[0];
    assert_eq!(job["businessId"], "order-42");
    assert_eq!(job["tags"], json!(["vip"]));

    assert_eq!(
        d.err("createInstance", json!({ "bpmnProcessId": "missing" })),
        "NOT_FOUND"
    );
    assert_eq!(
        d.err(
            "createInstance",
            json!({ "bpmnProcessId": "order", "variables": [1] })
        ),
        "INVALID_ARGUMENT"
    );
    assert_eq!(d.err("createInstance", json!({})), "BAD_REQUEST");
    assert_eq!(
        d.err(
            "createInstance",
            json!({ "bpmnProcessId": "order", "tags": "x" })
        ),
        "BAD_REQUEST"
    );
    assert_eq!(
        d.err(
            "createInstance",
            json!({ "bpmnProcessId": "order", "version": 9 })
        ),
        "NOT_FOUND"
    );
}

#[test]
fn cancels_instances() {
    let mut d = Driver::new();
    d.deploy(models::ONE_TASK);
    let key = d.create("order", json!({}));
    d.ok("cancelInstance", json!({ "instanceKey": key }));
    assert_eq!(d.state_of(&key), "CANCELED");
    let snapshot = d.snapshot();
    assert_eq!(snapshot["jobs"], json!([]));
    assert!(d.history(&key)["activeElementIds"]
        .as_array()
        .unwrap()
        .is_empty());
    assert_eq!(
        d.err("cancelInstance", json!({ "instanceKey": key })),
        "NOT_FOUND"
    );
    assert_eq!(
        d.err("cancelInstance", json!({ "instanceKey": "123456" })),
        "NOT_FOUND"
    );
    assert_eq!(
        d.err("cancelInstance", json!({ "instanceKey": "abc" })),
        "INVALID_ARGUMENT"
    );
    assert_eq!(
        d.err("cancelInstance", json!({ "instanceKey": 5 })),
        "BAD_REQUEST"
    );
}

#[test]
fn queries_unknown_instances() {
    let mut d = Driver::new();
    assert_eq!(
        d.ok("getInstance", json!({ "instanceKey": "99" }))["instance"],
        Json::Null
    );
    assert_eq!(
        d.err("history", json!({ "instanceKey": "99" })),
        "NOT_FOUND"
    );
    assert_eq!(
        d.err("getInstance", json!({ "instanceKey": "x" })),
        "INVALID_ARGUMENT"
    );
    assert_eq!(d.err("history", json!({})), "BAD_REQUEST");
}

// ---------------------------------------------------------------- jobs

#[test]
fn runs_a_service_task_through_activate_and_complete() {
    let mut d = Driver::new();
    d.deploy(models::ONE_TASK);
    let key = d.create("order", json!({ "amount": 10 }));
    let jobs = d.activate("charge", 10);
    assert_eq!(jobs.len(), 1);
    let job = &jobs[0];
    assert_eq!(job["type"], "charge");
    assert_eq!(job["instanceKey"], key);
    assert_eq!(job["elementId"], "charge");
    assert_eq!(job["bpmnProcessId"], "order");
    assert_eq!(job["processDefinitionVersion"], 1);
    assert_eq!(job["worker"], "test");
    assert_eq!(job["retries"], 3);
    assert_eq!(job["deadline"], 30_000);
    assert_eq!(job["customHeaders"], json!({ "currency": "EUR" }));
    assert_eq!(job["variables"], json!({ "amount": 10 }));
    assert_eq!(job["businessId"], Json::Null);
    assert!(job["elementInstanceKey"].is_string());
    assert!(job["processDefinitionKey"].is_string());

    let snapshot = d.snapshot();
    assert_eq!(snapshot["jobs"][0]["state"], "ACTIVATED");
    assert_eq!(snapshot["jobs"][0]["worker"], "test");

    // Already locked: nothing more to activate.
    assert!(d.activate("charge", 10).is_empty());

    d.complete(job, json!({ "charged": true }));
    let instance = d.instance(&key);
    assert_eq!(instance["state"], "COMPLETED");
    assert_eq!(
        instance["variables"],
        json!({ "amount": 10, "charged": true })
    );
    assert_eq!(instance["activeElementIds"], json!([]));

    let history = d.history(&key);
    assert_eq!(
        ids(&history["completedElementIds"]),
        vec!["start", "charge", "end"]
    );
    assert_eq!(flows(&history), vec!["f1", "f2"]);
    assert_eq!(history["takenSequenceFlows"][0]["from"], "start");
    assert_eq!(history["takenSequenceFlows"][0]["to"], "charge");

    let code = d.err("completeJob", json!({ "jobKey": job["key"] }));
    assert!(code == "REJECTED" || code == "NOT_FOUND", "{code}");
    assert_eq!(
        d.err("completeJob", json!({ "jobKey": "424242" })),
        "NOT_FOUND"
    );
}

#[test]
fn a_job_must_be_activated_before_it_is_completed() {
    let mut d = Driver::new();
    d.deploy(models::ONE_TASK);
    d.create("order", json!({}));
    let job_key = d.snapshot()["jobs"][0]["key"].clone();
    assert_eq!(d.snapshot()["jobs"][0]["state"], "CREATED");
    assert_eq!(
        d.err("completeJob", json!({ "jobKey": job_key })),
        "REJECTED"
    );
    assert_eq!(
        d.err(
            "failJob",
            json!({ "jobKey": job_key, "retries": 1, "errorMessage": "x" })
        ),
        "REJECTED"
    );
    assert_eq!(
        d.err("throwError", json!({ "jobKey": job_key, "errorCode": "E" })),
        "REJECTED"
    );
}

#[test]
fn validates_activate_jobs_arguments() {
    let mut d = Driver::new();
    d.deploy(models::ONE_TASK);
    for _ in 0..3 {
        d.create("order", json!({}));
    }
    let base = json!({ "type": "charge", "worker": "w", "maxJobs": 2, "timeoutMs": 1000 });
    let mut zero = base.clone();
    zero["maxJobs"] = json!(0);
    assert_eq!(d.err("activateJobs", zero), "INVALID_ARGUMENT");
    let mut no_timeout = base.clone();
    no_timeout["timeoutMs"] = json!(0);
    assert_eq!(d.err("activateJobs", no_timeout), "INVALID_ARGUMENT");
    let mut no_type = base.clone();
    no_type.as_object_mut().unwrap().remove("type");
    assert_eq!(d.err("activateJobs", no_type), "BAD_REQUEST");
    let mut text = base.clone();
    text["maxJobs"] = json!("2");
    assert_eq!(d.err("activateJobs", text), "BAD_REQUEST");

    let first = d.ok("activateJobs", base.clone());
    assert_eq!(first["jobs"].as_array().unwrap().len(), 2);
    let rest = d.ok("activateJobs", base.clone());
    assert_eq!(rest["jobs"].as_array().unwrap().len(), 1);
    // No job of that type: an empty list and no records.
    let response = d.call_at(
        None,
        "activateJobs",
        json!({ "type": "other", "worker": "w", "maxJobs": 5, "timeoutMs": 1000 }),
    );
    assert_eq!(response["result"]["jobs"], json!([]));
    assert!(response.get("records").is_none());
}

#[test]
fn failed_jobs_retry_after_back_off_then_raise_an_incident() {
    let mut d = Driver::new();
    d.deploy(models::ONE_TASK);
    let key = d.create("order", json!({}));
    let job = d.activate("charge", 1)[0].clone();
    d.ok_at(
        1_000,
        "failJob",
        json!({ "jobKey": job["key"], "retries": 2, "errorMessage": "card declined", "retryBackOffMs": 5_000, "variables": { "attempt": 1 } }),
    );
    let snapshot = d.snapshot();
    assert_eq!(snapshot["jobs"][0]["retries"], 2);
    assert_eq!(snapshot["jobs"][0]["state"], "CREATED");
    assert_eq!(snapshot["jobs"][0]["errorMessage"], "card declined");
    // Failure variables are local to the task: the instance does not see them.
    assert!(d.instance(&key)["variables"].get("attempt").is_none());
    // Still backing off.
    assert!(d.ok_at(
        5_999,
        "activateJobs",
        json!({ "type": "charge", "worker": "w", "maxJobs": 1, "timeoutMs": 100 })
    )["jobs"]
        .as_array()
        .unwrap()
        .is_empty());
    let again = d.ok_at(
        6_000,
        "activateJobs",
        json!({ "type": "charge", "worker": "w", "maxJobs": 1, "timeoutMs": 100 }),
    )["jobs"][0]
        .clone();
    assert_eq!(again["retries"], 2);
    assert_eq!(again["variables"]["attempt"], 1);

    // No retries left: an incident.
    d.ok(
        "failJob",
        json!({ "jobKey": again["key"], "retries": 0, "errorMessage": "gave up" }),
    );
    assert_eq!(d.state_of(&key), "INCIDENT");
    let snapshot = d.snapshot();
    let incident = &snapshot["incidents"][0];
    assert_eq!(incident["type"], "JOB_NO_RETRIES");
    assert_eq!(incident["elementId"], "charge");
    assert_eq!(incident["jobKey"], job["key"]);
    assert_eq!(incident["instanceKey"], key);
    assert_eq!(incident["message"], "gave up");
    assert_eq!(snapshot["jobs"][0]["state"], "FAILED");
    assert_eq!(d.history(&key)["incidentElementIds"], json!(["charge"]));
    assert_eq!(d.ok("stats", json!({}))["incidents"], 1);

    // Give the job retries back, resolve the incident, finish the work.
    d.ok(
        "updateJobRetries",
        json!({ "jobKey": job["key"], "retries": 1 }),
    );
    d.ok("resolveIncident", json!({ "incidentKey": incident["key"] }));
    assert_eq!(d.state_of(&key), "ACTIVE");
    assert!(d.history(&key)["incidentElementIds"]
        .as_array()
        .unwrap()
        .is_empty());
    let retried = d.activate("charge", 1)[0].clone();
    d.complete(&retried, json!({}));
    assert_eq!(d.state_of(&key), "COMPLETED");
    assert_eq!(d.snapshot()["incidents"], json!([]));

    assert_eq!(
        d.err("resolveIncident", json!({ "incidentKey": incident["key"] })),
        "REJECTED"
    );
    assert_eq!(
        d.err("resolveIncident", json!({ "incidentKey": "777777" })),
        "NOT_FOUND"
    );
    assert_eq!(
        d.err(
            "updateJobRetries",
            json!({ "jobKey": "777777", "retries": 1 })
        ),
        "NOT_FOUND"
    );
    assert_eq!(
        d.err("failJob", json!({ "jobKey": job["key"], "retries": 1 })),
        "BAD_REQUEST"
    );
}

#[test]
fn a_thrown_error_is_caught_by_the_boundary_event() {
    let mut d = Driver::new();
    d.deploy(models::ERROR_BOUNDARY);
    let key = d.create("checkout", json!({}));
    let job = d.activate("pay", 1)[0].clone();
    d.ok(
        "throwError",
        json!({ "jobKey": job["key"], "errorCode": "PAYMENT_FAILED", "errorMessage": "insufficient funds", "variables": { "reason": "funds" } }),
    );
    let instance = d.instance(&key);
    assert_eq!(instance["state"], "COMPLETED");
    assert_eq!(instance["variables"]["reason"], "funds");
    let history = d.history(&key);
    let completed = ids(&history["completedElementIds"]);
    assert!(completed.contains(&"onError".to_string()));
    assert!(completed.contains(&"failed".to_string()));
    assert!(!completed.contains(&"paid".to_string()));
    assert!(
        !completed.contains(&"pay".to_string()),
        "the task was terminated"
    );
    assert_eq!(flows(&history), vec!["f1", "f3"]);
}

#[test]
fn an_uncaught_error_raises_an_incident() {
    let mut d = Driver::new();
    d.deploy(models::ONE_TASK);
    let key = d.create("order", json!({}));
    let job = d.activate("charge", 1)[0].clone();
    d.ok(
        "throwError",
        json!({ "jobKey": job["key"], "errorCode": "NOPE" }),
    );
    assert_eq!(d.state_of(&key), "INCIDENT");
    let snapshot = d.snapshot();
    assert_eq!(snapshot["incidents"][0]["type"], "UNHANDLED_ERROR_EVENT");
    assert_eq!(snapshot["jobs"][0]["state"], "ERROR_THROWN");
}

#[test]
fn tick_expires_job_locks() {
    let mut d = Driver::new();
    d.deploy(models::ONE_TASK);
    d.create("order", json!({}));
    let activate = json!({ "type": "charge", "worker": "w", "maxJobs": 1, "timeoutMs": 1_000 });
    let job = d.ok_at(10_000, "activateJobs", activate.clone())["jobs"][0].clone();
    assert_eq!(job["deadline"], 11_000);
    let early = d.ok_at(10_999, "tick", json!({}));
    assert_eq!(early["warnings"], json!([]));
    assert_eq!(d.snapshot()["jobs"][0]["state"], "ACTIVATED");
    d.ok_at(11_000, "tick", json!({}));
    assert_eq!(d.snapshot()["jobs"][0]["state"], "CREATED");
    let again = d.ok("activateJobs", activate);
    assert_eq!(again["jobs"][0]["key"], job["key"]);
}

// ---------------------------------------------------------------- user tasks

#[test]
fn drives_a_user_task() {
    let mut d = Driver::new();
    d.deploy(models::USER_TASK);
    let key = d.create("approval", json!({ "amount": 21 }));
    let snapshot = d.snapshot();
    let task = snapshot["userTasks"][0].clone();
    assert_eq!(task["instanceKey"], key);
    assert_eq!(task["elementId"], "review");
    assert_eq!(task["bpmnProcessId"], "approval");
    assert_eq!(task["name"], "Review request");
    assert_eq!(task["state"], "CREATED");
    assert_eq!(task["assignee"], Json::Null);
    assert_eq!(task["candidateGroups"], json!(["managers"]));
    assert_eq!(task["candidateUsers"], json!([]));
    assert_eq!(task["dueDate"], Json::Null);
    assert_eq!(task["followUpDate"], Json::Null);
    assert_eq!(task["priority"], 50);
    // The task sees its local input mapping on top of the instance variables.
    assert_eq!(task["variables"], json!({ "amount": 21, "doubled": 42 }));
    assert_eq!(d.instance(&key)["variables"], json!({ "amount": 21 }));
    let task_key = task["key"].clone();

    d.ok(
        "assignUserTask",
        json!({ "userTaskKey": task_key, "assignee": "anna" }),
    );
    assert_eq!(d.snapshot()["userTasks"][0]["assignee"], "anna");
    assert_eq!(
        d.err(
            "assignUserTask",
            json!({ "userTaskKey": task_key, "assignee": "bob" })
        ),
        "REJECTED"
    );
    d.ok(
        "assignUserTask",
        json!({ "userTaskKey": task_key, "assignee": "bob", "allowOverride": true }),
    );
    assert_eq!(d.snapshot()["userTasks"][0]["assignee"], "bob");
    d.ok("unassignUserTask", json!({ "userTaskKey": task_key }));
    assert_eq!(d.snapshot()["userTasks"][0]["assignee"], Json::Null);
    assert_eq!(d.ok("stats", json!({}))["userTasks"], 1);

    d.ok(
        "completeUserTask",
        json!({ "userTaskKey": task_key, "variables": { "approved": true } }),
    );
    let instance = d.instance(&key);
    assert_eq!(instance["state"], "COMPLETED");
    assert_eq!(instance["variables"]["approved"], true);
    assert_eq!(d.snapshot()["userTasks"], json!([]));
    assert_eq!(
        ids(&d.history(&key)["completedElementIds"]),
        vec!["start", "review", "end"]
    );

    let code = d.err("completeUserTask", json!({ "userTaskKey": task_key }));
    assert!(code == "REJECTED" || code == "NOT_FOUND", "{code}");
    assert_eq!(
        d.err(
            "assignUserTask",
            json!({ "userTaskKey": "999999", "assignee": "x" })
        ),
        "NOT_FOUND"
    );
    assert_eq!(
        d.err("unassignUserTask", json!({ "userTaskKey": "999999" })),
        "NOT_FOUND"
    );
    assert_eq!(
        d.err("assignUserTask", json!({ "userTaskKey": task_key })),
        "BAD_REQUEST"
    );
}

// ---------------------------------------------------------------- events

#[test]
fn correlates_messages_by_key() {
    let mut d = Driver::new();
    d.deploy(models::MESSAGE_CATCH);
    let key = d.create("payment", json!({ "orderId": "A-1" }));
    let snapshot = d.snapshot();
    let subscription = &snapshot["messageSubscriptions"][0];
    assert_eq!(subscription["messageName"], "payment-received");
    assert_eq!(subscription["correlationKey"], "A-1");
    assert_eq!(subscription["elementId"], "wait");
    assert_eq!(subscription["instanceKey"], key);

    // Wrong key: no correlation, no buffering (TTL 0).
    d.ok(
        "publishMessage",
        json!({ "name": "payment-received", "correlationKey": "B-2" }),
    );
    assert_eq!(d.state_of(&key), "ACTIVE");

    d.ok(
        "publishMessage",
        json!({ "name": "payment-received", "correlationKey": "A-1", "variables": { "paid": 99 } }),
    );
    let instance = d.instance(&key);
    assert_eq!(instance["state"], "COMPLETED");
    assert_eq!(instance["variables"]["paid"], 99);
    assert_eq!(d.snapshot()["messageSubscriptions"], json!([]));
    assert_eq!(
        d.err("publishMessage", json!({ "name": "payment-received" })),
        "BAD_REQUEST"
    );
}

#[test]
fn buffers_messages_with_a_time_to_live() {
    let mut d = Driver::new();
    d.deploy(models::MESSAGE_CATCH);
    d.ok_at(
        1_000,
        "publishMessage",
        json!({ "name": "payment-received", "correlationKey": "early", "timeToLiveMs": 60_000, "messageId": "m-1" }),
    );
    // The same message id is still buffered.
    assert_eq!(
        d.err(
            "publishMessage",
            json!({ "name": "payment-received", "correlationKey": "early", "timeToLiveMs": 60_000, "messageId": "m-1" })
        ),
        "REJECTED"
    );
    let buffered = d.create("payment", json!({ "orderId": "early" }));
    assert_eq!(d.state_of(&buffered), "COMPLETED");

    // Without a TTL nothing waits for a later subscriber.
    d.ok(
        "publishMessage",
        json!({ "name": "payment-received", "correlationKey": "late" }),
    );
    let waiting = d.create("payment", json!({ "orderId": "late" }));
    assert_eq!(d.state_of(&waiting), "ACTIVE");
    assert_eq!(
        d.err(
            "publishMessage",
            json!({ "name": "x", "correlationKey": "y", "timeToLiveMs": -1 })
        ),
        "INVALID_ARGUMENT"
    );
}

#[test]
fn broadcasts_signals() {
    let mut d = Driver::new();
    d.deploy(models::SIGNAL_CATCH);
    let a = d.create("signalled", json!({}));
    let b = d.create("signalled", json!({}));
    let snapshot = d.snapshot();
    assert_eq!(snapshot["signalSubscriptions"].as_array().unwrap().len(), 2);
    assert_eq!(snapshot["signalSubscriptions"][0]["signalName"], "go");
    d.ok(
        "broadcastSignal",
        json!({ "name": "go", "variables": { "went": true } }),
    );
    assert_eq!(d.state_of(&a), "COMPLETED");
    assert_eq!(d.state_of(&b), "COMPLETED");
    assert_eq!(d.instance(&a)["variables"]["went"], true);
    assert_eq!(d.err("broadcastSignal", json!({})), "BAD_REQUEST");
}

#[test]
fn tick_fires_a_due_timer() {
    let mut d = Driver::new();
    d.deploy(models::TIMER_BOUNDARY);
    let key = d.ok_at(
        1_000_000,
        "createInstance",
        json!({ "bpmnProcessId": "deadline" }),
    )["instanceKey"]
        .as_str()
        .unwrap()
        .to_string();
    let snapshot = d.snapshot();
    let timer = &snapshot["timers"][0];
    assert_eq!(timer["elementId"], "timeout");
    assert_eq!(timer["dueAt"], 1_060_000);
    assert_eq!(timer["instanceKey"], key);
    assert_eq!(d.ok("stats", json!({}))["timers"], 1);

    let seq = d.worker.seq();
    let early = d.call_at(Some(1_059_999), "tick", json!({}));
    assert_eq!(early["ok"], true);
    assert!(early.get("records").is_none(), "nothing was due");
    assert_eq!(d.worker.seq(), seq);
    assert_eq!(d.state_of(&key), "ACTIVE");

    d.ok_at(1_060_000, "tick", json!({}));
    assert_eq!(d.state_of(&key), "COMPLETED");
    let snapshot = d.snapshot();
    assert_eq!(snapshot["timers"], json!([]));
    assert_eq!(
        snapshot["jobs"],
        json!([]),
        "the interrupted task's job is canceled"
    );
    let history = d.history(&key);
    let completed = ids(&history["completedElementIds"]);
    assert!(completed.contains(&"timeout".to_string()));
    assert!(completed.contains(&"timedOut".to_string()));
    assert_eq!(flows(&history), vec!["f1", "f3"]);
    let last: Json = serde_json::from_str(d.journal.last().unwrap()).unwrap();
    assert_eq!(last["now"], 1_060_000);
}

// ---------------------------------------------------------------- gateways and scopes

#[test]
fn joins_parallel_branches() {
    let mut d = Driver::new();
    d.deploy(models::PARALLEL);
    let key = d.create("parallel", json!({}));
    let mut active = ids(&d.instance(&key)["activeElementIds"]);
    active.sort();
    assert_eq!(active, vec!["taskA", "taskB"]);

    let a = d.activate("a", 1)[0].clone();
    d.complete(&a, json!({ "a": 1 }));
    let history = d.history(&key);
    assert_eq!(history["activeElementIds"], json!(["taskB"]));
    assert!(ids(&history["completedElementIds"]).contains(&"taskA".to_string()));
    assert_eq!(d.state_of(&key), "ACTIVE");

    let b = d.activate("b", 1)[0].clone();
    d.complete(&b, json!({ "b": 2 }));
    assert_eq!(d.state_of(&key), "COMPLETED");
    let history = d.history(&key);
    let mut taken = flows(&history);
    taken.sort();
    assert_eq!(taken, vec!["f1", "f2", "f3", "f4", "f5", "f6"]);
    let completed = ids(&history["completedElementIds"]);
    assert!(completed.contains(&"join".to_string()));
    assert!(completed.contains(&"end".to_string()));
    assert_eq!(d.instance(&key)["variables"], json!({ "a": 1, "b": 2 }));
}

#[test]
fn runs_a_multi_instance_task() {
    let mut d = Driver::new();
    d.deploy(models::MULTI_INSTANCE);
    let key = d.create("batch", json!({ "items": ["x", "y", "z"] }));
    let jobs = d.activate("item", 10);
    assert_eq!(jobs.len(), 3);
    assert_eq!(
        d.instance(&key)["activeElementIds"],
        json!(["process-item"])
    );
    let mut seen = Vec::new();
    for job in &jobs {
        let item = job["variables"]["item"].as_str().unwrap().to_string();
        seen.push(item.clone());
        d.complete(job, json!({ "result": format!("{item}!") }));
    }
    seen.sort();
    assert_eq!(seen, vec!["x", "y", "z"]);
    let instance = d.instance(&key);
    assert_eq!(instance["state"], "COMPLETED");
    assert_eq!(instance["variables"]["results"], json!(["x!", "y!", "z!"]));
    let history = d.history(&key);
    let completed = ids(&history["completedElementIds"]);
    // Three children and the multi-instance body.
    assert_eq!(
        completed.iter().filter(|id| *id == "process-item").count(),
        4
    );
}

#[test]
fn history_includes_sub_process_scopes() {
    let mut d = Driver::new();
    d.deploy(models::SUB_PROCESS);
    let key = d.create("nested", json!({}));
    let history = d.history(&key);
    let mut active = ids(&history["activeElementIds"]);
    active.sort();
    assert_eq!(active, vec!["innerTask", "sub"]);
    let job = d.activate("inner", 1)[0].clone();
    assert_eq!(job["instanceKey"], key);
    d.complete(&job, json!({}));
    let history = d.history(&key);
    assert_eq!(
        ids(&history["completedElementIds"]),
        vec!["start", "subStart", "innerTask", "subEnd", "sub", "end"]
    );
    assert_eq!(flows(&history), vec!["f1", "s1", "s2", "f2"]);
}

#[test]
fn a_gateway_incident_is_resolved_after_fixing_variables() {
    let mut d = Driver::new();
    d.deploy(models::GATEWAY);
    let key = d.create("route", json!({}));
    assert_eq!(d.state_of(&key), "INCIDENT");
    let snapshot = d.snapshot();
    let incident = snapshot["incidents"][0].clone();
    assert_eq!(incident["type"], "CONDITION_ERROR");
    assert_eq!(incident["elementId"], "decide");
    assert_eq!(incident["jobKey"], Json::Null);
    assert_eq!(d.history(&key)["incidentElementIds"], json!(["decide"]));

    d.ok(
        "setVariables",
        json!({ "scopeKey": key, "variables": { "approved": true } }),
    );
    d.ok("resolveIncident", json!({ "incidentKey": incident["key"] }));
    assert_eq!(d.state_of(&key), "COMPLETED");
    let history = d.history(&key);
    assert!(ids(&history["completedElementIds"]).contains(&"yes".to_string()));
    assert!(history["incidentElementIds"].as_array().unwrap().is_empty());
}

#[test]
fn sets_variables_globally_and_locally() {
    let mut d = Driver::new();
    d.deploy(models::USER_TASK);
    let key = d.create("approval", json!({ "amount": 1 }));
    let task = d.snapshot()["userTasks"][0].clone();
    d.ok(
        "setVariables",
        json!({ "scopeKey": key, "variables": { "note": "hi" } }),
    );
    assert_eq!(d.instance(&key)["variables"]["note"], "hi");
    d.ok(
        "setVariables",
        json!({ "scopeKey": task["elementInstanceKey"], "variables": { "draft": 1 }, "local": true }),
    );
    let task = d.snapshot()["userTasks"][0].clone();
    assert_eq!(task["variables"]["draft"], 1);
    assert!(d.instance(&key)["variables"].get("draft").is_none());

    assert_eq!(
        d.err("setVariables", json!({ "scopeKey": key })),
        "BAD_REQUEST"
    );
    assert_eq!(
        d.err("setVariables", json!({ "scopeKey": key, "variables": 5 })),
        "INVALID_ARGUMENT"
    );
    assert_eq!(
        d.err(
            "setVariables",
            json!({ "scopeKey": "8888888", "variables": {} })
        ),
        "NOT_FOUND"
    );
}

// ---------------------------------------------------------------- decisions

#[test]
fn evaluates_decisions() {
    let mut d = Driver::new();
    d.deploy(models::RISK_DMN);
    let result = d.ok(
        "evaluateDecision",
        json!({ "decisionId": "risk", "variables": { "amount": 5000 } }),
    );
    assert_eq!(result["output"], "high");
    assert_eq!(result["failure"], Json::Null);
    assert_eq!(result["decisionId"], "risk");
    let low = d.ok(
        "evaluateDecision",
        json!({ "decisionId": "risk", "variables": { "amount": 5 } }),
    );
    assert_eq!(low["output"], "low");
    assert_eq!(
        d.err("evaluateDecision", json!({ "decisionId": "missing" })),
        "NOT_FOUND"
    );

    d.deploy(models::BUSINESS_RULE);
    let key = d.create("assess", json!({ "amount": 10 }));
    let instance = d.instance(&key);
    assert_eq!(instance["state"], "COMPLETED");
    assert_eq!(instance["variables"]["risk"], "low");
}

#[test]
fn reports_a_failed_evaluation_with_its_records() {
    let mut d = Driver::new();
    // Two rules match every amount below 1000: a UNIQUE hit-policy violation.
    let ambiguous = models::RISK_DMN.replace("&gt;= 1000", "&lt; 2000");
    d.deploy(&ambiguous);
    let response = d.call_at(
        None,
        "evaluateDecision",
        json!({ "decisionId": "risk", "variables": { "amount": 5 } }),
    );
    // The failed evaluation is recorded as an event the host must journal, so
    // the request succeeds and carries the failure in its result.
    assert_eq!(response["ok"], true, "{response}");
    let result = &response["result"];
    assert!(result["output"].is_null());
    let failure = result["failure"].as_str().unwrap();
    assert!(failure.contains("risk"), "{failure}");
    assert!(!response["records"].as_array().unwrap().is_empty());
}

// ---------------------------------------------------------------- stats and snapshot

#[test]
fn counts_live_entities() {
    let mut d = Driver::new();
    d.deploy(models::ONE_TASK);
    d.deploy(models::USER_TASK);
    d.deploy(models::TIMER_BOUNDARY);
    let done = d.create("order", json!({}));
    d.create("order", json!({}));
    d.create("approval", json!({ "amount": 1 }));
    d.create("deadline", json!({}));
    let job = d.activate("charge", 1)[0].clone();
    assert_eq!(job["instanceKey"], done);
    d.complete(&job, json!({}));
    let stats = d.ok("stats", json!({}));
    assert_eq!(stats["instances"], 4);
    assert_eq!(stats["activeInstances"], 3);
    assert_eq!(stats["jobs"], 2);
    assert_eq!(stats["userTasks"], 1);
    assert_eq!(stats["timers"], 1);
    assert_eq!(stats["incidents"], 0);
    assert_eq!(stats["seq"], d.journal.len() as u64);

    let snapshot = d.snapshot();
    assert_eq!(snapshot["seq"], d.journal.len() as u64);
    assert_eq!(snapshot["instances"].as_array().unwrap().len(), 4);
    let states: Vec<&str> = snapshot["instances"]
        .as_array()
        .unwrap()
        .iter()
        .map(|i| i["state"].as_str().unwrap())
        .collect();
    assert_eq!(states, vec!["COMPLETED", "ACTIVE", "ACTIVE", "ACTIVE"]);
}

// ---------------------------------------------------------------- restore

/// Runs a mixed workload on `d`, leaving work in flight.
fn mixed_workload(d: &mut Driver) -> Vec<String> {
    d.ok_at(1_000, "deploy", json!({ "xml": models::PARALLEL }));
    d.deploy(models::USER_TASK);
    d.deploy(models::TIMER_BOUNDARY);
    d.deploy(models::MESSAGE_CATCH);
    d.deploy(models::MULTI_INSTANCE);
    d.deploy(models::SUB_PROCESS);
    let parallel = d.create("parallel", json!({}));
    let a = d.activate("a", 1)[0].clone();
    d.complete(&a, json!({ "a": true }));
    let approval = d.create("approval", json!({ "amount": 3 }));
    let deadline = d.ok_at(
        2_000,
        "createInstance",
        json!({ "bpmnProcessId": "deadline" }),
    )["instanceKey"]
        .as_str()
        .unwrap()
        .to_string();
    let payment = d.create("payment", json!({ "orderId": "P-1" }));
    let batch = d.create("batch", json!({ "items": [1, 2] }));
    let first = d.activate("item", 1)[0].clone();
    d.complete(&first, json!({ "result": 10 }));
    let nested = d.create("nested", json!({}));
    vec![parallel, approval, deadline, payment, batch, nested]
}

/// Finishes the workload started by [`mixed_workload`].
fn finish_workload(d: &mut Driver) {
    let b = d.activate("b", 1)[0].clone();
    d.complete(&b, json!({ "b": true }));
    let task = d.snapshot()["userTasks"][0]["key"].clone();
    d.ok("completeUserTask", json!({ "userTaskKey": task }));
    d.ok_at(62_000, "tick", json!({}));
    d.ok(
        "publishMessage",
        json!({ "name": "payment-received", "correlationKey": "P-1" }),
    );
    let item = d.activate("item", 1)[0].clone();
    d.complete(&item, json!({ "result": 20 }));
    let inner = d.activate("inner", 1)[0].clone();
    d.complete(&inner, json!({}));
}

fn restore_into(d: &mut Driver, journal: &[String], chunk: usize) -> Json {
    let mut chunks: Vec<&[String]> = journal.chunks(chunk).collect();
    let last = chunks.pop().unwrap_or(&[]);
    for (i, part) in chunks.iter().enumerate() {
        let result = d.ok("restore", json!({ "records": part, "final": false }));
        assert_eq!(result["buffered"], ((i + 1) * chunk) as u64);
    }
    d.ok("restore", json!({ "records": last, "final": true }))
}

#[test]
fn restore_round_trips_state_history_and_future_records() {
    let mut original = Driver::new();
    let keys = mixed_workload(&mut original);
    let journal = original.journal.clone();
    let snapshot_before = original.snapshot();
    let histories_before: Vec<Json> = keys.iter().map(|k| original.history(k)).collect();

    let mut restored = Driver::new();
    let result = restore_into(&mut restored, &journal, 7);
    assert_eq!(result["seq"], journal.len() as u64);
    assert_eq!(result["clock"], 2_000);
    restored.journal = journal.clone();
    assert_eq!(restored.ok("hello", json!({}))["seq"], journal.len() as u64);
    assert_eq!(restored.snapshot(), snapshot_before);
    let histories_after: Vec<Json> = keys.iter().map(|k| restored.history(k)).collect();
    assert_eq!(histories_after, histories_before);

    // Both engines continue identically: same requests, same records.
    finish_workload(&mut original);
    finish_workload(&mut restored);
    assert_eq!(restored.journal, original.journal);
    for key in &keys {
        assert_eq!(original.state_of(key), "COMPLETED", "instance {key}");
        assert_eq!(restored.history(key), original.history(key));
    }
    assert_eq!(restored.snapshot(), original.snapshot());

    // A third worker restored from the complete journal agrees too.
    let mut third = Driver::new();
    restore_into(&mut third, &original.journal, 1_000);
    assert_eq!(third.snapshot(), original.snapshot());
    for key in &keys {
        assert_eq!(third.history(key), original.history(key));
    }
}

#[test]
fn restore_keeps_a_later_host_clock() {
    let mut original = Driver::new();
    mixed_workload(&mut original);
    let mut restored = Driver::new();
    let result = restored.ok_at(
        5_000,
        "restore",
        json!({ "records": original.journal, "final": true }),
    );
    assert_eq!(result["clock"], 5_000);
}

#[test]
fn restore_is_only_allowed_on_a_fresh_worker() {
    let mut d = Driver::new();
    d.deploy(models::ONE_TASK);
    assert_eq!(
        d.err("restore", json!({ "records": [], "final": true })),
        "INVALID_STATE"
    );

    let mut empty = Driver::new();
    let result = empty.ok("restore", json!({ "final": true }));
    assert_eq!(result, json!({ "seq": 0, "clock": 0 }));
    assert_eq!(
        empty.err("restore", json!({ "records": [], "final": true })),
        "INVALID_STATE"
    );
    // The engine still works after an empty restore.
    empty.deploy(models::ONE_TASK);
}

#[test]
fn restore_rejects_bad_journals() {
    let mut source = Driver::new();
    source.deploy(models::ONE_TASK);
    source.create("order", json!({}));
    let journal = source.journal.clone();

    let mut d = Driver::new();
    let mut gap = journal.clone();
    gap.remove(1);
    assert_eq!(
        d.err("restore", json!({ "records": gap, "final": true })),
        "INVALID_ARGUMENT"
    );
    // The failed attempt is discarded: a correct journal still restores.
    let mut swapped = journal.clone();
    swapped.swap(0, 1);
    assert_eq!(
        d.err("restore", json!({ "records": swapped, "final": true })),
        "INVALID_ARGUMENT"
    );
    assert_eq!(
        d.err("restore", json!({ "records": ["garbage"], "final": true })),
        "INVALID_ARGUMENT"
    );
    assert_eq!(
        d.err("restore", json!({ "records": "x", "final": true })),
        "BAD_REQUEST"
    );
    assert_eq!(
        d.err("restore", json!({ "records": [1], "final": true })),
        "BAD_REQUEST"
    );
    assert_eq!(
        d.err("restore", json!({ "records": [], "final": "yes" })),
        "BAD_REQUEST"
    );
    let result = d.ok("restore", json!({ "records": journal, "final": true }));
    assert_eq!(result["seq"], journal.len() as u64);
    assert_eq!(d.snapshot()["jobs"].as_array().unwrap().len(), 1);
}

// ---------------------------------------------------------------- more Zeebe elements

const CALL_PARENT: &str = crate::bpmn_definitions!(
    r#"
  <bpmn:process id="parent" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:callActivity id="call">
      <bpmn:extensionElements>
        <zeebe:calledElement processId="order" propagateAllChildVariables="true" />
      </bpmn:extensionElements>
    </bpmn:callActivity>
    <bpmn:endEvent id="end" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="call" />
    <bpmn:sequenceFlow id="f2" sourceRef="call" targetRef="end" />
  </bpmn:process>"#
);

#[test]
fn runs_a_call_activity_child_instance() {
    let mut d = Driver::new();
    d.deploy(models::ONE_TASK);
    d.deploy(CALL_PARENT);
    let parent = d.create("parent", json!({ "amount": 3 }));
    let job = d.activate("charge", 1)[0].clone();
    let child = job["instanceKey"].as_str().unwrap().to_string();
    assert_ne!(child, parent);
    assert_eq!(job["variables"]["amount"], 3);
    assert_eq!(d.instance(&child)["parentInstanceKey"], parent);
    d.complete(&job, json!({ "charged": true }));
    let instance = d.instance(&parent);
    assert_eq!(instance["state"], "COMPLETED");
    assert_eq!(instance["variables"]["charged"], true);
    // Each instance has its own history.
    assert_eq!(
        ids(&d.history(&parent)["completedElementIds"]),
        vec!["start", "call", "end"]
    );
    assert_eq!(
        ids(&d.history(&child)["completedElementIds"]),
        vec!["start", "charge", "end"]
    );
}

const TIMER_AND_EVENT_GATEWAY: &str = crate::bpmn_definitions!(
    r#"
  <bpmn:message id="msg" name="reply">
    <bpmn:extensionElements><zeebe:subscription correlationKey="=ticket" /></bpmn:extensionElements>
  </bpmn:message>
  <bpmn:process id="waiting" isExecutable="true">
    <bpmn:startEvent id="start" />
    <bpmn:eventBasedGateway id="race" />
    <bpmn:intermediateCatchEvent id="gotReply">
      <bpmn:messageEventDefinition messageRef="msg" />
    </bpmn:intermediateCatchEvent>
    <bpmn:intermediateCatchEvent id="waitDay">
      <bpmn:timerEventDefinition><bpmn:timeDuration>PT24H</bpmn:timeDuration></bpmn:timerEventDefinition>
    </bpmn:intermediateCatchEvent>
    <bpmn:scriptTask id="score">
      <bpmn:extensionElements>
        <zeebe:script expression="=if escalated then 0 else 10" resultVariable="score" />
      </bpmn:extensionElements>
    </bpmn:scriptTask>
    <bpmn:endEvent id="end" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="race" />
    <bpmn:sequenceFlow id="f2" sourceRef="race" targetRef="gotReply" />
    <bpmn:sequenceFlow id="f3" sourceRef="race" targetRef="waitDay" />
    <bpmn:sequenceFlow id="f4" sourceRef="gotReply" targetRef="score" />
    <bpmn:sequenceFlow id="f5" sourceRef="waitDay" targetRef="score" />
    <bpmn:sequenceFlow id="f6" sourceRef="score" targetRef="end" />
  </bpmn:process>"#
);

#[test]
fn runs_event_based_gateways_timers_and_script_tasks() {
    let mut d = Driver::new();
    d.deploy(TIMER_AND_EVENT_GATEWAY);
    let replied = d.ok_at(
        0,
        "createInstance",
        json!({ "bpmnProcessId": "waiting", "variables": { "ticket": "T1", "escalated": false } }),
    )["instanceKey"]
        .as_str()
        .unwrap()
        .to_string();
    let timed_out = d.create("waiting", json!({ "ticket": "T2", "escalated": true }));
    let snapshot = d.snapshot();
    assert_eq!(snapshot["timers"].as_array().unwrap().len(), 2);
    assert_eq!(snapshot["timers"][0]["elementId"], "waitDay");
    assert_eq!(snapshot["timers"][0]["dueAt"], 86_400_000);
    assert_eq!(snapshot["messageSubscriptions"][0]["elementId"], "gotReply");

    d.ok(
        "publishMessage",
        json!({ "name": "reply", "correlationKey": "T1" }),
    );
    assert_eq!(d.instance(&replied)["variables"]["score"], 10);
    d.ok_at(86_400_000, "tick", json!({}));
    let instance = d.instance(&timed_out);
    assert_eq!(instance["state"], "COMPLETED");
    assert_eq!(instance["variables"]["score"], 0);
    // The engine records no SequenceFlowTaken for the gateway's outgoing
    // flow: history reports it by its ends, without an id.
    let history = d.history(&timed_out);
    let taken = history["takenSequenceFlows"].as_array().unwrap();
    assert_eq!(taken.len(), 4);
    assert_eq!(taken[1], json!({ "from": "race", "to": "waitDay" }));
    assert_eq!(taken[2]["id"], "f5");
    let replied_flows = d.history(&replied)["takenSequenceFlows"].clone();
    assert_eq!(
        replied_flows[1],
        json!({ "from": "race", "to": "gotReply" })
    );
}

const MESSAGE_START: &str = crate::bpmn_definitions!(
    r#"
  <bpmn:message id="msg" name="order-placed" />
  <bpmn:process id="byMessage" isExecutable="true">
    <bpmn:startEvent id="start"><bpmn:messageEventDefinition messageRef="msg" /></bpmn:startEvent>
    <bpmn:endEvent id="end" />
    <bpmn:sequenceFlow id="f1" sourceRef="start" targetRef="end" />
  </bpmn:process>"#
);

#[test]
fn starts_instances_from_a_message() {
    let mut d = Driver::new();
    d.deploy(MESSAGE_START);
    d.ok(
        "publishMessage",
        json!({ "name": "order-placed", "correlationKey": "", "variables": { "id": 1 } }),
    );
    let snapshot = d.snapshot();
    let instance = &snapshot["instances"][0];
    assert_eq!(instance["bpmnProcessId"], "byMessage");
    assert_eq!(instance["state"], "COMPLETED");
    assert_eq!(instance["variables"]["id"], 1);
}

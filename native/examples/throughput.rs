//! Throughput sanity check: runs N instances of a one-service-task process
//! (create, activate the job, complete it) and prints the rate.
//!
//! ```text
//! cargo run --release --example throughput -- [instances] [worker-binary]
//! ```
//!
//! Two measurements:
//! * `pipe`: through a real `nanobpm_worker` process over stdin/stdout, one
//!   request at a time, exactly as the .NET host talks to it (three round trips
//!   per instance: createInstance, activateJobs with maxJobs 1, completeJob).
//!   Needs the worker binary (default: target/release/nanobpm_worker).
//! * `in-process`: the same requests through `Worker::handle_request`, without
//!   process boundaries or framing (JSON requests, responses and journal
//!   records are still produced).
//! * `engine`: the same three engine commands applied directly to
//!   engine-core, no JSON at all: the engine's own cost.

use std::io::{BufReader, BufWriter, Read, Write};
use std::process::{Command as Process, Stdio};
use std::time::Instant;

use nanobpm_worker::{models, Worker};
use nanobpmn_engine_core::{
    bpmn, Command, Engine, Event, JobActivationOptions, Value as EngineValue,
};
use serde_json::{json, Value};

fn create(instance: usize) -> Value {
    json!({ "op": "createInstance", "args": { "bpmnProcessId": "order", "variables": { "n": instance } } })
}

fn activate() -> Value {
    json!({ "op": "activateJobs", "args": { "type": "charge", "worker": "bench", "maxJobs": 1, "timeoutMs": 60000 } })
}

fn complete(job_key: &Value) -> Value {
    json!({ "op": "completeJob", "args": { "jobKey": job_key, "variables": { "done": true } } })
}

trait Transport {
    fn call(&mut self, id: u64, request: Value) -> Value;
}

struct InProcess(Worker);

impl Transport for InProcess {
    fn call(&mut self, id: u64, mut request: Value) -> Value {
        request["id"] = json!(id);
        let outcome = self.0.handle_request(&request);
        serde_json::from_slice(&outcome.response).unwrap()
    }
}

struct Pipe {
    stdin: BufWriter<std::process::ChildStdin>,
    stdout: BufReader<std::process::ChildStdout>,
}

impl Transport for Pipe {
    fn call(&mut self, id: u64, mut request: Value) -> Value {
        request["id"] = json!(id);
        let payload = serde_json::to_vec(&request).unwrap();
        self.stdin
            .write_all(&(payload.len() as u32).to_le_bytes())
            .unwrap();
        self.stdin.write_all(&payload).unwrap();
        self.stdin.flush().unwrap();
        let mut header = [0u8; 4];
        self.stdout.read_exact(&mut header).unwrap();
        let mut body = vec![0u8; u32::from_le_bytes(header) as usize];
        self.stdout.read_exact(&mut body).unwrap();
        serde_json::from_slice(&body).unwrap()
    }
}

fn run(name: &str, transport: &mut dyn Transport, instances: usize) {
    let mut id = 0u64;
    let mut next = |t: &mut dyn Transport, request: Value| {
        id += 1;
        let response = t.call(id, request);
        assert_eq!(response["ok"], true, "{response}");
        response
    };
    next(
        transport,
        json!({ "op": "deploy", "args": { "xml": models::ONE_TASK } }),
    );
    let started = Instant::now();
    let mut records = 0usize;
    for i in 0..instances {
        let created = next(transport, create(i));
        records += created["records"].as_array().map_or(0, Vec::len);
        let jobs = next(transport, activate());
        records += jobs["records"].as_array().map_or(0, Vec::len);
        let key = jobs["result"]["jobs"][0]["key"].clone();
        let done = next(transport, complete(&key));
        records += done["records"].as_array().map_or(0, Vec::len);
    }
    let elapsed = started.elapsed();
    let stats = next(transport, json!({ "op": "stats" }));
    assert_eq!(stats["result"]["activeInstances"], 0);
    let secs = elapsed.as_secs_f64();
    println!(
        "{name:>10}: {instances} instances in {:.2} s = {:.0} instances/s, {:.0} requests/s, {:.0} records/s ({} records)",
        secs,
        instances as f64 / secs,
        (instances * 3) as f64 / secs,
        records as f64 / secs,
        records
    );
}

fn run_engine(instances: usize) {
    let mut engine = Engine::new_unbounded_fanout();
    let definitions = bpmn::parse_bpmn(models::ONE_TASK).unwrap();
    engine
        .apply_command_at(Command::DeployResources(definitions), 0)
        .unwrap();
    let started = Instant::now();
    let mut events = 0usize;
    for i in 0..instances {
        let mut variables = std::collections::BTreeMap::new();
        variables.insert("n".to_string(), EngineValue::Int(i as i64));
        let created = engine
            .apply_command_at(
                Command::CreateInstance {
                    process_id: "order".into(),
                    variables,
                    tags: Vec::new(),
                    business_id: None,
                    process_definition_key: None,
                    version: None,
                },
                0,
            )
            .unwrap();
        let activated = engine
            .apply_command_at(
                Command::activate_jobs_with_options(
                    "charge",
                    "bench",
                    1,
                    60_000,
                    0,
                    JobActivationOptions::default(),
                ),
                0,
            )
            .unwrap();
        let job_key = activated
            .iter()
            .find_map(|e| match e {
                Event::JobActivated { job_key, .. } => Some(*job_key),
                _ => None,
            })
            .unwrap();
        let mut done = std::collections::BTreeMap::new();
        done.insert("done".to_string(), EngineValue::Bool(true));
        let completed = engine
            .apply_command_at(
                Command::CompleteJob {
                    job_key,
                    attribution: None,
                    lease_token: None,
                    variables: done,
                    adhoc_result: None,
                    task_listener_result: None,
                    business_id: None,
                },
                0,
            )
            .unwrap();
        events += created.len() + activated.len() + completed.len();
    }
    let secs = started.elapsed().as_secs_f64();
    println!(
        "{:>10}: {instances} instances in {:.2} s = {:.0} instances/s, {:.0} commands/s, {:.0} events/s",
        "engine",
        secs,
        instances as f64 / secs,
        (instances * 3) as f64 / secs,
        events as f64 / secs
    );
}

fn main() {
    let mut args = std::env::args().skip(1);
    let instances: usize = args.next().map_or(10_000, |n| n.parse().unwrap());
    let binary = args.next().unwrap_or_else(|| {
        concat!(env!("CARGO_MANIFEST_DIR"), "/target/release/nanobpm_worker").to_string()
    });

    run_engine(instances);
    run("in-process", &mut InProcess(Worker::new()), instances);

    let mut child = Process::new(&binary)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .unwrap_or_else(|e| panic!("cannot start {binary}: {e}"));
    let mut pipe = Pipe {
        stdin: BufWriter::new(child.stdin.take().unwrap()),
        stdout: BufReader::new(child.stdout.take().unwrap()),
    };
    run("pipe", &mut pipe, instances);
    drop(pipe);
    child.wait().unwrap();
}

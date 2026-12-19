//! The request dispatcher: owns the engine, the clock, the sequence counter
//! and the history, and turns one request frame into one response frame.

use std::panic::{catch_unwind, AssertUnwindSafe};

use nanobpmn_engine_core::{
    bpmn, dmn, Command, DecisionReference, Engine, Event, JobActivationOptions,
};
use serde_json::{json, Value as Json};

use crate::args::Args;
use crate::error::{ErrorCode, WorkerError};
use crate::history::History;
use crate::journal;
use crate::views;

/// Version of the wire protocol (`docs/protocol.md`).
pub const PROTOCOL_VERSION: u32 = 1;

/// This worker's version.
pub const WORKER_VERSION: &str = env!("CARGO_PKG_VERSION");

/// The nano-bpm commit the engine is built from (`NANOBPM_VERSION`).
pub const ENGINE_REVISION: &str = include_str!("../../NANOBPM_VERSION").trim_ascii();

/// The outcome of one request.
pub struct Outcome {
    /// The serialized response frame payload.
    pub response: Vec<u8>,
    /// Whether the worker must exit after sending the response.
    pub shutdown: bool,
}

/// A successful operation: its result and, for mutating operations, the
/// journal records it produced.
struct Success {
    result: Json,
    records: Vec<String>,
}

impl Success {
    fn result(result: Json) -> Self {
        Self {
            result,
            records: Vec::new(),
        }
    }
}

type OpResult = Result<Success, WorkerError>;

/// The worker state.
pub struct Worker {
    engine: Engine,
    clock: u64,
    seq: u64,
    history: History,
    restore_buffer: Vec<String>,
    restored: bool,
}

impl Default for Worker {
    fn default() -> Self {
        Self::new()
    }
}

impl Worker {
    pub fn new() -> Self {
        Self {
            engine: Engine::new_unbounded_fanout(),
            clock: 0,
            seq: 0,
            history: History::default(),
            restore_buffer: Vec::new(),
            restored: false,
        }
    }

    /// The last sequence number emitted.
    pub fn seq(&self) -> u64 {
        self.seq
    }

    /// The worker clock (Unix epoch ms).
    pub fn clock(&self) -> u64 {
        self.clock
    }

    /// Handles one request frame. Never panics: a panic inside the operation
    /// becomes an `INTERNAL` error response.
    pub fn handle_frame(&mut self, frame: &[u8]) -> Outcome {
        let request: Json = match serde_json::from_slice(frame) {
            Ok(value) => value,
            Err(e) => {
                return Outcome {
                    response: error_response(
                        Json::Null,
                        &WorkerError::bad_request(format!("frame is not valid JSON: {e}")),
                    ),
                    shutdown: false,
                }
            }
        };
        self.handle_request(&request)
    }

    /// Handles one parsed request.
    pub fn handle_request(&mut self, request: &Json) -> Outcome {
        let id = request.get("id").cloned().unwrap_or(Json::Null);
        let parsed = parse_envelope(request);
        let (op, now, args) = match parsed {
            Ok(parts) => parts,
            Err(e) => {
                return Outcome {
                    response: error_response(id, &e),
                    shutdown: false,
                }
            }
        };
        let outcome = catch_unwind(AssertUnwindSafe(|| {
            if let Some(now) = now {
                self.clock = self.clock.max(now);
            }
            self.dispatch(op, args)
        }));
        let result = match outcome {
            Ok(result) => result,
            Err(payload) => Err(WorkerError::new(
                ErrorCode::Internal,
                format!("internal error: {}", panic_message(&payload)),
            )),
        };
        let shutdown = op == "shutdown" && result.is_ok();
        let response = match result {
            Ok(success) => success_response(id, success),
            Err(e) => error_response(id, &e),
        };
        Outcome { response, shutdown }
    }

    fn dispatch(&mut self, op: &str, args: Option<&Json>) -> OpResult {
        let args = Args::new(args)?;
        match op {
            "hello" => Ok(self.hello()),
            "restore" => self.restore(&args),
            "deploy" => self.deploy(&args),
            "createInstance" => self.create_instance(&args),
            "cancelInstance" => {
                let key = args.key("instanceKey")?;
                self.command(Command::cancel_instance_including_suspended(key))
            }
            "activateJobs" => self.activate_jobs(&args),
            "completeJob" => self.command(Command::CompleteJob {
                job_key: args.key("jobKey")?,
                attribution: None,
                lease_token: None,
                variables: args.variables("variables")?,
                adhoc_result: None,
                task_listener_result: None,
                business_id: None,
            }),
            "failJob" => self.command(Command::FailJob {
                job_key: args.key("jobKey")?,
                lease_token: None,
                retries: args.i32("retries")?,
                error_message: args.str("errorMessage")?.to_string(),
                retry_back_off: args.opt_u64("retryBackOffMs")?.unwrap_or(0),
                variables: args.variables("variables")?,
                attribution: None,
            }),
            "throwError" => self.command(Command::ThrowJobError {
                job_key: args.key("jobKey")?,
                attribution: None,
                error_code: args.str("errorCode")?.to_string(),
                error_message: args.opt_str("errorMessage")?.unwrap_or("").to_string(),
                variables: args.variables("variables")?,
                lease_token: None,
            }),
            "updateJobRetries" => self.command(Command::UpdateJobRetries {
                job_key: args.key("jobKey")?,
                lease_token: None,
                retries: args.i32("retries")?,
            }),
            "completeUserTask" => self.command(Command::CompleteUserTask {
                user_task_key: args.key("userTaskKey")?,
                variables: args.variables("variables")?,
            }),
            "assignUserTask" => self.command(Command::AssignUserTask {
                user_task_key: args.key("userTaskKey")?,
                assignee: args.str("assignee")?.to_string(),
                allow_override: args.opt_bool("allowOverride")?.unwrap_or(false),
            }),
            "unassignUserTask" => self.command(Command::UnassignUserTask {
                user_task_key: args.key("userTaskKey")?,
            }),
            "publishMessage" => self.command(Command::CorrelateMessage {
                message_name: args.str("name")?.to_string(),
                correlation_key: args.str("correlationKey")?.to_string(),
                variables: args.variables("variables")?,
                business_id: None,
                message_key: None,
                time_to_live: Some(args.opt_u64("timeToLiveMs")?.unwrap_or(0)),
                message_id: args.opt_str("messageId")?.map(str::to_string),
                deadline: None,
            }),
            "broadcastSignal" => self.command(Command::BroadcastSignal {
                signal_key: None,
                signal_name: args.str("name")?.to_string(),
                variables: args.variables("variables")?,
            }),
            "setVariables" => {
                if args.get("variables").is_none() {
                    return Err(WorkerError::bad_request("missing argument 'variables'"));
                }
                self.command(Command::SetVariables {
                    scope_key: args.key("scopeKey")?,
                    variables: args.variables("variables")?,
                    local: args.opt_bool("local")?.unwrap_or(false),
                })
            }
            "resolveIncident" => self.command(Command::ResolveIncident {
                incident_key: args.key("incidentKey")?,
            }),
            "evaluateDecision" => self.evaluate_decision(&args),
            "tick" => Ok(self.tick()),
            "snapshot" => Ok(Success::result(views::snapshot(
                &self.engine,
                &self.history,
                self.clock,
                self.seq,
            ))),
            "getInstance" => {
                let key = args.key("instanceKey")?;
                let state = self.engine.state();
                let instance = state
                    .instances
                    .get(&key)
                    .map(|i| views::instance_view(state, &self.history, i))
                    .unwrap_or(Json::Null);
                Ok(Success::result(json!({ "instance": instance })))
            }
            "history" => {
                let key = args.key("instanceKey")?;
                let history = self
                    .history
                    .get(key)
                    .ok_or_else(|| WorkerError::not_found(format!("unknown instance {key}")))?;
                let view = serde_json::to_value(history.view())
                    .map_err(|e| WorkerError::new(ErrorCode::Internal, e.to_string()))?;
                Ok(Success::result(view))
            }
            "stats" => {
                let c = views::counts(self.engine.state());
                Ok(Success::result(json!({
                    "seq": self.seq,
                    "clock": self.clock,
                    "instances": c.instances,
                    "activeInstances": c.active_instances,
                    "jobs": c.jobs,
                    "userTasks": c.user_tasks,
                    "timers": c.timers,
                    "incidents": c.incidents,
                })))
            }
            "shutdown" => Ok(Success::result(json!({}))),
            #[cfg(test)]
            "panic" => panic!("requested panic"),
            other => Err(WorkerError::bad_request(format!("unknown op '{other}'"))),
        }
    }

    fn hello(&self) -> Success {
        Success::result(json!({
            "protocol": PROTOCOL_VERSION,
            "workerVersion": WORKER_VERSION,
            "engineRevision": ENGINE_REVISION,
            "seq": self.seq,
            "clock": self.clock,
        }))
    }

    /// Applies one engine command at the worker clock and journals its events.
    fn apply(&mut self, command: Command) -> Result<(Vec<Event>, Vec<String>), WorkerError> {
        let now = self.clock;
        let events = self
            .engine
            .apply_command_at(command, now)
            .map_err(|e| WorkerError::from_engine(&e))?;
        let mut records = Vec::with_capacity(events.len());
        for event in &events {
            self.seq += 1;
            self.history.fold(event);
            let line = journal::encode(self.seq, now, event)
                .map_err(|e| WorkerError::new(ErrorCode::Internal, e))?;
            records.push(line);
        }
        Ok((events, records))
    }

    /// Applies a command whose result is `{}`.
    fn command(&mut self, command: Command) -> OpResult {
        let (_, records) = self.apply(command)?;
        Ok(Success {
            result: json!({}),
            records,
        })
    }

    fn restore(&mut self, args: &Args<'_>) -> OpResult {
        if self.seq != 0 || self.restored {
            return Err(WorkerError::invalid_state(
                "restore is only allowed on a fresh worker",
            ));
        }
        let records = match args.get("records") {
            None => Vec::new(),
            Some(Json::Array(items)) => items
                .iter()
                .map(|item| match item {
                    Json::String(s) => Ok(s.clone()),
                    _ => Err(WorkerError::bad_request(
                        "argument 'records' must be an array of strings",
                    )),
                })
                .collect::<Result<Vec<_>, _>>()?,
            Some(_) => {
                return Err(WorkerError::bad_request(
                    "argument 'records' must be an array of strings",
                ))
            }
        };
        let is_final = args.opt_bool("final")?.unwrap_or(false);
        self.restore_buffer.extend(records);
        if !is_final {
            return Ok(Success::result(
                json!({ "buffered": self.restore_buffer.len() }),
            ));
        }
        let lines = std::mem::take(&mut self.restore_buffer);
        let mut decoded = Vec::with_capacity(lines.len());
        for (index, line) in lines.iter().enumerate() {
            let record = journal::decode(line).map_err(WorkerError::invalid_argument)?;
            let expected = index as u64 + 1;
            if record.seq != expected {
                return Err(WorkerError::invalid_argument(format!(
                    "journal is not contiguous: record {index} has seq {}, expected {expected}",
                    record.seq
                )));
            }
            decoded.push(record);
        }
        let mut history = History::default();
        let mut clock = 0;
        for record in &decoded {
            history.fold(&record.event);
            clock = record.now;
        }
        let count = decoded.len() as u64;
        let mut engine = Engine::replay(decoded.into_iter().map(|r| r.event));
        engine.unbound_fanout();
        self.engine = engine;
        self.history = history;
        self.seq = count;
        self.clock = self.clock.max(clock);
        self.restored = true;
        Ok(Success::result(
            json!({ "seq": self.seq, "clock": self.clock }),
        ))
    }

    fn deploy(&mut self, args: &Args<'_>) -> OpResult {
        let xml = args.str("xml")?;
        let name = args.opt_str("name")?.unwrap_or("resource");
        let bpmn_error = match bpmn::parse_bpmn(xml) {
            Ok(definitions) if !definitions.is_empty() => {
                return self.deploy_processes(definitions);
            }
            Ok(_) => "the document contains no process".to_string(),
            Err(e) => e.to_string(),
        };
        match dmn::parse_dmn(xml) {
            Ok(drg) => self.deploy_decisions(drg),
            Err(dmn_error) => {
                let detail = if xml.contains("/spec/DMN/") {
                    dmn_error.to_string()
                } else {
                    bpmn_error
                };
                Err(WorkerError::new(
                    ErrorCode::ParseError,
                    format!("cannot parse '{name}': {detail}"),
                ))
            }
        }
    }

    fn deploy_processes(
        &mut self,
        definitions: Vec<nanobpmn_engine_core::ProcessDefinition>,
    ) -> OpResult {
        let ids: Vec<String> = definitions.iter().map(|d| d.id.clone()).collect();
        let (_, records) = self.apply(Command::DeployResources(definitions))?;
        let state = self.engine.state();
        let processes: Vec<Json> = ids
            .iter()
            .filter_map(|id| state.processes.get(id).map(|p| (id, p)))
            .map(|(id, p)| {
                json!({
                    "bpmnProcessId": id,
                    "version": p.version,
                    "processDefinitionKey": p.key.to_string(),
                })
            })
            .collect();
        Ok(Success {
            result: json!({ "processes": processes, "decisions": [] }),
            records,
        })
    }

    fn deploy_decisions(&mut self, drg: dmn::DecisionRequirementsGraph) -> OpResult {
        let decision_ids: Vec<String> = drg.decisions.iter().map(|d| d.id.clone()).collect();
        let (_, records) = self.apply(Command::DeployDecisionRequirements(vec![drg]))?;
        let state = self.engine.state();
        let decisions: Vec<Json> = decision_ids
            .iter()
            .filter_map(|id| state.decisions.get(id).map(|d| (id, d)))
            .map(|(id, d)| {
                json!({
                    "decisionId": id,
                    "version": d.version,
                    "decisionKey": d.key.to_string(),
                })
            })
            .collect();
        Ok(Success {
            result: json!({ "processes": [], "decisions": decisions }),
            records,
        })
    }

    fn create_instance(&mut self, args: &Args<'_>) -> OpResult {
        let process_id = args.str("bpmnProcessId")?.to_string();
        let command = Command::CreateInstance {
            process_id: process_id.clone(),
            variables: args.variables("variables")?,
            tags: args.opt_strings("tags")?,
            business_id: args.opt_str("businessId")?.map(str::to_string),
            process_definition_key: None,
            version: args.opt_i32("version")?,
        };
        let (events, records) = self.apply(command)?;
        let created = events.iter().find_map(|e| match e {
            Event::ProcessInstanceCreated {
                instance_key,
                process_definition_key,
                version,
                ..
            } => Some((*instance_key, *process_definition_key, *version)),
            _ => None,
        });
        let (instance_key, definition_key, version) = created.ok_or_else(|| {
            WorkerError::new(ErrorCode::Internal, "the engine created no instance")
        })?;
        Ok(Success {
            result: json!({
                "instanceKey": instance_key.to_string(),
                "bpmnProcessId": process_id,
                "version": version,
                "processDefinitionKey": definition_key.to_string(),
            }),
            records,
        })
    }

    fn activate_jobs(&mut self, args: &Args<'_>) -> OpResult {
        let job_type = args.str("type")?.to_string();
        let worker = args.str("worker")?.to_string();
        let max_jobs = args.i64("maxJobs")?;
        let timeout = args.i64("timeoutMs")?;
        if max_jobs < 1 {
            return Err(WorkerError::invalid_argument("maxJobs must be at least 1"));
        }
        if timeout < 1 {
            return Err(WorkerError::invalid_argument(
                "timeoutMs must be greater than 0",
            ));
        }
        let max_jobs = usize::try_from(max_jobs).unwrap_or(usize::MAX);
        let command = Command::activate_jobs_with_options(
            job_type,
            worker,
            max_jobs,
            timeout as u64,
            self.clock,
            JobActivationOptions::default(),
        );
        let (events, records) = self.apply(command)?;
        let jobs: Vec<Json> = events
            .iter()
            .filter_map(|e| match e {
                Event::JobActivated { job_key, .. } => self.engine.activated_job(*job_key),
                _ => None,
            })
            .map(|job| views::activated_job_view(&job))
            .collect();
        Ok(Success {
            result: json!({ "jobs": jobs }),
            records,
        })
    }

    fn evaluate_decision(&mut self, args: &Args<'_>) -> OpResult {
        let decision_id = args.str("decisionId")?.to_string();
        let command = Command::EvaluateDecision {
            decision: DecisionReference::Id(decision_id.clone()),
            variables: args.variables("variables")?,
        };
        let (events, records) = self.apply(command)?;
        let evaluated = events.iter().find_map(|e| match e {
            Event::DecisionEvaluated {
                decision_output,
                failure,
                decision_key,
                ..
            } => Some((decision_output, failure, decision_key)),
            _ => None,
        });
        let result = match evaluated {
            Some((output, None, key)) => json!({
                "decisionId": decision_id,
                "decisionKey": key.to_string(),
                "output": views::value_to_json(output),
                "failure": null,
            }),
            Some((_, Some(failure), key)) => json!({
                "decisionId": decision_id,
                "decisionKey": key.to_string(),
                "output": null,
                "failure": format!(
                    "failed to evaluate decision '{}': {}",
                    failure.failed_decision_id, failure.message
                ),
            }),
            None => json!({
                "decisionId": decision_id,
                "decisionKey": null,
                "output": null,
                "failure": "the engine recorded no evaluation",
            }),
        };
        Ok(Success { result, records })
    }

    fn tick(&mut self) -> Success {
        let now = self.clock;
        let mut records = Vec::new();
        let mut warnings = Vec::new();
        for command in [Command::TriggerTimers { now }, Command::ExpireJobs { now }] {
            match self.apply(command) {
                Ok((_, mut produced)) => records.append(&mut produced),
                Err(e) => warnings.push(e.message),
            }
        }
        Success {
            result: json!({ "warnings": warnings }),
            records,
        }
    }
}

/// Splits a request into `(op, now, args)`.
fn parse_envelope(request: &Json) -> Result<(&str, Option<u64>, Option<&Json>), WorkerError> {
    let object = request
        .as_object()
        .ok_or_else(|| WorkerError::bad_request("request must be a JSON object"))?;
    match object.get("id") {
        Some(Json::Number(n)) if n.is_i64() || n.is_u64() => {}
        Some(_) => return Err(WorkerError::bad_request("'id' must be an integer")),
        None => return Err(WorkerError::bad_request("missing 'id'")),
    }
    let op = match object.get("op") {
        Some(Json::String(op)) => op.as_str(),
        Some(_) => return Err(WorkerError::bad_request("'op' must be a string")),
        None => return Err(WorkerError::bad_request("missing 'op'")),
    };
    let now = match object.get("now") {
        None | Some(Json::Null) => None,
        Some(Json::Number(n)) => Some(
            n.as_u64()
                .ok_or_else(|| WorkerError::bad_request("'now' must be a non-negative integer"))?,
        ),
        Some(_) => {
            return Err(WorkerError::bad_request(
                "'now' must be a non-negative integer",
            ))
        }
    };
    Ok((op, now, object.get("args")))
}

fn panic_message(payload: &Box<dyn std::any::Any + Send>) -> String {
    if let Some(s) = payload.downcast_ref::<&str>() {
        (*s).to_string()
    } else if let Some(s) = payload.downcast_ref::<String>() {
        s.clone()
    } else {
        "panic".to_string()
    }
}

fn success_response(id: Json, success: Success) -> Vec<u8> {
    let mut response = json!({ "id": id, "ok": true, "result": success.result });
    if !success.records.is_empty() {
        response["records"] = Json::from(success.records);
    }
    serde_json::to_vec(&response).unwrap_or_else(|e| {
        error_response(
            response["id"].clone(),
            &WorkerError::new(ErrorCode::Internal, format!("cannot encode response: {e}")),
        )
    })
}

fn error_response(id: Json, error: &WorkerError) -> Vec<u8> {
    let response = json!({
        "id": id,
        "ok": false,
        "error": { "code": error.code.as_str(), "message": error.message },
    });
    // A JSON value built from strings and numbers always serializes.
    serde_json::to_vec(&response).unwrap_or_default()
}

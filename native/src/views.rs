//! JSON views of engine state: the snapshot entities of `docs/protocol.md`
//! (section 4.6) and the `ActivatedJob` shape (section 4.4).

use std::collections::BTreeMap;

use nanobpmn_engine_core::{
    ActivatedJob, Engine, IncidentKind, IncidentState, Job, JobState, Key, MessageSubscriptionKind,
    MessageSubscriptionState, ProcessInstance, ProcessInstanceState, State, TimerKind, TimerState,
    UserTask, UserTaskState, Value,
};
use serde_json::{json, Map, Value as Json};

use crate::history::{dedup_in_order, History};

/// Converts an engine value to JSON.
pub fn value_to_json(value: &Value) -> Json {
    match value {
        Value::Null => Json::Null,
        Value::Bool(b) => Json::Bool(*b),
        Value::Int(i) => Json::from(*i),
        Value::Double(d) => serde_json::Number::from_f64(*d)
            .map(Json::Number)
            .unwrap_or(Json::Null),
        Value::Str(s) => Json::String(s.clone()),
        Value::List(items) => Json::Array(items.iter().map(value_to_json).collect()),
        Value::Map(entries) => Json::Object(
            entries
                .iter()
                .map(|(k, v)| (k.clone(), value_to_json(v)))
                .collect(),
        ),
    }
}

/// Converts a variables map to a JSON object.
pub fn vars_to_json(vars: &BTreeMap<String, Value>) -> Json {
    Json::Object(
        vars.iter()
            .map(|(k, v)| (k.clone(), value_to_json(v)))
            .collect::<Map<_, _>>(),
    )
}

fn key(k: Key) -> Json {
    Json::String(k.to_string())
}

fn opt_key(k: Option<Key>) -> Json {
    k.map(key).unwrap_or(Json::Null)
}

/// The protocol spelling of an instance state. An instance with an open
/// incident is `INCIDENT`.
pub fn instance_state(state: &State, instance: &ProcessInstance) -> &'static str {
    match instance.state {
        ProcessInstanceState::Active => {
            let has_incident = instance.incidents.iter().any(|k| {
                state
                    .incidents
                    .get(k)
                    .is_some_and(|i| i.state == IncidentState::Active)
            });
            if has_incident {
                "INCIDENT"
            } else {
                "ACTIVE"
            }
        }
        ProcessInstanceState::Completed => "COMPLETED",
        ProcessInstanceState::Terminated => "CANCELED",
        ProcessInstanceState::Terminating => "CANCELING",
        ProcessInstanceState::Suspended => "SUSPENDED",
    }
}

/// Whether the instance still runs (neither completed nor canceled).
pub fn instance_is_live(instance: &ProcessInstance) -> bool {
    !matches!(
        instance.state,
        ProcessInstanceState::Completed | ProcessInstanceState::Terminated
    )
}

pub fn job_state(state: JobState) -> &'static str {
    match state {
        JobState::Created => "CREATED",
        JobState::Activated => "ACTIVATED",
        JobState::Completed => "COMPLETED",
        JobState::Failed => "FAILED",
        JobState::Errored => "ERROR_THROWN",
        JobState::Canceled => "CANCELED",
    }
}

/// Whether a job is listed in the snapshot: everything not finished.
pub fn job_is_live(job: &Job) -> bool {
    !matches!(job.state, JobState::Completed | JobState::Canceled)
}

pub fn user_task_state(state: UserTaskState) -> &'static str {
    match state {
        UserTaskState::Created => "CREATED",
        UserTaskState::Completed => "COMPLETED",
        UserTaskState::Canceled => "CANCELED",
    }
}

/// The Zeebe error-type spelling of an incident kind.
pub fn incident_type(kind: &IncidentKind) -> &'static str {
    match kind {
        IncidentKind::JobNoRetries => "JOB_NO_RETRIES",
        IncidentKind::NoMatchingSequenceFlow => "CONDITION_ERROR",
        IncidentKind::ExpressionEvaluation => "EXTRACT_VALUE_ERROR",
        IncidentKind::ExtractValueError => "EXTRACT_VALUE_ERROR",
        IncidentKind::UnhandledError => "UNHANDLED_ERROR_EVENT",
        IncidentKind::DecisionEvaluation => "DECISION_EVALUATION_ERROR",
        IncidentKind::CalledElementError => "CALLED_ELEMENT_ERROR",
        IncidentKind::IoMapping => "IO_MAPPING_ERROR",
        IncidentKind::VariablesLost => "VARIABLES_LOST",
        IncidentKind::StepBudgetExceeded => "STEP_BUDGET_EXCEEDED",
    }
}

fn subscription_is_open(state: &MessageSubscriptionState) -> bool {
    matches!(
        state,
        MessageSubscriptionState::Open | MessageSubscriptionState::Opening
    )
}

/// The variable scope that owns `element_instance_key`'s variables: the key
/// itself when it is a scope owner, else the nearest enclosing scope owner,
/// else the instance (root) scope.
fn variable_scope_of(instance: &ProcessInstance, element_instance_key: Key) -> Key {
    if element_instance_key == 0 || element_instance_key == instance.key {
        return instance.key;
    }
    if instance.scope_parents.contains_key(&element_instance_key) {
        return element_instance_key;
    }
    let mut current = element_instance_key;
    for _ in 0..=instance.scopes.len() {
        match instance.scopes.get(&current) {
            Some(&enclosing) if enclosing != 0 && enclosing != instance.key => {
                if instance.scope_parents.contains_key(&enclosing) {
                    return enclosing;
                }
                if enclosing == current {
                    break;
                }
                current = enclosing;
            }
            _ => break,
        }
    }
    instance.key
}

/// The variables visible from an element instance: its scope's locals layered
/// over every ancestor scope up to the instance's root variables.
pub fn visible_variables(
    instance: &ProcessInstance,
    element_instance_key: Key,
) -> BTreeMap<String, Value> {
    let mut merged = (*instance.variables).clone();
    if instance.scope_variables.is_empty() {
        return merged;
    }
    let mut chain = Vec::new();
    let mut current = variable_scope_of(instance, element_instance_key);
    for _ in 0..=instance.scope_parents.len() {
        if current == instance.key {
            break;
        }
        chain.push(current);
        match instance.scope_parents.get(&current) {
            Some(&parent) if parent != current => current = parent,
            _ => break,
        }
    }
    for scope in chain.iter().rev() {
        if let Some(locals) = instance.scope_variables.get(scope) {
            for (k, v) in locals {
                merged.insert(k.clone(), v.clone());
            }
        }
    }
    merged
}

/// The version of the definition an instance runs on (0 when unknown).
fn instance_version(state: &State, instance: &ProcessInstance) -> i32 {
    state
        .definition_for(instance)
        .map(|d| d.version)
        .unwrap_or(0)
}

/// The event element a boundary subscription or timer belongs to (the
/// engine keys them on the activity they are attached to).
fn message_event_element<'a>(kind: &'a MessageSubscriptionKind, element_id: &'a str) -> &'a str {
    match kind {
        MessageSubscriptionKind::InterruptingBoundary {
            boundary_element_id,
        }
        | MessageSubscriptionKind::NonInterruptingBoundary {
            boundary_element_id,
        } => boundary_element_id,
        _ => element_id,
    }
}

fn timer_event_element<'a>(kind: &'a TimerKind, element_id: &'a str) -> &'a str {
    match kind {
        TimerKind::InterruptingBoundary {
            boundary_element_id,
        }
        | TimerKind::NonInterruptingBoundary {
            boundary_element_id,
        } => boundary_element_id,
        _ => element_id,
    }
}

/// The root variables of an instance. The engine drops the variables of a
/// finished instance, so those come from the event-derived history.
fn instance_variables(instance: &ProcessInstance, history: &History) -> Json {
    if instance_is_live(instance) {
        return vars_to_json(&instance.variables);
    }
    history
        .get(instance.key)
        .map(|h| vars_to_json(h.variables()))
        .unwrap_or_else(|| vars_to_json(&instance.variables))
}

/// The `Instance` snapshot entity.
pub fn instance_view(state: &State, history: &History, instance: &ProcessInstance) -> Json {
    let active = dedup_in_order(
        instance
            .active
            .iter()
            .filter(|(k, _)| **k != instance.key)
            .map(|(_, id)| id),
    );
    json!({
        "key": key(instance.key),
        "bpmnProcessId": instance.process_id,
        "version": instance_version(state, instance),
        "processDefinitionKey": key(instance.process_definition_key),
        "state": instance_state(state, instance),
        "businessId": instance.business_id,
        "tags": instance.tags,
        "parentInstanceKey": opt_key(instance.parent_process_instance_key),
        "createdAt": instance.created_at,
        "activeElementIds": active,
        "variables": instance_variables(instance, history),
    })
}

/// The `Job` snapshot entity.
pub fn job_view(job: &Job) -> Json {
    json!({
        "key": key(job.key),
        "type": job.job_type,
        "instanceKey": key(job.instance_key),
        "elementInstanceKey": key(job.element_instance_key),
        "elementId": job.element_id,
        "state": job_state(job.state),
        "retries": job.retries,
        "worker": job.worker,
        "deadline": job.deadline,
        "errorMessage": job.error_message,
    })
}

/// The name of a flow element of the instance's process definition.
fn element_name(state: &State, instance: Option<&ProcessInstance>, element_id: &str) -> Json {
    instance
        .and_then(|i| state.definition_for(i))
        .and_then(|d| d.definition.element(element_id))
        .and_then(|e| e.name.clone())
        .map(Json::String)
        .unwrap_or(Json::Null)
}

/// The `UserTask` snapshot entity.
pub fn user_task_view(state: &State, task: &UserTask) -> Json {
    let instance = state.instances.get(&task.instance_key);
    let variables = instance
        .map(|i| vars_to_json(&visible_variables(i, task.element_instance_key)))
        .unwrap_or_else(|| json!({}));
    json!({
        "key": key(task.key),
        "instanceKey": key(task.instance_key),
        "elementInstanceKey": key(task.element_instance_key),
        "elementId": task.element_id,
        "bpmnProcessId": instance.map(|i| i.process_id.clone()),
        "name": element_name(state, instance, &task.element_id),
        "state": user_task_state(task.state),
        "assignee": task.assignee,
        "candidateGroups": task.candidate_groups,
        "candidateUsers": task.candidate_users,
        "dueDate": task.due_date,
        "followUpDate": task.follow_up_date,
        "priority": task.priority,
        "formKey": opt_key(task.form_key),
        "createdAt": task.created_at,
        "variables": variables,
    })
}

/// The `ActivatedJob` shape returned by `activateJobs`.
pub fn activated_job_view(job: &ActivatedJob) -> Json {
    json!({
        "key": key(job.key),
        "type": job.job_type,
        "instanceKey": key(job.instance_key),
        "elementInstanceKey": key(job.element_instance_key),
        "elementId": job.element_id,
        "bpmnProcessId": job.bpmn_process_id,
        "processDefinitionKey": key(job.process_definition_key),
        "processDefinitionVersion": job.process_definition_version,
        "worker": job.worker,
        "retries": job.retries,
        "deadline": job.deadline,
        "customHeaders": job.custom_headers,
        "variables": vars_to_json(&job.variables),
        "businessId": job.business_id,
        "tags": job.tags,
    })
}

/// Counts for the `stats` operation.
pub struct Counts {
    pub instances: usize,
    pub active_instances: usize,
    pub jobs: usize,
    pub user_tasks: usize,
    pub timers: usize,
    pub incidents: usize,
}

pub fn counts(state: &State) -> Counts {
    Counts {
        instances: state.instances.len(),
        active_instances: state
            .instances
            .values()
            .filter(|i| instance_is_live(i))
            .count(),
        jobs: state.jobs.values().filter(|j| job_is_live(j)).count(),
        user_tasks: state
            .user_tasks
            .values()
            .filter(|t| t.state == UserTaskState::Created)
            .count(),
        timers: state
            .timers
            .values()
            .filter(|t| t.state == TimerState::Created)
            .count(),
        incidents: state
            .incidents
            .values()
            .filter(|i| i.state == IncidentState::Active)
            .count(),
    }
}

/// The full `Snapshot` (section 4.6), entities ordered by key.
pub fn snapshot(engine: &Engine, history: &History, clock: u64, seq: u64) -> Json {
    let state = engine.state();
    let instances: Vec<Json> = state
        .instances
        .values()
        .map(|i| instance_view(state, history, i))
        .collect();
    let jobs: Vec<Json> = state
        .jobs
        .values()
        .filter(|j| job_is_live(j))
        .map(job_view)
        .collect();
    let user_tasks: Vec<Json> = state
        .user_tasks
        .values()
        .filter(|t| t.state == UserTaskState::Created)
        .map(|t| user_task_view(state, t))
        .collect();
    let incidents: Vec<Json> = state
        .incidents
        .values()
        .filter(|i| i.state == IncidentState::Active)
        .map(|i| {
            json!({
                "key": key(i.key),
                "instanceKey": key(i.instance_key),
                "elementInstanceKey": key(i.element_instance_key),
                "elementId": i.element_id,
                "jobKey": opt_key(i.job_key),
                "type": incident_type(&i.kind),
                "message": i.reason,
                "createdAt": i.created_at,
            })
        })
        .collect();
    let timers: Vec<Json> = state
        .timers
        .values()
        .filter(|t| t.state == TimerState::Created)
        .map(|t| {
            json!({
                "key": key(t.key),
                "instanceKey": key(t.instance_key),
                "elementInstanceKey": key(t.element_instance_key),
                "elementId": timer_event_element(&t.kind, &t.element_id),
                "dueAt": t.due_at,
            })
        })
        .collect();
    let message_subscriptions: Vec<Json> = state
        .message_subscriptions
        .values()
        .filter(|s| subscription_is_open(&s.state))
        .map(|s| {
            json!({
                "key": key(s.key),
                "instanceKey": key(s.instance_key),
                "elementInstanceKey": key(s.element_instance_key),
                "elementId": message_event_element(&s.kind, &s.element_id),
                "messageName": s.message_name,
                "correlationKey": s.correlation_key,
            })
        })
        .collect();
    let signal_subscriptions: Vec<Json> = state
        .signal_subscriptions
        .values()
        .filter(|s| subscription_is_open(&s.state))
        .map(|s| {
            json!({
                "key": key(s.key),
                "instanceKey": key(s.instance_key),
                "elementInstanceKey": key(s.element_instance_key),
                "elementId": message_event_element(&s.kind, &s.element_id),
                "signalName": s.signal_name,
            })
        })
        .collect();
    json!({
        "clock": clock,
        "seq": seq,
        "instances": instances,
        "jobs": jobs,
        "userTasks": user_tasks,
        "incidents": incidents,
        "timers": timers,
        "messageSubscriptions": message_subscriptions,
        "signalSubscriptions": signal_subscriptions,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn converts_values() {
        let mut inner = BTreeMap::new();
        inner.insert("k".to_string(), Value::Bool(true));
        let mut vars = BTreeMap::new();
        vars.insert("n".to_string(), Value::Null);
        vars.insert("i".to_string(), Value::Int(-3));
        vars.insert("d".to_string(), Value::Double(1.5));
        vars.insert("nan".to_string(), Value::Double(f64::NAN));
        vars.insert("s".to_string(), Value::Str("x".into()));
        vars.insert(
            "l".to_string(),
            Value::List(vec![Value::Int(1), Value::Str("a".into())]),
        );
        vars.insert("m".to_string(), Value::Map(inner));
        assert_eq!(
            vars_to_json(&vars),
            json!({"n": null, "i": -3, "d": 1.5, "nan": null, "s": "x", "l": [1, "a"], "m": {"k": true}})
        );
    }

    #[test]
    fn spells_states_and_kinds() {
        for (s, t) in [
            (JobState::Created, "CREATED"),
            (JobState::Activated, "ACTIVATED"),
            (JobState::Completed, "COMPLETED"),
            (JobState::Failed, "FAILED"),
            (JobState::Errored, "ERROR_THROWN"),
            (JobState::Canceled, "CANCELED"),
        ] {
            assert_eq!(job_state(s), t);
        }
        for (s, t) in [
            (UserTaskState::Created, "CREATED"),
            (UserTaskState::Completed, "COMPLETED"),
            (UserTaskState::Canceled, "CANCELED"),
        ] {
            assert_eq!(user_task_state(s), t);
        }
        for (k, t) in [
            (IncidentKind::JobNoRetries, "JOB_NO_RETRIES"),
            (IncidentKind::NoMatchingSequenceFlow, "CONDITION_ERROR"),
            (IncidentKind::ExpressionEvaluation, "EXTRACT_VALUE_ERROR"),
            (IncidentKind::ExtractValueError, "EXTRACT_VALUE_ERROR"),
            (IncidentKind::UnhandledError, "UNHANDLED_ERROR_EVENT"),
            (
                IncidentKind::DecisionEvaluation,
                "DECISION_EVALUATION_ERROR",
            ),
            (IncidentKind::CalledElementError, "CALLED_ELEMENT_ERROR"),
            (IncidentKind::IoMapping, "IO_MAPPING_ERROR"),
            (IncidentKind::VariablesLost, "VARIABLES_LOST"),
            (IncidentKind::StepBudgetExceeded, "STEP_BUDGET_EXCEEDED"),
        ] {
            assert_eq!(incident_type(&k), t);
        }
    }
}

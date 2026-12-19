//! Per-instance execution history, folded from the event log.
//!
//! Every event the worker applies or replays is folded here, so `history`
//! answers for instances restored from a journal exactly as for instances run
//! in this process. Elements of embedded sub-processes and multi-instance
//! bodies carry their process instance's key, so they are part of the same
//! history. Child process instances started by a call activity have their own.

use std::collections::{BTreeMap, HashMap, HashSet};

use nanobpmn_engine_core::{Event, Key, Value};
use serde::Serialize;

/// A sequence flow that was taken.
#[derive(Debug, Clone, PartialEq, Eq, Hash, Serialize)]
pub struct TakenFlow {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub id: Option<String>,
    pub from: String,
    pub to: String,
}

/// What happened to one process instance.
#[derive(Debug, Default, Clone)]
pub struct InstanceHistory {
    /// Element instance key -> element id of the elements with a live token.
    active: BTreeMap<Key, String>,
    /// Completed element ids, in completion order (repeats allowed).
    completed: Vec<String>,
    /// Distinct taken flows, in first-taken order.
    flows: Vec<TakenFlow>,
    seen_flows: HashSet<TakenFlow>,
    /// Incident key -> element id of the open incidents.
    incidents: BTreeMap<Key, String>,
    /// The root-scope variables, kept because the engine drops them when the
    /// instance finishes.
    variables: BTreeMap<String, Value>,
    /// Event-based gateways waiting for their first event: element instance
    /// key -> gateway element id.
    open_gateways: BTreeMap<Key, String>,
}

/// The `history` result.
#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct HistoryView {
    pub completed_element_ids: Vec<String>,
    pub active_element_ids: Vec<String>,
    pub taken_sequence_flows: Vec<TakenFlow>,
    pub incident_element_ids: Vec<String>,
}

impl InstanceHistory {
    /// The root-scope variables as of the last folded event.
    pub fn variables(&self) -> &BTreeMap<String, Value> {
        &self.variables
    }

    fn merge_variables(&mut self, variables: &BTreeMap<String, Value>) {
        for (name, value) in variables {
            self.variables.insert(name.clone(), value.clone());
        }
    }

    fn take_flow(&mut self, flow: TakenFlow) {
        if self.seen_flows.insert(flow.clone()) {
            self.flows.push(flow);
        }
    }

    pub fn view(&self) -> HistoryView {
        HistoryView {
            completed_element_ids: self.completed.clone(),
            active_element_ids: dedup_in_order(self.active.values()),
            taken_sequence_flows: self.flows.clone(),
            incident_element_ids: dedup_in_order(self.incidents.values()),
        }
    }
}

pub fn dedup_in_order<'a>(ids: impl Iterator<Item = &'a String>) -> Vec<String> {
    let mut seen = HashSet::new();
    ids.filter(|id| seen.insert(id.as_str())).cloned().collect()
}

/// The history of every instance the worker has seen.
#[derive(Debug, Default)]
pub struct History {
    instances: HashMap<Key, InstanceHistory>,
}

impl History {
    /// The history of `instance_key`, if any event of it was seen.
    pub fn get(&self, instance_key: Key) -> Option<&InstanceHistory> {
        self.instances.get(&instance_key)
    }

    /// Number of instances tracked.
    pub fn len(&self) -> usize {
        self.instances.len()
    }

    pub fn is_empty(&self) -> bool {
        self.instances.is_empty()
    }

    /// Folds one event.
    pub fn fold(&mut self, event: &Event) {
        match event {
            Event::ProcessInstanceCreated {
                instance_key,
                variables,
                ..
            } => {
                self.instances
                    .entry(*instance_key)
                    .or_default()
                    .merge_variables(variables);
            }
            Event::VariablesUpdated {
                instance_key,
                variables,
            } => {
                self.instances
                    .entry(*instance_key)
                    .or_default()
                    .merge_variables(variables);
            }
            Event::ScopedVariablesUpdated {
                instance_key,
                scope_key,
                variables,
            } if *scope_key == 0 || scope_key == instance_key => {
                self.instances
                    .entry(*instance_key)
                    .or_default()
                    .merge_variables(variables);
            }
            Event::ElementActivating {
                instance_key,
                element_instance_key,
                element_id,
                ..
            }
            | Event::ElementActivated {
                instance_key,
                element_instance_key,
                element_id,
                ..
            } => {
                // The process itself is an element instance keyed by the
                // instance key; it is not a flow node of the diagram.
                if element_instance_key != instance_key {
                    self.instances
                        .entry(*instance_key)
                        .or_default()
                        .active
                        .insert(*element_instance_key, element_id.clone());
                }
            }
            Event::ElementCompleted {
                instance_key,
                element_instance_key,
                element_id,
            } => {
                if element_instance_key != instance_key {
                    let h = self.instances.entry(*instance_key).or_default();
                    h.active.remove(element_instance_key);
                    h.completed.push(element_id.clone());
                }
            }
            Event::ElementTerminated {
                instance_key,
                element_instance_key,
                ..
            } => {
                if let Some(h) = self.instances.get_mut(instance_key) {
                    h.active.remove(element_instance_key);
                }
            }
            Event::SequenceFlowTaken {
                instance_key,
                from,
                to,
                flow_id,
            } => {
                self.instances
                    .entry(*instance_key)
                    .or_default()
                    .take_flow(TakenFlow {
                        id: flow_id.clone(),
                        from: from.clone(),
                        to: to.clone(),
                    });
            }
            Event::EventGatewaySubscriptionsOpened {
                instance_key,
                gateway_element_instance_key,
                gateway_element_id,
                ..
            } => {
                self.instances
                    .entry(*instance_key)
                    .or_default()
                    .open_gateways
                    .insert(*gateway_element_instance_key, gateway_element_id.clone());
            }
            Event::EventGatewayTriggered {
                instance_key,
                gateway_element_instance_key,
                catch_element_id,
                ..
            } => {
                // The engine activates the winning catch event directly, with
                // no SequenceFlowTaken record: the flow is known by its ends.
                if let Some(h) = self.instances.get_mut(instance_key) {
                    if let Some(gateway) = h.open_gateways.remove(gateway_element_instance_key) {
                        h.take_flow(TakenFlow {
                            id: None,
                            from: gateway,
                            to: catch_element_id.clone(),
                        });
                    }
                }
            }
            Event::IncidentRaised {
                incident_key,
                instance_key,
                element_id,
                ..
            } => {
                self.instances
                    .entry(*instance_key)
                    .or_default()
                    .incidents
                    .insert(*incident_key, element_id.clone());
            }
            Event::IncidentResolved {
                incident_key,
                instance_key,
                ..
            } => {
                if let Some(h) = self.instances.get_mut(instance_key) {
                    h.incidents.remove(incident_key);
                }
            }
            Event::ProcessInstanceCompleted { instance_key }
            | Event::ProcessInstanceTerminated { instance_key } => {
                // A finished instance has no live token and no open incident
                // (termination closes incidents without an IncidentResolved).
                if let Some(h) = self.instances.get_mut(instance_key) {
                    h.active.clear();
                    h.incidents.clear();
                    h.open_gateways.clear();
                }
            }
            _ => {}
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn activated(instance: Key, element_instance: Key, id: &str) -> Event {
        Event::ElementActivated {
            instance_key: instance,
            element_instance_key: element_instance,
            element_id: id.into(),
            scope: 0,
        }
    }

    fn completed(instance: Key, element_instance: Key, id: &str) -> Event {
        Event::ElementCompleted {
            instance_key: instance,
            element_instance_key: element_instance,
            element_id: id.into(),
        }
    }

    #[test]
    fn folds_elements_flows_and_incidents() {
        let mut h = History::default();
        assert!(h.is_empty());
        h.fold(&activated(1, 1, "process"));
        h.fold(&activated(1, 2, "start"));
        h.fold(&completed(1, 2, "start"));
        for _ in 0..2 {
            h.fold(&Event::SequenceFlowTaken {
                instance_key: 1,
                from: "start".into(),
                to: "task".into(),
                flow_id: Some("f1".into()),
            });
        }
        h.fold(&Event::SequenceFlowTaken {
            instance_key: 1,
            from: "a".into(),
            to: "b".into(),
            flow_id: None,
        });
        h.fold(&activated(1, 3, "task"));
        h.fold(&Event::IncidentRaised {
            incident_key: 10,
            instance_key: 1,
            element_instance_key: 3,
            element_id: "task".into(),
            kind: nanobpmn_engine_core::IncidentKind::JobNoRetries,
            redrive: None,
            reason: "boom".into(),
            job_key: None,
            created_at: 0,
        });
        let view = h.get(1).unwrap().view();
        assert_eq!(view.completed_element_ids, vec!["start"]);
        assert_eq!(view.active_element_ids, vec!["task"]);
        assert_eq!(view.incident_element_ids, vec!["task"]);
        assert_eq!(view.taken_sequence_flows.len(), 2);
        assert_eq!(view.taken_sequence_flows[0].id.as_deref(), Some("f1"));
        let json = serde_json::to_value(&view).unwrap();
        assert!(json["takenSequenceFlows"][1].get("id").is_none());

        h.fold(&Event::IncidentResolved {
            incident_key: 10,
            instance_key: 1,
            job_key: None,
            resolved_at: 0,
            operation_reference: None,
        });
        assert!(h.get(1).unwrap().view().incident_element_ids.is_empty());

        h.fold(&Event::ElementTerminated {
            instance_key: 1,
            element_instance_key: 3,
            element_id: "task".into(),
        });
        assert!(h.get(1).unwrap().view().active_element_ids.is_empty());
        h.fold(&completed(1, 1, "process"));
        assert_eq!(
            h.get(1).unwrap().view().completed_element_ids,
            vec!["start"]
        );
        h.fold(&Event::ProcessInstanceTerminated { instance_key: 1 });
        h.fold(&Event::ProcessInstanceCompleted { instance_key: 99 });
        h.fold(&Event::IncidentResolved {
            incident_key: 1,
            instance_key: 99,
            job_key: None,
            resolved_at: 0,
            operation_reference: None,
        });
        h.fold(&Event::ElementTerminated {
            instance_key: 99,
            element_instance_key: 3,
            element_id: "task".into(),
        });
        assert_eq!(h.len(), 1);
        assert!(h.get(99).is_none());
    }
}

//! Journal records: one line per engine event, stamped with the worker's
//! sequence number and clock (see `docs/protocol.md`, section 3).
//!
//! A record is the JSON object `{"seq":N,"now":T,"event":E}` where `E` is
//! exactly the text engine-core's `encode_record_json(&event, None)` produces
//! (the engine's own journal encoding). Decoding hands `E` back to
//! `decode_record_json`, so the engine owns the event format and the worker only
//! owns the envelope.

use nanobpmn_engine_core::{decode_record_json, encode_record_json, Event};
use serde::Deserialize;
use serde_json::value::RawValue;

/// One decoded journal record.
#[derive(Debug, Clone)]
pub struct JournalRecord {
    pub seq: u64,
    pub now: u64,
    pub event: Event,
}

/// Encodes one event as a journal line.
pub fn encode(seq: u64, now: u64, event: &Event) -> Result<String, String> {
    let event_json =
        encode_record_json(event, None).map_err(|e| format!("cannot encode event: {e}"))?;
    let mut line = String::with_capacity(event_json.len() + 48);
    line.push_str("{\"seq\":");
    line.push_str(&seq.to_string());
    line.push_str(",\"now\":");
    line.push_str(&now.to_string());
    line.push_str(",\"event\":");
    line.push_str(&event_json);
    line.push('}');
    Ok(line)
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Envelope<'a> {
    seq: u64,
    now: u64,
    #[serde(borrow)]
    event: &'a RawValue,
}

/// Decodes one journal line.
pub fn decode(line: &str) -> Result<JournalRecord, String> {
    let envelope: Envelope<'_> =
        serde_json::from_str(line).map_err(|e| format!("malformed journal record: {e}"))?;
    let record = decode_record_json(envelope.event.get())
        .map_err(|e| format!("undecodable event in record {}: {e}", envelope.seq))?;
    Ok(JournalRecord {
        seq: envelope.seq,
        now: envelope.now,
        event: record.event,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample() -> Event {
        Event::ProcessInstanceCompleted { instance_key: 42 }
    }

    #[test]
    fn round_trips_an_event() {
        let line = encode(7, 1_766_150_000_000, &sample()).unwrap();
        assert!(line.starts_with("{\"seq\":7,\"now\":1766150000000,\"event\":"));
        assert!(!line.contains('\n'));
        let parsed: serde_json::Value = serde_json::from_str(&line).unwrap();
        assert_eq!(parsed["seq"], 7);
        let record = decode(&line).unwrap();
        assert_eq!(record.seq, 7);
        assert_eq!(record.now, 1_766_150_000_000);
        assert_eq!(record.event, sample());
    }

    #[test]
    fn event_payload_is_the_engine_encoding() {
        let line = encode(1, 0, &sample()).unwrap();
        let parsed: serde_json::Value = serde_json::from_str(&line).unwrap();
        let engine = encode_record_json(&sample(), None).unwrap();
        let engine: serde_json::Value = serde_json::from_str(&engine).unwrap();
        assert_eq!(parsed["event"], engine);
    }

    #[test]
    fn rejects_malformed_lines() {
        assert!(decode("not json").unwrap_err().contains("malformed"));
        assert!(decode("{\"seq\":1,\"now\":0}")
            .unwrap_err()
            .contains("malformed"));
        assert!(decode("{\"seq\":1,\"now\":0,\"event\":{},\"x\":1}")
            .unwrap_err()
            .contains("malformed"));
        assert!(decode("{\"seq\":-1,\"now\":0,\"event\":{}}")
            .unwrap_err()
            .contains("malformed"));
    }

    #[test]
    fn rejects_unknown_events() {
        let err = decode("{\"seq\":3,\"now\":0,\"event\":{\"NoSuchEvent\":{}}}").unwrap_err();
        assert!(err.contains("record 3"), "{err}");
    }
}

//! Typed access to a request's `args` object.
//!
//! A missing required argument or one of the wrong JSON type is `BAD_REQUEST`;
//! a value of the right type that is not acceptable (a key string that is not a
//! decimal number, an out-of-range integer, variables that are not an object) is
//! `INVALID_ARGUMENT`.

use std::collections::BTreeMap;

use nanobpmn_engine_core::{value_from_json, Key, Value};
use serde_json::{Map, Value as Json};

use crate::error::WorkerError;

/// The `args` of one request.
pub struct Args<'a> {
    map: Option<&'a Map<String, Json>>,
}

impl<'a> Args<'a> {
    /// Wraps the request's `args` member (`None`/`null` means `{}`).
    pub fn new(args: Option<&'a Json>) -> Result<Self, WorkerError> {
        match args {
            None | Some(Json::Null) => Ok(Self { map: None }),
            Some(Json::Object(map)) => Ok(Self { map: Some(map) }),
            Some(_) => Err(WorkerError::bad_request("args must be a JSON object")),
        }
    }

    /// The raw value of `name`, treating JSON `null` as absent.
    pub fn get(&self, name: &str) -> Option<&'a Json> {
        self.map.and_then(|m| m.get(name)).filter(|v| !v.is_null())
    }

    fn type_error(name: &str, expected: &str) -> WorkerError {
        WorkerError::bad_request(format!("argument '{name}' must be {expected}"))
    }

    fn missing(name: &str) -> WorkerError {
        WorkerError::bad_request(format!("missing argument '{name}'"))
    }

    pub fn opt_str(&self, name: &str) -> Result<Option<&'a str>, WorkerError> {
        match self.get(name) {
            None => Ok(None),
            Some(Json::String(s)) => Ok(Some(s.as_str())),
            Some(_) => Err(Self::type_error(name, "a string")),
        }
    }

    pub fn str(&self, name: &str) -> Result<&'a str, WorkerError> {
        self.opt_str(name)?.ok_or_else(|| Self::missing(name))
    }

    pub fn opt_bool(&self, name: &str) -> Result<Option<bool>, WorkerError> {
        match self.get(name) {
            None => Ok(None),
            Some(Json::Bool(b)) => Ok(Some(*b)),
            Some(_) => Err(Self::type_error(name, "a boolean")),
        }
    }

    pub fn opt_i64(&self, name: &str) -> Result<Option<i64>, WorkerError> {
        match self.get(name) {
            None => Ok(None),
            Some(Json::Number(n)) => match n.as_i64() {
                Some(i) => Ok(Some(i)),
                None if n.is_u64() => Err(WorkerError::invalid_argument(format!(
                    "argument '{name}' is out of range"
                ))),
                None => Err(Self::type_error(name, "an integer")),
            },
            Some(_) => Err(Self::type_error(name, "an integer")),
        }
    }

    pub fn i64(&self, name: &str) -> Result<i64, WorkerError> {
        self.opt_i64(name)?.ok_or_else(|| Self::missing(name))
    }

    pub fn opt_i32(&self, name: &str) -> Result<Option<i32>, WorkerError> {
        self.opt_i64(name)?
            .map(|v| {
                i32::try_from(v).map_err(|_| {
                    WorkerError::invalid_argument(format!("argument '{name}' is out of range"))
                })
            })
            .transpose()
    }

    pub fn i32(&self, name: &str) -> Result<i32, WorkerError> {
        self.opt_i32(name)?.ok_or_else(|| Self::missing(name))
    }

    /// A non-negative integer, `INVALID_ARGUMENT` when negative.
    pub fn opt_u64(&self, name: &str) -> Result<Option<u64>, WorkerError> {
        self.opt_i64(name)?
            .map(|v| {
                u64::try_from(v).map_err(|_| {
                    WorkerError::invalid_argument(format!("argument '{name}' must not be negative"))
                })
            })
            .transpose()
    }

    /// An entity key, sent as a decimal string.
    pub fn key(&self, name: &str) -> Result<Key, WorkerError> {
        match self.get(name) {
            None => Err(Self::missing(name)),
            Some(Json::String(s)) => parse_key(name, s),
            Some(_) => Err(Self::type_error(name, "a decimal string")),
        }
    }

    /// A variables object (`null`/omitted = `{}`).
    pub fn variables(&self, name: &str) -> Result<BTreeMap<String, Value>, WorkerError> {
        match self.get(name) {
            None => Ok(BTreeMap::new()),
            Some(Json::Object(map)) => Ok(map
                .iter()
                .map(|(k, v)| (k.clone(), value_from_json(v)))
                .collect()),
            Some(_) => Err(WorkerError::invalid_argument(format!(
                "argument '{name}' must be a JSON object"
            ))),
        }
    }

    /// An optional array of strings.
    pub fn opt_strings(&self, name: &str) -> Result<Vec<String>, WorkerError> {
        match self.get(name) {
            None => Ok(Vec::new()),
            Some(Json::Array(items)) => items
                .iter()
                .map(|item| match item {
                    Json::String(s) => Ok(s.clone()),
                    _ => Err(Self::type_error(name, "an array of strings")),
                })
                .collect(),
            Some(_) => Err(Self::type_error(name, "an array of strings")),
        }
    }
}

/// Parses a decimal key string.
pub fn parse_key(name: &str, text: &str) -> Result<Key, WorkerError> {
    let valid = !text.is_empty() && text.bytes().all(|b| b.is_ascii_digit());
    valid
        .then(|| text.parse::<Key>().ok())
        .flatten()
        .ok_or_else(|| {
            WorkerError::invalid_argument(format!("argument '{name}' is not a valid key: '{text}'"))
        })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::error::ErrorCode;
    use serde_json::json;

    fn with(value: Json) -> (Json, ErrorCode) {
        (value, ErrorCode::BadRequest)
    }

    #[test]
    fn treats_missing_and_null_args_as_empty() {
        let none = Args::new(None).unwrap();
        assert!(none.get("x").is_none());
        let null = json!(null);
        assert!(Args::new(Some(&null)).unwrap().get("x").is_none());
        let bad = json!([1]);
        assert_eq!(
            Args::new(Some(&bad)).err().unwrap().code,
            ErrorCode::BadRequest
        );
    }

    #[test]
    fn reads_typed_values() {
        let (v, _) = with(json!({
            "s": "x", "b": true, "i": 5, "neg": -1, "big": 5_000_000_000i64,
            "k": "123", "vars": {"a": 1}, "tags": ["a", "b"], "n": null
        }));
        let a = Args::new(Some(&v)).unwrap();
        assert_eq!(a.str("s").unwrap(), "x");
        assert_eq!(a.opt_str("n").unwrap(), None);
        assert_eq!(a.opt_bool("b").unwrap(), Some(true));
        assert_eq!(a.i64("i").unwrap(), 5);
        assert_eq!(a.i32("i").unwrap(), 5);
        assert_eq!(a.opt_u64("i").unwrap(), Some(5));
        assert_eq!(a.key("k").unwrap(), 123);
        assert_eq!(a.variables("vars").unwrap().len(), 1);
        assert!(a.variables("missing").unwrap().is_empty());
        assert_eq!(a.opt_strings("tags").unwrap(), vec!["a", "b"]);
        assert!(a.opt_strings("missing").unwrap().is_empty());

        assert_eq!(
            a.i32("big").unwrap_err().code,
            ErrorCode::InvalidArgument,
            "out of i32 range"
        );
        assert_eq!(
            a.opt_u64("neg").unwrap_err().code,
            ErrorCode::InvalidArgument
        );
    }

    #[test]
    fn reports_type_errors_as_bad_request() {
        let v = json!({"s": 1, "b": "x", "i": "1", "f": 1.5, "k": 5, "tags": [1], "t2": "x"});
        let a = Args::new(Some(&v)).unwrap();
        assert_eq!(a.str("s").unwrap_err().code, ErrorCode::BadRequest);
        assert_eq!(a.str("missing").unwrap_err().code, ErrorCode::BadRequest);
        assert_eq!(a.opt_bool("b").unwrap_err().code, ErrorCode::BadRequest);
        assert_eq!(a.i64("i").unwrap_err().code, ErrorCode::BadRequest);
        assert_eq!(a.i64("f").unwrap_err().code, ErrorCode::BadRequest);
        assert_eq!(a.i64("missing").unwrap_err().code, ErrorCode::BadRequest);
        assert_eq!(a.i32("missing").unwrap_err().code, ErrorCode::BadRequest);
        assert_eq!(a.key("k").unwrap_err().code, ErrorCode::BadRequest);
        assert_eq!(a.key("missing").unwrap_err().code, ErrorCode::BadRequest);
        assert_eq!(
            a.opt_strings("tags").unwrap_err().code,
            ErrorCode::BadRequest
        );
        assert_eq!(a.opt_strings("t2").unwrap_err().code, ErrorCode::BadRequest);
    }

    #[test]
    fn reports_invalid_values() {
        let v = json!({"k": "12a", "e": "", "neg": "-1", "huge": "99999999999999999999999", "vars": [1]});
        let a = Args::new(Some(&v)).unwrap();
        for name in ["k", "e", "neg", "huge"] {
            assert_eq!(a.key(name).unwrap_err().code, ErrorCode::InvalidArgument);
        }
        assert_eq!(
            a.variables("vars").unwrap_err().code,
            ErrorCode::InvalidArgument
        );
        let big = json!({"u": u64::MAX});
        let a = Args::new(Some(&big)).unwrap();
        assert_eq!(a.opt_i64("u").unwrap_err().code, ErrorCode::InvalidArgument);
    }
}

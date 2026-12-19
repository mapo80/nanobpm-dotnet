//! Error codes of the worker protocol (`docs/protocol.md`, section 5).

use nanobpmn_engine_core::{EngineError, ProblemKind};

/// A protocol error code.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ErrorCode {
    BadRequest,
    InvalidArgument,
    ParseError,
    NotFound,
    Rejected,
    InvalidState,
    Internal,
}

impl ErrorCode {
    /// The wire spelling.
    pub fn as_str(self) -> &'static str {
        match self {
            ErrorCode::BadRequest => "BAD_REQUEST",
            ErrorCode::InvalidArgument => "INVALID_ARGUMENT",
            ErrorCode::ParseError => "PARSE_ERROR",
            ErrorCode::NotFound => "NOT_FOUND",
            ErrorCode::Rejected => "REJECTED",
            ErrorCode::InvalidState => "INVALID_STATE",
            ErrorCode::Internal => "INTERNAL",
        }
    }
}

/// A failed request: a code and a human-readable message.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct WorkerError {
    pub code: ErrorCode,
    pub message: String,
}

impl WorkerError {
    pub fn new(code: ErrorCode, message: impl Into<String>) -> Self {
        Self {
            code,
            message: message.into(),
        }
    }

    pub fn bad_request(message: impl Into<String>) -> Self {
        Self::new(ErrorCode::BadRequest, message)
    }

    pub fn invalid_argument(message: impl Into<String>) -> Self {
        Self::new(ErrorCode::InvalidArgument, message)
    }

    pub fn not_found(message: impl Into<String>) -> Self {
        Self::new(ErrorCode::NotFound, message)
    }

    pub fn invalid_state(message: impl Into<String>) -> Self {
        Self::new(ErrorCode::InvalidState, message)
    }

    /// Maps an engine rejection: the engine's own "not found" class, an
    /// unknown process id and an unknown variable scope become `NOT_FOUND`,
    /// everything else `REJECTED`. The message is the engine's text.
    pub fn from_engine(error: &EngineError) -> Self {
        let code = match error {
            // The engine classes these as invalid request data (HTTP 400);
            // for this protocol they are unknown ids/keys.
            EngineError::ProcessNotFound { .. } | EngineError::ScopeNotFound { .. } => {
                ErrorCode::NotFound
            }
            _ => match error.problem_kind() {
                ProblemKind::NotFound => ErrorCode::NotFound,
                _ => ErrorCode::Rejected,
            },
        };
        Self::new(code, error.to_string())
    }
}

impl std::fmt::Display for WorkerError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{}: {}", self.code.as_str(), self.message)
    }
}

impl std::error::Error for WorkerError {}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn spells_every_code() {
        let all = [
            (ErrorCode::BadRequest, "BAD_REQUEST"),
            (ErrorCode::InvalidArgument, "INVALID_ARGUMENT"),
            (ErrorCode::ParseError, "PARSE_ERROR"),
            (ErrorCode::NotFound, "NOT_FOUND"),
            (ErrorCode::Rejected, "REJECTED"),
            (ErrorCode::InvalidState, "INVALID_STATE"),
            (ErrorCode::Internal, "INTERNAL"),
        ];
        for (code, text) in all {
            assert_eq!(code.as_str(), text);
        }
    }

    #[test]
    fn maps_engine_errors() {
        let missing = WorkerError::from_engine(&EngineError::JobNotFound { job_key: 9 });
        assert_eq!(missing.code, ErrorCode::NotFound);
        assert!(missing.message.contains('9'), "{}", missing.message);
        let inactive = WorkerError::from_engine(&EngineError::JobNotActivated { job_key: 9 });
        assert_eq!(inactive.code, ErrorCode::Rejected);
        let process = WorkerError::from_engine(&EngineError::ProcessNotFound {
            process_id: "p".into(),
        });
        assert_eq!(process.code, ErrorCode::NotFound);
        assert_eq!(
            WorkerError::bad_request("x").to_string(),
            "BAD_REQUEST: x".to_string()
        );
    }
}

//! Length-prefixed framing: a 4-byte little-endian length followed by that
//! many bytes of UTF-8 JSON (see `docs/protocol.md`, section 1).

use std::io::{self, Read, Write};

/// The largest frame either side accepts: 256 MiB.
pub const MAX_FRAME_LEN: u32 = 256 * 1024 * 1024;

/// Why a frame could not be read.
#[derive(Debug)]
pub enum FrameError {
    /// The stream ended cleanly before the first byte of a frame header.
    Eof,
    /// The stream ended in the middle of a frame header or body.
    Truncated { expected: usize, got: usize },
    /// The header announced a frame larger than [`MAX_FRAME_LEN`].
    TooLarge(u32),
    /// Any other I/O failure.
    Io(io::Error),
}

impl std::fmt::Display for FrameError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            FrameError::Eof => write!(f, "end of input"),
            FrameError::Truncated { expected, got } => {
                write!(f, "truncated frame: expected {expected} bytes, got {got}")
            }
            FrameError::TooLarge(len) => {
                write!(
                    f,
                    "frame of {len} bytes exceeds the {MAX_FRAME_LEN}-byte limit"
                )
            }
            FrameError::Io(e) => write!(f, "i/o error: {e}"),
        }
    }
}

impl std::error::Error for FrameError {}

/// Reads as many bytes as possible into `buf`, returning how many were read
/// (less than `buf.len()` only at end of input).
fn read_full<R: Read>(reader: &mut R, buf: &mut [u8]) -> io::Result<usize> {
    let mut filled = 0;
    while filled < buf.len() {
        match reader.read(&mut buf[filled..]) {
            Ok(0) => break,
            Ok(n) => filled += n,
            Err(e) if e.kind() == io::ErrorKind::Interrupted => {}
            Err(e) => return Err(e),
        }
    }
    Ok(filled)
}

/// Reads one frame and returns its payload.
pub fn read_frame<R: Read>(reader: &mut R) -> Result<Vec<u8>, FrameError> {
    let mut header = [0u8; 4];
    let got = read_full(reader, &mut header).map_err(FrameError::Io)?;
    if got == 0 {
        return Err(FrameError::Eof);
    }
    if got < header.len() {
        return Err(FrameError::Truncated { expected: 4, got });
    }
    let len = u32::from_le_bytes(header);
    if len > MAX_FRAME_LEN {
        return Err(FrameError::TooLarge(len));
    }
    let len = len as usize;
    let mut payload = vec![0u8; len];
    let got = read_full(reader, &mut payload).map_err(FrameError::Io)?;
    if got < len {
        return Err(FrameError::Truncated { expected: len, got });
    }
    Ok(payload)
}

/// Writes one frame (header + payload). Does not flush.
pub fn write_frame<W: Write>(writer: &mut W, payload: &[u8]) -> io::Result<()> {
    let len = u32::try_from(payload.len())
        .ok()
        .filter(|len| *len <= MAX_FRAME_LEN)
        .ok_or_else(|| {
            io::Error::new(
                io::ErrorKind::InvalidData,
                format!(
                    "response of {} bytes exceeds the {MAX_FRAME_LEN}-byte limit",
                    payload.len()
                ),
            )
        })?;
    writer.write_all(&len.to_le_bytes())?;
    writer.write_all(payload)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    #[test]
    fn round_trips_frames() {
        let mut buf = Vec::new();
        write_frame(&mut buf, b"{\"a\":1}").unwrap();
        write_frame(&mut buf, b"").unwrap();
        assert_eq!(&buf[..4], &7u32.to_le_bytes());
        let mut cursor = Cursor::new(buf);
        assert_eq!(read_frame(&mut cursor).unwrap(), b"{\"a\":1}");
        assert_eq!(read_frame(&mut cursor).unwrap(), b"");
        assert!(matches!(read_frame(&mut cursor), Err(FrameError::Eof)));
    }

    #[test]
    fn detects_truncated_header() {
        let mut cursor = Cursor::new(vec![1u8, 0]);
        assert!(matches!(
            read_frame(&mut cursor),
            Err(FrameError::Truncated {
                expected: 4,
                got: 2
            })
        ));
    }

    #[test]
    fn detects_truncated_body() {
        let mut data = 10u32.to_le_bytes().to_vec();
        data.extend_from_slice(b"abc");
        let err = read_frame(&mut Cursor::new(data)).unwrap_err();
        assert!(matches!(
            err,
            FrameError::Truncated {
                expected: 10,
                got: 3
            }
        ));
        assert!(err.to_string().contains("truncated"));
    }

    #[test]
    fn rejects_oversized_frames() {
        let data = (MAX_FRAME_LEN + 1).to_le_bytes().to_vec();
        let err = read_frame(&mut Cursor::new(data)).unwrap_err();
        assert!(matches!(err, FrameError::TooLarge(_)));
        assert!(err.to_string().contains("exceeds"));
    }

    #[test]
    fn accepts_the_maximum_length_header() {
        // Only the header is checked here: the body is missing, so the read is
        // truncated rather than rejected as too large.
        let data = MAX_FRAME_LEN.to_le_bytes().to_vec();
        assert!(matches!(
            read_frame(&mut Cursor::new(data)),
            Err(FrameError::Truncated { .. })
        ));
    }

    struct Flaky {
        interrupted: bool,
        inner: Cursor<Vec<u8>>,
    }

    impl Read for Flaky {
        fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
            if !self.interrupted {
                self.interrupted = true;
                return Err(io::Error::new(io::ErrorKind::Interrupted, "again"));
            }
            self.inner.read(buf)
        }
    }

    #[test]
    fn retries_interrupted_reads() {
        let mut data = Vec::new();
        write_frame(&mut data, b"hi").unwrap();
        let mut reader = Flaky {
            interrupted: false,
            inner: Cursor::new(data),
        };
        assert_eq!(read_frame(&mut reader).unwrap(), b"hi");
    }

    struct Broken;

    impl Read for Broken {
        fn read(&mut self, _buf: &mut [u8]) -> io::Result<usize> {
            Err(io::Error::other("boom"))
        }
    }

    #[test]
    fn surfaces_io_errors() {
        let err = read_frame(&mut Broken).unwrap_err();
        assert!(matches!(err, FrameError::Io(_)));
        assert!(err.to_string().contains("boom"));
        assert_eq!(FrameError::Eof.to_string(), "end of input");
    }
}

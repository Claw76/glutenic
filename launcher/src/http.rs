//! HTTPS downloads through the system's `curl`, which Windows and Linux both include.

use std::io::{self, Read};
use std::process::{Child, ChildStdout, Command, Stdio};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

use thiserror::Error;

/// curl's exit code for `--fail` and an HTTP error.
const HTTP_ERROR: i32 = 22;

/// Thread-safe cancellation handle that also kills any active `curl` child process.
#[derive(Debug, Clone, Default)]
pub struct CancelToken {
    cancelled: Arc<AtomicBool>,
    child: Arc<Mutex<Option<Child>>>,
}

impl CancelToken {
    /// Create a fresh uncancelled token.
    #[must_use]
    pub fn new() -> Self {
        Self::default()
    }

    /// True once [`Self::cancel`] has been called.
    #[must_use]
    pub fn is_cancelled(&self) -> bool {
        self.cancelled.load(Ordering::Acquire)
    }

    /// True when two handles refer to the same cancellation ticket.
    #[must_use]
    pub fn ptr_eq(&self, other: &Self) -> bool {
        Arc::ptr_eq(&self.cancelled, &other.cancelled)
    }

    /// Mark cancelled and immediately terminate any active child process.
    pub fn cancel(&self) {
        self.cancelled.store(true, Ordering::Release);
        if let Ok(mut slot) = self.child.lock()
            && let Some(mut child) = slot.take()
        {
            let _ = child.kill();
            let _ = child.wait();
        }
    }

    /// Hand over a running child, or kill it when already cancelled.
    fn register_child(&self, mut child: Child) -> bool {
        if let Ok(mut slot) = self.child.lock()
            && !self.is_cancelled()
        {
            *slot = Some(child);
            return true;
        }
        let _ = child.kill();
        let _ = child.wait();
        false
    }

    fn take_child(&self) -> Option<Child> {
        self.child.lock().ok().and_then(|mut slot| slot.take())
    }
}

#[derive(Debug, Error)]
pub enum HttpError {
    #[error("download cancelled")]
    Cancelled,
    #[error("could not run curl: {0}")]
    Start(io::Error),
    #[error("the server answered with an error ({0})")]
    Status(String),
    #[error("no connection ({0})")]
    Connection(String),
    #[error("the server sent too much or too little data")]
    Size,
}

/// A running download. Read it to the end, then call [`Download::finish`].
pub(crate) struct Download<'a> {
    output: Option<ChildStdout>,
    cancel: &'a CancelToken,
}

fn command() -> Command {
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        let mut command = Command::new("curl.exe");
        command.creation_flags(CREATE_NO_WINDOW);
        command
    }
    #[cfg(not(windows))]
    Command::new("curl")
}

/// Start a download. `extra` holds more curl options, such as a byte range.
pub(crate) fn start<'a>(
    url: &str,
    max_size: u64,
    extra: &[&str],
    cancel: &'a CancelToken,
) -> Result<Download<'a>, HttpError> {
    let mut child = command()
        // First, so the player's own curl settings cannot weaken the others.
        .arg("--disable")
        .args(["--proto", "=https", "--tlsv1.2"])
        .args(["--fail", "--silent", "--show-error"])
        // A stalled connection fails instead of waiting forever.
        .args(["--connect-timeout", "15"])
        .args(["--speed-limit", "1", "--speed-time", "30"])
        .args(["--max-filesize", &max_size.to_string()])
        .args(extra)
        .args(["--", url])
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .map_err(HttpError::Start)?;
    let output = child.stdout.take();
    if cancel.register_child(child) {
        Ok(Download { output, cancel })
    } else {
        Err(HttpError::Cancelled)
    }
}

impl Read for Download<'_> {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        self.output
            .as_mut()
            .map_or(Ok(0), |output| output.read(buffer))
    }
}

impl Download<'_> {
    /// Wait for curl and report how it ended. Stops it if there is more to read.
    pub(crate) fn finish(self) -> Result<(), HttpError> {
        let mut child = self.cancel.take_child().ok_or(HttpError::Cancelled)?;
        drop(self.output);
        let mut message = String::new();
        if let Some(errors) = child.stderr.take() {
            let _ = errors.take(4096).read_to_string(&mut message);
        }
        let status = child.wait().map_err(HttpError::Start)?;
        if self.cancel.is_cancelled() {
            return Err(HttpError::Cancelled);
        }
        if status.success() {
            return Ok(());
        }
        let message = describe(&message);
        Err(if status.code() == Some(HTTP_ERROR) {
            HttpError::Status(message)
        } else {
            HttpError::Connection(message)
        })
    }
}

/// The last error line, without curl's prefix.
fn describe(message: &str) -> String {
    let line = message.trim().lines().next_back().unwrap_or("curl failed");
    let line = line.strip_prefix("curl: ").unwrap_or(line);
    line.chars().filter(|c| !c.is_control()).take(200).collect()
}

/// Read a small file into memory. Retries when the server is busy or slow to answer.
pub(crate) fn get(
    url: &str,
    max_size: usize,
    cancel: &CancelToken,
    received: &mut dyn FnMut(usize),
) -> Result<Vec<u8>, HttpError> {
    read_all(url, max_size, &["--max-redirs", "0"], cancel, received)
}

/// Like [`get`] for GitHub releases, which redirect to a storage server. Still HTTPS only.
pub(crate) fn get_redirected(
    url: &str,
    max_size: usize,
    cancel: &CancelToken,
) -> Result<Vec<u8>, HttpError> {
    let follow = ["--location", "--max-redirs", "5"];
    read_all(url, max_size, &follow, cancel, &mut |_| {})
}

fn read_all(
    url: &str,
    max_size: usize,
    redirects: &[&str],
    cancel: &CancelToken,
    received: &mut dyn FnMut(usize),
) -> Result<Vec<u8>, HttpError> {
    let mut options = vec!["--retry", "3", "--retry-connrefused"];
    options.extend(redirects);
    let mut download = start(url, max_size as u64, &options, cancel)?;
    let mut data = Vec::new();
    let mut buffer = vec![0; 65_536];
    loop {
        let count = match download.read(&mut buffer) {
            Ok(0) => break,
            Ok(count) => count,
            Err(error) if error.kind() == io::ErrorKind::Interrupted => continue,
            // The exit code says more about what went wrong.
            Err(_) => break,
        };
        data.extend_from_slice(&buffer[..count]);
        if data.len() > max_size {
            let _ = download.finish();
            return Err(HttpError::Size);
        }
        received(data.len());
    }
    download.finish()?;
    Ok(data)
}

#[cfg(test)]
#[allow(clippy::unwrap_used, reason = "test assertions")]
mod tests {
    use super::*;

    #[test]
    fn only_https_is_allowed() {
        let error = get("http://127.0.0.1:9/", 10, &CancelToken::new(), &mut |_| {}).unwrap_err();
        assert!(matches!(error, HttpError::Connection(_)), "{error}");
        let error = get("file:///etc/hostname", 10, &CancelToken::new(), &mut |_| {});
        assert!(matches!(error, Err(HttpError::Connection(_))));
    }

    #[test]
    fn a_cancelled_download_does_not_start() {
        let cancel = CancelToken::new();
        cancel.cancel();
        let result = get("https://127.0.0.1:9/", 10, &cancel, &mut |_| {});
        assert!(matches!(result, Err(HttpError::Cancelled)));
    }

    #[test]
    fn errors_are_one_short_line() {
        assert_eq!(
            describe("Warning: x\ncurl: (22) The requested URL returned error: 503\n"),
            "(22) The requested URL returned error: 503"
        );
        assert_eq!(describe(""), "curl failed");
    }
}

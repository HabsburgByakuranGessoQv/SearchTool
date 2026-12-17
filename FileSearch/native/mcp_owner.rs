use super::{require, Result, MAX_FRAME};
use serde::Deserialize;
use serde_json::Value;
use std::{
    fs::File,
    io::{self, Read, Write},
    os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle},
    process::{Child, ChildStdin},
    sync::atomic::{compiler_fence, Ordering},
    time::{Duration, Instant},
};
use windows::{
    core::{HRESULT, PCWSTR},
    Win32::{
        Foundation::{ERROR_IO_PENDING, HANDLE, WAIT_TIMEOUT},
        Storage::FileSystem::{ReadFile, WriteFile},
        System::{
            IO::{CancelIoEx, GetOverlappedResult, GetOverlappedResultEx, OVERLAPPED},
            Threading::{CreateEventW, ResetEvent},
        },
    },
};

#[link(name = "bcrypt")]
extern "system" {
    fn BCryptGenRandom(algorithm: *mut std::ffi::c_void, buffer: *mut u8, length: u32, flags: u32) -> i32;
}

pub(super) struct Seed(Box<[u8; 32]>);

impl Seed {
    pub(super) fn generate() -> Option<Self> {
        let mut seed = Self(Box::new([0; 32]));
        const BCRYPT_USE_SYSTEM_PREFERRED_RNG: u32 = 2;
        let status = unsafe {
            BCryptGenRandom(std::ptr::null_mut(), seed.0.as_mut_ptr(), 32, BCRYPT_USE_SYSTEM_PREFERRED_RNG)
        };
        if status >= 0 { Some(seed) } else { None }
    }

    pub(super) fn bind(self, child: &mut Child) -> Option<Owner> {
        let mut input = child.stdin.take()?;
        input.write_all(self.0.as_ref()).ok()?;
        Some(Owner { seed: self, _input: input })
    }
}

impl Drop for Seed {
    fn drop(&mut self) {
        for byte in self.0.iter_mut() {
            unsafe { std::ptr::write_volatile(byte, 0) };
        }
        compiler_fence(Ordering::SeqCst);
    }
}

pub(super) struct Owner {
    seed: Seed,
    // EOF tells the Host to revoke its authority and drain outstanding delivery.
    _input: ChildStdin,
}

impl Owner {
    pub(super) fn transact(&self, pipe: &File, request: &[u8]) -> Result<Vec<u8>> {
        let mut channel = DeadlineChannel::new(pipe)?;
        channel.write_all(&(request.len() as u32).to_le_bytes())?;
        channel.write_all(request)?;
        channel.write_all(self.seed.0.as_ref())?;
        let mut header = [0; 4];
        channel.read_exact(&mut header)?;
        let length = u32::from_le_bytes(header) as usize;
        require((1..=MAX_FRAME).contains(&length), "本机工具管理响应大小无效")?;
        let mut bytes = vec![0; length];
        channel.read_exact(&mut bytes)?;
        Ok(bytes)
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct AdminReply {
    request_id: String,
    ok: bool,
    payload: Value,
    error_code: Option<String>,
    error: Option<String>,
    #[serde(default)]
    waiting_for_read_budget: bool,
    #[serde(default)]
    reading_progress: bool,
}

pub(super) fn reply(bytes: &[u8], id: &str) -> Result<Value> {
    let reply: AdminReply = serde_json::from_slice(bytes)?;
    require(reply.request_id == id && !reply.waiting_for_read_budget && !reply.reading_progress,
        "本机工具管理响应无法确认")?;
    if !reply.ok {
        return Err(reply.error.filter(|error| !error.is_empty())
            .unwrap_or_else(|| "本机工具管理请求被拒绝".into()).into());
    }
    require(reply.error.is_none() && reply.error_code.is_none(), "本机工具管理成功响应无效")?;
    Ok(reply.payload)
}

struct DeadlineChannel<'a> {
    pipe: &'a File,
    event: OwnedHandle,
    deadline: Instant,
}

impl<'a> DeadlineChannel<'a> {
    fn new(pipe: &'a File) -> Result<Self> {
        let event = unsafe { CreateEventW(None, true, false, PCWSTR::null())? };
        Ok(Self {
            pipe,
            event: unsafe { OwnedHandle::from_raw_handle(event.0) },
            deadline: Instant::now() + Duration::from_secs(65),
        })
    }

    fn run(&self, issue: impl FnOnce(HANDLE, &mut OVERLAPPED) -> windows::core::Result<()>) -> io::Result<usize> {
        let timed_out = || io::Error::new(io::ErrorKind::TimedOut, "本机工具管理响应超时，请刷新状态确认");
        if Instant::now() >= self.deadline {
            return Err(timed_out());
        }
        let handle = HANDLE(self.pipe.as_raw_handle());
        let event = HANDLE(self.event.as_raw_handle());
        unsafe { ResetEvent(event) }.map_err(io::Error::other)?;
        let mut operation = OVERLAPPED { hEvent: event, ..Default::default() };
        let mut amount = 0;
        match issue(handle, &mut operation) {
            Ok(()) => unsafe { GetOverlappedResult(handle, &operation, &mut amount, false) }
                .map_err(io::Error::other)?,
            Err(error) if error.code() == HRESULT::from_win32(ERROR_IO_PENDING.0) => {
                let wait = self.deadline.saturating_duration_since(Instant::now()).as_millis() as u32;
                if let Err(error) = unsafe { GetOverlappedResultEx(handle, &operation, &mut amount, wait, false) } {
                    // Do not release the borrowed buffer until the kernel completes or cancels its I/O.
                    let _ = unsafe { CancelIoEx(handle, Some(&operation)) };
                    let _ = unsafe { GetOverlappedResult(handle, &operation, &mut amount, true) };
                    return Err(if error.code() == HRESULT::from_win32(WAIT_TIMEOUT.0) {
                        timed_out()
                    } else {
                        io::Error::other(error)
                    });
                }
            }
            Err(error) => return Err(io::Error::other(error)),
        }
        Ok(amount as usize)
    }
}

impl Read for DeadlineChannel<'_> {
    fn read(&mut self, bytes: &mut [u8]) -> io::Result<usize> {
        self.run(|file, operation| unsafe { ReadFile(file, Some(bytes), None, Some(operation)) })
    }
}

impl Write for DeadlineChannel<'_> {
    fn write(&mut self, bytes: &[u8]) -> io::Result<usize> {
        self.run(|file, operation| unsafe { WriteFile(file, Some(bytes), None, Some(operation)) })
    }

    fn flush(&mut self) -> io::Result<()> { Ok(()) }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn admin_reply_must_match_request_and_confirm_completion() {
        let good = br#"{"requestId":"one","ok":true,"payload":{"enabled":false},"error":null,"errorCode":null}"#;
        assert_eq!(reply(good, "one").unwrap()["enabled"], false);
        assert!(reply(good, "two").is_err());
        assert!(reply(br#"{"requestId":"one","ok":true,"payload":true,"readingProgress":true}"#, "one").is_err());
        assert!(reply(br#"{"requestId":"one","ok":true,"ok":false,"payload":true}"#, "one").is_err());
        assert!(reply(br#"{"requestId":"one","ok":true,"payload":true,"errorCode":"denied"}"#, "one").is_err());
        assert!(reply(br#"{"requestId":"one","ok":false,"payload":false,"error":"denied"}"#, "one").is_err());
    }
}

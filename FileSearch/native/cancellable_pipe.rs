use super::Result;
use std::{
    fs::File,
    io::{self, Read, Write},
    os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle},
    sync::atomic::{AtomicBool, Ordering},
    time::{Duration, Instant},
};
use windows::{core::{HRESULT, PCWSTR}, Win32::{
    Foundation::{ERROR_IO_PENDING, HANDLE, WAIT_TIMEOUT},
    Storage::FileSystem::{ReadFile, WriteFile},
    System::{IO::{CancelIoEx, GetOverlappedResult, GetOverlappedResultEx, OVERLAPPED},
        Threading::{CreateEventW, ResetEvent}},
}};

pub(crate) struct Channel<'a> { until:Option<Instant>, file: &'a File, event: OwnedHandle, stop: &'a AtomicBool, writer_failed: Option<&'a AtomicBool>, operation: &'static str }

impl<'a> Channel<'a> {
    pub(crate) fn new(file: &'a File, stop: &'a AtomicBool, writer_failed: Option<&'a AtomicBool>, operation: &'static str) -> Result<Self> {
        let event = unsafe { CreateEventW(None,true,false,PCWSTR::null())? };
        Ok(Self { until:None,file, event: unsafe { OwnedHandle::from_raw_handle(event.0) }, stop, writer_failed, operation })
    }

    pub(crate) fn until(mut self,deadline:Instant)->Self{
        self.until=Some(deadline);self
    }

    pub(crate) fn interrupt(&self) {
        self.stop.store(true,Ordering::Release);
        let _ = unsafe { CancelIoEx(HANDLE(self.file.as_raw_handle()),None) };
    }

    pub(crate) fn run(&self, issue: impl FnOnce(HANDLE, &mut OVERLAPPED) -> windows::core::Result<()>) -> io::Result<usize> {
        let interrupted = ||io::Error::other(format!("{}已中断", self.operation));
        if self.stop.load(Ordering::Acquire) { return Err(interrupted()); }
        if self.until.is_some_and(|end|Instant::now()>=end){
            return Err(io::Error::new(io::ErrorKind::TimedOut,format!("{}管道等待超时",self.operation)));
        }
        let handle = HANDLE(self.file.as_raw_handle());
        let event = HANDLE(self.event.as_raw_handle());
        unsafe { ResetEvent(event) }.map_err(io::Error::other)?;
        let mut operation = OVERLAPPED { hEvent:event, ..Default::default() };
        let mut amount = 0;
        match issue(handle,&mut operation) {
            Ok(()) => {
                unsafe { GetOverlappedResult(handle,&operation,&mut amount,false) }.map_err(io::Error::other)?;
                return Ok(amount as usize);
            },
            Err(error) if error.code()==HRESULT::from_win32(ERROR_IO_PENDING.0) => {},
            Err(error) => return Err(io::Error::other(error)),
        }
        let mut deadline = self.until.unwrap_or_else(||Instant::now()+Duration::from_secs(75));
        loop {
            let cancelled = self.stop.load(Ordering::Acquire);
            let now = Instant::now();
            // A Host rejecting an archive can close the writer before its final reply is read.
            if self.writer_failed.is_some_and(|failed|failed.load(Ordering::Acquire)) {
                deadline = deadline.min(now+Duration::from_secs(3));
            }
            if cancelled || now>=deadline {
                // Wait for the kernel to release the borrowed buffer even if cancellation lost the race.
                let _ = unsafe { CancelIoEx(handle,Some(&operation)) };
                let _ = unsafe { GetOverlappedResult(handle,&operation,&mut amount,true) };
                return Err(if cancelled { interrupted() } else { io::Error::new(io::ErrorKind::TimedOut,format!("{}管道等待超时", self.operation)) });
            }
            let wait=(deadline-now).as_millis().clamp(1,250) as u32;
            match unsafe { GetOverlappedResultEx(handle,&operation,&mut amount,wait,false) } {
                Ok(()) => return Ok(amount as usize),
                Err(error) if error.code()==HRESULT::from_win32(WAIT_TIMEOUT.0) => {},
                Err(error) => return Err(io::Error::other(error)),
            }
        }
    }
}

impl Read for Channel<'_> {
    fn read(&mut self, bytes: &mut [u8]) -> io::Result<usize> {
        self.run(|file,operation|unsafe{ReadFile(file,Some(bytes),None,Some(operation))})
    }
}

impl Write for Channel<'_> {
    fn write(&mut self, bytes: &[u8]) -> io::Result<usize> {
        self.run(|file,operation|unsafe{WriteFile(file,Some(bytes),None,Some(operation))})
    }
    fn flush(&mut self) -> io::Result<()> { Ok(()) }
}


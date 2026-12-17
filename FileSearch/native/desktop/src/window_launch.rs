
//! Single-instance Explorer delivery. Only the holder of the desktop session
//! lease listens. Neither a request nor an acknowledgement is retried.
use super::{launch_request::{self, Kind, Request}, owned_client::cancellable_pipe::Channel, *};
use std::{time::Duration, ffi::OsString, fs::{File, OpenOptions}, io::{self, Read}, mem::size_of,
    os::windows::{fs::OpenOptionsExt, io::{AsRawHandle, FromRawHandle, OwnedHandle}}};
use windows::{core::{PWSTR, HRESULT}, Win32::{
    Foundation::{HANDLE, ERROR_PIPE_CONNECTED},
    Security::{GetTokenInformation, TokenStatistics, TokenSessionId, TokenElevation,
        TOKEN_QUERY, TOKEN_STATISTICS, TOKEN_ELEVATION},
    System::{IO::OVERLAPPED, Threading::{GetCurrentProcess, OpenProcess, OpenProcessToken,
        QueryFullProcessImageNameW, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_NAME_WIN32}},
}};

#[link(name="kernel32")]
extern "system" {
    fn CreateNamedPipeW(name: *const u16, open: u32, mode: u32, instances: u32,
        out_size: u32, in_size: u32, timeout: u32, security: *const std::ffi::c_void) -> HANDLE;
    fn ConnectNamedPipe(pipe: HANDLE, operation: *mut OVERLAPPED) -> i32;
    fn DisconnectNamedPipe(pipe: HANDLE) -> i32;
    fn GetNamedPipeClientProcessId(pipe: HANDLE, pid: *mut u32) -> i32;
    fn GetNamedPipeServerProcessId(pipe: *mut std::ffi::c_void, pid: *mut u32) -> i32;
}

const LIMIT: usize = 128 * 1024;
const OVERLAPPED_IO: u32 = 0x40000000;
const MAGIC: &[u8; 4] = b"STW\x01";
const UNKNOWN: &str = "无法确认运行中的窗口是否已收到请求，请先查看窗口，避免重复导入。";

fn endpoint(root: &Path) -> Result<String> {
    Ok(format!(r"\\.\pipe\{}-desktop-v1", package_entry::endpoint(root)?))
}

fn login(process: HANDLE) -> Result<(u32, i32, u32, u32)> {
    let mut raw = HANDLE::default();
    unsafe { OpenProcessToken(process, TOKEN_QUERY, &mut raw)?; }
    let _owner = unsafe { OwnedHandle::from_raw_handle(raw.0) };
    let mut stats = TOKEN_STATISTICS::default();
    let mut session = 0u32;
    let mut elevation = TOKEN_ELEVATION::default();
    let mut used = 0;
    unsafe {
        GetTokenInformation(raw, TokenStatistics, Some(std::ptr::from_mut(&mut stats).cast()),
            size_of::<TOKEN_STATISTICS>() as u32, &mut used)?;
        GetTokenInformation(raw, TokenSessionId, Some(std::ptr::from_mut(&mut session).cast()), 4, &mut used)?;
        GetTokenInformation(raw, TokenElevation, Some(std::ptr::from_mut(&mut elevation).cast()),
            size_of::<TOKEN_ELEVATION>() as u32, &mut used)?;
    }
    Ok((stats.AuthenticationId.LowPart, stats.AuthenticationId.HighPart, session, elevation.TokenIsElevated))
}

fn image(process: HANDLE) -> Result<OsString> {
    use std::os::windows::ffi::OsStringExt;
    let mut buffer = vec![0u16; 32768];
    let mut size = buffer.len() as u32;
    unsafe { QueryFullProcessImageNameW(process, PROCESS_NAME_WIN32, PWSTR(buffer.as_mut_ptr()), &mut size)?; }
    Ok(OsString::from_wide(&buffer[..size as usize]))
}

fn check_peer(file: &File, server: bool) -> Result<OwnedHandle> {
    let mut pid = 0;
    let pipe = HANDLE(file.as_raw_handle());
    let ok = unsafe { if server { GetNamedPipeClientProcessId(pipe, &mut pid) }
        else { GetNamedPipeServerProcessId(pipe.0, &mut pid) } };
    require(ok != 0 && pid != 0, "无法确认窗口进程。")?;
    let process = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid)? };
    let pinned = unsafe { OwnedHandle::from_raw_handle(process.0) };
    let own = unsafe { GetCurrentProcess() };
    require(login(process)? == login(own)? && image(process)? == image(own)?, "运行窗口版本或登录身份不一致。")?;
    Ok(pinned)
}

fn encode(request: &Request) -> Result<Vec<u8>> {
    let mut args = Vec::new();
    if let Some(path) = &request.data {
        args.extend(["--data", path.to_str().ok_or("数据位置编码无效")?]);
    }
    if let Some((kind, path)) = &request.target {
        args.extend([match kind { Kind::File => "--scan-file", Kind::Folder => "--scan-folder",
            Kind::Workspace => "--open-workspace" }, path.to_str().ok_or("位置编码无效")?]);
    }
    let bytes = serde_json::to_vec(&args)?;
    require(bytes.len() <= LIMIT, "位置请求过长。")?;
    Ok(bytes)
}

fn decode(input: &mut impl Read, data: &Path) -> Result<Request> {
    let mut len = [0; 4];
    input.read_exact(&mut len)?;
    let n = u32::from_le_bytes(len) as usize;
    require((2..=LIMIT).contains(&n), "位置请求长度无效。")?;
    let mut bytes = vec![0; n];
    input.read_exact(&mut bytes)?;
    let args: Vec<String> = serde_json::from_slice(&bytes)?;
    let request = launch_request::parse(&args.into_iter().map(OsString::from).collect::<Vec<_>>())?;
    require(!request.background && request.data.as_deref().is_none_or(|expected| expected == data),
        "窗口与请求的数据位置不一致。")?;
    Ok(request)
}

pub(super) fn forward(root: &Path, request: &Request) -> Result<()> {
    if request.background { return Ok(()); }
    let bytes = encode(request)?;
    let name = endpoint(root)?;
    let timeout = if matches!(request.target, Some((Kind::File | Kind::Workspace, _))) { 10 } else { 2 };
    let deadline = Instant::now() + Duration::from_secs(timeout);
    // SECURITY_SQOS_PRESENT with SecurityAnonymous prevents impersonation.
    let file = loop {
        match OpenOptions::new().read(true).write(true).custom_flags(OVERLAPPED_IO | 0x100000).open(&name) {
            Ok(file) => break file,
            Err(e) if matches!(e.raw_os_error(), Some(2 | 231)) && Instant::now() < deadline =>
                thread::sleep(Duration::from_millis(50)),
            Err(_) => return Err("无法进入运行中的窗口，请从任务栏右侧打开后重试。".into()),
        }
    };
    let _peer = check_peer(&file, false)?;
    let stop = AtomicBool::new(false);
    let mut channel = Channel::new(&file, &stop, None, "传递位置")?.until(deadline);
    let mut magic = [0; 4];
    channel.read_exact(&mut magic)?;
    require(&magic == MAGIC, "窗口请求版本不一致。")?;
    channel.write_all(&(bytes.len() as u32).to_le_bytes())?;
    channel.write_all(&bytes).map_err(|_| UNKNOWN)?;
    let mut result = [0];
    channel.read_exact(&mut result).map_err(|_| UNKNOWN)?;
    let _ = channel.write_all(b".");
    match result[0] {
        2 => Ok(()),
        0 => Err("运行中的窗口暂时无法接收，请完成当前操作后重试。".into()),
        _ => Err(UNKNOWN.into()),
    }
}

fn serve(file: &File, stop: &AtomicBool, data: &Path, deliver: &impl Fn(Request, Instant, &AtomicBool) -> Result<bool>) -> Result<()> {
    let _peer = check_peer(file, true)?;
    let deadline = Instant::now() + Duration::from_secs(10);
    let mut channel = Channel::new(file, stop, None, "接收位置")?.until(deadline);
    channel.write_all(MAGIC)?;
    let accepted = match decode(&mut channel, data) {
        Ok(request) => deliver(request, deadline, stop)?,
        Err(_) => false,
    };
    channel.write_all(&[if accepted { 2 } else { 0 }])?;
    channel.read_exact(&mut [0])?;
    Ok(())
}

fn deliver(ui: &slint::Weak<SearchWindow>, request: Request, deadline: Instant, stop: &AtomicBool) -> Result<bool> {
    let (tx, rx) = mpsc::sync_channel(1);
    ui.upgrade_in_event_loop(move |ui| {
        let accepted = if Instant::now() >= deadline || !ui.get_ready() || ui.get_exit_preparing()
            || ui.get_exit_pending() || ui.get_owned_dialog_open() {
            false
        } else {
            ui.invoke_wake_window();
            if let Some((kind, path)) = request.target {
                let mode = match kind { Kind::Folder => 0, Kind::File => 1, Kind::Workspace => 2 };
                ui.invoke_forward_launch(mode, path.to_string_lossy().as_ref().into())
            } else { true }
        };
        let _ = tx.send(accepted);
    })?;
    loop {
        require(!stop.load(Ordering::Acquire) && Instant::now() < deadline, UNKNOWN)?;
        match rx.recv_timeout(Duration::from_millis(100)) {
            Ok(value) => return Ok(value),
            Err(mpsc::RecvTimeoutError::Timeout) => continue,
            Err(_) => return Err(UNKNOWN.into()),
        }
    }
}

pub(super) struct Listener(Arc<AtomicBool>, Option<thread::JoinHandle<()>>);
impl Drop for Listener {
    fn drop(&mut self) {
        self.0.store(true, Ordering::Release);
        if let Some(worker) = self.1.take() { let _ = worker.join(); }
    }
}

pub(super) fn listen(ui: &SearchWindow, root: &Path, data: PathBuf) -> Result<Listener> {
    let weak = ui.as_weak();
    start(root, data, move |request, deadline, stop| deliver(&weak, request, deadline, stop))
}

fn start(root: &Path, data: PathBuf, deliver: impl Fn(Request, Instant, &AtomicBool) -> Result<bool> + Send + 'static) -> Result<Listener> {
    let name: Vec<_> = endpoint(root)?.encode_utf16().chain([0]).collect();
    // Duplex, first instance only, byte stream, reject remote clients.
    let handle = unsafe { CreateNamedPipeW(name.as_ptr(), OVERLAPPED_IO | 0x80000 | 3,
        8, 1, 1024, LIMIT as u32, 0, std::ptr::null()) };
    if handle.is_invalid() { return Err(io::Error::last_os_error().into()); }
    let file = unsafe { File::from_raw_handle(handle.0) };
    let stop = Arc::new(AtomicBool::new(false));
    let cancel = stop.clone();
    let worker = thread::Builder::new().name("desktop-launch".into()).spawn(move || {
        let Ok(channel) = Channel::new(&file, &cancel, None, "等待窗口请求") else { return; };
        while !cancel.load(Ordering::Acquire) {
            let connected = channel.run(|pipe, op| {
                if unsafe { ConnectNamedPipe(pipe, op) } != 0 { return Ok(()); }
                Err(windows::core::Error::from_thread())
            });
            let pipe = HANDLE(file.as_raw_handle());
            let early = connected.as_ref().err().and_then(|e| e.get_ref())
                .and_then(|e| e.downcast_ref::<windows::core::Error>())
                .is_some_and(|e| e.code() == HRESULT::from_win32(ERROR_PIPE_CONNECTED.0));
            if connected.is_ok() || early {
                let _ = serve(&file, &cancel, &data, &deliver);
            } else if !cancel.load(Ordering::Acquire) {
                thread::sleep(Duration::from_millis(50));
            }
            unsafe { DisconnectNamedPipe(pipe); }
        }
    })?;
    Ok(Listener(stop, Some(worker)))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn local_pipe_acknowledges_once_rejects_wrong_profile_and_releases() -> Result<()> {
        let root = std::env::temp_dir().join(format!("searchtool-window-{}", std::process::id()));
        std::fs::create_dir(&root)?;
        let (tx, rx) = mpsc::channel();
        let listener = start(&root, root.join("data"), move |r, _, _| {
            let accepted = r.target.is_some();
            tx.send(r.target)?;
            Ok(accepted)
        })?;
        let mut r = Request { target: Some((Kind::File, r"D:\中文 文档.txt".into())), ..Request::default() };
        forward(&root, &r)?;
        assert_eq!(rx.recv_timeout(Duration::from_secs(1))?, r.target);
        r.data = Some(r"D:\wrong".into());
        assert!(forward(&root, &r).is_err());
        assert!(rx.try_recv().is_err());
        assert!(forward(&root, &Request::default()).is_err());
        assert_eq!(rx.recv_timeout(Duration::from_secs(1))?, None);
        drop(listener);
        drop(start(&root, root.join("data"), |_, _, _| Ok(false))?);
        std::fs::remove_dir(root)?;
        Ok(())
    }

    #[test]
    fn refuse_oversize_truncated_and_ambiguous_requests() {
        for bytes in [0u32.to_le_bytes().to_vec(), u32::MAX.to_le_bytes().to_vec(),
            vec![8,0,0,0,b'[',b']'], vec![2,0,0,0,255,255]] {
            assert!(decode(&mut bytes.as_slice(), Path::new("data")).is_err());
        }
    }
}

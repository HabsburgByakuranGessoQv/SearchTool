//! Transport for the exact Host process launched by the desktop.
//! Synchronous transport: run off the UI thread.
use serde_json::{json, Value};
use std::{error::Error, fs::{File, OpenOptions}, io::{self, Read, Write},
    os::windows::{fs::OpenOptionsExt, io::AsRawHandle, process::CommandExt}, path::Path,
    process::{Child, Command, Stdio}, sync::atomic::{AtomicBool, Ordering}, thread, time::{Duration, Instant}};
#[path = "cancellable_pipe.rs"]
pub(crate) mod cancellable_pipe;
#[path = "private_runtime.rs"]
mod private_runtime;
#[path = "mcp_owner.rs"]
mod mcp_owner;
pub(crate) use private_runtime::configure_runtime;

pub(crate) type Result<T> = std::result::Result<T, Box<dyn Error>>;
#[derive(Debug)]
pub(crate) struct AnnotationConflict(String);
impl std::fmt::Display for AnnotationConflict {
    fn fmt(&self, format:&mut std::fmt::Formatter<'_>)->std::fmt::Result { format.write_str(&self.0) }
}
impl Error for AnnotationConflict {}

#[derive(Debug)]
pub(crate) struct RejectedCommand {
    pub code: String,
    pub message: String,
}
impl std::fmt::Display for RejectedCommand {
    fn fmt(&self, format: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        format.write_str(&self.message)
    }
}
impl Error for RejectedCommand {}

fn unconfirmed_read() -> Box<dyn Error> {
    RejectedCommand { code: "ReadCleanupFailed".into(), message: "读取资源状态无法确认，请重新打开。".into() }.into()
}

fn guard_read_reply<T>(result: Result<T>) -> Result<T> {
    match result {
        Err(error) if !error.is::<RejectedCommand>() => Err(unconfirmed_read()),
        other => other,
    }
}

pub(crate) const VERSION: u32 = 153;
const MAX_FRAME: usize = 1024 * 1024;

#[link(name = "kernel32")]
extern "system" {
    fn GetNamedPipeServerProcessId(pipe: *mut std::ffi::c_void, pid: *mut u32) -> i32;
    fn WaitNamedPipeW(name: *const u16, timeout: u32) -> i32;
}

pub(crate) fn require(ok: bool, reason: &str) -> Result<()> {
    if ok { Ok(()) } else { Err(io::Error::new(io::ErrorKind::InvalidData, reason).into()) }
}
pub(crate) fn field<'a>(v: &'a Value, key: &str) -> Result<&'a str> {
    v[key].as_str().ok_or_else(|| format!("Missing string field {key}").into())
}
pub(crate) fn endpoint_absent(pipe:&str)->bool{
    let wide:Vec<u16>=pipe.encode_utf16().chain(Some(0)).collect();
    (unsafe{WaitNamedPipeW(wide.as_ptr(),1)}==0)&&io::Error::last_os_error().raw_os_error()==Some(2)
}
#[derive(Debug, PartialEq, Eq)]
enum ExitState {
    WorkChanged,
    Pending,
    Failed(i64),
    Completed,
}

#[derive(Debug)]
pub(crate) struct ExitCleanupFailed(pub(crate) i64);

impl std::fmt::Display for ExitCleanupFailed {
    fn fmt(&self, format: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        format.write_str("退出未完成，请检查后重试。")
    }
}
impl Error for ExitCleanupFailed {}

#[derive(Debug)]
pub(crate) struct ExitStatusChanged;

impl std::fmt::Display for ExitStatusChanged {
    fn fmt(&self, format: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        format.write_str("退出状态已变化，请重新检查。")
    }
}
impl Error for ExitStatusChanged {}

fn require_retry_attempt(state: ExitState, expected: i64) -> Result<()> {
    if state == ExitState::Failed(expected) { Ok(()) } else { Err(ExitStatusChanged.into()) }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum ExitReturn {
    NotSubmitted,
    WorkChanged,
}

impl ExitReturn {
    pub(crate) fn message(self) -> &'static str {
        match self {
            Self::NotSubmitted => "退出未完成，可以返回软件后重试。",
            Self::WorkChanged => "查找状态已变化，请返回软件后重新退出。",
        }
    }
}

struct PendingExit {
    instance: String,
    attempt: i64,
    return_reason: Option<ExitReturn>,
}

impl PendingExit {
    fn receipt(&mut self, value: &Value, after_continue: bool) -> Result<ExitState> {
        require(
            value.as_object().is_some_and(|fields| fields.len() == 3)
                && value["instanceId"] == self.instance,
            "Exit receipt is not for the original transaction",
        )?;
        let attempt = value["attempt"].as_i64().ok_or("Exit attempt missing")?;
        let state = match value["state"].as_str() {
            Some("WorkChanged") if self.attempt == 0 && attempt == 0 && !after_continue => {
                return Ok(ExitState::WorkChanged);
            }
            Some("CommittedPending") => ExitState::Pending,
            Some("CleanupFailed") => ExitState::Failed(attempt),
            Some("Completed") => ExitState::Completed,
            _ => return Err("Exit receipt state could not be confirmed".into()),
        };
        require(
            attempt > 0 && attempt >= self.attempt && (!after_continue || attempt > self.attempt),
            "Exit receipt attempt could not be confirmed",
        )?;
        self.attempt = attempt;
        Ok(state)
    }

    fn require_return(&self, snapshot: &Value) -> Result<()> {
        require(
            self.return_reason.is_some() && self.attempt == 0 && snapshot["instanceId"] == self.instance,
            "The original Host cannot be confirmed ready to return",
        )
    }
}

fn write_request(pipe: &mut impl Write, bytes: &[u8]) -> Result<()> {
    pipe.write_all(&(bytes.len() as u32).to_le_bytes())?;
    pipe.write_all(bytes)?;
    pipe.flush()?;
    Ok(())
}

pub(crate) struct Peer {
    pub(crate) child: Child,
    pipe: String,
    next: u64,
    requests: u64,
    mcp_owner: Option<mcp_owner::Owner>,
    exit: Option<PendingExit>,
}
impl Peer {
    fn live(&mut self) -> Result<()> {
        require(self.child.try_wait()?.is_none(), "Original Host already exited")
    }
    fn verify_pipe(&mut self, pipe: &File) -> Result<()> {
        let mut pid = 0;
        let status = unsafe { GetNamedPipeServerProcessId(pipe.as_raw_handle(), &mut pid) };
        require(status != 0 && pid == self.child.id(), "Pipe server is not the original owned Host")?;
        self.live()
    }
    fn connect(&mut self,flags:u32) -> Result<File> {
        self.connect_until(flags,Instant::now()+Duration::from_secs(8))
    }
    fn connect_until(&mut self,flags:u32,until:Instant)->Result<File>{
        loop {
            self.live()?;
            // SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION: don't grant an
            // unverified server impersonation during connection setup.
            match OpenOptions::new().read(true).write(true).custom_flags(flags).security_qos_flags(0x0011_0000).open(&self.pipe) {
                Ok(pipe) => {
                    self.verify_pipe(&pipe)?;
                    return Ok(pipe);
                }
                Err(e) if matches!(e.raw_os_error(), Some(2|231)) && Instant::now()<until =>
                    thread::sleep(Duration::from_millis(40)),
                Err(e) => return Err(e.into()),
            }
        }
    }
    fn begin(&mut self, command: &str, payload: Value) -> Result<(File,String)> {
        let mut pipe=self.connect(0)?;
        let (id,bytes)=self.request(command,payload)?;
        write_request(&mut pipe, &bytes)?;
        Ok((pipe,id))
    }
    fn request(&mut self,command:&str,payload:Value)->Result<(String,Vec<u8>)>{
        self.next+=1;self.requests+=1;
        let id=format!("rust-{}-{}", std::process::id(), self.next);
        let bytes=serde_json::to_vec(&json!({"command":command,"requestId":id,"payload":payload,"protocolVersion":VERSION}))?;
        require(!bytes.is_empty() && bytes.len()<=MAX_FRAME,"Request exceeds original frame limit")?;
        Ok((id,bytes))
    }
    pub(crate) fn mcp_admin(&mut self, command: &str, payload: Value) -> Result<Value> {
        require(matches!(command, "mcpDesktopPending" | "mcpDesktopConnections" | "mcpDesktopState" |
            "mcpDesktopSetEnabled" | "mcpDesktopApprove" | "mcpDesktopRetire"), "未知的本机工具管理操作")?;
        require(self.mcp_owner.is_some(), "本机工具管理通道不可用")?;
        let pipe = self.connect(0x4000_0000)?; // FILE_FLAG_OVERLAPPED
        let (id, request) = self.request(command, payload)?;
        let owner = self.mcp_owner.as_ref().ok_or("本机工具管理通道不可用")?;
        let reply = owner.transact(&pipe, &request)?;
        self.verify_pipe(&pipe)?;
        mcp_owner::reply(&reply, &id)
    }
    #[allow(dead_code)]
    pub(crate) fn framed_upload<T>(&mut self,command:&str,payload:Value,run:impl FnOnce(&File,&str,&[u8])->Result<T>)->Result<T>{
        let pipe=self.connect(0x4000_0000)?; // FILE_FLAG_OVERLAPPED
        require(matches!(command,"portableImport"|"bodyIndexSnapshotInspect"|"bodyIndexSnapshotImport"),"Unknown framed upload")?;
        let (id,request)=self.request(command,payload)?;
        run(&pipe,&id,&request)
    }
    // The receiver owns all response frames until the verified receipt.
    // This is a separate read-only route; ordinary call() cannot mistake a
    // provisional data frame for a completed transfer.
    #[allow(dead_code)]
    pub(crate) fn transfer<T>(&mut self,command:&str,payload:Value,receive:impl FnOnce(&mut File,&str)->Result<T>)->Result<T>{
        require(matches!(command,"reportEvidence"|"reportTermEvidence"|"archiveTransfer"|"bodyIndexSnapshotCopy"|"portableCopy"|"portableViewSession"|"portableViewRows"|"portableViewOrderedRows"),"Unknown read-only transfer command")?;
        let (mut pipe,id)=self.begin(command,payload)?;
        receive(&mut pipe,&id)
    }
    pub(crate) fn call(&mut self, command: &str, payload: Value) -> Result<Value> {
        require(command != "commitExit", "Use the tracked exit transaction to commit exit")?;
        let (pipe,id)=self.begin(command,payload)?;
        Self::read_reply(pipe, &id, command)
    }
    pub(crate) fn start_control(&mut self,command:&str,payload:Value,deadline:Instant)->Result<Value>{
        require(matches!(command,"startReceipt"|"cancelStart"|"status"|"stopVerified"),"未知的启动核对操作")?;
        self.timed_control(command,payload,deadline,"扫描准备核对")
    }
    #[allow(dead_code)]
    pub(crate) fn parse_cache_control(&mut self,command:&str,payload:Value,deadline:Instant)->Result<Value>{
        require(matches!(command,"documentParseCacheState"|"documentParseCacheApply"|"documentParseCachePersist"|"documentParseCacheClear"),"未知的文档解析缓存操作")?;
        self.timed_control(command,payload,deadline,"文档解析缓存")
    }
    fn timed_control(&mut self,command:&str,payload:Value,deadline:Instant,label:&'static str)->Result<Value>{
        require(Instant::now()<deadline,"本次核对已超时，请再确认状态。")?;
        let pipe=self.connect_until(0x4000_0000,deadline)?;
        let (id,request)=self.request(command,payload)?;
        let cancel=AtomicBool::new(false);
        let mut channel=cancellable_pipe::Channel::new(&pipe,&cancel,None,label)?.until(deadline);
        write_request(&mut channel,&request)?;
        Self::read_reply(channel,&id,command)
    }
    pub(crate) fn start_cancellable(&mut self, payload:Value, cancel:&AtomicBool)->Result<Value>{
        require(!cancel.load(Ordering::Acquire),"已取消本次准备。")?;
        let pipe=self.connect(0x4000_0000)?;
        let (id,request)=self.request("start",payload)?;
        let mut channel=cancellable_pipe::Channel::new(&pipe,cancel,None,"提交查找")?;
        write_request(&mut channel,&request)?;
        Self::read_reply(channel,&id,"start")
    }
    #[allow(dead_code)]
    pub(crate) fn read_quick_page(&mut self,payload:Value,cancel:&AtomicBool)->Result<Value>{
        require(!cancel.load(Ordering::Acquire),"筛选条件已变化。")?;
        let pipe=self.connect(0x4000_0000)?;
        let (id,request)=self.request("page",payload)?;
        let mut channel=cancellable_pipe::Channel::new(&pipe,cancel,None,"读取筛选结果")?;
        write_request(&mut channel,&request)?;
        Self::read_reply(channel,&id,"page")
    }

    pub(crate) fn call_location(&mut self, command: &str, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        require(Self::reads_locations(command), "未知的位置读取操作")?;
        let pipe = self.connect(0x4000_0000)?; // FILE_FLAG_OVERLAPPED
        let (id, request) = self.request(command, payload)?;
        let mut channel = cancellable_pipe::Channel::new(&pipe, cancel, None, "读取位置清单")?;
        write_request(&mut channel, &request)?;
        Self::read_reply(channel, &id, command)
    }

    #[allow(dead_code)]
    pub(crate) fn call_result_annotation(&mut self, command: &str, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        require(matches!(command,"resultAnnotationsRead"|"resultAnnotationsApply"|"resultAnnotationsUndo"|"confirmResultAnnotation"|"pageAnnotationSources"),
            "未知的结果标记操作")?;
        self.read_with_cleanup(command,payload,cancel,"处理标记与备注")
    }

    pub(crate) fn read_location_with_cleanup(&mut self, command: &str, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        require(matches!(command, "previewDesktopLocationExpression" | "readDesktopConditionSources" | "readDesktopLocationList"), "未知的位置读取操作")?;
        self.read_with_cleanup(command, payload, cancel, "读取位置和范围")
    }

    #[allow(dead_code)]
    pub(crate) fn read_rule_package(&mut self, command: &str, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        require(matches!(command, "rulePackagePreview" | "rulePackageInspect"), "未知的规则包读取操作")?;
        let reply = self.read_with_cleanup(command, payload, cancel, "读取规则备份")?;
        require(!cancel.load(Ordering::Acquire), "已取消读取。")?;
        Ok(reply)
    }

    pub(crate) fn file_list(&mut self, command: &str, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        require(matches!(command, "fileListDiscover" | "fileListPrepare" | "fileListInspect" | "fileListRevise" | "readLegacyWordListSettings"),
            "未知的词表组合操作")?;
        self.read_with_cleanup(command, payload, cancel, "核对词表组合")
    }

    pub(crate) fn read_body_source(&mut self, command: &str, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        require(matches!(command, "wordList" | "fileHash"), "未知的正文来源读取操作")?;
        self.read_with_cleanup(command, payload, cancel, "读取正文来源")
    }

    pub(crate) fn convert_reference(&mut self,name:bool,quotes:bool,payload:Value,cancel:&AtomicBool)->Result<Value>{
        let command=match (name,quotes){
            (false,false)=>"referenceWords",(false,true)=>"referenceWordsSmartQuotes",
            (true,false)=>"referenceNameWords",(true,true)=>"referenceNameSmartQuotes",
        };
        self.read_with_cleanup(command,payload,cancel,"检查旧词表")
    }
    pub(crate) fn preview_text_import(&mut self,merge:bool,payload:Value,cancel:&AtomicBool)->Result<Value>{
        self.read_with_cleanup(if merge{"previewRuleTextMerge"}else{"previewRuleTextImport"},payload,cancel,"检查导入词表")
    }

    pub(crate) fn check_rule_text_edit(&mut self, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        self.read_with_cleanup("previewRuleTextEdit", payload, cancel, "检查词表修改")
    }

    pub(crate) fn preview_rule_text_selection(&mut self, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        self.read_with_cleanup("previewRuleTextSelection", payload, cancel, "检查勾选词表")
    }

    pub(crate) fn trial_rule_text_row(&mut self, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        self.read_with_cleanup("trialRuleTextRow", payload, cancel, "核对词表样例")
    }

    pub(crate) fn preview_rule_text_visual(&mut self, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        self.read_with_cleanup("previewRuleTextVisual", payload, cancel, "可视编辑词表条目")
    }

    pub(crate) fn complete_result(&mut self, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        self.read_with_cleanup("complete-result", payload, cancel, "补全命中次数")
    }

    pub(crate) fn read_selected_hit(&mut self, command: &str, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        require(matches!(command, "preview" | "navigateHits"), "未知的位置读取操作")?;
        self.read_with_cleanup(command, payload, cancel, "读取匹配前后文")
    }

    pub(crate) fn read_result_snippet(&mut self, command: &str, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        require(matches!(command, "preview" | "navigateHits"), "未知的片段读取操作")?;
        self.read_after_upload(command, payload, &[], cancel, "读取匹配前后文", true,
            |channel, id| Self::read_reply(channel, id, command))
    }

    pub(crate) fn read_preview_find(&mut self, command: &str, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        require(matches!(command, "findInFile" | "preview"), "未知的文件查找操作")?;
        self.read_with_cleanup(command, payload, cancel, "在文件内查找")
    }

    pub(crate) fn read_visual_preview(&mut self, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        self.read_with_cleanup("visualPreview", payload, cancel, "读取原文页面")
    }

    pub(crate) fn workspace_read(&mut self,command:&str,payload:Value,cancel:&AtomicBool)->Result<Value>{
        require(matches!(command,"portableViewOpen"|"portableViewSelection"|"portableList"|"portableImportReceipt"),"未知的工作区读取操作")?;
        self.read_with_cleanup(command,payload,cancel,"读取保存包")
    }
    pub(crate) fn workspace_rows<T>(&mut self,command:&str,payload:Value,cancel:&AtomicBool,
        receive:impl FnOnce(cancellable_pipe::Channel<'_>, &str)->Result<T>)->Result<T>{
        require(matches!(command,"portableViewSession"|"portableViewOrderedRows"|"portableCopy"),"未知的工作区分页操作")?;
        self.read_after_upload(command,payload,&[],cancel,"读取保存记录",false,receive)
    }

    pub(crate) fn read_scan_comparison(&mut self, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        self.read_with_cleanup("scanComparison", payload, cancel, "读取扫描记录对照")
    }

    pub(crate) fn query_body_index(&mut self, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        self.read_with_cleanup("bodyIndexQuery", payload, cancel, "输入时预查")
    }

    pub(crate) fn read_index_locations(&mut self, command: &str, payload: Value, cancel: &AtomicBool) -> Result<Value> {
        require(matches!(command, "resolveDesktopConditionLocations" | "previewDesktopLocationExpression" | "preparePublicLocationFilters"),
            "未知的预查范围读取操作")?;
        self.read_with_cleanup(command, payload, cancel, "准备预查范围")
    }

    fn read_with_cleanup(&mut self, command: &str, payload: Value, cancel: &AtomicBool, label: &'static str) -> Result<Value> {
        self.read_after_upload(command, payload, &[], cancel, label, false,
            |channel, id| Self::read_reply(channel, id, command))
    }

    pub(crate) fn wordlist_examples<T>(&mut self, payload: Value, upload: &[u8], cancel: &AtomicBool,
        receive: impl FnOnce(cancellable_pipe::Channel<'_>, &str) -> Result<T>) -> Result<T> {
        self.read_after_upload("wordListExamples", payload, upload, cancel, "处理词表样例集合", false, receive)
    }

    fn read_after_upload<T>(&mut self, command: &str, payload: Value, upload: &[u8], cancel: &AtomicBool,
        label: &'static str, guard_cleanup: bool, receive: impl FnOnce(cancellable_pipe::Channel<'_>, &str) -> Result<T>) -> Result<T> {
        let check_cancel = || {
            if cancel.load(Ordering::Acquire) {
                Err(io::Error::new(io::ErrorKind::Interrupted, "已取消读取。"))
            } else {
                Ok(())
            }
        };
        check_cancel()?;
        let pipe = self.connect(0x4000_0000)?;
        let (id, request) = self.request(command, payload)?;
        check_cancel()?;
        let finished = AtomicBool::new(false);
        let mut channel = cancellable_pipe::Channel::new(&pipe, &finished, None, label)?;
        write_request(&mut channel, &request).map_err(|error| if guard_cleanup { unconfirmed_read() } else { error })?;
        channel.write_all(upload)?;
        thread::scope(|scope| {
            let relay = scope.spawn(|| {
                while !finished.load(Ordering::Acquire) {
                    if cancel.load(Ordering::Acquire) {
                        // The Host's disconnect monitor cancels on this byte. Keep reading until it releases the sources.
                        if let Ok(mut writer) = cancellable_pipe::Channel::new(&pipe, &finished, None, label) {
                            let _ = writer.write_all(&[0]);
                        }
                        break;
                    }
                    thread::park_timeout(Duration::from_millis(25));
                }
            });
            let result = receive(channel, &id);
            let result = if guard_cleanup { guard_read_reply(result) } else { result };
            finished.store(true, Ordering::Release);
            relay.thread().unpark();
            result
        })
    }

    fn reads_locations(command: &str) -> bool {
        matches!(command, "resolveDesktopConditionLocations" | "previewDesktopLocationExpression" | "readDesktopConditionSources" | "readDesktopLocationList" | "preparePublicLocationFilters")
    }

    fn read_reply(mut pipe: impl Read, id: &str, command: &str) -> Result<Value> {
        loop {
            let mut header=[0;4];pipe.read_exact(&mut header)?;
            let size=u32::from_le_bytes(header) as usize;
            require(size>0&&size<=MAX_FRAME,"Invalid reply frame length")?;
            let mut body=vec![0;size];pipe.read_exact(&mut body)?;
            let reply: Value=serde_json::from_slice(&body)?;
            require(reply["requestId"]==id,"Response request ID differs")?;
            if reply["ok"]!=true {
                if matches!(command, "preview" | "navigateHits" | "visualPreview" | "scanComparison") && reply["ok"] == false && reply["payload"] == false
                    && reply["errorCode"] == "ReadCleanupFailed" && reply["error"].is_string()
                    && reply["waitingForReadBudget"] != true && reply["readingProgress"] != true {
                    return Err(RejectedCommand {
                        code: "ReadCleanupFailed".into(),
                        message: format!("Host {command}: {}", reply["error"]),
                    }.into());
                }
                if matches!(command, "preview" | "navigateHits") {
                    require(reply["ok"] == false && reply["payload"] == false && reply["waitingForReadBudget"] != true && reply["readingProgress"] != true,
                        "Invalid read rejection")?;
                    let code = field(&reply, "errorCode")?;
                    let message = field(&reply, "error")?;
                    require(!code.is_empty() && !message.is_empty(), "Invalid read rejection")?;
                    return Err(RejectedCommand { code: code.to_owned(), message: message.to_owned() }.into());
                }
                if matches!(command,"resultAnnotationsApply"|"resultAnnotationsUndo")&&reply["ok"]==false&&reply["payload"]==false&&
                    reply["errorCode"]=="AnnotationConflict"&&reply["error"].is_string()&&
                    reply["waitingForReadBudget"]!=true&&reply["readingProgress"]!=true{
                    return Err(Box::new(AnnotationConflict(format!("Host {command}: {}",reply["error"]))));
                }
                if matches!(command, "start" | "complete-result" | "bodyIndexQuery" | "resolveDesktopConditionLocations"
                    | "previewDesktopLocationExpression" | "preparePublicLocationFilters") && reply["ok"] == false
                    && reply["payload"] == false && reply["waitingForReadBudget"] != true && reply["readingProgress"] != true {
                    let code = field(&reply, "errorCode")?;
                    let message = field(&reply, "error")?;
                    require(!code.is_empty() && !message.is_empty(), "Invalid command rejection")?;
                    return Err(RejectedCommand { code: code.to_owned(), message: message.to_owned() }.into());
                }
                if (Self::reads_locations(command) || matches!(command, "prepareDesktopLocationListSave" | "saveDesktopLocationList"
                    | "referenceWords" | "referenceWordsSmartQuotes" | "referenceNameWords" | "referenceNameSmartQuotes"
                    | "previewRuleTextImport" | "previewRuleTextMerge" | "previewRuleTextEdit" | "previewRuleTextSelection" | "previewRuleTextVisual" | "readLegacyWordListSettings"
                    | "readRuleTextExamplePair" | "encodeRuleTextExamplePair")) && reply["ok"] == false {
                    return Err(field(&reply, "error")?.to_owned().into());
                }
                return Err(format!("Host {command}: {}",reply["error"]).into());
            }
            require(reply["errorCode"].is_null()&&reply["error"].is_null(),"Invalid success envelope")?;
            let wait=reply["waitingForReadBudget"]==true;
            let progress=reply["readingProgress"]==true;
            if wait||progress {
                require((Self::reads_locations(command) || matches!(command,"fileListPrepare"|"start"|"complete-result"|"preview"|"navigateHits"|"findInFile"|"visualPreview"|"scanComparison"|"bodyIndexQuery"|"readLegacyWordListSettings"|"readRuleTextExamplePair"|"referenceWords"|"referenceWordsSmartQuotes"|"referenceNameWords"|"referenceNameSmartQuotes"|"previewRuleTextImport"|"bodyIndexBuildReceipt"|"bodyIndexRenewalReceipt"|"bodyIndexSnapshotImportReceipt"|"bodyIndexDefinition"|"portableCreateAll"|"portableImportReceipt"|"portableList"|"portableViewOpen")) && !(wait&&progress)&&reply["payload"].is_null(),"Unexpected progress frame")?;
                continue;
            }
            require(reply.get("payload").is_some(),"Response payload missing")?;
            return Ok(reply["payload"].clone());
        }
    }
    pub(crate) fn inspect_exit(&mut self) -> Result<Value> {
        let snapshot = self.call("inspectExit", json!({}))?;
        field(&snapshot, "instanceId")?;
        require(
            snapshot.as_object().is_some_and(|fields| fields.len() == 3)
                && snapshot["generation"].as_i64().is_some_and(|generation| generation >= 0)
                && snapshot["hasWork"].is_boolean(),
            "Exit snapshot not confirmed",
        )?;
        Ok(snapshot)
    }

    pub(crate) fn close(&mut self, data: &Path) -> Result<Value> {
        let snapshot = self.inspect_exit()?;
        require(snapshot["hasWork"] == false, "Original Host is not confirmed idle")?;
        match self.commit_exit(data, snapshot, || {})? {
            Some(receipt) => Ok(receipt),
            None => {
                let reason = self.exit_return_reason().ok_or("Exit return reason missing")?;
                self.exit = None;
                Err(reason.message().into())
            }
        }
    }

    pub(crate) fn commit_exit(&mut self, data: &Path, snapshot: Value, submitted: impl FnOnce()) -> Result<Option<Value>> {
        require(self.exit.is_none(), "Original exit is awaiting confirmation")?;
        let instance = field(&snapshot, "instanceId")?.to_owned();
        let mut exit = PendingExit { instance, attempt: 0, return_reason: None };
        let request = self.connect(0).and_then(|pipe| {
            let (id, bytes) = self.request("commitExit", snapshot)?;
            Ok((pipe, id, bytes))
        });
        let (mut pipe, id, bytes) = match request {
            Ok(request) => request,
            Err(error) => {
                eprintln!("Original Host exit could not be submitted: {error}");
                exit.return_reason = Some(ExitReturn::NotSubmitted);
                self.exit = Some(exit);
                return Ok(None);
            }
        };
        // Keep the original identity from the first write onward, even if writing fails.
        self.exit = Some(exit);
        write_request(&mut pipe, &bytes)?;
        submitted();
        let receipt = Self::read_reply(pipe, &id, "commitExit")?;
        let exit = self.exit.as_mut().ok_or("Exit transaction missing")?;
        let state = exit.receipt(&receipt, false)?;
        if state == ExitState::WorkChanged {
            exit.return_reason = Some(ExitReturn::WorkChanged);
            return Ok(None);
        }
        self.wait_exit(data, state).map(Some)
    }

    pub(crate) fn exit_pending(&self) -> bool {
        self.exit.is_some()
    }

    pub(crate) fn exit_return_reason(&self) -> Option<ExitReturn> {
        self.exit.as_ref()?.return_reason
    }

    pub(crate) fn resolve_exit_return(&mut self, data: &Path, return_to_app: bool) -> Result<Option<Value>> {
        if let Some(receipt) = self.exited(data)? {
            return Ok(Some(receipt));
        }
        let snapshot = self.inspect_exit()?;
        // inspect_exit also verifies the pipe belongs to the original live child.
        self.exit.as_ref().ok_or("Exit transaction missing")?.require_return(&snapshot)?;
        if return_to_app {
            self.exit = None;
        }
        Ok(None)
    }

    pub(crate) fn resume_exit(&mut self, data: &Path, retry_attempt: Option<i64>, confirm_retry: impl FnOnce() -> bool) -> Result<Value> {
        if let Some(receipt) = self.exited(data)? {
            return Ok(receipt);
        }
        let state = self.observe_exit();
        if let Some(receipt) = self.exited(data)? {
            return Ok(receipt);
        }
        let state = state?;
        let Some(attempt) = retry_attempt else { return self.wait_exit(data, state); };
        require_retry_attempt(state, attempt)?;
        if !confirm_retry() {
            return Err(ExitCleanupFailed(attempt).into());
        }
        let current = self.observe_exit();
        if let Some(receipt) = self.exited(data)? {
            return Ok(receipt);
        }
        require_retry_attempt(current?, attempt)?;
        let instance = &self.exit.as_ref().ok_or("Exit transaction missing")?.instance;
        let receipt = self.call("continueExit", json!({"instanceId":instance,"expectedAttempt":attempt}));
        if let Some(exited) = self.exited(data)? {
            return Ok(exited);
        }
        let state = self.exit.as_mut().ok_or("Exit transaction missing")?.receipt(&receipt?, true)?;
        self.wait_exit(data, state)
    }

    fn observe_exit(&mut self) -> Result<ExitState> {
        let instance = &self.exit.as_ref().ok_or("Exit transaction missing")?.instance;
        let receipt = self.call("observeExit", json!({"instanceId":instance}))?;
        let state = self.exit.as_mut().ok_or("Exit transaction missing")?.receipt(&receipt, false)?;
        require(state != ExitState::WorkChanged, "Original exit status could not be confirmed")?;
        Ok(state)
    }

    fn wait_exit(&mut self, data: &Path, mut state: ExitState) -> Result<Value> {
        let until = Instant::now() + Duration::from_secs(60);
        loop {
            if let Some(receipt) = self.exited(data)? {
                return Ok(receipt);
            }
            if let ExitState::Failed(attempt) = state {
                return Err(ExitCleanupFailed(attempt).into());
            }
            require(Instant::now() < until, "无法确认原后台已退出")?;
            thread::sleep(Duration::from_millis(if state == ExitState::Pending { 400 } else { 40 }));
            if state == ExitState::Pending {
                let observed = self.observe_exit();
                if let Some(receipt) = self.exited(data)? {
                    return Ok(receipt);
                }
                state = observed?;
            }
        }
    }

    fn exited(&mut self, data: &Path) -> Result<Option<Value>> {
        let Some(status) = self.child.try_wait()? else { return Ok(None); };
        require(status.success(), "Original Host abnormal exit")?;
        let _lock=OpenOptions::new().read(true).write(true).share_mode(0).open(data.join("writer.lock"))?;
        require(endpoint_absent(&self.pipe),"Original endpoint absence not confirmed")?;
        self.exit = None;
        Ok(Some(json!({"pid":self.child.id(),"exitCode":0,"writerLockReleased":true,"endpointAbsent":true,"requests":self.requests})))
    }
}
pub(crate) fn launch(host:&Path,data:&Path,pipe:&str,log:&Path)->Result<Peer>{
    launch_with_runtime(host,data,pipe,log,None)
}
pub(crate) fn launch_with_runtime(host:&Path,data:&Path,pipe:&str,log:&Path,runtime:Option<&Path>)->Result<Peer>{
    launch_with_mode(host,data,pipe,log,runtime,true)
}
pub(crate) fn launch_with_mode(host:&Path,data:&Path,pipe:&str,log:&Path,runtime:Option<&Path>,qa_diagnostics:bool)->Result<Peer>{
    launch_inner(host,data,pipe,log,runtime,qa_diagnostics,None)
}
pub(crate) fn launch_with_mcp(host:&Path,data:&Path,pipe:&str,log:&Path,runtime:Option<&Path>,qa_diagnostics:bool)->Result<Peer>{
    // A random-source failure leaves ordinary search available with no owner authority.
    launch_inner(host,data,pipe,log,runtime,qa_diagnostics,mcp_owner::Seed::generate())
}
fn launch_inner(host:&Path,data:&Path,pipe:&str,log:&Path,runtime:Option<&Path>,qa_diagnostics:bool,seed:Option<mcp_owner::Seed>)->Result<Peer>{
    let mut command=Command::new(host);
    command.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
    if let Some(runtime)=runtime{
        configure_runtime(&mut command,runtime)?;
        if qa_diagnostics{command.env("FILESEARCH_RUST_LITERAL_RECEIPTS","1");}
    }
    command.arg("--data").arg(data)
        .current_dir(host.parent().ok_or("Host parent missing")?);
    if seed.is_some(){
        command.arg("--desktop-seed").stdin(Stdio::piped());
    }else{
        command.stdin(Stdio::null());
    }
    if qa_diagnostics{
        command.env("DOTNET_HOST_TRACE","1").env("DOTNET_HOST_TRACEFILE",log.with_extension("trace"))
            .stdout(File::create(log.with_extension("stdout"))?).stderr(File::create(log.with_extension("stderr"))?);
    }else{
        command.stdout(Stdio::null()).stderr(Stdio::null());
        // Suppress any inherited diagnostic environment even when a caller
        // accidentally omits a private runtime.
        command.env_remove("DOTNET_HOST_TRACE").env_remove("DOTNET_HOST_TRACEFILE")
            .env_remove("FILESEARCH_RUST_LITERAL_RECEIPTS");
    }
    let mut child=command.spawn()?;
    let mcp_owner=seed.and_then(|seed|seed.bind(&mut child));
    Ok(Peer{child,pipe:pipe.to_owned(),next:0,requests:0,mcp_owner,exit:None})
}

#[cfg(test)]
mod exit_tests {
    use super::*;

    #[test]
    fn snippet_reads_preserve_cleanup_failure() {
        let body=serde_json::to_vec(&json!({"requestId":"read-1","ok":false,"payload":false,
            "errorCode":"ReadCleanupFailed","error":"cleanup unconfirmed"})).unwrap();
        let mut frame=(body.len() as u32).to_le_bytes().to_vec();
        frame.extend_from_slice(&body);
        for command in ["preview","navigateHits"] {
            let error=Peer::read_reply(frame.as_slice(),"read-1",command).unwrap_err();
            assert_eq!(error.downcast_ref::<RejectedCommand>().unwrap().code,"ReadCleanupFailed");
        }
    }

    #[test]
    fn snippet_progress_waits_for_the_final_reply() {
        let progress=json!({"requestId":"read-1","ok":true,"payload":null,"readingProgress":true});
        let final_reply=json!({"requestId":"read-1","ok":true,"payload":42});
        let mut frames=Vec::new();
        for value in [progress,final_reply] {
            let body=serde_json::to_vec(&value).unwrap();
            frames.extend_from_slice(&(body.len() as u32).to_le_bytes());
            frames.extend_from_slice(&body);
        }
        for command in ["preview","navigateHits"] {
            assert_eq!(Peer::read_reply(frames.as_slice(),"read-1",command).unwrap(),42);
            let interrupted=Peer::read_reply(&frames[..frames.len()-2],"read-1",command);
            let error=guard_read_reply(interrupted).unwrap_err();
            assert_eq!(error.downcast_ref::<RejectedCommand>().unwrap().code,"ReadCleanupFailed");
        }
    }

    #[test]
    fn snippet_without_final_reply_keeps_cleanup_guard() {
        let interrupted = || Peer::read_reply(&[4, 0][..], "read-1", "preview");
        let error = guard_read_reply(interrupted()).unwrap_err();
        assert_eq!(error.downcast_ref::<RejectedCommand>().unwrap().code, "ReadCleanupFailed");
        assert_eq!(guard_read_reply(interrupted()).unwrap_err().downcast_ref::<RejectedCommand>().unwrap().code, "ReadCleanupFailed");
        let body=serde_json::to_vec(&json!({"requestId":"read-1","ok":true,"payload":42})).unwrap();
        let mut frame=(body.len() as u32).to_le_bytes().to_vec();
        frame.extend_from_slice(&body);
        assert_eq!(guard_read_reply(Peer::read_reply(frame.as_slice(), "read-1", "preview")).unwrap(), 42);
        let body=serde_json::to_vec(&json!({"requestId":"read-1","ok":false,"payload":false,
            "errorCode":"OperationFailed","error":"rejected"})).unwrap();
        let mut frame=(body.len() as u32).to_le_bytes().to_vec();
        frame.extend_from_slice(&body);
        let error=guard_read_reply(Peer::read_reply(frame.as_slice(), "read-1", "preview")).unwrap_err();
        assert_eq!(error.downcast_ref::<RejectedCommand>().unwrap().code, "OperationFailed");
    }

    #[test]
    fn only_original_current_exit_attempt_advances() {
        let mut exit = PendingExit { instance: "original".into(), attempt: 0, return_reason: None };
        let receipt = |instance, state, attempt| json!({"instanceId":instance,"state":state,"attempt":attempt});
        assert!(exit.receipt(&receipt("another", "WorkChanged", 0), false).is_err());
        assert!(exit.receipt(&receipt("original", "WorkChanged", 1), false).is_err());
        assert!(exit.receipt(&receipt("original", "WorkChanged", 0), true).is_err());
        assert_eq!(exit.receipt(&receipt("original", "WorkChanged", 0), false).unwrap(), ExitState::WorkChanged);
        assert!(exit.receipt(&receipt("another", "CleanupFailed", 1), false).is_err());
        assert!(exit.receipt(&receipt("original", "StateUnknown", 0), false).is_err());
        assert_eq!(exit.receipt(&receipt("original", "CleanupFailed", 1), false).unwrap(), ExitState::Failed(1));
        assert!(exit.receipt(&receipt("original", "CleanupFailed", 1), true).is_err());
        assert_eq!(exit.receipt(&receipt("original", "CommittedPending", 2), true).unwrap(), ExitState::Pending);
        assert!(exit.receipt(&receipt("original", "CleanupFailed", 1), false).is_err());
        assert!(exit.receipt(&receipt("original", "WorkChanged", 0), false).is_err());
        assert_eq!(exit.receipt(&receipt("original", "Completed", 2), false).unwrap(), ExitState::Completed);
    }

    #[test]
    fn return_requires_a_definite_uncommitted_exit_and_the_original_host() {
        let mut exit = PendingExit { instance: "original".into(), attempt: 0, return_reason: None };
        let original = json!({"instanceId":"original","generation":4,"hasWork":true});
        let other = json!({"instanceId":"another","generation":4,"hasWork":true});
        assert!(exit.require_return(&original).is_err());
        for reason in [ExitReturn::NotSubmitted, ExitReturn::WorkChanged] {
            exit.return_reason = Some(reason);
            assert!(exit.require_return(&original).is_ok());
            assert!(exit.require_return(&other).is_err());
        }
        exit.attempt = 1;
        assert!(exit.require_return(&original).is_err());
    }

    #[test]
    fn an_exit_retry_requires_the_exact_displayed_failed_attempt() {
        assert!(require_retry_attempt(ExitState::Failed(1), 1).is_ok());
        assert!(require_retry_attempt(ExitState::Failed(2), 2).is_ok());
        for state in [ExitState::Failed(2), ExitState::Pending, ExitState::Completed, ExitState::WorkChanged] {
            assert!(require_retry_attempt(state, 1).unwrap_err().is::<ExitStatusChanged>());
        }
    }
}

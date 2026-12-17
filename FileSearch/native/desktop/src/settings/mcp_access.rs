use super::{field, require, Peer, Result, SearchWindow, SettingsWindow, McpWindow, McpReviewWindow, McpChoice, desktop_shell, history_tasks::History, search_scope::Policy};
use serde_json::{json, Value};
use slint::{ComponentHandle, Model, ModelRc, VecModel};
use std::{collections::BTreeMap, path::{Path, PathBuf}};

pub(super) enum Action {
    Open, Refresh, Enable, BeginDisable, Connection(String), Job(String, bool, bool), AllJobs, Page(i32),
    BeginApproval(String), BeginRetirement, Confirm, Cancel,
}

#[derive(Clone)]
struct Connection { id: String, label: String, state: String }

fn refresh_choices(current: ModelRc<McpChoice>, rows: Vec<McpChoice>) -> Option<ModelRc<McpChoice>> {
    // Preserve the repeated controls, and their accessibility identities,
    // when a connection, selection, or label changes without reordering rows.
    if let Some(model) = current.as_any().downcast_ref::<VecModel<McpChoice>>() {
        if model.row_count() == rows.len() && rows.iter().enumerate().all(|(index, row)| {
            model.row_data(index).is_some_and(|old| old.key == row.key)
        }) {
            for (index, row) in rows.into_iter().enumerate() {
                if model.row_data(index).is_some_and(|old| old.checked != row.checked || old.label != row.label) {
                    model.set_row_data(index, row);
                }
            }
            return None;
        }
    }
    Some(ModelRc::new(VecModel::from(rows)))
}

enum Review {
    Approve { connection: Connection, roots: Vec<PathBuf>, jobs: BTreeMap<String, String> },
    Retire(Connection),
}

#[derive(Default)]
pub(super) struct Workspace {
    enabled: Option<bool>,
    connections: Vec<Connection>,
    connection: Option<String>,
    history: History,
    revision: String,
    visible: Vec<(String, String)>,
    selected: BTreeMap<String, String>,
    anchor: Option<String>,
    previous: bool,
    more: bool,
    review: Option<Review>,
}

fn label_valid(value: &str) -> bool {
    !value.trim().is_empty() && value.encode_utf16().count() <= 128 && !value.chars().any(char::is_control)
}

fn history_choice(job: &Value) -> Result<(String, String)> {
    let id = field(job, "id")?;
    let started = chrono::DateTime::parse_from_rfc3339(field(job, "started")?)?.with_timezone(&chrono::Local);
    let state = match field(job, "status")? {
        "Queued" => "等待中", "Running" => "扫描中", "Pausing" => "正在暂停", "Paused" => "已暂停",
        "Stopping" => "正在停止", "Stopped" => "已停止", "Completed" => "已完成",
        "CompletedWithIssues" => "已完成，有待处理项", "RecoveryNeeded" => "等待恢复", _ => "未完成",
    };
    Ok((id.to_owned(), format!("{}  {}  {}  [{}]", started.format("%Y-%m-%d %H:%M"), state, field(job, "location")?, id)))
}

fn append_root_paths(existing: &str, additions: &[PathBuf]) -> String {
    let mut paths = existing.lines().filter(|line| !line.trim().is_empty()).map(str::to_owned).collect::<Vec<_>>();
    for path in additions {
        let value = path.to_string_lossy().into_owned();
        if paths.len() < 32 && !paths.iter().any(|old| old.to_lowercase() == value.to_lowercase()) {
            paths.push(value);
        }
    }
    paths.join("\n")
}

fn select_history_row(visible: &[(String, String)], selected: &mut BTreeMap<String, String>, anchor: &mut Option<String>, id: &str, control: bool, shift: bool) -> Result<()> {
    let index = visible.iter().position(|(key, _)| key == id).ok_or("任务不在当前页")?;
    if shift {
        let start = anchor.as_ref().and_then(|key| visible.iter().position(|(id, _)| id == key)).unwrap_or(index);
        if !control { selected.clear(); }
        for (key, label) in &visible[start.min(index)..=start.max(index)] { selected.insert(key.clone(), label.clone()); }
    } else {
        *anchor = Some(id.to_owned());
        if !control { selected.clear(); }
        if !control || selected.remove(id).is_none() { selected.insert(id.to_owned(), visible[index].1.clone()); }
    }
    Ok(())
}

fn session_valid(id: &str) -> bool {
    id.len() == 36 && id.bytes().enumerate().all(|(i, byte)| {
        if matches!(i, 8 | 13 | 18 | 23) { byte == b'-' } else { byte.is_ascii_hexdigit() }
    }) && id.bytes().any(|byte| byte != b'-' && byte != b'0')
}

fn admitted_roots(text: &str, policy: &Policy) -> Result<Vec<PathBuf>> {
    require(text.encode_utf16().count() <= 120_000, "允许目录文字过长")?;
    let mut paths: Vec<PathBuf> = Vec::new();
    for line in text.lines().filter(|line| !line.trim().is_empty()) {
        let path = policy.check_local(Path::new(line.trim()))?;
        require(path.to_string_lossy().encode_utf16().count() <= 32760, "允许目录路径过长")?;
        if !paths.iter().any(|old| old.to_string_lossy().to_lowercase() == path.to_string_lossy().to_lowercase()) {
            require(paths.len() < 32, "最多可以授权 32 个目录")?;
            paths.push(path);
        }
    }
    require(!paths.is_empty(), "请填写或选择至少一个允许目录")?;
    Ok(paths)
}

fn submit_selection(ui: &SearchWindow, tx: &std::sync::mpsc::SyncSender<super::Command>, action: Action) {
    if !ui.get_mcp_active() || !ui.get_ready() || ui.get_busy() { return; }
    if tx.try_send(super::Command::Mcp(action)).is_err() {
        ui.set_mcp_status("后台正忙，请重试选择。".into());
        ui.invoke_mcp_sync();
    }
}

pub(super) fn wire(ui: &SearchWindow, settings: &SettingsWindow, dialog: &McpWindow, review: &McpReviewWindow, tx: &std::sync::mpsc::SyncSender<super::Command>, bridge: PathBuf, data: PathBuf, picker_start: PathBuf) {
    use super::{Command, submit};
    ui.set_mcp_label(super::new_guid().map(|id| format!("client-{}", &id[..8])).unwrap_or_default().into());
    desktop_shell::track_window_icons(dialog.window());
    desktop_shell::track_window_icons(review.window());
    let pending = std::rc::Rc::new(std::cell::Cell::new(false));
    let main = ui.as_weak(); let view = dialog.as_weak(); let review_view = review.as_weak();
    ui.on_mcp_sync(move || {
        let (Some(ui), Some(dialog), Some(review)) = (main.upgrade(), view.upgrade(), review_view.upgrade()) else { return };
        if !ui.get_mcp_active() { return; }
        dialog.set_busy(ui.get_busy());
        dialog.set_known(ui.get_mcp_known());
        dialog.set_enabled_access(ui.get_mcp_enabled());
        dialog.set_status(ui.get_mcp_status());
        dialog.set_connections(ui.get_mcp_connections());
        dialog.set_jobs(ui.get_mcp_jobs());
        dialog.set_history_previous(ui.get_mcp_history_previous());
        dialog.set_history_more(ui.get_mcp_history_more());
        dialog.set_review_title(ui.get_mcp_review_title());
        dialog.set_review_details(ui.get_mcp_review_details());
        dialog.set_review_kind(ui.get_mcp_review_kind());
        dialog.set_can_approve(ui.get_mcp_can_approve());
        dialog.set_can_revoke(ui.get_mcp_can_revoke());
        let roots = ui.get_mcp_roots();
        let paths = roots.lines().filter(|line| !line.trim().is_empty()).map(slint::SharedString::from).collect::<Vec<_>>();
        let current = dialog.get_root_paths();
        if current.row_count() != paths.len() || paths.iter().enumerate().any(|(i, path)| current.row_data(i).as_ref() != Some(path)) {
            dialog.set_root_paths(ModelRc::new(VecModel::from(paths)));
        }
        dialog.set_roots(roots);
        dialog.set_connection_label(ui.get_mcp_label());
        review.set_busy(ui.get_busy());
        review.set_details(ui.get_mcp_review_details());
        let kind = ui.get_mcp_review_kind();
        if !ui.get_busy() && kind != 0 && !review.window().is_visible() && !pending.replace(true) {
            let main = ui.as_weak(); let view = dialog.as_weak(); let review_view = review.as_weak(); let pending = pending.clone();
            slint::Timer::single_shot(std::time::Duration::ZERO, move || {
                let (Some(ui), Some(dialog), Some(review)) = (main.upgrade(), view.upgrade(), review_view.upgrade()) else { pending.set(false); return };
                if !ui.get_mcp_active() || ui.get_busy() || ui.get_mcp_review_kind() != kind || !dialog.window().is_visible() { pending.set(false); return; }
                if kind == 1 {
                    review.set_ui_font(ui.get_ui_font()); review.set_dark(ui.get_dark());
                    review.window().set_size(slint::LogicalSize::new(664.0, 521.0));
                    match desktop_shell::show_window_owned_by(dialog.window(), dialog.window(), review.window()) {
                        Ok(()) => review.invoke_focus_cancel(),
                        Err(error) => { ui.set_mcp_status(format!("无法打开授权确认：{error}").into()); ui.invoke_mcp_action(6); }
                    }
                } else if kind == 2 {
                    let accepted = desktop_shell::confirm_owned(dialog.window(), "本机工具接入", ui.get_mcp_review_details().as_str(), false);
                    ui.invoke_mcp_action(if matches!(accepted, Ok(true)) { 5 } else { 6 });
                }
                pending.set(false);
            });
        }
    });
    let main = ui.as_weak(); let view = dialog.as_weak(); let review_view = review.as_weak();
    let review_close = move |accept: bool| {
        let (Some(ui), Some(dialog), Some(review)) = (main.upgrade(), view.upgrade(), review_view.upgrade()) else { return };
        if ui.get_busy() || !review.window().is_visible() { return; }
        desktop_shell::hide_child_window(dialog.window(), review.window());
        ui.invoke_mcp_action(if accept { 5 } else { 6 });
    };
    let confirm = review_close.clone();
    review.on_confirm(move || confirm(true));
    let cancel = review_close.clone();
    review.on_cancel(move || cancel(false));
    review.window().on_close_requested(move || { review_close(false); slint::CloseRequestResponse::KeepWindowShown });
    let main = ui.as_weak();
    dialog.on_roots_edited(move |value| if let Some(ui) = main.upgrade() { ui.set_mcp_roots(value); });
    let main = ui.as_weak();
    dialog.on_label_edited(move |value| if let Some(ui) = main.upgrade() { ui.set_mcp_label(value); });
    let main = ui.as_weak();
    dialog.on_refresh(move || if let Some(ui) = main.upgrade() { ui.invoke_mcp_action(0); });
    let main = ui.as_weak(); let view = dialog.as_weak();
    dialog.on_enable_access(move || {
        let (Some(ui), Some(dialog)) = (main.upgrade(), view.upgrade()) else { return };
        if ui.get_busy() { return; }
        match desktop_shell::confirm_owned(dialog.window(), "本机工具接入", "启用后，本机客户端可发起连接请求。每个连接仍需在此窗口单独批准。是否启用？", false) {
            Ok(true) => ui.invoke_mcp_action(1),
            Ok(false) => {},
            Err(error) => { ui.set_mcp_status(format!("无法打开确认提示：{error}").into()); ui.invoke_mcp_sync(); }
        }
    });
    let main = ui.as_weak(); let view = dialog.as_weak();
    dialog.on_begin_disable(move || {
        let (Some(ui), Some(dialog)) = (main.upgrade(), view.upgrade()) else { return };
        if ui.get_busy() { return; }
        match desktop_shell::confirm_owned(dialog.window(), "本机工具接入", "关闭后将撤销所有 AI 连接，并等待已经开始的输出结束。是否关闭？", false) {
            Ok(true) => ui.invoke_mcp_action(2),
            Ok(false) => {},
            Err(error) => { ui.set_mcp_status(format!("无法打开确认提示：{error}").into()); ui.invoke_mcp_sync(); }
        }
    });
    let main = ui.as_weak();
    dialog.on_pick_root(move || if let Some(ui) = main.upgrade() { ui.invoke_mcp_pick_root(); });
    let main = ui.as_weak(); let view = dialog.as_weak();
    dialog.on_remove_root(move |index| {
        let (Some(ui), Some(dialog)) = (main.upgrade(), view.upgrade()) else { return };
        if !ui.get_mcp_active() || ui.get_busy() || index < 0 { return; }
        let roots = ui.get_mcp_roots();
        let mut paths = roots.lines().filter(|line| !line.trim().is_empty()).collect::<Vec<_>>();
        let index = index as usize;
        if index >= paths.len() { return; }
        paths.remove(index);
        dialog.set_selected_root(if paths.is_empty() { -1 } else { index.min(paths.len() - 1) as i32 });
        ui.set_mcp_roots(paths.join("\n").into());
        ui.invoke_mcp_sync();
    });
    let main = ui.as_weak();
    dialog.on_select_connection(move |id| if let Some(ui) = main.upgrade() { ui.invoke_mcp_connection(id); });
    let main = ui.as_weak();
    dialog.on_select_job(move |id, control, shift| if let Some(ui) = main.upgrade() { ui.invoke_mcp_job(id, control, shift); });
    let main = ui.as_weak();
    dialog.on_select_all_jobs(move || if let Some(ui) = main.upgrade() { ui.invoke_mcp_job_all(); });
    let main = ui.as_weak();
    dialog.on_history_page(move |direction| if let Some(ui) = main.upgrade() { ui.invoke_mcp_page(direction); });
    let main = ui.as_weak();
    dialog.on_review_approval(move || if let Some(ui) = main.upgrade() { ui.invoke_mcp_action(3); });
    let main = ui.as_weak();
    dialog.on_review_revoke(move || if let Some(ui) = main.upgrade() { ui.invoke_mcp_action(4); });
    let main = ui.as_weak();
    dialog.on_confirm(move || if let Some(ui) = main.upgrade() { ui.invoke_mcp_action(5); });
    let main = ui.as_weak();
    dialog.on_cancel_review(move || if let Some(ui) = main.upgrade() { ui.invoke_mcp_action(6); });
    let main = ui.as_weak();
    dialog.on_copy_config(move || if let Some(ui) = main.upgrade() { ui.invoke_mcp_copy_config(); });
    let main = ui.as_weak(); let owner = settings.as_weak(); let view = dialog.as_weak();
    let close = move || {
        let (Some(ui), Some(settings), Some(dialog)) = (main.upgrade(), owner.upgrade(), view.upgrade()) else { return };
        if !ui.get_mcp_active() || ui.get_busy() { return; }
        if ui.get_mcp_review_kind() != 0 { ui.invoke_mcp_action(6); return; }
        desktop_shell::hide_child_window(settings.window(), dialog.window());
        ui.set_mcp_active(false);
        settings.invoke_focus_mcp();
    };
    dialog.on_back(close.clone());
    dialog.window().on_close_requested(move || { close(); slint::CloseRequestResponse::KeepWindowShown });
    let w = ui.as_weak(); let owner = settings.as_weak(); let view = dialog.as_weak(); let t = tx.clone();
    ui.on_mcp_open(move || {
        let (Some(u), Some(settings), Some(dialog)) = (w.upgrade(), owner.upgrade(), view.upgrade()) else { return };
        if !u.get_ready() || u.get_busy() || !settings.window().is_visible() || dialog.window().is_visible() { return; }
        u.set_mcp_roots("".into());
        dialog.set_selected_root(-1);
        u.set_mcp_status("".into());
        u.set_mcp_known(false);
        dialog.set_ui_font(u.get_ui_font()); dialog.set_dark(u.get_dark());
        dialog.window().set_size(slint::LogicalSize::new(964.0, 681.0));
        u.set_mcp_active(true);
        u.invoke_mcp_sync();
        if let Err(error) = desktop_shell::show_window_owned_by(settings.window(), settings.window(), dialog.window()) {
            u.set_mcp_active(false); settings.set_appearance_status(format!("无法打开本机工具接入：{error}").into()); return;
        }
        submit(&u, &t, Command::Mcp(Action::Open));
    });
    let w = ui.as_weak(); let t = tx.clone();
    ui.on_mcp_action(move |code| if let Some(u) = w.upgrade().filter(|u| u.get_mcp_active()) {
        let action = match code {
            0 => Action::Refresh,
            1 => Action::Enable,
            2 => Action::BeginDisable,
            3 => Action::BeginApproval(u.get_mcp_roots().to_string()),
            4 => Action::BeginRetirement,
            5 => Action::Confirm,
            6 => Action::Cancel,
            _ => return,
        };
        submit(&u, &t, Command::Mcp(action));
    });
    let w = ui.as_weak(); let t = tx.clone();
    ui.on_mcp_connection(move |id| if let Some(u) = w.upgrade().filter(|u| u.get_mcp_active()) {
        submit_selection(&u, &t, Action::Connection(id.to_string()));
    });
    let w = ui.as_weak(); let t = tx.clone();
    ui.on_mcp_job(move |id, control, shift| if let Some(u) = w.upgrade().filter(|u| u.get_mcp_active()) {
        submit_selection(&u, &t, Action::Job(id.to_string(), control, shift));
    });
    let w = ui.as_weak(); let t = tx.clone();
    ui.on_mcp_job_all(move || if let Some(u) = w.upgrade().filter(|u| u.get_mcp_active()) {
        submit_selection(&u, &t, Action::AllJobs);
    });
    let w = ui.as_weak(); let t = tx.clone();
    ui.on_mcp_page(move |direction| if let Some(u) = w.upgrade().filter(|u| u.get_mcp_active()) {
        submit(&u, &t, Command::Mcp(Action::Page(direction)));
    });
    let view = dialog.as_weak();
    let w = ui.as_weak();
    ui.on_mcp_pick_root(move || if let Some(u) = w.upgrade().filter(|u| u.get_mcp_active() && !u.get_busy()) {
        let Some(dialog) = view.upgrade() else { return };
        match super::folder_picker::pick_named_folders(dialog.window(), &picker_start, "选择允许访问的目录", "选择文件夹") {
            Ok(Some(roots)) => {
                let paths = append_root_paths(u.get_mcp_roots().as_str(), &roots);
                u.set_mcp_roots(paths.into());
                u.invoke_mcp_sync();
            }
            Ok(None) => {}
            Err(error) => { u.set_mcp_status(format!("无法打开目录选择器：{error}").into()); u.invoke_mcp_sync(); },
        }
    });
    let w = ui.as_weak();
    ui.on_mcp_copy_config(move || if let Some(u) = w.upgrade().filter(|u| u.get_mcp_active() && !u.get_busy()) {
        let status = match copy_config(&u, &bridge, &data, u.get_mcp_label().as_str()) {
            Ok(()) => "连接配置已复制。启用后在客户端使用，并回来批准连接请求。".into(),
            Err(error) => format!("无法复制连接配置：{error}").into(),
        };
        u.set_mcp_status(status);
        u.invoke_mcp_sync();
    });
}

impl Workspace {
    fn refresh(&mut self, peer: &mut Peer) -> Result<()> {
        self.enabled = None;
        let reply = peer.mcp_admin("mcpDesktopState", json!({}))?;
        let enabled = reply["enabled"].as_bool().ok_or("接入状态回执无效")?;
        let reply = peer.mcp_admin("mcpDesktopConnections", json!({}))?;
        let rows = reply.as_array().ok_or("连接列表回执无效")?;
        require(rows.len() <= 32, "连接数超过协议上限")?;
        let mut connections: Vec<Connection> = Vec::new();
        for row in rows {
            let id = field(row, "sessionId")?;
            let label = field(row, "label")?;
            let state = field(row, "state")?;
            require(session_valid(id) && label_valid(label) && matches!(state, "pending" | "active" | "ending") &&
                !connections.iter().any(|other| other.id.eq_ignore_ascii_case(id)), "连接回执身份无效")?;
            connections.push(Connection { id: id.into(), label: label.into(), state: state.into() });
        }
        self.connections = connections;
        if self.current().is_none() { self.connection = None; }
        self.enabled = Some(enabled);
        Ok(())
    }

    fn page(&mut self, peer: &mut Peer, direction: i32) -> Result<()> {
        let direction = match direction { -1 => 2, 0 | 1 => direction, _ => return Err("历史翻页操作无效".into()) };
        let view = self.history.read(direction, &self.revision, |request| peer.call("history", request))?;
        self.revision = view.revision;
        self.selected.clear();
        self.anchor = None;
        self.previous = view.previous;
        self.more = view.more;
        self.visible = view.proof.as_array().ok_or("历史记录无效")?.iter().map(history_choice).collect::<Result<Vec<_>>>()?;
        Ok(())
    }

    fn current(&self) -> Option<&Connection> {
        let id = self.connection.as_deref()?;
        self.connections.iter().find(|connection| connection.id == id)
    }

    pub(super) fn perform(&mut self, peer: &mut Peer, action: Action, policy: &Policy) -> Result<&'static str> {
        require(self.review.is_none() || matches!(action, Action::Confirm | Action::Cancel | Action::Open),
            "请先确认或取消当前操作")?;
        let note = match action {
            Action::Open => {
                *self = Self::default();
                self.refresh(peer)?;
                self.page(peer, 0)?;
                ""
            }
            Action::Refresh => { self.refresh(peer)?; "" }
            Action::Enable => {
                require(self.enabled == Some(false), "请先刷新接入状态")?;
                self.update(peer, "mcpDesktopSetEnabled", json!({"enabled": true}))?;
                ""
            }
            Action::BeginDisable => {
                require(self.enabled == Some(true), "请先刷新接入状态")?;
                self.update(peer, "mcpDesktopSetEnabled", json!({"enabled": false}))?;
                ""
            }
            Action::Connection(id) => {
                require(self.enabled == Some(true) && self.connections.iter().any(|item| item.id == id), "连接已变化，请刷新列表")?;
                self.connection = Some(id);
                ""
            }
            Action::Job(id, control, shift) => {
                self.history.accepts(&id, &self.revision)?;
                select_history_row(&self.visible, &mut self.selected, &mut self.anchor, &id, control, shift)?;
                ""
            }
            Action::AllJobs => {
                self.selected = self.visible.iter().cloned().collect();
                self.anchor = self.visible.first().map(|row| row.0.clone());
                ""
            }
            Action::Page(direction) => { self.page(peer, direction)?; "" }
            Action::BeginApproval(roots) => {
                let connection = self.current().filter(|item| self.enabled == Some(true) && item.state == "pending")
                    .ok_or("请先选择待批准的连接。")?.clone();
                require(!self.selected.is_empty() && !roots.trim().is_empty(), "请至少选择一个历史任务和一个允许目录。")?;
                self.review = Some(Review::Approve { connection, roots: admitted_roots(&roots, policy)?, jobs: self.selected.clone() });
                ""
            }
            Action::BeginRetirement => {
                let connection = self.current().filter(|item| self.enabled == Some(true) && item.state != "ending")
                    .ok_or("请先选择可拒绝或撤销的连接。")?.clone();
                self.review = Some(Review::Retire(connection));
                ""
            }
            Action::Confirm => match self.review.take().ok_or("没有待确认的操作")? {
                Review::Approve { connection, roots, jobs } => {
                    let jobs = jobs.keys().collect::<Vec<_>>();
                    self.update(peer, "mcpDesktopApprove", json!({"sessionId": connection.id, "jobs": jobs, "roots": roots, "allowContent": false}))?;
                    self.selected.clear();
                    "连接已批准。支持列表变更通知的客户端可自动刷新；如未显示，请在客户端刷新工具列表。不要重启连接，否则需要重新批准。"
                }
                Review::Retire(connection) => {
                    self.update(peer, "mcpDesktopRetire", json!({"sessionId": connection.id}))?;
                    ""
                }
            },
            Action::Cancel => { self.review = None; "" }
        };
        Ok(note)
    }

    fn update(&mut self, peer: &mut Peer, command: &str, payload: Value) -> Result<()> {
        // A missing acknowledgement can mean the operation committed. Only a
        // deliberate refresh can make another mutating control available.
        self.enabled = None;
        require(peer.mcp_admin(command, payload)? == true, "后台未确认接入操作")?;
        self.refresh(peer)
    }

    pub(super) fn render(&self, weak: &slint::Weak<SearchWindow>, outcome: Result<&str>) {
        let known = self.enabled.is_some();
        let enabled = self.enabled == Some(true);
        let previous = self.previous;
        let more = self.more;
        let selected = self.current().filter(|_| enabled);
        let approve = selected.is_some_and(|item| item.state == "pending") && !self.selected.is_empty();
        let revoke = selected.is_some_and(|item| item.state != "ending");
        let connections = self.connections.iter().map(|item| McpChoice {
            key: item.id.clone().into(), checked: self.connection.as_deref() == Some(&item.id),
            label: format!("{} · {}", item.label, match item.state.as_str() { "pending" => "待批准", "active" => "已授权", _ => "正在结束" }).into(),
        }).collect::<Vec<_>>();
        let jobs = self.visible.iter().map(|(id, label)| McpChoice {
            key: id.clone().into(), label: label.clone().into(), checked: self.selected.contains_key(id),
        }).collect::<Vec<_>>();
        let (review, title, detail) = match &self.review {
            Some(Review::Approve { connection, roots, jobs }) => {
                let paths = roots.iter().map(|path| path.display().to_string()).collect::<Vec<_>>().join("\n");
                let tasks = jobs.values().cloned().collect::<Vec<_>>().join("\n");
                (1, "确认共享范围", format!("连接名称（由客户端提供）：{}\n\n允许目录：\n{paths}\n\n共享任务：\n{tasks}\n\n获准内容的后续使用由客户端决定。确认只授权上面列出的范围吗？", connection.label))
            }
            Some(Review::Retire(connection)) => (2, "确认拒绝或撤销", format!("拒绝或撤销连接“{}”？已开始的输出需要结束后才能确认。", connection.label)),
            None => (0, "", String::new()),
        };
        let note = match outcome { Ok(message) => message.to_owned(), Err(error) => format!("接入操作未完成：{error}") };
        super::post(weak, move |ui| {
            ui.set_mcp_known(known);
            ui.set_mcp_enabled(enabled);
            ui.set_mcp_can_approve(approve);
            ui.set_mcp_can_revoke(revoke);
            ui.set_mcp_history_previous(previous);
            ui.set_mcp_history_more(more);
            if let Some(model) = refresh_choices(ui.get_mcp_connections(), connections) {
                ui.set_mcp_connections(model);
            }
            if let Some(model) = refresh_choices(ui.get_mcp_jobs(), jobs) {
                ui.set_mcp_jobs(model);
            }
            ui.set_mcp_review_kind(review);
            ui.set_mcp_review_title(title.into());
            ui.set_mcp_review_details(detail.into());
            ui.set_mcp_status(note.into());
            ui.invoke_mcp_sync();
        });
    }
}

pub(super) fn bridge_path(path: &Path) -> Result<PathBuf> {
    require(path.is_absolute() && path.file_name().is_some_and(|value| value == "Search.Mcp.exe") &&
        path.parent().and_then(Path::file_name).is_some_and(|value| value == "mcp"), "连接程序位置无效")?;
    require(super::package_entry::plain(path)?.is_file(), "连接程序不可用")?;
    Ok(path.to_owned())
}

pub(super) fn copy_config(ui: &SearchWindow, bridge: &Path, data: &Path, label: &str) -> Result<()> {
    let label = label.trim();
    require(label_valid(label), "请输入有效的连接名称")?;
    let bridge = bridge_path(bridge)?;
    let data = data.to_str().ok_or("数据路径编码无效")?;
    let config = serde_json::to_string_pretty(&json!({"mcpServers": {"FileSearch": {
        "command": bridge, "args": ["--data", data, "--connection", label]
    }}}))?;
    super::desktop_shell::copy_text(ui.window(), &config)
}

#[cfg(test)]
#[test]
fn history_selection_supports_single_toggle_range_and_rejects_stale_rows() {
    let rows = [("a", "A"), ("b", "B"), ("c", "C"), ("d", "D")].into_iter().map(|(id, label)| (id.to_owned(), label.to_owned())).collect::<Vec<_>>();
    let mut selected = BTreeMap::new();
    let mut anchor = None;
    select_history_row(&rows, &mut selected, &mut anchor, "b", false, false).unwrap();
    select_history_row(&rows, &mut selected, &mut anchor, "d", true, false).unwrap();
    assert_eq!(selected.keys().map(String::as_str).collect::<Vec<_>>(), ["b", "d"]);
    select_history_row(&rows, &mut selected, &mut anchor, "b", false, true).unwrap();
    assert_eq!(selected.keys().map(String::as_str).collect::<Vec<_>>(), ["b", "c", "d"]);
    select_history_row(&rows, &mut selected, &mut anchor, "c", true, false).unwrap();
    assert_eq!(selected.keys().map(String::as_str).collect::<Vec<_>>(), ["b", "d"]);
    assert!(select_history_row(&rows, &mut selected, &mut anchor, "stale", false, false).is_err());
    assert_eq!(selected.keys().map(String::as_str).collect::<Vec<_>>(), ["b", "d"]);
}

#[test]
fn history_selection_accepts_unfinished_tasks_on_current_page() {
    let mut history = History::default();
    let items = ["Running", "Stopped", "Completed"].iter().enumerate().map(|(i, status)| json!({
            "id":format!("job-{i}"), "started":"2026-11-27T00:00:00Z", "status":status,
            "location":"fixture", "processed":1, "matches":1, "issues":0
        })).collect::<Vec<_>>();
    let view = history.read(0, "", |_| Ok(json!({"cursor":"first","nextCursor":null,"items":items}))).unwrap();
    let visible = view.proof.as_array().unwrap().iter().map(history_choice).collect::<Result<Vec<_>>>().unwrap();
    let mut selected = BTreeMap::new();
    let mut anchor = None;
    for (id, _) in &visible {
        history.accepts(id, &view.revision).unwrap();
        select_history_row(&visible, &mut selected, &mut anchor, id, true, false).unwrap();
    }
    assert_eq!(selected.len(), 3);
    assert!(visible[0].1.contains("  扫描中  fixture  [job-0]"));
    assert!(visible[1].1.contains("  已停止  fixture  [job-1]"));
    assert!(history.accepts("job-0", "0").is_err());
}

#[cfg(test)]
#[test]
fn allowed_roots_preserve_order_deduplicate_and_limit() {
    let more = (0..35).map(|i| PathBuf::from(format!(r"C:\qa\{i}"))).collect::<Vec<_>>();
    let paths = append_root_paths(r"C:\QA\0", &more);
    let values = paths.lines().collect::<Vec<_>>();
    assert_eq!(values.len(), 32);
    assert_eq!(values[0], r"C:\QA\0");
    assert_eq!(values[1], r"C:\qa\1");
    assert_eq!(values[31], r"C:\qa\31");
}

#[cfg(test)]
#[test]
fn client_labels_and_session_ids_respect_the_managed_wire_contract() {
    assert!(label_valid("本机客户端"));
    assert!(!label_valid("client\nnext"));
    assert!(!label_valid(&"🔗".repeat(65)));
    assert!(session_valid("116de0c3-d9d4-4114-a252-10cefb9e706a"));
    assert!(!session_valid("00000000-0000-0000-0000-000000000000"));
    assert!(!session_valid("116de0c3-d9d4-4114-a252-10cefb9e706x"));
}

#[cfg(test)]
#[test]
fn selection_updates_the_original_rows_and_changes_of_order_replace_them() {
    let choice = |key: &str, checked| McpChoice { key: key.into(), label: key.into(), checked };
    let model = refresh_choices(ModelRc::default(), vec![choice("new", false), choice("old", false)]).unwrap();
    assert!(refresh_choices(model.clone(), vec![choice("new", true), choice("old", false)]).is_none());
    assert!(model.row_data(0).unwrap().checked);
    assert!(!model.row_data(1).unwrap().checked);
    let reordered = refresh_choices(model.clone(), vec![choice("old", true), choice("new", false)]).unwrap();
    assert_eq!(reordered.row_data(0).unwrap().key, "old");
    assert_eq!(model.row_data(0).unwrap().key, "new");
}


#[cfg(test)]
#[test]
#[ignore = "requires the dedicated interactive Windows QA guest"]
fn qa_owned_window_and_enable_confirmation() {
    use std::{sync::mpsc, thread, time::Duration};
    use windows::{core::w, Win32::{Foundation::{LPARAM, WPARAM}, UI::WindowsAndMessaging::{
        FindWindowW, GetWindow, PostMessageW, GW_OWNER, IDCANCEL, IDOK, WM_COMMAND,
    }}};
    assert_eq!(std::env::var("USERNAME").as_deref(), Ok("FileSearchQA"));
    desktop_shell::install_window_icons().unwrap();
    let ui = SearchWindow::new().unwrap();
    let settings = SettingsWindow::new().unwrap();
    let dialog = McpWindow::new().unwrap();
    let review = McpReviewWindow::new().unwrap();
    let (tx, rx) = mpsc::sync_channel(8);
    wire(&ui, &settings, &dialog, &review, &tx, PathBuf::new(), PathBuf::new(), PathBuf::new());
    ui.set_ready(true);
    ui.set_busy(false);
    ui.show().unwrap();
    let completed = std::rc::Rc::new(std::cell::Cell::new(false));
    let result = completed.clone();
    slint::Timer::single_shot(Duration::from_millis(150), move || {
    ui.set_owned_dialog_open(true);
    desktop_shell::show_window_owned_by(ui.window(), ui.window(), settings.window()).unwrap();
    ui.invoke_mcp_open();
    assert!(matches!(rx.try_recv(), Ok(super::Command::Mcp(Action::Open))));
    let parent = desktop_shell::window_hwnd(settings.window()).unwrap();
    let child = desktop_shell::window_hwnd(dialog.window()).unwrap();
    assert_eq!(unsafe { GetWindow(child, GW_OWNER) }.unwrap(), parent);
    assert!(!desktop_shell::accepts_input(settings.window()));
    ui.set_busy(false);
    ui.set_mcp_known(true);
    ui.set_mcp_enabled(false);
    ui.set_mcp_roots("C:\\QA\\one\nC:\\QA\\two".into());
    ui.invoke_mcp_sync();
    assert_eq!(dialog.get_root_paths().row_count(), 2);
    dialog.set_selected_root(0);
    dialog.invoke_remove_root(0);
    assert_eq!(ui.get_mcp_roots().as_str(), r"C:\QA\two");
    assert_eq!(dialog.get_root_paths().row_count(), 1);
    assert_eq!(dialog.get_selected_root(), 0);
    let answer = |button: i32| {
        let owner = child.0 as isize;
        thread::spawn(move || {
            for _ in 0..100 {
                if let Ok(window) = unsafe { FindWindowW(w!("#32770"), w!("本机工具接入")) } {
                    if unsafe { GetWindow(window, GW_OWNER) }.ok().is_some_and(|h| h.0 as isize == owner) {
                        unsafe { PostMessageW(Some(window), WM_COMMAND, WPARAM(button as usize), LPARAM(0)) }.unwrap();
                        return;
                    }
                }
                thread::sleep(Duration::from_millis(100));
            }
            panic!("owned confirmation did not appear");
        })
    };
    let cancelled = answer(IDCANCEL.0);
    dialog.invoke_enable_access();
    cancelled.join().unwrap();
    assert!(rx.try_recv().is_err(), "cancel must not submit enable");
    let confirmed = answer(IDOK.0);
    dialog.invoke_enable_access();
    confirmed.join().unwrap();
    assert!(matches!(rx.try_recv(), Ok(super::Command::Mcp(Action::Enable))));
    ui.set_busy(false);
    ui.set_mcp_enabled(true);
    ui.invoke_mcp_sync();
    let cancelled = answer(IDCANCEL.0);
    dialog.invoke_begin_disable();
    cancelled.join().unwrap();
    assert!(rx.try_recv().is_err(), "cancel must not submit disable");
    let confirmed = answer(IDOK.0);
    dialog.invoke_begin_disable();
    confirmed.join().unwrap();
    assert!(matches!(rx.try_recv(), Ok(super::Command::Mcp(Action::BeginDisable))));
    ui.set_busy(false);
    dialog.invoke_back();
    assert!(!dialog.window().is_visible());
    assert!(desktop_shell::accepts_input(settings.window()));
    assert!(!ui.get_mcp_active());
    desktop_shell::hide_child_window(ui.window(), settings.window());
    ui.hide().unwrap();
    result.set(true);
    slint::quit_event_loop().unwrap();
    });
    slint::run_event_loop().unwrap();
    assert!(completed.get(), "QA event loop exited before the checks");
}

#[cfg(test)]
#[test]
#[ignore = "requires the dedicated interactive Windows QA guest"]
fn qa_approval_review_is_owned_and_requires_confirmation() {
    use std::{sync::mpsc, time::Duration};
    use windows::Win32::UI::WindowsAndMessaging::{GetWindow, GW_OWNER};
    assert_eq!(std::env::var("USERNAME").as_deref(), Ok("FileSearchQA"));
    desktop_shell::install_window_icons().unwrap();
    let ui = SearchWindow::new().unwrap();
    let settings = SettingsWindow::new().unwrap();
    let dialog = McpWindow::new().unwrap();
    let review = McpReviewWindow::new().unwrap();
    let (tx, rx) = mpsc::sync_channel(8);
    wire(&ui, &settings, &dialog, &review, &tx, PathBuf::new(), PathBuf::new(), PathBuf::new());
    ui.set_ready(true);
    ui.set_busy(false);
    ui.show().unwrap();
    let completed = std::rc::Rc::new(std::cell::Cell::new(false));
    let result = completed.clone();
    slint::Timer::single_shot(Duration::from_millis(150), move || {
        ui.set_owned_dialog_open(true);
        desktop_shell::show_window_owned_by(ui.window(), ui.window(), settings.window()).unwrap();
        ui.invoke_mcp_open();
        assert!(matches!(rx.try_recv(), Ok(super::Command::Mcp(Action::Open))));
        ui.set_busy(false);
        ui.set_mcp_roots(r"C:\QA\one".into());
        ui.set_mcp_review_details("QA scope".into());
        ui.set_mcp_review_kind(1);
        ui.invoke_mcp_sync();
        slint::Timer::single_shot(Duration::from_millis(250), move || {
            let child = desktop_shell::window_hwnd(dialog.window()).unwrap();
            let review_handle = desktop_shell::window_hwnd(review.window()).unwrap();
            assert!(review.window().is_visible());
            assert_eq!(unsafe { GetWindow(review_handle, GW_OWNER) }.unwrap(), child);
            assert!(!desktop_shell::accepts_input(dialog.window()));
            review.invoke_cancel();
            assert!(matches!(rx.try_recv(), Ok(super::Command::Mcp(Action::Cancel))));
            assert!(desktop_shell::accepts_input(dialog.window()));
            assert_eq!(ui.get_mcp_roots().as_str(), r"C:\QA\one");
            ui.set_mcp_review_kind(0);
            ui.set_busy(false);
            ui.set_mcp_review_kind(1);
            ui.invoke_mcp_sync();
            slint::Timer::single_shot(Duration::from_millis(250), move || {
                assert!(review.window().is_visible());
                review.invoke_confirm();
                assert!(matches!(rx.try_recv(), Ok(super::Command::Mcp(Action::Confirm))));
                ui.set_mcp_review_kind(0);
                ui.set_busy(false);
                dialog.invoke_back();
                assert!(!dialog.window().is_visible());
                assert!(desktop_shell::accepts_input(settings.window()));
                desktop_shell::hide_child_window(ui.window(), settings.window());
                ui.hide().unwrap();
                result.set(true);
                slint::quit_event_loop().unwrap();
            });
        });
    });
    slint::run_event_loop().unwrap();
    assert!(completed.get(), "QA event loop exited before the checks");
}


#[cfg(test)]
#[test]
#[ignore = "requires the dedicated interactive Windows QA guest"]
fn qa_history_selection_preserves_input_and_command_order() {
    use std::{sync::mpsc, time::Duration};
    assert_eq!(std::env::var("USERNAME").as_deref(), Ok("FileSearchQA"));
    desktop_shell::install_window_icons().unwrap();
    let ui = SearchWindow::new().unwrap();
    let settings = SettingsWindow::new().unwrap();
    let dialog = McpWindow::new().unwrap();
    let review = McpReviewWindow::new().unwrap();
    let (tx, rx) = mpsc::sync_channel(8);
    wire(&ui, &settings, &dialog, &review, &tx, PathBuf::new(), PathBuf::new(), PathBuf::new());
    ui.set_ready(true);
    ui.set_busy(false);
    ui.show().unwrap();
    let completed = std::rc::Rc::new(std::cell::Cell::new(false));
    let result = completed.clone();
    slint::Timer::single_shot(Duration::from_millis(150), move || {
        ui.set_owned_dialog_open(true);
        desktop_shell::show_window_owned_by(ui.window(), ui.window(), settings.window()).unwrap();
        ui.invoke_mcp_open();
        assert!(matches!(rx.try_recv(), Ok(super::Command::Mcp(Action::Open))));
        ui.set_busy(false);
        ui.invoke_mcp_job("qa-job".into(), false, false);
        assert!(!ui.get_busy(), "selection must not disable the list");
        ui.invoke_mcp_action(3);
        assert!(ui.get_busy());
        assert!(matches!(rx.try_recv(), Ok(super::Command::Mcp(Action::Job(id, false, false))) if id == "qa-job"));
        assert!(matches!(rx.try_recv(), Ok(super::Command::Mcp(Action::BeginApproval(_)))));
        ui.set_busy(false);
        dialog.invoke_back();
        desktop_shell::hide_child_window(ui.window(), settings.window());
        ui.hide().unwrap();
        result.set(true);
        slint::quit_event_loop().unwrap();
    });
    slint::run_event_loop().unwrap();
    assert!(completed.get(), "QA event loop exited before the checks");
}

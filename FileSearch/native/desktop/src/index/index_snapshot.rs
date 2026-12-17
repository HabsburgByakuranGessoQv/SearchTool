
use super::{identifier, new_id, Operation, Pending, Workspace};
use crate::{count, desktop_shell, field, folder_picker, package_entry::{hex, safe_relative},
    post, profile_copy::DirectoryBinding, report_transfer, require, result_export, submit, workspace_upload,
    Command, IndexManagerWindow, Peer, Policy, Result, SearchWindow};
use serde_json::{json, Value};
use slint::{ComponentHandle, Model, ModelRc, SharedString, VecModel};
use std::{fs::OpenOptions, os::windows::fs::{MetadataExt, OpenOptionsExt}, path::{Path, PathBuf},
    sync::{atomic::AtomicBool, mpsc::SyncSender}, time::Instant};

const LIMIT: u64 = 64 * 1024 * 1024 + 44;
pub(crate) enum Action {
    Inspect(PathBuf), Export(PathBuf, String, String), Verify, End, Import(String, Vec<String>),
}

#[derive(Default)]
pub(super) struct Files {
    inspected: Option<(PathBuf, Value)>,
    pending: Option<(PathBuf, Value, Value)>,
}

fn copy_name(name: &str) -> String {
    let mut copy = String::new();
    let mut units = 0;
    for ch in name.chars() {
        units += ch.len_utf16();
        if units > 122 { break; }
        copy.push(ch);
    }
    if !copy.is_empty() { copy.push_str("（副本）"); }
    copy
}

pub(crate) fn wire(ui: &SearchWindow, dialog: &IndexManagerWindow, tx: &SyncSender<Command>, initial: PathBuf) {
    let (main, window, tx) = (ui.as_weak(), dialog.as_weak(), tx.clone());
    dialog.on_snapshot(move |kind| {
        let (Some(ui), Some(dialog)) = (main.upgrade(), window.upgrade()) else { return; };
        if !dialog.get_can_observe() || (!dialog.get_available() && !matches!(kind, 2 | 3)) { return; }
        let owner = dialog.window();
        let chosen = (|| -> Result<Option<Action>> {
            Ok(match kind {
                0 => folder_picker::pick_index_snapshot(owner, &initial)?.map(Action::Inspect),
                1 if dialog.get_pending_export().is_empty() => {
                    let key = dialog.get_selected_id().to_string();
                    let generation = dialog.get_generation().to_string();
                    if !identifier(&key) || !identifier(&generation) { return Ok(None); }
                    if !desktop_shell::confirm_owned_yes_no(owner, "另存索引快照",
                        "快照包含来源路径和派生词项，可能透露文件内容；虽然不保存原始正文，仍需妥善保管。\n快照文件不加密，不会覆盖已有文件。是否继续选择新的保存位置？")? { return Ok(None); }
                    folder_picker::save_file(owner, &initial, "索引快照另存新文件（不覆盖）", "保存",
                        &format!("索引快照-{}.flidx", &key[..8]), "flidx", "SearchTool 索引快照")?
                        .map(|path| Action::Export(path, key, generation))
                }
                2 => Some(Action::Verify),
                3 if desktop_shell::confirm_owned_yes_no(owner, "结束另存核对",
                    &format!("结束核对不会删除、重写或取消可能已保存的文件。重复另存可能留下另一份副本。\n上次位置：{}\n是否结束这次核对？", dialog.get_pending_export()))? => Some(Action::End),
                4 => Some(Action::Import(dialog.get_snapshot_name().into(),
                    dialog.get_snapshot_targets().iter().map(String::from).collect())),
                _ => None,
            })
        })();
        match chosen {
            Ok(Some(action)) => submit(&ui, &tx, Command::Snapshot(action, dialog.as_weak())),
            Ok(None) => (),
            Err(error) => dialog.set_status(format!("快照操作未开始：{error}").into()),
        }
    });
}

fn validate_summary(value: &Value) -> Result<Vec<String>> {
    let roots: Vec<String> = serde_json::from_value(value["roots"].clone())?;
    let total = count(value,"sources")?;
    require((1..=256).contains(&roots.len()) && roots.iter().all(|s| !s.is_empty())
        && identifier(field(value,"sourceIndexId")?) && identifier(field(value,"sourceGenerationId")?)
        && (45..=LIMIT).contains(&count(value,"bytes")?) && hex(field(value,"sha256")?)
        && !field(value,"name")?.trim().is_empty() && chrono::DateTime::parse_from_rfc3339(field(value,"createdUtc")?).is_ok()
        && total <= 100000 && count(value,"completeBodies")?.checked_add(count(value,"nameOnly")?)
            .and_then(|n| n.checked_add(value["uncovered"].as_u64()?)) == Some(total), "索引快照摘要或覆盖计数无效。")?;
    Ok(roots)
}

fn upload(peer: &mut Peer, root: &Path, policy: &Policy, path: &Path, operation: &str,
    import: &Value, submitted: &mut Option<String>) -> Result<Value> {
    let name = path.file_name().and_then(|s|s.to_str()).ok_or("索引快照文件名无效。")?;
    require(safe_relative(name) && name.to_ascii_lowercase().ends_with(".flidx"), "请选择 .flidx 索引快照。")?;
    let parent = DirectoryBinding::open(path.parent().ok_or("索引快照目录无效。")?)?;
    if policy.preview() { policy.check_local(&parent.path)?; }
    else { require(parent.path == root.join("exports") || parent.path == root.join("imports"), "开发版仅允许专用导入或导出目录。")?; }
    require(parent.path.join(name) == path && path.canonicalize()?.to_str().and_then(|s|s.strip_prefix(r"\\?\"))
        .is_some_and(|p|Path::new(p) == path), "快照路径身份已变化。")?;
    let mut input = OpenOptions::new().read(true).share_mode(1).custom_flags(0x0020_0000).open(path)?;
    let metadata = input.metadata()?;
    require(metadata.is_file() && metadata.file_attributes() & (0x400|0x1000|0x00400000) == 0
        && (45..=LIMIT).contains(&metadata.len()), "快照不是可用的本机文件或大小超出限制。")?;
    let reply = workspace_upload::send_file(peer, operation, &mut input, metadata.len(), &AtomicBool::new(false), submitted, Some(import))?;
    validate_summary(&reply["summary"])?;
    Ok(reply)
}

fn check_export(summary: &Value, selection: &Value, receipt: &Value) -> Result<()> {
    require(summary["sourceIndexId"] == selection["indexId"] && summary["sourceGenerationId"] == selection["generationId"]
        && summary["bytes"] == receipt["length"] && summary["sha256"] == receipt["sha256"],
        "快照来源、代次、长度或摘要不一致，原文件已保留。")
}

impl Workspace {
    pub(crate) fn snapshot(&mut self, action: Action, dialog: slint::Weak<IndexManagerWindow>,
        peer: &mut Peer, root: &Path, policy: &Policy, weak: &slint::Weak<SearchWindow>) {
        if self.running() || (self.needs_reconcile() && !matches!(action, Action::Verify | Action::End)) { return; }
        let inspecting = matches!(action, Action::Inspect(_));
        let result = self.run_snapshot(action, peer, root, policy, weak);
        let pending = self.files.pending.as_ref().map(|(path, _, _)| path.display().to_string()).unwrap_or_default();
        let inspected = if inspecting { self.files.inspected.clone() } else { None };
        let status = match result {
            Ok(message) => message,
            Err(error) => format!("快照操作未完成：{error}"),
        };
        post(weak, move |ui| {
            if !status.is_empty() { ui.set_index_status(status.into()); }
            let Some(dialog) = dialog.upgrade() else { return; };
            dialog.set_pending_export(pending.into());
            if inspecting {
                let mut roots = Vec::<SharedString>::new();
                let mut name = String::new();
                let mut details = String::new();
                if let Some((path, summary)) = inspected {
                    roots = summary["roots"].as_array().unwrap().iter().map(|s|s.as_str().unwrap().into()).collect();
                    name = copy_name(summary["name"].as_str().unwrap());
                    let created = chrono::DateTime::parse_from_rfc3339(summary["createdUtc"].as_str().unwrap()).unwrap().with_timezone(&chrono::Local);
                    details = format!("已检查：{}\n记录时间 {}，历史来源 {}，当时完整正文 {}。这些是旧快照信息，不代表当前本机来源。\n导入会另建索引，保留原数据且默认不启用；需要明确更新才能用于正文排除。",
                        path.display(), created.format("%Y-%m-%d %H:%M"), super::grouped(summary["sources"].as_u64().unwrap()),
                        super::grouped(summary["completeBodies"].as_u64().unwrap()));
                }
                dialog.set_snapshot_name(name.into());
                dialog.set_snapshot_details(details.into());
                dialog.set_snapshot_targets(ModelRc::new(VecModel::from(vec![SharedString::default();roots.len()])));
                dialog.set_snapshot_roots(ModelRc::new(VecModel::from(roots)));
            }
        });
    }

    fn run_snapshot(&mut self, action: Action, peer: &mut Peer, root: &Path, policy: &Policy,
        weak: &slint::Weak<SearchWindow>) -> Result<String> {
        match action {
            Action::Inspect(path) => {
                self.files.inspected = None;
                let reply = upload(peer,root,policy,&path,&new_id()?,&Value::Null,&mut None)?;
                self.files.inspected = Some((path, reply["summary"].clone()));
                Ok("索引快照已检查，尚未导入。".into())
            }
            Action::Export(path, key, generation) => {
                require(self.files.pending.is_none(), "请先核对上次另存。")?;
                self.refresh_input_state(peer,root)?;
                require(self.catalog.as_ref().is_some_and(|c|c.idle() && c.contains_generation(&key,&generation)),
                    "所选索引代次已变化，请重新核对目录。")?;
                let folder = path.parent().and_then(|s|s.to_str()).ok_or("快照目录无效。")?;
                let name = path.file_name().and_then(|s|s.to_str()).ok_or("快照文件名无效。")?;
                let target = result_export::destination(root,policy,folder,name,result_export::Format::IndexSnapshot)?;
                let selection = json!({"indexId":key,"generationId":generation});
                let stop = AtomicBool::new(false);
                result_export::publish(target, &stop, |file, _| {
                    let receipt = peer.transfer("bodyIndexSnapshotCopy", selection.clone(), |pipe,id|
                        report_transfer::receive(pipe,id,&mut &*file,LIMIT,&stop))?;
                    require(count(&receipt,"length")? >= 45, "索引快照过短。")?;
                    self.files.pending = Some((path.clone(), selection, receipt.clone()));
                    Ok(json!({"bytes":receipt["length"],"sha256":receipt["sha256"]}))
                })?;
                self.files.pending = None;
                Ok(format!("索引快照已另存：{}", path.display()))
            }
            Action::Verify => {
                let (path,selection,receipt) = self.files.pending.as_ref().ok_or("没有需要核对的另存操作。")?;
                let reply = upload(peer,root,policy,path,&new_id()?,&Value::Null,&mut None)?;
                check_export(&reply["summary"],selection,receipt)?;
                let message = format!("上次另存文件已完整核对，未再次写入：{}",path.display());
                self.files.pending = None;
                Ok(message)
            }
            Action::End => {
                let (path,_,_) = self.files.pending.take().ok_or("没有需要结束的核对。")?;
                Ok(format!("已结束另存核对，原文件仍保留；上次所选位置：{}",path.display()))
            }
            Action::Import(name, targets) => {
                let (path, summary) = self.files.inspected.as_ref().ok_or("请先检查索引快照。")?;
                let roots = validate_summary(summary)?;
                require(!name.trim().is_empty() && name.encode_utf16().count() <= 128 && !name.chars().any(char::is_control), "请填写有效的独立索引名称。")?;
                require(targets.len() == roots.len() && targets.iter().all(|p| !p.trim().is_empty()), "请明确映射每个本机位置。")?;
                let paths = roots.into_iter().zip(targets).map(|(source,target)|json!({"sourceRoot":source,"targetRoot":target})).collect::<Vec<_>>();
                let command = new_id()?;
                let key = new_id()?;
                let import = json!({"commandId":command,"indexId":key,"name":name,"snapshotSha256":summary["sha256"],"paths":paths});
                let mut submitted = None;
                let response = upload(peer,root,policy,path,&command,&import,&mut submitted)
                    .and_then(|reply| Operation::parse(&reply["operation"]));
                if submitted.is_none() || response.as_ref().is_err_and(|e|e.is::<workspace_upload::Rejected>()) {
                    response?;
                    return Err("快照导入未完成交接。".into());
                }
                self.receipt = Some(("bodyIndexSnapshotImportReceipt",import));
                self.pending = Some(Pending { command, index: Some(key), kind: "ImportSnapshot".into(), due: Instant::now(),
                    cancel_sent:false, choose_until:None, selection:Vec::new(), select_on_create:false });
                self.render(weak);
                self.settle(response?,peer,root,weak)?;
                Ok(String::new())
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn snapshot_copy_name_preserves_surrogate_pairs() {
        let prefix = "中".repeat(121);
        assert_eq!(copy_name(&format!("{prefix}😀abc")), format!("{prefix}（副本）"));
    }

    #[test]
    fn inspected_coverage_must_account_for_every_source() {
        let mut summary = json!({"sourceIndexId":"a".repeat(32),"sourceGenerationId":"b".repeat(32),
            "name":"中文索引", "createdUtc":"2026-12-13T05:00:00Z","roots":[r"C:\中文"],"bytes":45,
            "sha256":"C".repeat(64),"sources":3,"completeBodies":1,"nameOnly":1,"uncovered":1});
        assert_eq!(validate_summary(&summary).unwrap(), vec![r"C:\中文"]);
        for (key, value) in [("uncovered",json!(0)), ("bytes",json!(LIMIT+1)), ("roots",json!([])),
            ("sha256",json!("not-a-hash")), ("sourceGenerationId",json!("0".repeat(32)))] {
            let old = std::mem::replace(&mut summary[key],value);
            assert!(validate_summary(&summary).is_err());
            summary[key] = old;
        }
    }

    #[test]
    fn verification_requires_generation_and_byte_identity() {
        let selected = json!({"indexId":"a","generationId":"b"});
        let receipt = json!({"length":90,"sha256":"abc"});
        let summary = json!({"sourceIndexId":"a","sourceGenerationId":"b","bytes":90,"sha256":"abc"});
        check_export(&summary,&selected,&receipt).unwrap();
        for key in ["sourceIndexId","sourceGenerationId","bytes","sha256"] {
            let mut bad = summary.clone();
            bad[key] = Value::Null;
            assert!(check_export(&bad,&selected,&receipt).is_err());
        }
    }
}
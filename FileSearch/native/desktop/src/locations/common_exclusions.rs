use super::{condition_settings::read_bounded, desktop_shell, history_tasks, package_entry::plain,
    post, profile_copy::DirectoryBinding, report_transfer, require, result_export, submit, Command,
    Peer, Policy, Result, SearchWindow, SettingsWindow};
use serde_json::{json, Value};
use slint::{ComponentHandle, Weak};
use std::{collections::HashSet, path::Path, sync::mpsc::SyncSender};

const FILE: &str = "common-exclusions.json";
const LIMIT: u64 = 256 * 1024;
const MAX_PATHS: usize = 256;
const READ_ERROR: &str = "公共不查位置无法读取，请在设置中检查并保存后再开始扫描。";

pub(super) type Stored = std::result::Result<Vec<String>, String>;

pub(super) enum Operation {
    Add(Vec<String>),
    Save,
}

pub(super) struct Action {
    operation: Operation,
    text: String,
    literals: String,
}

fn concrete(path: &str) -> Result<String> {
    let spelling = path.replace('/', "\\");
    let raw = spelling.as_bytes();
    require(raw.len() >= 3 && raw[0].is_ascii_alphabetic() && raw[1..3] == *b":\\"
        && spelling.encode_utf16().count() <= 32_767 && !spelling.chars().any(char::is_control)
        && !spelling[2..].contains([':', '"', '*', '?']), "请填写本机的完整位置，每行一个。")?;
    let full = std::path::absolute(Path::new(&spelling))?;
    let full = full.to_str().ok_or("位置包含无法识别的文字。")?;
    Ok(if full.len() > 3 { full.trim_end_matches('\\') } else { full }.to_owned())
}

fn normalize(paths: impl IntoIterator<Item = String>) -> Result<Vec<String>> {
    let mut seen = HashSet::new();
    let mut values = Vec::new();
    for (index, path) in paths.into_iter().enumerate() {
        require(index < MAX_PATHS, "公共不查位置最多256项。")?;
        let path = concrete(&path)?;
        if seen.insert(path.clone()) { values.push(path); }
    }
    Ok(values)
}

fn load_file(data: &Path) -> Result<Vec<String>> {
    let _binding = DirectoryBinding::open(data)?;
    let Some(bytes) = read_bounded(&data.join(FILE), LIMIT)? else { return Ok(Vec::new()); };
    let mut value = report_transfer::parse(&bytes)?;
    require(report_transfer::exact(&value, &["paths"]), READ_ERROR)?;
    normalize(serde_json::from_value::<Vec<String>>(value["paths"].take())?)
}

pub(super) fn load(data: &Path) -> Stored {
    load_file(data).map_err(|_| READ_ERROR.to_owned())
}

fn write(data: &Path, paths: &[String]) -> Result<()> {
    let _binding = DirectoryBinding::open(data)?;
    let target = data.join(FILE);
    let original = read_bounded(&target, LIMIT)?;
    let bytes = serde_json::to_vec(&json!({"paths": paths}))?;
    require(bytes.len() as u64 <= LIMIT, "公共不查位置内容过长，请减少部分位置。")?;
    let staging = data.join(format!("{FILE}.{}.tmp", super::new_guid()?));
    result_export::write_setting(&target, staging, &bytes, original.is_some(), || {
        require(read_bounded(&target, LIMIT)? == original, "公共不查位置已被其他程序更新。")
    })?;
    require(plain(&target)?.is_file() && read_bounded(&target, LIMIT)?.as_deref() == Some(&bytes),
        "公共不查位置写入后无法确认。")
}

fn resolve(peer: &mut Peer, root: &Path, policy: &Policy, text: &str, literals: &str) -> Result<Vec<String>> {
    require(text.encode_utf16().count() as u64 <= LIMIT, "公共不查位置内容过长，请减少部分位置。")?;
    let literals: HashSet<_> = literals.lines().collect();
    let mut lines = Vec::new();
    let mut literal_lines = Vec::new();
    for (line, raw) in text.lines().enumerate() {
        let raw = raw.trim();
        if raw.is_empty() { continue; }
        if lines.len() == MAX_PATHS { return Err(format!("第{}行：公共不查位置最多256项。", line + 1).into()); }
        if literals.contains(raw) {
            literal_lines.push(raw);
        } else if !raw.starts_with(['$', '%', '"']) {
            concrete(raw).map_err(|error| format!("第{}行：{error}", line + 1))?;
        } else if raw.starts_with('"') && raw.ends_with('"') {
            let inner = raw.trim_matches('"');
            if !inner.starts_with(['$', '%']) {
                concrete(inner).map_err(|error| format!("第{}行：{error}", line + 1))?;
            }
        }
        lines.push(raw);
    }
    if lines.is_empty() { return Ok(Vec::new()); }
    let mut payload = history_tasks::location_authority(root, policy)?;
    payload["location"] = json!({"rootsText":"","excludedText":lines.join("\n"),
        "literalRoots":[],"literalExcluded":literal_lines});
    let mut resolved = peer.call("previewDesktopLocationExpression", payload)?;
    normalize(serde_json::from_value::<Vec<String>>(resolved["excluded"].take())?)
}

pub(super) fn apply(saved: &Stored, mut request: Value) -> Result<Value> {
    let paths = saved.as_ref().map_err(|error| error.as_str())?;
    if paths.is_empty() { return Ok(request); }
    let old = request["excludedRoots"].as_array_mut().ok_or("不查位置列表无效。")?;
    let mut seen = old.iter().filter_map(Value::as_str).map(str::to_lowercase).collect::<HashSet<_>>();
    for path in paths {
        if seen.insert(path.to_lowercase()) { old.push(json!(path)); }
    }
    require(old.len() <= MAX_PATHS, "本次和公共不查位置合计最多256项，请先减少部分位置。")?;
    Ok(request)
}

fn display(ui: &SettingsWindow, paths: &[String], saved: bool) {
    let draft = paths.join("\n");
    ui.set_common_exclusion_draft(draft.clone().into());
    ui.set_common_exclusion_literals(draft.clone().into());
    if saved {
        ui.set_common_exclusion_saved(draft.into());
        ui.set_common_exclusion_load_error("".into());
    }
}

pub(super) fn notice(saved: &Stored) -> String {
    match saved {
        Ok(paths) if paths.is_empty() => String::new(),
        Ok(paths) => format!("新扫描另有{}项公共不查位置", paths.len()),
        Err(_) => "公共不查位置需检查".to_owned(),
    }
}

pub(super) fn execute(action: Action, stored: &mut Stored, peer: &mut Peer, data: &Path, root: &Path, policy: &Policy,
    main: &Weak<SearchWindow>, dialog: Weak<SettingsWindow>) {
    let save = matches!(&action.operation, Operation::Save);
    let result = resolve(peer, root, policy, &action.text, &action.literals).and_then(|paths| match action.operation {
        Operation::Add(additions) => normalize(paths.into_iter().chain(additions)),
        Operation::Save => {
            write(data, &paths).map_err(|error| format!("公共不查位置未能保存，已保留编辑和原设置。{error}"))?;
            *stored = Ok(paths.clone());
            Ok(paths)
        }
    }).map_err(|error| error.to_string());
    let notice = notice(stored);
    post(main, move |ui| {
        if save && result.is_ok() {
            ui.set_common_exclusion_notice(notice.into());
            ui.invoke_refresh_input_index();
        }
        if let Some(dialog) = dialog.upgrade() {
            match result {
                Ok(paths) => {
                    display(&dialog, &paths, save);
                    dialog.set_common_exclusion_error("".into());
                }
                Err(error) => {
                    dialog.set_common_exclusion_error(error.clone().into());
                    dialog.set_appearance_status(error.into());
                }
            }
            dialog.set_common_exclusion_pending(false);
        }
    });
}

pub(super) fn wire(main: &SearchWindow, dialog: &SettingsWindow, data: &Path, sender: &SyncSender<Command>) {
    let current = load(data);
    match &current {
        Ok(paths) => display(dialog, paths, true),
        Err(error) => dialog.set_common_exclusion_load_error(error.as_str().into()),
    }
    main.set_common_exclusion_notice(notice(&current).into());
    let main = main.as_weak();
    let settings = dialog.as_weak();
    let sender = sender.clone();
    let send = move |operation| {
        let (Some(main), Some(dialog)) = (main.upgrade(), settings.upgrade()) else { return; };
        if main.get_exit_pending() || main.get_exit_preparing() || !main.get_ready() || main.get_busy()
            || main.get_index_running() || dialog.get_common_exclusion_pending()
            || !desktop_shell::accepts_input(dialog.window()) { return; }
        let action = Action { operation, text: dialog.get_common_exclusion_draft().into(),
            literals: dialog.get_common_exclusion_literals().into() };
        dialog.set_common_exclusion_saving(matches!(&action.operation, Operation::Save));
        dialog.set_common_exclusion_pending(true);
        dialog.set_appearance_status("".into());
        submit(&main, &sender, Command::CommonExclusions(action, dialog.as_weak()));
        if !main.get_ready() { dialog.set_common_exclusion_pending(false); }
    };
    let save = send.clone();
    dialog.on_save_common_exclusions(move || save(Operation::Save));
    dialog.on_stage_common_exclusions(move |paths| {
        use slint::Model;
        send(Operation::Add(paths.iter().map(|text| text.to_string()).collect()));
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn exclusion_snapshot_merges_without_rewriting_the_original_request() -> Result<()> {
        let previous = json!({"excludedRoots":[r"C:\Test\Old",r"C:\Test\Same"],"roots":[r"C:\Test"]});
        let saved = Ok(vec![r"c:\test\same".to_owned(), r"C:\Test\New%Folder".to_owned()]);
        let result = apply(&saved, previous.clone())?;
        assert_eq!(result["excludedRoots"], json!([r"C:\Test\Old",r"C:\Test\Same",r"C:\Test\New%Folder"]));
        assert_eq!(previous["excludedRoots"].as_array().unwrap().len(), 2);
        assert_eq!(result["roots"], previous["roots"]);
        let full = json!({"excludedRoots":(0..MAX_PATHS).map(|index| format!(r"C:\Test\{index}")).collect::<Vec<_>>()});
        assert!(apply(&saved, full).is_err());
        assert!(apply(&Err(READ_ERROR.into()), previous).is_err());
        assert!(concrete(r"relative\folder").is_err());
        assert!(concrete(r"\\server\share").is_err());
        Ok(())
    }
}

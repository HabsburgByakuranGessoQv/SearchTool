use crate::{
    condition_settings::read_bounded, desktop_shell, new_guid, package_entry::{plain, sha256},
    profile_copy::DirectoryBinding, require, result_export::write_setting,
    AdvancedConditionsWindow, AdvancedDraft, FileTypeGroupRow, FileTypeGroupsWindow, Result, SearchWindow, SettingsWindow,
};
use serde::{Deserialize, Serialize};
use slint::{winit_030::WinitWindowAccessor, CloseRequestResponse, ComponentHandle, Model, ModelRc, VecModel, Weak};
use std::{
    collections::BTreeSet,
    fs::{self, File, OpenOptions},
    os::windows::fs::{MetadataExt, OpenOptionsExt},
    path::{Path, PathBuf},
    thread,
    time::Duration,
};

const CATALOG: &str = "file-type-groups.json";
const LIMIT: u64 = 64 * 1024;
const RECOVERY_FILE_LIMIT: u64 = 4 * 1024 * 1024;
const TITLE: &str = "自定义文件类型组";
const GENERAL_HINT: &str = "按后缀筛选，选择后仍可修改；部分格式暂不支持正文查找";
const REFERENCE_HINT: &str = "仅限制文件后缀，不代表支持读取这些格式的正文。";
const PRESETS: &[(&str, &str)] = &[
    ("自定义类型", ""),
    ("文档", "txt, md, csv, log, pdf, xps, vsdx, doc, dot, docx, docm, dotx, dotm, xls, xlt, xlsx, xlsm, xltx, xltm, xlsb, ppt, pot, pps, pptx, pptm, potx, potm, ppsx, ppsm, rtf, odt, ott, ods, odp, epub"),
    ("音乐", "mp3, wav, flac, aac, m4a, ogg, wma"),
    ("图片", "png, jpg, jpeg, gif, bmp, tif, tiff, webp, heic, svg, ico"),
    ("视频", "mp4, mkv, avi, mov, wmv, m4v, webm, mpeg, mpg"),
    ("参考预设 · 文档", "pdf, doc, docx, docm, dot, dotx, ods, odt, xls, xlsx, xlsm, ppt, pptx, one, rtf, txt, sxw, sxc, wpd, htm, html, msg"),
    ("参考预设 · 音乐", "wav, wma, mp3, ogg, m4a, flac, aiff, alac, aac, ape"),
    ("参考预设 · 图片", "ai, dxf, cdr, epi, eps, exif, svg, svgx, ico, cur, sxd, jpg, jpeg, gif, tif, tiff, bmp, png"),
    ("参考预设 · 视频", "3gp, avi, asf, camrec, camv, flv, mpg, mpeg, mov, mp4, swf, wmv, xmv"),
];

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Group {
    id: String,
    name: String,
    extensions: Vec<String>,
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Catalog {
    format: u32,
    revision: String,
    groups: Vec<Group>,
}

#[derive(Default)]
struct Snapshot {
    stamp: String,
    groups: Vec<Group>,
}

fn valid_id(id: &str) -> bool {
    id.len() == 32 && id.bytes().all(|c| c.is_ascii_digit() || (b'a'..=b'f').contains(&c))
        && id.bytes().any(|c| c != b'0')
}

fn normalized_groups(mut groups: Vec<Group>) -> Result<Vec<Group>> {
    require(groups.len() <= 32, "类型组最多32组。")?;
    let (mut ids, mut names) = (BTreeSet::new(), BTreeSet::new());
    let mut total = 0;
    for group in &mut groups {
        require(valid_id(&group.id) && ids.insert(group.id.clone()), "类型组标识无效或重复。")?;
        let name = group.name.trim();
        require(!name.is_empty() && name.encode_utf16().count() <= 80
            && !name.chars().any(char::is_control) && names.insert(name.to_lowercase()),
            "类型组名称需为1至80个字符，且不能重复。")?;
        group.name = name.into();
        require((1..=128).contains(&group.extensions.len()), "每组需填写1至128种后缀；句点表示无后缀文件。")?;
        let mut seen = BTreeSet::new();
        let mut extensions = Vec::new();
        for raw in &group.extensions {
            let suffix = raw.trim();
            let part = suffix.strip_prefix("*.").or_else(|| suffix.strip_prefix('.')).unwrap_or(suffix);
            require(raw.encode_utf16().count() <= 66 && part.encode_utf16().count() < 64
                && (!part.is_empty() || matches!(suffix, "." | "*."))
                && !part.chars().any(|c| c.is_whitespace() || c.is_control() || ".*?/\\:<>|\";,，；".contains(c)),
                "请填写单个后缀，如 txt、.pdf 或 *.docx。")?;
            let extension = format!(".{}", part.to_lowercase());
            if seen.insert(extension.clone()) { extensions.push(extension); }
        }
        total += extensions.len();
        require(total <= 512, "已保存类型组合计最多512种后缀。")?;
        group.extensions = extensions;
    }
    Ok(groups)
}

fn digest(bytes: &[u8]) -> Result<String> {
    sha256(bytes, bytes.len() as u64)
}

fn decode(bytes: &[u8]) -> Result<Snapshot> {
    require(!bytes.is_empty() && bytes.len() as u64 <= LIMIT, "自定义类型组格式无效，原文件已保留。")?;
    let catalog: Catalog = serde_json::from_slice(bytes)?;
    require(catalog.format == 1 && valid_id(&catalog.revision), "自定义类型组格式无效，原文件已保留。")?;
    Ok(Snapshot { stamp: digest(bytes)?, groups: normalized_groups(catalog.groups)? })
}

fn pending_files(folder: &Path, ignored: &str) -> Result<impl Iterator<Item = Result<String>>> {
    let start = format!("{CATALOG}.");
    let ignored = ignored.to_owned();
    Ok(fs::read_dir(folder)?.filter_map(move |entry| {
        let entry = match entry { Ok(entry) => entry, Err(error) => return Some(Err(error.into())) };
        let name = entry.file_name();
        let Some(name) = name.to_str() else { return Some(Err("无法确认自定义类型组目录项名称。".into())) };
        let lower = name.to_ascii_lowercase();
        (name != ignored && lower.starts_with(&start) && lower.ends_with(".tmp")).then(|| Ok(name.into()))
    }))
}

fn load(folder: &Path, ignored: &str) -> Result<Snapshot> {
    let folder = DirectoryBinding::open(folder)?;
    if let Some(bytes) = read_bounded(&folder.path.join(CATALOG), LIMIT)? {
        return decode(&bytes);
    }
    require(pending_files(&folder.path, ignored)?.next().transpose()?.is_none(),
        "自定义类型组有未确认的保存文件，已保留，请先核对。")?;
    Ok(Snapshot::default())
}

fn writer(folder: &DirectoryBinding) -> Result<File> {
    let path = folder.path.join(format!("{CATALOG}.lock"));
    if path.exists() { plain(&path)?; }
    let lock = OpenOptions::new().read(true).write(true).create(true).truncate(false)
        .share_mode(0).custom_flags(0x00200000).open(path)?;
    let metadata = lock.metadata()?;
    require(metadata.is_file() && metadata.file_attributes() & 0x00441400 == 0, "无法确认类型组写锁。")?;
    Ok(lock)
}

fn as_catalog(groups: Vec<Group>) -> Result<(Vec<u8>, Snapshot)> {
    let bytes = serde_json::to_vec(&Catalog { format: 1, revision: new_guid()?, groups })?;
    let snapshot = decode(&bytes)?;
    Ok((bytes, snapshot))
}

fn confirm_stamp(folder: &Path, expected: &str, ignored: &str) -> Result<()> {
    require(load(folder, ignored)?.stamp == expected, "自定义类型组已被其他操作修改，请重新读取后再保存。")
}

fn save(folder: &Path, expected: &str, groups: Vec<Group>) -> Result<Snapshot> {
    let folder = DirectoryBinding::open(folder)?;
    let _writer = writer(&folder)?;
    confirm_stamp(&folder.path, expected, "")?;
    let (bytes, snapshot) = as_catalog(groups)?;
    let staging = format!("{CATALOG}.{}.tmp", new_guid()?);
    write_setting(&folder.path.join(CATALOG), folder.path.join(&staging), &bytes, !expected.is_empty(),
        || confirm_stamp(&folder.path, expected, &staging))?;
    confirm_stamp(&folder.path, &snapshot.stamp, "")?;
    Ok(snapshot)
}

#[derive(PartialEq, Eq, Serialize)]
struct RecoveryFile {
    name: String,
    length: u64,
    sha256: String,
}

fn inspect(folder: &Path, ignored: &str) -> Result<Vec<RecoveryFile>> {
    let folder = DirectoryBinding::open(folder)?;
    let mut files = Vec::new();
    let mut total = 0;
    let names = std::iter::once(Ok(CATALOG.to_owned())).chain(pending_files(&folder.path, ignored)?);
    for name in names {
        let name = name?;
        let Some(bytes) = read_bounded(&folder.path.join(&name), RECOVERY_FILE_LIMIT)? else {
            require(name == CATALOG, "待确认的类型组文件已变化，请重新核对。")?;
            continue;
        };
        let length = bytes.len() as u64;
        total += length;
        require(files.len() < 32 && total <= 16 * 1024 * 1024, "待核对类型组文件超过恢复预算，原文件已保留。")?;
        files.push(RecoveryFile { name, length, sha256: digest(&bytes)? });
    }
    files.sort_by(|a,b| a.name.cmp(&b.name));
    Ok(files)
}

fn restore(folder: &Path, expected: &[RecoveryFile]) -> Result<(Snapshot, PathBuf)> {
    let folder = DirectoryBinding::open(folder)?;
    let _writer = writer(&folder)?;
    let confirm = |ignored| require(inspect(&folder.path, ignored)? == expected, "待确认的类型组文件已变化，请重新核对。");
    require(!expected.is_empty(), "没有需要保留的设置文件，请先重新读取。")?;
    confirm("")?;
    let backup = folder.path.join(format!("{CATALOG}.recovery-{}", new_guid()?));
    fs::create_dir(&backup)?;
    let backup = DirectoryBinding::open(&backup)?;
    for item in expected {
        let source = folder.path.join(&item.name);
        let bytes = read_bounded(&source, RECOVERY_FILE_LIMIT)?.ok_or("待确认文件已消失。")?;
        require(digest(&bytes)? == item.sha256, "待确认文件已变化，原设置已保留。")?;
        let dest = backup.path.join(&item.name);
        write_setting(&dest, backup.path.join(format!("{}.tmp", new_guid()?)), &bytes, false, || Ok(()))?;
        let copied = read_bounded(&dest, RECOVERY_FILE_LIMIT)?.ok_or("无法重读类型组备份。")?;
        require(digest(&copied)? == item.sha256, "类型组备份摘要未能确认，原设置已保留。")?;
    }
    let receipt = serde_json::to_vec(&serde_json::json!({
        "format": 1, "catalog": CATALOG, "captured": chrono::Utc::now().to_rfc3339(), "files": expected,
    }))?;
    write_setting(&backup.path.join("recovery.json"), backup.path.join(format!("{}.tmp", new_guid()?)),
        &receipt, false, || Ok(()))?;
    let (bytes, snapshot) = as_catalog(Vec::new())?;
    let staging = format!("{CATALOG}.{}.tmp", new_guid()?);
    write_setting(&folder.path.join(CATALOG), folder.path.join(&staging), &bytes,
        expected.iter().any(|file| file.name == CATALOG), || confirm(&staging))
        .map_err(|err| format!("{err}\n原文件副本：{}", backup.path.display()))?;
    confirm_stamp(&folder.path, &snapshot.stamp, "")?;
    Ok((snapshot, backup.path.clone()))
}

fn rows(groups: &[Group]) -> Vec<FileTypeGroupRow> {
    groups.iter().map(|group| FileTypeGroupRow {
        id: group.id.as_str().into(), name: group.name.as_str().into(), suffixes: group.extensions.join(", ").into(),
    }).collect()
}

fn read_rows(model: ModelRc<FileTypeGroupRow>) -> Result<Vec<Group>> {
    let mut groups = Vec::new();
    for row in model.iter() {
        require(row.suffixes.encode_utf16().count() <= 8192, "类型组后缀内容过长。")?;
        let extensions = row.suffixes.split([',', '，', ';', '；', ' ', '\t', '\r', '\n'])
            .map(str::trim).filter(|value| !value.is_empty()).map(str::to_owned).collect();
        groups.push(Group { id: row.id.into(), name: row.name.into(), extensions });
    }
    normalized_groups(groups)
}

fn dirty(view: &FileTypeGroupsWindow) -> bool {
    match (read_rows(view.get_rows()), read_rows(view.get_baseline())) {
        (Ok(draft), Ok(baseline)) => draft != baseline,
        _ => true,
    }
}

#[derive(Clone)]
struct Bridge {
    main: Weak<SearchWindow>,
    advanced: Weak<AdvancedConditionsWindow>,
    settings: Weak<SettingsWindow>,
    editor: Weak<FileTypeGroupsWindow>,
    folder: PathBuf,
}

#[derive(Clone, Copy)]
enum Entry { Search, Advanced, Settings }

impl Bridge {
    fn options(&self, groups: &[Group], error: Option<&str>) {
        let mut labels: Vec<_> = PRESETS.iter().map(|(name, _)| (*name).into()).collect();
        let mut hints: Vec<_> = PRESETS.iter().enumerate().map(|(index, (_, extensions))| {
            if index < 5 { GENERAL_HINT.into() } else { format!("{extensions}\n{REFERENCE_HINT}").into() }
        }).collect();
        for group in groups {
            labels.push(format!("自定义 · {}", group.name).into());
            hints.push(group.extensions.join(", ").into());
        }
        labels.push(if error.is_some() { "类型组需核对…" } else { "管理类型组…" }.into());
        hints.push(error.unwrap_or("保存和维护常用后缀集合").into());
        let labels = ModelRc::new(VecModel::from(labels));
        let hints = ModelRc::new(VecModel::from(hints));
        let update = |form: AdvancedDraft<'_>| {
            if form.get_type_preset_index() > 4 { form.set_type_preset_index(0); }
            form.set_type_preset_labels(labels.clone());
            form.set_type_preset_hints(hints.clone());
        };
        if let Some(ui) = self.main.upgrade() { update(ui.global::<AdvancedDraft>()); }
        if let Some(view) = self.advanced.upgrade() { update(view.global::<AdvancedDraft>()); }
    }

    fn publish(&self, editor: &FileTypeGroupsWindow, snapshot: Snapshot, message: &str) {
        let rows = rows(&snapshot.groups);
        editor.set_selected_row(if rows.is_empty() { -1 } else { 0 });
        editor.set_baseline(ModelRc::new(VecModel::from(rows.clone())));
        editor.set_rows(ModelRc::new(VecModel::from(rows)));
        editor.set_stamp(snapshot.stamp.into());
        editor.set_status(message.into());
        editor.set_must_reload(false);
        editor.set_recovery_needs_read(false);
        editor.invoke_scroll_to_row(0);
        self.options(&snapshot.groups, None);
    }

    fn error(&self, editor: &FileTypeGroupsWindow, message: String) {
        editor.set_must_reload(true);
        editor.set_status(message.as_str().into());
        self.options(&[], Some(&message));
    }

    fn choice(&self, draft: &AdvancedDraft<'_>, index: i32, from_advanced: bool) {
        let Ok(index) = usize::try_from(index) else { return; };
        if index == 0 { return; }
        if let Some((_, suffixes)) = PRESETS.get(index) {
            draft.set_scan_target(0);
            draft.set_scan_extensions((*suffixes).into());
            return;
        }
        let labels = draft.get_type_preset_labels();
        if index + 1 == labels.row_count() {
            draft.set_type_preset_index(0);
            let bridge = self.clone();
            let entry = if from_advanced { Entry::Advanced } else { Entry::Search };
            slint::Timer::single_shot(Duration::ZERO, move || bridge.open(entry));
        } else if let Some(group) = self.editor.upgrade()
            .and_then(|editor| editor.get_baseline().row_data(index - PRESETS.len())) {
            draft.set_scan_target(0);
            draft.set_scan_extensions(group.suffixes);
        }
    }

    fn open(&self, entry: Entry) {
        let (Some(main), Some(advanced), Some(settings), Some(editor)) =
            (self.main.upgrade(), self.advanced.upgrade(), self.settings.upgrade(), self.editor.upgrade()) else { return };
        let nested = !matches!(entry, Entry::Search);
        if !main.get_ready() || main.get_busy() || main.get_scanning() || main.get_index_running()
            || main.get_exit_pending() || main.get_exit_preparing() || editor.window().is_visible()
            || main.get_owned_dialog_open() != nested {
            return;
        }
        let (owner, active) = match entry {
            Entry::Search if main.get_section() == 0 => (main.window(), main.window()),
            Entry::Advanced if advanced.window().is_visible() && main.get_section() == 0 => (main.window(), advanced.window()),
            Entry::Settings if settings.window().is_visible() => (settings.window(), settings.window()),
            _ => return,
        };
        editor.set_dark(main.get_dark());
        editor.set_ui_font(main.get_ui_font());
        editor.set_rows(ModelRc::new(VecModel::from(editor.get_baseline().iter().collect::<Vec<_>>())));
        editor.set_selected_row(if editor.get_rows().row_count() == 0 { -1 } else { 0 });
        if !editor.get_must_reload() { editor.set_status("".into()); }
        editor.invoke_scroll_to_row(0);
        main.set_owned_dialog_open(true);
        match desktop_shell::show_window_owned_by(owner, active, editor.window()) {
            Ok(()) => editor.invoke_focus_editor(),
            Err(error) => {
                main.set_owned_dialog_open(nested);
                if matches!(entry, Entry::Settings) {
                    settings.set_appearance_status(format!("未打开自定义文件类型组：{error}").into());
                }
                main.set_status(format!("未打开自定义文件类型组：{error}").into());
            }
        }
    }

    fn dismiss(&self) {
        let (Some(main), Some(advanced), Some(settings), Some(editor)) =
            (self.main.upgrade(), self.advanced.upgrade(), self.settings.upgrade(), self.editor.upgrade()) else { return };
        if !editor.window().is_visible() { return; }
        if editor.get_busy() {
            editor.set_status("文件操作尚未结束，请稍候再关闭。".into());
            return;
        }
        if dirty(&editor) && !accept(&editor, "类型组还有未保存编辑。放弃本次编辑并关闭？", false) {
            return;
        }
        let from_advanced = advanced.window().is_visible();
        let from_settings = settings.window().is_visible();
        let active = if from_settings { settings.window() } else if from_advanced { advanced.window() } else { main.window() };
        desktop_shell::hide_child_window(active, editor.window());
        main.set_owned_dialog_open(from_advanced || from_settings);
        if from_settings {
            settings.invoke_focus_file_types();
        } else if main.get_section() == 0 {
            let fields = if from_advanced { advanced.global::<AdvancedDraft>() } else { main.global::<AdvancedDraft>() };
            fields.set_type_preset_focus(fields.get_type_preset_focus() + 1);
        }
        crate::finish_deferred_session_notice(&main);
    }

    fn run(&self, task: Task) {
        let Some(editor) = self.editor.upgrade() else { return };
        if editor.get_busy() { return; }
        let (working, failure) = task.messages();
        editor.set_busy(true);
        editor.set_status(working.into());
        let bridge = self.clone();
        let launch = thread::Builder::new().name("file-type-groups".into()).spawn(move || {
            let result = task.execute(&bridge.folder).map_err(|error| error.to_string());
            let _ = slint::invoke_from_event_loop(move || {
                let Some(editor) = bridge.editor.upgrade() else { return };
                editor.set_busy(false);
                match result {
                    Ok(Outcome::Snapshot(snapshot, message)) => bridge.publish(&editor, snapshot, &message),
                    Ok(Outcome::Inspect(files)) => {
                        let total = files.iter().map(|file| file.length).sum::<u64>();
                        let names = files.iter().take(8).map(|file| file.name.as_str()).collect::<Vec<_>>().join("\n");
                        let question = format!("将完整保留当前设置及待确认文件的副本，然后把自定义文件类型组恢复为空。\n这会替换窗口内未保存编辑，并仅影响后续查找；旧任务和数据库不变。\n待保留 {} 个文件，共 {total} 字节。\n{names}\n是否继续？", files.len());
                        if accept(&editor, &question, true) {
                            bridge.run(Task::Restore(files));
                        } else {
                            editor.set_status("已取消恢复，原设置和编辑不变。".into());
                        }
                    }
                    Err(error) => {
                        editor.set_recovery_needs_read(failure.starts_with("恢复"));
                        bridge.error(&editor, format!("{failure}\n{error}"));
                    }
                }
            });
        });
        if let Err(error) = launch {
            editor.set_busy(false);
            editor.set_status(format!("未能启动类型组文件操作：{error}").into());
        }
    }
}

fn accept(editor: &FileTypeGroupsWindow, message: &str, warning: bool) -> bool {
    match desktop_shell::confirm_owned(editor.window(), TITLE, message, warning) {
        Ok(accepted) => accepted,
        Err(error) => {
            editor.set_status(format!("无法打开确认提示：{error}").into());
            false
        }
    }
}

enum Task {
    Reload,
    Save(String, Vec<Group>),
    Inspect,
    Restore(Vec<RecoveryFile>),
}

enum Outcome {
    Snapshot(Snapshot, String),
    Inspect(Vec<RecoveryFile>),
}

impl Task {
    fn messages(&self) -> (&'static str, &'static str) {
        match self {
            Self::Reload => ("正在读取…", "自定义类型组无法读取，已有后缀和内置预设仍可使用。"),
            Self::Save(..) => ("正在保存…", "保存未确认，编辑仍保留。请先重新读取，不要重复保存。"),
            Self::Inspect => ("正在核对待恢复文件…", "恢复未确认，请先重新读取并核对。"),
            Self::Restore(_) => ("正在保留副本并恢复空组…", "恢复未确认，请先重新读取并核对。"),
        }
    }

    fn execute(self, folder: &Path) -> Result<Outcome> {
        match self {
            Self::Reload => Ok(Outcome::Snapshot(load(folder, "")?, "已重新读取，请核对后继续。".into())),
            Self::Save(expected, groups) => Ok(Outcome::Snapshot(save(folder, &expected, groups)?, "已保存，请在类型列表中选择后使用。".into())),
            Self::Inspect => {
                let files = inspect(folder, "")?;
                require(!files.is_empty(), "没有需要保留的设置文件，请先重新读取。")?;
                Ok(Outcome::Inspect(files))
            }
            Self::Restore(files) => {
                let (snapshot, backup) = restore(folder, &files)?;
                Ok(Outcome::Snapshot(snapshot, format!("已恢复为空组。原文件副本：{}", backup.display())))
            }
        }
    }
}

pub(super) fn wire(main: &SearchWindow, advanced: &AdvancedConditionsWindow, settings: &SettingsWindow, editor: &FileTypeGroupsWindow, folder: &Path) {
    let bridge = Bridge { main: main.as_weak(), advanced: advanced.as_weak(), settings: settings.as_weak(), editor: editor.as_weak(), folder: folder.into() };
    let _ = editor.window().has_winit_window();
    desktop_shell::track_window_icons(editor.window());
    match load(folder, "") {
        Ok(snapshot) => bridge.publish(editor, snapshot, ""),
        Err(error) => bridge.error(editor, format!("自定义类型组无法读取，已有后缀和内置预设仍可使用。{error}")),
    }
    let link = bridge.clone();
    main.global::<AdvancedDraft>().on_choose_type_preset(move |index| {
        if let Some(ui) = link.main.upgrade() { link.choice(&ui.global::<AdvancedDraft>(), index, false); }
    });
    let link = bridge.clone();
    advanced.global::<AdvancedDraft>().on_choose_type_preset(move |index| {
        if let Some(view) = link.advanced.upgrade() { link.choice(&view.global::<AdvancedDraft>(), index, true); }
    });
    let link = bridge.clone();
    settings.on_open_file_type_groups(move || link.open(Entry::Settings));
    let link = bridge.clone();
    editor.on_dismiss(move || link.dismiss());
    let link = bridge.clone();
    editor.window().on_close_requested(move || {
        link.dismiss();
        CloseRequestResponse::KeepWindowShown
    });

    let view = editor.as_weak();
    editor.on_add(move || {
        let Some(view) = view.upgrade() else { return };
        let mut rows = view.get_rows().iter().collect::<Vec<_>>();
        if rows.len() >= 32 { return; }
        let id = match new_guid() {
            Ok(id) => id,
            Err(error) => { view.set_status(error.to_string().into()); return; }
        };
        let names: BTreeSet<_> = rows.iter().map(|row| row.name.to_lowercase()).collect();
        let mut name = String::from("新类型组");
        let mut number = 1;
        while names.contains(&name) {
            number += 1;
            name = format!("新类型组 {number}");
        }
        let index = rows.len() as i32;
        rows.push(FileTypeGroupRow { id: id.into(), name: name.into(), suffixes: "".into() });
        view.set_rows(ModelRc::new(VecModel::from(rows)));
        view.set_selected_row(index);
        view.invoke_scroll_to_row(index);
    });
    let view = editor.as_weak();
    editor.on_remove(move || {
        let Some(view) = view.upgrade() else { return };
        let mut rows = view.get_rows().iter().collect::<Vec<_>>();
        let index = view.get_selected_row() as usize;
        if index >= rows.len() { return; }
        rows.remove(index);
        view.set_selected_row(if rows.is_empty() { -1 } else { index.min(rows.len() - 1) as i32 });
        view.set_rows(ModelRc::new(VecModel::from(rows)));
    });
    let view = editor.as_weak();
    editor.on_edit(move |index, name, value| {
        let Some(view) = view.upgrade() else { return };
        let rows = view.get_rows();
        if let Some(mut row) = rows.row_data(index as usize) {
            if name { row.name = value; } else { row.suffixes = value; }
            rows.set_row_data(index as usize, row);
        }
    });
    let link = bridge.clone();
    editor.on_save(move || {
        let Some(view) = link.editor.upgrade() else { return };
        if view.get_must_reload() || view.get_busy() { return; }
        match read_rows(view.get_rows()) {
            Ok(groups) if read_rows(view.get_baseline()).is_ok_and(|clean| clean == groups) => view.set_status("没有需要保存的修改。".into()),
            Ok(groups) => link.run(Task::Save(view.get_stamp().into(), groups)),
            Err(error) => view.set_status(error.to_string().into()),
        }
    });
    let link = bridge.clone();
    editor.on_reload(move || {
        let Some(view) = link.editor.upgrade() else { return };
        if !dirty(&view) || accept(&view, "重新读取将替换尚未保存的编辑。是否继续？", false) {
            link.run(Task::Reload);
        }
    });
    editor.on_recover(move || bridge.run(Task::Inspect));
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn wpf_catalog_round_trips_and_preserves_a_conflicting_or_broken_file() -> Result<()> {
        let target = PathBuf::from(std::env::var_os("CARGO_TARGET_DIR").ok_or("缺少测试目标目录")?);
        let folder = target.join(format!("file-types-test-{}", new_guid()?));
        fs::create_dir(&folder)?;
        struct Folder(PathBuf);
        impl Drop for Folder {
            fn drop(&mut self) { let _ = fs::remove_dir_all(&self.0); }
        }
        let _folder = Folder(folder.clone());
        let legacy = br#"{"format":1,"revision":"cf5291d368394ce6b6e61273947d6a12","groups":[{"id":"fdb7a1f9457242a88f467ca05504156e","name":"Legacy","extensions":["TXT","*.PDF","txt","."]}]}"#;
        let target = folder.join(CATALOG);
        fs::write(&target, legacy)?;
        let initial = load(&folder, "")?;
        assert_eq!(initial.groups[0].extensions, [".txt", ".pdf", "."]);
        let mut edited = initial.groups.clone();
        edited[0].name = "修改后的组".into();
        let saved = save(&folder, &initial.stamp, edited.clone())?;
        assert_eq!(saved.groups, edited);
        assert_eq!(load(&folder, "")?.stamp, saved.stamp);
        assert!(save(&folder, &initial.stamp, initial.groups).is_err());
        assert_eq!(load(&folder, "")?.groups, edited);

        let corrupt = b"invalid legacy JSON";
        fs::write(&target, corrupt)?;
        let pending = format!("{CATALOG}.{}.tmp", new_guid()?);
        fs::write(folder.join(&pending), b"unpublished")?;
        assert!(load(&folder, "").is_err());
        let evidence = inspect(&folder, "")?;
        fs::write(folder.join(&pending), b"updated")?;
        assert!(restore(&folder, &evidence).is_err());
        assert_eq!(fs::read(&target)?, corrupt);
        let (cleared, backup) = restore(&folder, &inspect(&folder, "")?)?;
        assert!(cleared.groups.is_empty() && load(&folder, "")?.groups.is_empty());
        assert_eq!(fs::read(backup.join(CATALOG))?, corrupt);
        assert_eq!(fs::read(backup.join(&pending))?, b"updated");
        assert_eq!(fs::read(folder.join(pending))?, b"updated");
        Ok(())
    }
}

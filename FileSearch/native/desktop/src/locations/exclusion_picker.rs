use crate::desktop_shell;
use crate::profile_copy::{checked_scan_directory, with_scan_directory};
use crate::{
    AdvancedConditionsWindow, AdvancedDraft, ExclusionBasketWindow, ExclusionNewFolderWindow,
    ExclusionPickerRow, ExclusionPickerWindow, SearchWindow, SettingsWindow,
};
use slint::winit_030::{winit::event::{Ime, WindowEvent}, EventResult, WinitWindowAccessor};
use slint::{CloseRequestResponse, ComponentHandle, LogicalSize, Model, ModelRc, SharedString, VecModel, Weak};
use std::cmp::Ordering;
use std::collections::BinaryHeap;
use std::fs;
use std::hash::{DefaultHasher, Hash, Hasher};
use std::os::windows::fs::MetadataExt;
use std::path::{Component, Path, PathBuf, Prefix};
use std::sync::{Arc, Mutex};

#[path = "exclusion_shortcut.rs"]
pub(crate) mod shortcut;

const PAGE_SIZE: usize = 512;
const MAX_SELECTED: usize = 256;
const UNSAFE_ATTRIBUTES: u32 = 0x400 | 0x1000 | 0x4000 | 0x40000 | 0x400000;
const ADDRESS_PENDING: &str = "请先按回车确认位置。";
const STALE_PAGE: &str = "文件夹内容已变化，请刷新后重新查看。";
const INVALID_ENTRY: &str = "所选项目无法使用，请重新选择。";
const TOO_MANY: &str = "请选择合适的项目，最多 256 项。";

#[link(name = "kernel32")]
extern "system" {
    fn GetLogicalDrives() -> u32;
    fn CompareStringOrdinal(a: *const u16, a_len: i32, b: *const u16, b_len: i32, ignore_case: i32) -> i32;
}

#[derive(Clone)]
pub(super) struct Entry {
    pub(super) path: PathBuf,
    pub(super) name: String,
    wide: Vec<u16>,
    pub(super) folder: bool,
    pub(super) blocked: bool,
}

pub(super) enum BrowseMode { Exclusion, Xml, Text, Json, Program, Files, Folders, Extension(String) }

impl Entry {
    fn listed(entry: fs::DirEntry, hidden: bool, mode: &BrowseMode) -> std::io::Result<Option<Self>> {
        let attrs = entry.metadata()?.file_attributes();
        if !hidden && attrs & 0x2 != 0 {
            return Ok(None);
        }
        let folder = attrs & 0x10 != 0;
        let path = entry.path();
        let visible = match mode {
            BrowseMode::Exclusion => shortcut::is_link(&path),
            BrowseMode::Xml => path.extension().is_some_and(|extension| extension.eq_ignore_ascii_case("xml")),
            BrowseMode::Text => path.extension().is_some_and(|extension| extension.eq_ignore_ascii_case("txt")),
            BrowseMode::Json => path.extension().is_some_and(|extension| extension.eq_ignore_ascii_case("json")),
            BrowseMode::Program => path.extension().is_some_and(|extension| extension.eq_ignore_ascii_case("exe")),
            BrowseMode::Files => true,
            BrowseMode::Folders => false,
            BrowseMode::Extension(filter) => path.extension().is_some_and(|extension| extension.eq_ignore_ascii_case(filter)),
        };
        if !folder && !visible {
            return Ok(None);
        }
        let name = entry.file_name().to_string_lossy().into_owned();
        Ok(Some(Self {
            path,
            wide: name.encode_utf16().collect(),
            name,
            folder,
            blocked: attrs & UNSAFE_ATTRIBUTES != 0,
        }))
    }
}

fn ordinal(a: &[u16], b: &[u16], ignore_case: bool) -> Ordering {
    unsafe {
        CompareStringOrdinal(a.as_ptr(), a.len() as i32, b.as_ptr(), b.len() as i32, ignore_case as i32)
    }
    .cmp(&2)
}

impl Ord for Entry {
    fn cmp(&self, other: &Self) -> Ordering {
        other.folder.cmp(&self.folder)
            .then_with(|| ordinal(&self.wide, &other.wide, true))
            .then_with(|| ordinal(&self.wide, &other.wide, false))
    }
}

impl PartialOrd for Entry {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

impl PartialEq for Entry {
    fn eq(&self, other: &Self) -> bool {
        self.cmp(other) == Ordering::Equal
    }
}

impl Eq for Entry {}

fn same_path(a: &Path, b: &Path) -> bool {
    use std::os::windows::ffi::OsStrExt;
    if a == b {
        return true;
    }
    if let (Some(a), Some(b)) = (a.to_str(), b.to_str()) {
        if a.is_ascii() && b.is_ascii() {
            return a.eq_ignore_ascii_case(b);
        }
    }
    let a: Vec<_> = a.as_os_str().encode_wide().collect();
    let b: Vec<_> = b.as_os_str().encode_wide().collect();
    ordinal(&a, &b, true) == Ordering::Equal
}

fn contains(paths: &[PathBuf], path: &Path) -> bool {
    paths.iter().any(|item| item == path)
}

#[derive(Clone, Copy, Default, PartialEq, Eq)]
pub(super) struct Fingerprint {
    count: usize,
    sum: u64,
    xor: u64,
}

impl Fingerprint {
    fn accumulate(&mut self, entry: &Entry) {
        let mut hash = DefaultHasher::new();
        (&entry.path, entry.folder, entry.blocked).hash(&mut hash);
        let hash = hash.finish();
        self.count += 1;
        self.sum = self.sum.wrapping_add(hash);
        self.xor ^= hash;
    }
}

pub(super) struct Listing {
    pub(super) folder: PathBuf,
    pub(super) entries: Vec<Entry>,
    pub(super) next: Option<Entry>,
    pub(super) fingerprint: Fingerprint,
}

fn read_page(path: &Path, hidden: bool, after: Option<&Entry>) -> Result<Listing, &'static str> {
    browse_page(path, hidden, after, &BrowseMode::Exclusion)
}

pub(super) fn browse_page(path: &Path, hidden: bool, after: Option<&Entry>, mode: &BrowseMode) -> Result<Listing, &'static str> {
    with_scan_directory(path, |folder| read_pinned_page(folder, hidden, after, mode))
        .map_err(|_| "无法打开该文件夹，请检查位置或权限。")?
}

fn read_pinned_page(folder: &Path, hidden: bool, after: Option<&Entry>, mode: &BrowseMode) -> Result<Listing, &'static str> {
    let failed = "无法读取该文件夹，请检查位置或权限。";
    let mut fingerprint = Fingerprint::default();
    let mut page = BinaryHeap::with_capacity(PAGE_SIZE + 1);
    for item in fs::read_dir(&folder).map_err(|_| failed)? {
        let Some(entry) = Entry::listed(item.map_err(|_| failed)?, hidden, mode).map_err(|_| failed)? else {
            continue;
        };
        fingerprint.accumulate(&entry);
        if after.is_some_and(|cursor| &entry <= cursor) {
            continue;
        }
        if page.len() <= PAGE_SIZE {
            page.push(entry);
        } else if page.peek().is_some_and(|last| &entry < last) {
            *page.peek_mut().expect("nonempty page") = entry;
        }
    }
    let mut entries = page.into_sorted_vec();
    let next = if entries.len() > PAGE_SIZE {
        entries.pop();
        entries.last().cloned()
    } else {
        None
    };
    Ok(Listing { folder: folder.to_owned(), entries, next, fingerprint })
}

pub(super) fn local_address(raw: &str, current: Option<&Path>) -> Option<PathBuf> {
    if raw.trim().is_empty() || raw.contains(['\0', '\r', '\n']) {
        return None;
    }
    let input = Path::new(raw);
    let mut result = PathBuf::new();
    let mut components = input.components();
    if let Some(Component::Prefix(prefix)) = components.clone().next() {
        let Prefix::Disk(letter) = prefix.kind() else { return None };
        if !input.is_absolute() {
            return None;
        }
        result.push(format!("{}:\\", (letter as char).to_ascii_uppercase()));
        components.next();
        components.next();
    } else {
        if input.has_root() || raw.contains(':') {
            return None;
        }
        result.push(current?);
    }
    for part in components {
        match part {
            Component::Normal(part) if part.to_str().is_some_and(valid_folder_name) => result.push(part),
            Component::CurDir => {},
            Component::ParentDir => { result.pop(); },
            _ => return None,
        }
    }
    Some(result)
}

pub(super) fn local_drives() -> Vec<PathBuf> {
    let mask = unsafe { GetLogicalDrives() };
    (0..26)
        .filter(|index| mask & (1 << index) != 0)
        .filter_map(|index| {
            let root = PathBuf::from(format!("{}:\\", char::from(b'A' + index)));
            checked_scan_directory(&root).ok()
        })
        .collect()
}

#[derive(Default)]
struct Session {
    open: bool,
    owner: PickerOwner,
    creating_folder: bool,
    original: String,
    generation: u64,
    listing: Option<Listing>,
    drives: Vec<PathBuf>,
    cursors: Vec<Option<Entry>>,
    page: usize,
    stale: bool,
    selected: Vec<PathBuf>,
    navigation_selection: Option<(PathBuf, Vec<PathBuf>)>,
    anchor: Option<usize>,
    blocked: Option<usize>,
    proposed: Option<Proposal>,
}

#[derive(Clone, Copy, Default, PartialEq, Eq)]
enum PickerOwner {
    #[default]
    Main,
    Advanced,
    Settings,
}

#[derive(Clone)]
enum Intent {
    Navigate(PathBuf),
    Confirm(Vec<PathBuf>),
}

impl Intent {
    fn paths(&self) -> &[PathBuf] {
        match self {
            Self::Navigate(path) => std::slice::from_ref(path),
            Self::Confirm(paths) => paths,
        }
    }
}

struct Proposal {
    intent: Intent,
    resolution: shortcut::Resolution,
    approved: usize,
}

impl Session {
    fn promote_selection(&mut self) {
        self.navigation_selection = None;
    }

    fn before_navigation(&mut self, path: &Path) {
        if let Some((focused, previous)) = self.navigation_selection.take() {
            if focused == path {
                self.selected = previous;
            }
        }
    }

    fn select(&mut self, index: usize, toggle: bool, range: bool) -> Result<(), &'static str> {
        let Some(listing) = &self.listing else { return Ok(()) };
        let Some(row) = listing.entries.get(index) else { return Ok(()) };
        let path = row.path.clone();
        let mut next = self.selected.clone();
        let displaced = next.clone();
        if !toggle {
            next.retain(|item| !listing.entries.iter().any(|row| &row.path == item));
        }
        self.blocked = row.blocked.then_some(index);
        if range {
            let anchor = self.anchor.unwrap_or(index);
            for row in &listing.entries[anchor.min(index)..=anchor.max(index)] {
                if !row.blocked && !contains(&next, &row.path) {
                    next.push(row.path.clone());
                }
            }
        } else if !row.blocked {
            if toggle && contains(&next, &path) {
                next.retain(|item| item != &path);
            } else {
                next.push(path.clone());
            }
        }
        if next.len() > MAX_SELECTED {
            return Err(TOO_MANY);
        }
        if !range {
            self.anchor = Some(index);
        }
        let repeated = !toggle && !range && self.navigation_selection.as_ref()
            .is_some_and(|(focused, _)| focused == &path);
        if repeated {
            return Ok(());
        }
        self.navigation_selection = if !toggle && !range && !row.blocked && !contains(&displaced, &path) {
            Some((path, displaced))
        } else {
            None
        };
        self.selected = next;
        Ok(())
    }

    fn add(&mut self, paths: impl IntoIterator<Item = PathBuf>) -> Result<(), &'static str> {
        let mut next = self.selected.clone();
        for path in paths {
            if !contains(&next, &path) {
                next.push(path);
            }
        }
        if next.len() > MAX_SELECTED {
            return Err(TOO_MANY);
        }
        self.promote_selection();
        self.blocked = None;
        self.selected = next;
        Ok(())
    }
}

#[derive(Clone)]
struct Picker {
    main: Weak<SearchWindow>,
    advanced: Weak<AdvancedConditionsWindow>,
    settings: Weak<SettingsWindow>,
    picker: Weak<ExclusionPickerWindow>,
    basket: Weak<ExclusionBasketWindow>,
    create: Weak<ExclusionNewFolderWindow>,
    session: Arc<Mutex<Session>>,
}

fn model<T: Clone + 'static>(rows: Vec<T>) -> ModelRc<T> {
    ModelRc::new(VecModel::from(rows))
}

fn path_text(path: &Path) -> SharedString {
    path.to_string_lossy().as_ref().into()
}

impl Picker {
    fn open(&self, source: PickerOwner) {
        let (Some(main), Some(advanced), Some(settings), Some(picker)) =
            (self.main.upgrade(), self.advanced.upgrade(), self.settings.upgrade(), self.picker.upgrade())
        else { return };
        let nested=source != PickerOwner::Main;
        if source != PickerOwner::Settings && (main.get_section() != 0 || main.get_scope_live() || main.get_scanning())
            || !main.get_ready() || main.get_busy()
            || main.get_index_running() || main.get_exit_pending() || main.get_exit_preparing()
            || main.get_owned_dialog_open() != nested
            || advanced.window().is_visible() != (source == PickerOwner::Advanced)
            || settings.window().is_visible() != (source == PickerOwner::Settings)
            || picker.window().is_visible()
        {
            return;
        }
        let (owner, original) = match source {
            PickerOwner::Main => (main.window(), main.global::<AdvancedDraft>().get_scan_excluded_locations()),
            PickerOwner::Advanced => (advanced.window(), advanced.global::<AdvancedDraft>().get_scan_excluded_locations()),
            PickerOwner::Settings => (settings.window(), settings.get_common_exclusion_draft()),
        };
        {
            let mut state = self.session.lock().unwrap();
            *state = Session {
                open: true,
                owner: source,
                original: original.into(),
                generation: state.generation.wrapping_add(1),
                cursors: vec![None],
                ..Session::default()
            };
        }
        picker.set_dark(main.get_dark());
        picker.set_caption(if source == PickerOwner::Settings { "选择公共不查位置" } else { "选择不扫描的位置" }.into());
        picker.set_ui_font(main.get_ui_font());
        picker.set_hidden(false);
        picker.set_address("".into());
        picker.set_active_row(-1);
        picker.set_pending(true);
        picker.window().set_size(LogicalSize::new(744., 501.));
        self.sync(&picker, "正在读取，请稍候。");
        main.set_owned_dialog_open(true);
        if let Err(error) = desktop_shell::show_window_owned_by(owner, owner, picker.window()) {
            self.session.lock().unwrap().open = false;
            main.set_owned_dialog_open(nested);
            main.set_status(format!("未打开选择不扫描的位置：{error}").into());
            return;
        }
        self.work(
            || {
                let drives = local_drives();
                let system_drive = std::env::var("SystemDrive").ok();
                let preferred = drives.iter().position(|path| {
                    system_drive.as_ref().is_some_and(|system| {
                        path.to_string_lossy().trim_end_matches('\\').eq_ignore_ascii_case(system)
                    })
                });
                let listing = preferred.and_then(|index| read_page(&drives[index], false, None).ok())
                    .or_else(|| drives.iter().find_map(|drive| read_page(drive, false, None).ok()));
                (drives, listing)
            },
            |link, picker, (drives, listing)| {
                link.session.lock().unwrap().drives = drives;
                picker.invoke_focus_listing();
                link.finish_read(picker, listing.ok_or("没有可用的本机磁盘位置。"), None, 0, true);
            },
        );
    }

    fn close(&self, accepted: Option<Vec<PathBuf>>) {
        let (Some(main), Some(advanced), Some(settings), Some(picker)) =
            (self.main.upgrade(), self.advanced.upgrade(), self.settings.upgrade(), self.picker.upgrade())
        else { return };
        let creating_folder = self.session.lock().unwrap().creating_folder;
        if accepted.is_none() && creating_folder
            && !desktop_shell::confirm_owned_yes_no(
                picker.window(),
                "新建文件夹",
                "文件夹正在创建，关闭窗口后操作可能仍会完成。是否关闭？",
            ).unwrap_or(false)
        {
            return;
        }
        let (source, original) = {
            let mut state = self.session.lock().unwrap();
            if !state.open || !picker.window().is_visible() {
                return;
            }
            state.open = false;
            (state.owner, state.original.clone())
        };
        if source == PickerOwner::Settings {
            self.close_basket();
            self.close_create();
            desktop_shell::hide_child_window(settings.window(), picker.window());
            settings.invoke_focus_common_exclusion_picker();
            if let Some(accepted) = accepted.filter(|_| settings.get_common_exclusion_draft().as_str() == original) {
                settings.invoke_stage_common_exclusions(model(accepted.iter().map(|path| path_text(path)).collect()));
            }
            crate::finish_deferred_session_notice(&main);
            return;
        }
        let nested = source == PickerOwner::Advanced;
        let (owner, fields) = if nested {
            (advanced.window(), advanced.global::<AdvancedDraft>())
        } else {
            (main.window(), main.global::<AdvancedDraft>())
        };
        if let Some(accepted) = accepted {
            if !main.get_exit_pending() && !main.get_exit_preparing() && main.get_section() == 0 && !main.get_scope_live()
                && advanced.window().is_visible() == nested
                && fields.get_scan_excluded_locations().as_str() == original
            {
                let text = crate::search_scope::draft_text(&accepted);
                fields.set_scan_excluded_locations(text.into());
            }
        }
        self.close_basket();
        self.close_create();
        desktop_shell::hide_child_window(owner, picker.window());
        main.set_owned_dialog_open(nested);
        fields.set_excluded_picker_focus(fields.get_excluded_picker_focus().wrapping_add(1));
        crate::finish_deferred_session_notice(&main);
    }

    fn work<T: Send + 'static>(
        &self,
        job: impl FnOnce() -> T + Send + 'static,
        done: impl FnOnce(&Self, &ExclusionPickerWindow, T) + Send + 'static,
    ) {
        let generation = {
            let mut state = self.session.lock().unwrap();
            state.generation = state.generation.wrapping_add(1);
            state.generation
        };
        let link = self.clone();
        std::thread::spawn(move || {
            let result = job();
            let _ = slint::invoke_from_event_loop(move || {
                let current = {
                    let state = link.session.lock().unwrap();
                    state.open && state.generation == generation
                };
                if current {
                    if let Some(picker) = link.picker.upgrade() {
                        picker.set_pending(false);
                        done(&link, &picker, result);
                    }
                }
            });
        });
    }

    fn sync(&self, picker: &ExclusionPickerWindow, message: &str) {
        let state = self.session.lock().unwrap();
        let rows: Vec<ExclusionPickerRow> = state.listing.as_ref().map(|listing| {
            listing.entries.iter().enumerate().map(|(index, row)| ExclusionPickerRow {
                name: if row.blocked { format!("{}（不可选择）", row.name).into() } else { row.name.as_str().into() },
                kind: if row.folder { "文件夹".into() } else { "快捷方式".into() },
                chosen: contains(&state.selected, &row.path) || state.blocked == Some(index),
                blocked: row.blocked,
            }).collect()
        }).unwrap_or_default();
        let current_rows = picker.get_rows();
        if current_rows.row_count() == rows.len() {
            for (index, row) in rows.into_iter().enumerate() {
                if current_rows.row_data(index).as_ref() != Some(&row) {
                    current_rows.set_row_data(index, row);
                }
            }
        } else {
            picker.set_rows(model(rows));
        }
        let current_disks = picker.get_disks();
        if current_disks.row_count() != state.drives.len()
            || !current_disks.iter().eq(state.drives.iter().map(|path| path_text(path)))
        {
            picker.set_disks(model(state.drives.iter().map(|path| path_text(path)).collect()));
        }
        picker.set_disk_index(state.listing.as_ref().and_then(|listing| {
            state.drives.iter().position(|path| listing.folder.starts_with(path))
        }).map_or(-1, |index| index as i32));
        picker.set_has_directory(state.listing.is_some());
        picker.set_has_parent(state.listing.as_ref().is_some_and(|listing| listing.folder.parent().is_some()));
        picker.set_has_next(state.listing.as_ref().is_some_and(|listing| listing.next.is_some()));
        picker.set_has_previous(state.page > 0);
        picker.set_requires_refresh(state.stale);
        picker.set_selected_count(state.selected.len() as i32);
        picker.set_status(if !message.is_empty() {
            message.into()
        } else if state.stale {
            STALE_PAGE.into()
        } else if state.selected.is_empty() {
            "".into()
        } else {
            format!("已选择 {} 项", state.selected.len()).into()
        });
    }

    fn current(&self, picker: &ExclusionPickerWindow) -> Option<PathBuf> {
        if picker.get_pending() {
            return None;
        }
        let state = self.session.lock().unwrap();
        let directory = &state.listing.as_ref()?.folder;
        if picker.get_address() != path_text(directory) {
            picker.set_status(ADDRESS_PENDING.into());
            return None;
        }
        Some(directory.clone())
    }

    fn finish_read(
        &self,
        picker: &ExclusionPickerWindow,
        result: Result<Listing, &'static str>,
        expected: Option<Fingerprint>,
        page: usize,
        update_address: bool,
    ) {
        let listing = match result {
            Ok(listing) if expected.is_none_or(|digest| digest == listing.fingerprint) => listing,
            Ok(_) => {
                self.session.lock().unwrap().stale = true;
                self.sync(picker, STALE_PAGE);
                return;
            }
            Err(error) => {
                self.sync(picker, error);
                return;
            }
        };
        if update_address {
            picker.set_address(path_text(&listing.folder));
        }
        {
            let mut state = self.session.lock().unwrap();
            state.listing = Some(listing);
            state.page = page;
            if page == 0 {
                state.cursors.truncate(1);
            }
            state.stale = false;
            state.anchor = None;
            state.blocked = None;
        }
        picker.set_active_row(-1);
        self.sync(picker, "");
        picker.invoke_reset_listing_scroll();
    }

    fn load(&self, path: PathBuf, update_address: bool) {
        let Some(picker) = self.picker.upgrade() else { return };
        {
            let mut state = self.session.lock().unwrap();
            if !state.open || picker.get_pending() {
                return;
            }
            state.before_navigation(&path);
        }
        let hidden = picker.get_hidden();
        picker.set_pending(true);
        self.sync(&picker, "正在读取，请稍候。");
        self.work(
            move || read_page(&path, hidden, None),
            move |link, picker, result| link.finish_read(picker, result, None, 0, update_address),
        );
    }

    fn page(&self, forward: bool) {
        let Some(picker) = self.picker.upgrade() else { return };
        let Some(path) = self.current(&picker) else { return };
        let (cursor, expected, page) = {
            let mut state = self.session.lock().unwrap();
            if state.stale {
                return;
            }
            let Some(list) = &state.listing else { return };
            let fingerprint = list.fingerprint;
            let page = if forward { state.page + 1 } else { state.page.saturating_sub(1) };
            if forward {
                let Some(cursor) = list.next.clone() else { return };
                state.cursors.truncate(page);
                state.cursors.push(Some(cursor));
            }
            state.promote_selection();
            (state.cursors[page].clone(), fingerprint, page)
        };
        let hidden = picker.get_hidden();
        picker.set_pending(true);
        self.sync(&picker, "正在读取，请稍候。");
        self.work(
            move || read_page(&path, hidden, cursor.as_ref()),
            move |link, picker, result| link.finish_read(picker, result, Some(expected), page, false),
        );
    }

    fn disk(&self, index: i32) {
        let path = self.session.lock().unwrap().drives.get(index as usize).cloned();
        if let Some(path) = path {
            self.load(path, true);
        }
    }

    fn address(&self) {
        let Some(picker) = self.picker.upgrade() else { return };
        let current = self.session.lock().unwrap().listing.as_ref().map(|listing| listing.folder.clone());
        if let Some(path) = local_address(picker.get_address().as_str(), current.as_deref()) {
            if shortcut::is_link(&path) {
                self.open_link(path);
            } else {
                self.load(path, true);
            }
        } else {
            picker.set_status("请选择本机磁盘中的文件夹。".into());
        }
    }

    fn parent(&self) {
        let Some(picker) = self.picker.upgrade() else { return };
        if let Some(path) = self.current(&picker).as_deref().and_then(Path::parent) {
            self.load(path.to_owned(), true);
        }
    }

    fn refresh(&self) {
        let current = self.session.lock().unwrap().listing.as_ref().map(|listing| listing.folder.clone());
        if let Some(path) = current {
            self.load(path, false);
        }
    }

    fn select(&self, index: i32, toggle: bool, range: bool) {
        let Some(picker) = self.picker.upgrade() else { return };
        if self.current(&picker).is_none() || picker.get_requires_refresh() {
            return;
        }
        let result = self.session.lock().unwrap().select(index as usize, toggle, range);
        picker.set_active_row(index);
        self.sync(&picker, result.err().unwrap_or(""));
        picker.invoke_reveal_listing_row();
    }

    fn select_all(&self) {
        let Some(picker) = self.picker.upgrade() else { return };
        if self.current(&picker).is_none() || picker.get_requires_refresh() {
            return;
        }
        let result = {
            let mut state = self.session.lock().unwrap();
            let rows = state.listing.iter().flat_map(|listing| &listing.entries)
                .filter(|entry| !entry.blocked).map(|entry| entry.path.clone()).collect::<Vec<_>>();
            state.add(rows)
        };
        self.sync(&picker, result.err().unwrap_or(""));
    }

    fn activate(&self, index: i32, from_mouse: bool) {
        let Some(picker) = self.picker.upgrade() else { return };
        if self.current(&picker).is_none() || picker.get_requires_refresh() {
            return;
        }
        let row = {
            let state = self.session.lock().unwrap();
            let Some(listing) = &state.listing else { return };
            if !from_mouse && listing.entries.iter().filter(|entry| contains(&state.selected, &entry.path)).count() != 1 {
                return;
            }
            listing.entries.get(index as usize).cloned()
        };
        if let Some(row) = row {
            if row.blocked {
                self.sync(&picker, INVALID_ENTRY);
            } else if row.folder {
                self.load(row.path, true);
            } else {
                self.open_link(row.path);
            }
        }
    }

    fn add_current(&self) {
        let Some(picker) = self.picker.upgrade() else { return };
        let Some(path) = self.current(&picker) else { return };
        if picker.get_requires_refresh() {
            return;
        }
        let result = self.session.lock().unwrap().add([path]);
        self.sync(&picker, result.err().unwrap_or(""));
    }

    fn clear(&self) {
        let Some(picker) = self.picker.upgrade() else { return };
        if picker.get_pending() { return; }
        {
            let mut state = self.session.lock().unwrap();
            state.selected.clear();
            state.promote_selection();
            state.blocked = None;
        }
        self.sync(&picker, "");
        self.sync_basket();
    }

    fn confirm(&self) {
        let Some(picker) = self.picker.upgrade() else { return };
        let Some(current) = self.current(&picker) else { return };
        if picker.get_requires_refresh() { return; }
        let mut paths = {
            let state = self.session.lock().unwrap();
            if state.blocked.is_some() {
                self.sync_error(&picker, INVALID_ENTRY);
                return;
            }
            state.selected.clone()
        };
        if paths.is_empty() {
            paths.push(current);
        }
        self.validate_choices(&picker, paths);
    }

    fn validate_choices(&self, picker: &ExclusionPickerWindow, paths: Vec<PathBuf>) {
        self.resolve(picker, Intent::Confirm(paths));
    }

    fn open_link(&self, path: PathBuf) {
        let Some(picker) = self.picker.upgrade() else { return };
        if !picker.get_pending() {
            self.resolve(&picker, Intent::Navigate(path));
        }
    }

    fn resolve(&self, picker: &ExclusionPickerWindow, intent: Intent) {
        let paths = intent.paths().to_vec();
        picker.set_pending(true);
        self.sync(picker, "正在确认位置，请稍候。");
        self.work(
            move || shortcut::resolve(&paths),
            move |link, picker, result| {
                match result {
                    Err(error) => {
                        if let Intent::Navigate(path) = &intent {
                            link.session.lock().unwrap().before_navigation(path);
                        }
                        link.sync(picker, error);
                    }
                    Ok(resolution) if resolution.links.iter().any(|link| link.consent) => {
                        link.session.lock().unwrap().proposed = Some(Proposal { intent, resolution, approved: 0 });
                        link.prompt_next(picker);
                    }
                    Ok(resolution) => link.apply_resolution(picker, intent, resolution),
                }
            },
        );
    }

    fn prompt_next(&self, picker: &ExclusionPickerWindow) {
        let Some(create) = self.create.upgrade() else { return };
        let candidate = {
            let mut state = self.session.lock().unwrap();
            let Some(proposal) = state.proposed.as_ref() else { return };
            if let Some(candidate) = proposal.resolution.links.iter().filter(|link| link.consent).nth(proposal.approved) {
                Some((path_text(&candidate.source), path_text(&candidate.target)))
            } else {
                let proposal = state.proposed.take().expect("same proposal");
                drop(state);
                self.close_create();
                let paths = proposal.intent.paths().to_vec();
                picker.set_pending(true);
                self.work(
                    move || shortcut::resolve(&paths),
                    move |link, picker, result| {
                        if result.as_ref().is_ok_and(|current| current == &proposal.resolution) {
                            link.apply_resolution(picker, proposal.intent, proposal.resolution);
                        } else {
                            link.sync(picker, "快捷方式或目标已变化，请重新选择。");
                        }
                    },
                );
                return;
            }
        };
        let Some((source, target)) = candidate else { return };
        create.set_dark(picker.get_dark());
        create.set_ui_font(picker.get_ui_font());
        create.set_shortcut_source(source);
        create.set_shortcut_target(target);
        create.window().set_size(LogicalSize::new(540., 204.));
        if !create.window().is_visible()
            && desktop_shell::show_window_owned_by(picker.window(), picker.window(), create.window()).is_err()
        {
            self.session.lock().unwrap().proposed = None;
            self.sync(picker, "无法确认快捷方式目标。");
            return;
        }
        create.invoke_focus_input();
    }

    fn apply_resolution(&self, picker: &ExclusionPickerWindow, intent: Intent, resolution: shortcut::Resolution) {
        match intent {
            Intent::Navigate(path) => {
                self.session.lock().unwrap().before_navigation(&path);
                if let Some(target) = resolution.folders.into_iter().next() {
                    self.load(target, true);
                } else {
                    self.sync(picker, "所选快捷方式指向文件，请选择文件夹。");
                }
            }
            Intent::Confirm(_) if !resolution.skipped.is_empty() => {
                let mut state = self.session.lock().unwrap();
                state.selected.retain(|path| !contains(&resolution.skipped, path));
                state.promote_selection();
                drop(state);
                if resolution.folders.is_empty() {
                    self.sync(picker, "所选快捷方式指向文件，请选择文件夹。");
                } else {
                    self.sync(picker, &format!("已移除 {} 个指向文件的快捷方式，请再次确认。", resolution.skipped.len()));
                }
            }
            Intent::Confirm(_) => {
                let text = crate::search_scope::draft_text(&resolution.folders);
                if crate::search_scope::validate_location_text(&text).is_err() {
                    self.sync(picker, "目录列表过大，请减少选中项目。");
                    return;
                }
                self.close(Some(resolution.folders));
            }
        }
    }

    fn sync_error(&self, picker: &ExclusionPickerWindow, message: &str) {
        picker.set_status(message.into());
    }

    fn show_basket(&self) {
        let (Some(picker), Some(basket)) = (self.picker.upgrade(), self.basket.upgrade()) else { return };
        if !picker.window().is_visible() || picker.get_pending() || basket.window().is_visible() { return; }
        self.session.lock().unwrap().promote_selection();
        basket.set_dark(picker.get_dark());
        basket.set_ui_font(picker.get_ui_font());
        basket.set_active_row(-1);
        basket.window().set_size(LogicalSize::new(584., 301.));
        self.sync_basket();
        match desktop_shell::show_window_owned_by(picker.window(), picker.window(), basket.window()) {
            Ok(()) => basket.invoke_focus_listing(),
            Err(_) => self.sync_error(&picker, "无法打开已选项目。"),
        }
    }

    fn sync_basket(&self) {
        let Some(basket) = self.basket.upgrade() else { return };
        let state = self.session.lock().unwrap();
        basket.set_paths(model(state.selected.iter().map(|path| path_text(path)).collect()));
        if basket.get_active_row() >= state.selected.len() as i32 {
            basket.set_active_row(state.selected.len() as i32 - 1);
        }
    }

    fn remove(&self, index: i32) {
        let Some(picker) = self.picker.upgrade() else { return };
        {
            let mut state = self.session.lock().unwrap();
            if index < 0 || index as usize >= state.selected.len() { return; }
            state.selected.remove(index as usize);
            state.promote_selection();
        }
        self.sync(&picker, "");
        self.sync_basket();
    }

    fn close_basket(&self) {
        let (Some(picker), Some(basket)) = (self.picker.upgrade(), self.basket.upgrade()) else { return };
        if basket.window().is_visible() {
            desktop_shell::hide_child_window(picker.window(), basket.window());
            picker.invoke_focus_basket_button();
        }
    }

    fn show_create(&self) {
        let (Some(picker), Some(create)) = (self.picker.upgrade(), self.create.upgrade()) else { return };
        if create.window().is_visible() || self.current(&picker).is_none() { return; }
        create.set_dark(picker.get_dark());
        create.set_ui_font(picker.get_ui_font());
        create.set_folder_name("".into());
        create.set_shortcut_source("".into());
        create.set_shortcut_target("".into());
        create.window().set_size(LogicalSize::new(346., 146.));
        match desktop_shell::show_window_owned_by(picker.window(), picker.window(), create.window()) {
            Ok(()) => create.invoke_focus_input(),
            Err(_) => self.sync_error(&picker, "无法打开新建文件夹。"),
        }
    }

    fn close_create(&self) {
        let (Some(picker), Some(create)) = (self.picker.upgrade(), self.create.upgrade()) else { return };
        if create.window().is_visible() {
            desktop_shell::hide_child_window(picker.window(), create.window());
        }
    }

    fn cancel_create(&self) {
        let Some(picker) = self.picker.upgrade() else { return };
        let proposal = self.session.lock().unwrap().proposed.take();
        self.close_create();
        if let Some(Proposal { intent, .. }) = proposal {
            if let Intent::Navigate(path) = intent {
                self.session.lock().unwrap().before_navigation(&path);
            }
            self.sync(&picker, "已取消使用快捷方式。");
        }
    }

    fn confirm_create(&self) {
        let (Some(picker), Some(create)) = (self.picker.upgrade(), self.create.upgrade()) else { return };
        let proposed = {
            let mut state = self.session.lock().unwrap();
            if let Some(proposal) = state.proposed.as_mut() {
                proposal.approved += 1;
                true
            } else {
                false
            }
        };
        if proposed {
            self.prompt_next(&picker);
            return;
        }
        let Some(path) = self.current(&picker) else { return };
        let name = create.get_folder_name().to_string();
        self.close_create();
        if !valid_folder_name(&name) {
            self.sync(&picker, "无法新建文件夹，请检查名称或权限。");
            return;
        }
        self.session.lock().unwrap().creating_folder = true;
        picker.set_pending(true);
        self.sync(&picker, "正在新建文件夹，请稍候。");
        self.work(
            move || with_scan_directory(&path, |folder| fs::create_dir(folder.join(name))).is_ok_and(|created| created.is_ok()),
            |link, picker, created| {
                link.session.lock().unwrap().creating_folder = false;
                if created {
                    link.refresh();
                } else {
                    link.sync(picker, "无法新建文件夹，请检查名称或权限。");
                }
            },
        );
    }
}

pub(super) fn valid_folder_name(name: &str) -> bool {
    if name.trim().is_empty() || name.ends_with(['.', ' ']) || name.chars().any(|c| {
        c < ' ' || matches!(c, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*')
    }) {
        return false;
    }
    let base = name.split('.').next().unwrap_or_default().trim_end().to_ascii_uppercase();
    if matches!(base.as_str(), "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$") {
        return false;
    }
    !["COM", "LPT"].iter().any(|prefix| {
        base.strip_prefix(prefix).is_some_and(|tail| {
            matches!(tail, "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³")
        })
    })
}

pub(super) fn compose(event: &WindowEvent) -> Option<bool> {
    match event {
        WindowEvent::Ime(Ime::Preedit(text, _)) => Some(!text.is_empty()),
        WindowEvent::Ime(Ime::Commit(_) | Ime::Disabled) | WindowEvent::Focused(false) => Some(false),
        _ => None,
    }
}

pub(super) fn wire(
    main: &SearchWindow,
    advanced: &AdvancedConditionsWindow,
    settings: &SettingsWindow,
    picker: &ExclusionPickerWindow,
    basket: &ExclusionBasketWindow,
    create: &ExclusionNewFolderWindow,
) {
    for window in [picker.window(), basket.window(), create.window()] {
        let _ = window.has_winit_window();
        desktop_shell::track_window_icons(window);
    }
    let link = Picker {
        main: main.as_weak(),
        advanced: advanced.as_weak(),
        settings: settings.as_weak(),
        picker: picker.as_weak(),
        basket: basket.as_weak(),
        create: create.as_weak(),
        session: Arc::new(Mutex::new(Session::default())),
    };
    let open = link.clone();
    main.global::<AdvancedDraft>().on_pick_excluded_locations(move || open.open(PickerOwner::Main));
    let open = link.clone();
    advanced.global::<AdvancedDraft>().on_pick_excluded_locations(move || open.open(PickerOwner::Advanced));
    let open = link.clone();
    settings.on_pick_common_exclusions(move || open.open(PickerOwner::Settings));

    let view = picker.as_weak();
    picker.window().on_winit_window_event(move |_, event| {
        if let (Some(view), Some(value)) = (view.upgrade(), compose(event)) {
            view.set_composing(value);
        }
        EventResult::Propagate
    });
    let view = create.as_weak();
    create.window().on_winit_window_event(move |_, event| {
        if let (Some(view), Some(value)) = (view.upgrade(), compose(event)) {
            view.set_composing(value);
        }
        EventResult::Propagate
    });

    let action = link.clone();
    picker.on_pick_drive(move |index| action.disk(index));
    let action = link.clone();
    picker.on_submit_address(move || action.address());
    let action = link.clone();
    picker.on_go_parent(move || action.parent());
    let action = link.clone();
    picker.on_refresh(move || action.refresh());
    let action = link.clone();
    picker.on_change_page(move |forward| action.page(forward));
    let action = link.clone();
    picker.on_choose_row(move |index, toggle, range| action.select(index, toggle, range));
    let action = link.clone();
    picker.on_choose_all(move || action.select_all());
    let action = link.clone();
    picker.on_activate_row(move |index, mouse| action.activate(index, mouse));
    let action = link.clone();
    picker.on_add_current(move || action.add_current());
    let action = link.clone();
    picker.on_show_basket(move || action.show_basket());
    let action = link.clone();
    picker.on_clear_selection(move || action.clear());
    let action = link.clone();
    picker.on_show_create(move || action.show_create());
    let action = link.clone();
    picker.on_confirm(move || action.confirm());
    let action = link.clone();
    picker.on_cancel(move || action.close(None));
    let action = link.clone();
    picker.window().on_close_requested(move || {
        if let Some(picker) = action.picker.upgrade() {
            picker.invoke_cancel();
        }
        CloseRequestResponse::KeepWindowShown
    });

    let action = link.clone();
    basket.on_remove(move |index| action.remove(index));
    let action = link.clone();
    basket.on_finish(move || action.close_basket());
    let view = basket.as_weak();
    basket.window().on_close_requested(move || {
        if let Some(basket) = view.upgrade() {
            basket.invoke_finish();
        }
        CloseRequestResponse::KeepWindowShown
    });

    let action = link.clone();
    create.on_confirm(move || action.confirm_create());
    create.on_cancel(move || link.cancel_create());
    let view = create.as_weak();
    create.window().on_close_requested(move || {
        if let Some(create) = view.upgrade() {
            create.invoke_cancel();
        }
        CloseRequestResponse::KeepWindowShown
    });
}

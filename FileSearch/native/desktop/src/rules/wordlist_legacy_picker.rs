use crate::exclusion_picker::{
    BrowseMode, Entry, Fingerprint, Listing, browse_page, compose, local_address, local_drives, valid_folder_name,
};
use crate::{
    ExclusionNewFolderWindow, ExclusionPickerRow, ExclusionPickerWindow, Result, ResultOpenWithWindow, RuleWordListEditorWindow, SearchWindow,
    WordListExamplesWindow, WordListSelectionExportWindow, desktop_shell, folder_picker, package_entry, profile_copy, require,
    result_export, result_open_with, rule_source, search_scope::Policy,
};
use slint::winit_030::{EventResult, WinitWindowAccessor, winit::platform::windows::WindowExtWindows};
use slint::{CloseRequestResponse, ComponentHandle, LogicalSize, Model, ModelRc, SharedString, VecModel, Weak};
use std::fs;
use std::os::windows::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

pub(super) fn checked_file(path: &Path, root: &Path, policy: &Policy) -> Result<PathBuf> {
    if !policy.preview() {
        return rule_source::import_path(root, path.to_str().ok_or("文件名无效")?, policy);
    }
    let path = policy.check_location(path)?;
    let info = package_entry::plain(&path)?;
    require(info.is_file() && info.file_attributes() & (0x1000 | 0x40000 | 0x400000) == 0,
        "请选择本机可读取的普通设置文件。")?;
    Ok(path)
}

#[derive(Default)]
struct Session {
    generation: u64,
    drives: Vec<PathBuf>,
    listing: Option<Listing>,
    cursors: Vec<Entry>,
    page: usize,
    manual_name: bool,
    creating_folder: bool,
    collection: bool,
    program: Option<ProgramOwner>,
    result_folder_revision: Option<String>,
}

#[derive(Clone, Copy)]
enum ProgramOwner { Results, Applications, EditorSettings }

enum ResultDestination {
    Copy(PathBuf),
    Export { directory: PathBuf, extension: SharedString, filter: SharedString },
    FilterFolder { directory: PathBuf, revision: String },
}

#[derive(Clone)]
struct Picker {
    main: Weak<SearchWindow>,
    applications: Weak<ResultOpenWithWindow>,
    external_editor: Weak<super::ExternalEditorWindow>,
    editor: Weak<RuleWordListEditorWindow>,
    export: Weak<WordListSelectionExportWindow>,
    examples: Weak<WordListExamplesWindow>,
    view: Weak<ExclusionPickerWindow>,
    create: Weak<ExclusionNewFolderWindow>,
    policy: Arc<Policy>,
    root: PathBuf,
    session: Arc<Mutex<Session>>,
}

impl Picker {
    fn open(&self) {
        let (Some(editor), Some(view)) = (self.editor.upgrade(), self.view.upgrade()) else { return };
        if !editor.window().is_visible() || editor.get_busy() || view.window().is_visible()
            || (!editor.get_name_source() && !editor.get_settings().legacy_options_visible) { return; }
        self.show(&view, editor.window(), editor.get_dark(), editor.get_ui_font(), false, false, "".into(), "".into(), None, None);
    }

    fn open_save(&self, title: SharedString, filename: SharedString) {
        let Some(export) = self.export.upgrade().filter(|export|export.window().is_visible()) else { return };
        let Some(view) = self.view.upgrade().filter(|view|!view.window().is_visible()) else {
            export.invoke_path_error("无法打开词表保存位置选择窗口。".into());
            return;
        };
        self.show(&view, export.window(), export.get_dark(), export.get_ui_font(), false, false, title, filename, None, None);
    }

    fn open_example(&self, save: bool) {
        let (Some(editor), Some(view)) = (self.editor.upgrade(), self.view.upgrade()) else { return };
        if !editor.window().is_visible() || !editor.get_trial_open() || view.window().is_visible() {
            editor.invoke_trial_example_file_selected("".into(), "无法打开正反例文件选择窗口。".into());
            return;
        }
        let (title, filename) = if save { ("另存本条正反例", "词表正反例.json") } else { ("", "") };
        self.show(&view, editor.window(), editor.get_dark(), editor.get_ui_font(), true, false, title.into(), filename.into(), None, None);
    }

    fn open_collection_file(&self, save: bool) {
        let (Some(examples), Some(view)) = (self.examples.upgrade(), self.view.upgrade()) else { return };
        if !examples.window().is_visible() || view.window().is_visible() {
            examples.invoke_path_result("".into(), "无法打开正反例文件选择窗口。".into());
            return;
        }
        let (title, filename) = if save { ("另存本条正反例", "词表正反例.json") } else { ("", "") };
        self.show(&view, examples.window(), examples.get_dark(), examples.get_ui_font(), true, true, title.into(), filename.into(), None, None);
    }

    fn open_program(&self, owner: ProgramOwner) {
        let (Some(main), Some(applications), Some(external_editor), Some(view)) =
            (self.main.upgrade(), self.applications.upgrade(), self.external_editor.upgrade(), self.view.upgrade()) else { return; };
        if view.window().is_visible() { return; }
        let owner_window = match owner {
            ProgramOwner::Results => main.window(),
            ProgramOwner::Applications => applications.window(),
            ProgramOwner::EditorSettings => external_editor.window(),
        };
        if !owner_window.is_visible() || !desktop_shell::accepts_input(owner_window) { return; }
        self.show(&view, owner_window, main.get_dark(), main.get_ui_font(), false, false, "".into(), "".into(), Some(owner), None);
    }

    fn open_result_copy(&self, directory: SharedString, filename: SharedString) {
        let Some(main) = self.main.upgrade() else { return };
        let Some(view) = self.view.upgrade().filter(|view| !view.window().is_visible()) else {
            main.invoke_result_copy_path("".into(), "无法打开另存副本窗口。".into());
            return;
        };
        if !main.get_owned_dialog_open() { return; }
        self.show(&view, main.window(), main.get_dark(), main.get_ui_font(), false, false,
            "另存副本".into(), filename, None, Some(ResultDestination::Copy(PathBuf::from(directory.as_str()))));
    }

    fn open_result_export(&self, directory: SharedString, title: SharedString, filename: SharedString,
        extension: SharedString, filter: SharedString) {
        let Some(main) = self.main.upgrade() else { return };
        let Some(view) = self.view.upgrade().filter(|view| !view.window().is_visible()) else {
            main.invoke_result_export_target("".into(), "无法打开导出位置选择窗口。".into());
            return;
        };
        if !main.get_owned_dialog_open() { return; }
        self.show(&view, main.window(), main.get_dark(), main.get_ui_font(), false, false, title, filename,
            None, Some(ResultDestination::Export { directory: PathBuf::from(directory.as_str()), extension, filter }));
    }

    fn open_result_folder_filter(&self) {
        let Some(main)=self.main.upgrade() else {return};
        let Some(view)=self.view.upgrade().filter(|view|!view.window().is_visible()) else {return};
        if !main.get_ready() || main.get_busy() || main.get_section()!=0 || main.get_result_applied_view()!=1
            || main.get_page_revision().is_empty() || main.get_owned_dialog_open() {return;}
        let revision=main.get_page_revision().to_string();
        let directory=std::env::var_os("SystemDrive").map(|drive|PathBuf::from(format!("{}\\",drive.to_string_lossy())))
            .unwrap_or_else(||PathBuf::from(r"C:\"));
        main.set_owned_dialog_open(true);
        self.show(&view,main.window(),main.get_dark(),main.get_ui_font(),false,false,
            "选择结果文件夹".into(),"".into(),None,Some(ResultDestination::FilterFolder {directory,revision}));
    }

    fn browse_mode(view: &ExclusionPickerWindow) -> BrowseMode {
        if view.get_program_mode() { BrowseMode::Program }
        else if view.get_export_folder() { BrowseMode::Folders }
        else if view.get_export_mode() { BrowseMode::Extension(view.get_export_extension().to_string()) }
        else if view.get_result_copy_mode() { BrowseMode::Files }
        else if view.get_example_file() { BrowseMode::Json }
        else if !view.get_save_title().is_empty() { BrowseMode::Text }
        else if view.get_file_filter() == 0 { BrowseMode::Xml }
        else { BrowseMode::Files }
    }

    fn show(&self, view: &ExclusionPickerWindow, owner: &slint::Window, dark: bool, font: SharedString,
        example_file: bool, collection: bool, save_title: SharedString, filename: SharedString,
        program: Option<ProgramOwner>, destination: Option<ResultDestination>) {
        let saving = !save_title.is_empty();
        {
            let mut state = self.session.lock().unwrap();
            let result_folder_revision=match &destination {Some(ResultDestination::FilterFolder {revision,..})=>Some(revision.clone()),_=>None};
            *state = Session { generation: state.generation, collection, program, result_folder_revision, ..Session::default() };
        }
        view.set_dark(dark);
        view.set_ui_font(font);
        view.set_program_mode(program.is_some());
        view.set_result_copy_mode(destination.is_some());
        view.set_export_mode(matches!(&destination, Some(ResultDestination::Export { .. } | ResultDestination::FilterFolder { .. })));
        let preferred_directory = match destination {
            Some(ResultDestination::Copy(directory)) => Some(directory),
            Some(ResultDestination::Export { directory, extension, filter }) => {
                view.set_export_extension(extension);
                view.set_export_filter(filter);
                Some(directory)
            }
            Some(ResultDestination::FilterFolder {directory,..})=>{
                view.set_export_extension("".into());view.set_export_filter("".into());Some(directory)
            }
            None => None,
        };
        view.set_example_file(example_file);
        view.set_save_title(save_title);
        view.set_active_row(-1);
        view.set_address("".into());
        view.set_file_name(filename);
        view.set_hidden(false);
        view.set_file_filter(0);
        view.set_disks(ModelRc::default());
        view.set_rows(ModelRc::default());
        view.set_has_directory(false);
        view.set_has_parent(false);
        view.set_has_previous(false);
        view.set_has_next(false);
        view.set_requires_refresh(false);
        view.window().set_size(LogicalSize::new(744., 501.));
        let shown = if preferred_directory.is_some() {
            desktop_shell::show_window_owned_by_rounded(owner, owner, view.window())
        } else {
            desktop_shell::show_window_owned_by(owner, owner, view.window())
        };
        if let Err(error) = shown {
            if self.session.lock().unwrap().result_folder_revision.is_some() {
                if let Some(main)=self.main.upgrade() {main.set_owned_dialog_open(false);main.set_status(format!("无法打开文件夹选择器：{error}").into());}
            } else if let Some(program) = program {
                self.program_reply(program, "".into(), error.to_string().into());
            } else if view.get_export_mode() {
                if let Some(main) = self.main.upgrade() { main.invoke_result_export_target("".into(), error.to_string().into()); }
            } else if preferred_directory.is_some() {
                if let Some(main) = self.main.upgrade() { main.invoke_result_copy_path("".into(), error.to_string().into()); }
            } else if collection {
                if let Some(examples) = self.examples.upgrade() { examples.invoke_path_result("".into(), error.to_string().into()); }
            } else if example_file {
                if let Some(editor) = self.editor.upgrade() { editor.invoke_trial_example_file_selected("".into(), error.to_string().into()); }
            } else if saving {
                if let Some(export) = self.export.upgrade() { export.invoke_path_error(error.to_string().into()); }
            } else if let Some(editor) = self.editor.upgrade() { editor.set_status(error.to_string().into()); }
            return;
        }
        view.invoke_focus_listing();
        let (root, policy) = (self.root.clone(), self.policy.clone());
        let mode = Self::browse_mode(view);
        self.work(view, move || {
            let drives = local_drives();
            let system = std::env::var("SystemDrive").ok().map(|drive| PathBuf::from(format!("{drive}\\")));
            let preferred = if preferred_directory.is_some() { preferred_directory }
                else if program.is_some() { std::env::var_os("ProgramFiles").map(PathBuf::from) }
                else if saving { (if policy.preview() { folder_picker::documents_dir() } else { result_export::qa_directory(&root) }).ok() }
                else { None };
            let first = system.as_ref().filter(|drive| drives.contains(drive)).or_else(|| drives.first());
            let listing = preferred.as_deref().and_then(|path| browse_page(path, false, None, &mode).ok()).map(Ok)
                .unwrap_or_else(|| first.ok_or("没有可用的磁盘。").and_then(|path| browse_page(path, false, None, &mode)));
            (drives, listing)
        }, |link, view, (drives, listing)| {
            view.set_disks(ModelRc::new(VecModel::from(drives.iter().map(|path| path.to_string_lossy().as_ref().into()).collect::<Vec<_>>())));
            link.session.lock().unwrap().drives = drives;
            link.show_listing(view, listing, None, 0);
        });
    }

    fn work<T: Send + 'static>(
        &self, view: &ExclusionPickerWindow, run: impl FnOnce() -> T + Send + 'static,
        done: impl FnOnce(Self, &ExclusionPickerWindow, T) + Send + 'static,
    ) {
        let generation = {
            let mut state = self.session.lock().unwrap();
            state.generation = state.generation.wrapping_add(1);
            state.generation
        };
        view.set_pending(true);
        view.set_status("正在读取，请稍候。".into());
        let link = self.clone();
        std::thread::spawn(move || {
            let result = run();
            let _ = slint::invoke_from_event_loop(move || {
                let Some(view) = link.view.upgrade() else { return };
                if !view.window().is_visible() || link.session.lock().unwrap().generation != generation { return; }
                view.set_pending(false);
                done(link, &view, result);
            });
        });
    }

    fn current(&self, view: &ExclusionPickerWindow) -> Option<PathBuf> {
        if view.get_pending() { return None; }
        let directory = self.session.lock().unwrap().listing.as_ref()?.folder.clone();
        if view.get_address().as_str() != directory.to_string_lossy() {
            view.set_status("请先按回车确认位置。".into());
            return None;
        }
        Some(directory)
    }

    fn show_listing(&self, view: &ExclusionPickerWindow, result: std::result::Result<Listing, &'static str>,
        expected: Option<Fingerprint>, page: usize,
    ) {
        let listing = match result {
            Ok(listing) if expected.is_none_or(|fingerprint| fingerprint == listing.fingerprint) => listing,
            Ok(_) => {
                view.set_requires_refresh(true);
                view.set_status("文件夹内容已变化，请刷新后重新查看。".into());
                return;
            }
            Err(error) => { view.set_status(error.into()); return; }
        };
        let mut state = self.session.lock().unwrap();
        if view.get_save_title().is_empty() {
            if state.manual_name {
                if let Some(previous) = &state.listing {
                    if previous.folder != listing.folder {
                        if let Some(path) = local_address(&view.get_file_name(), Some(&previous.folder)) {
                            view.set_file_name(path.to_string_lossy().as_ref().into());
                        }
                    }
                }
            } else {
                view.set_file_name("".into());
            }
        }
        if page == 0 { state.cursors.clear(); }
        state.page = page;
        view.set_address(listing.folder.to_string_lossy().as_ref().into());
        view.set_disk_index(state.drives.iter().position(|path| listing.folder.starts_with(path)).map_or(-1, |index| index as i32));
        view.set_has_directory(true);
        view.set_has_parent(listing.folder.parent().is_some());
        view.set_has_previous(page > 0);
        view.set_has_next(listing.next.is_some());
        view.set_requires_refresh(false);
        view.set_active_row(-1);
        view.set_rows(ModelRc::new(VecModel::from(listing.entries.iter().map(|entry| ExclusionPickerRow {
            name: entry.name.as_str().into(),
            kind: if entry.folder { "文件夹".into() } else { "文件".into() },
            chosen: false, blocked: entry.blocked,
        }).collect::<Vec<_>>())));
        view.invoke_reset_listing_scroll();
        view.set_status("".into());
        state.listing = Some(listing);
    }

    fn load(&self, view: &ExclusionPickerWindow, path: PathBuf, cursor: Option<Entry>, expected: Option<Fingerprint>, page: usize) {
        if view.get_pending() { return; }
        let mode = Self::browse_mode(view);
        let hidden = view.get_hidden();
        self.work(view, move || browse_page(&path, hidden, cursor.as_ref(), &mode),
            move |link, view, listing| link.show_listing(view, listing, expected, page));
    }

    fn refresh(&self, view: &ExclusionPickerWindow) {
        let path = self.session.lock().unwrap().listing.as_ref().map(|listing| listing.folder.clone());
        if let Some(path) = path { self.load(view, path, None, None, 0); }
    }

    fn page(&self, view: &ExclusionPickerWindow, forward: bool) {
        let Some(path) = self.current(view) else { return };
        let (cursor, expected, page) = {
            let mut state = self.session.lock().unwrap();
            let Some(listing) = &state.listing else { return };
            let fingerprint = listing.fingerprint;
            let page = if forward { state.page + 1 } else { state.page.saturating_sub(1) };
            if forward {
                let Some(cursor) = listing.next.clone() else { return };
                state.cursors.truncate(page - 1);
                state.cursors.push(cursor);
            }
            (page.checked_sub(1).and_then(|index| state.cursors.get(index)).cloned(), Some(fingerprint), page)
        };
        self.load(view, path, cursor, expected, page);
    }

    fn row(&self, index: i32) -> Option<Entry> {
        self.session.lock().unwrap().listing.as_ref()?.entries.get(index as usize).cloned()
    }

    fn select(&self, view: &ExclusionPickerWindow, index: i32) {
        if self.current(view).is_none() { return; }
        let Some(entry) = self.row(index) else { return };
        if entry.blocked {
            view.set_status("所选项目无法使用，请重新选择。".into());
            return;
        }
        let rows = view.get_rows();
        for (line, chosen) in [(view.get_active_row(), false), (index, true)] {
            if let Some(mut row) = rows.row_data(line as usize) {
                row.chosen = chosen;
                rows.set_row_data(line as usize, row);
            }
        }
        view.set_active_row(index);
        if !entry.folder { view.set_file_name(entry.name.as_str().into()); }
        else if view.get_save_title().is_empty() { view.set_file_name("".into()); }
        self.session.lock().unwrap().manual_name = false;
        view.set_status("".into());
        view.invoke_reveal_listing_row();
    }

    fn confirm(&self, view: &ExclusionPickerWindow, index: i32) {
        let Some(directory) = self.current(view) else { return };
        let text = view.get_file_name();
        let selected = self.row(index).filter(|entry| !entry.blocked);
        if view.get_export_folder() {
            let parent = selected.map_or(directory, |entry| entry.path);
            self.close_with_path(parent.to_string_lossy().as_ref().into());
            return;
        }
        if !view.get_save_title().is_empty() {
            if let Some(entry) = selected.filter(|entry| entry.folder) {
                self.load(view, entry.path, None, None, 0);
                return;
            }
            let valid_name = if view.get_export_mode() {
                text.rsplit(['/', '\\']).next().is_some_and(valid_folder_name)
            } else {
                !text.ends_with(['/', '\\'])
            };
            let Some(mut path) = local_address(text.as_str(), Some(&directory)).filter(|_| valid_name) else {
                view.set_status("无法使用该文件名或位置，请检查后重试。".into());
                return;
            };
            if path.extension().is_none() {
                if view.get_export_mode() {
                    path.set_extension(view.get_export_extension().as_str());
                } else if !view.get_result_copy_mode() {
                    path.set_extension(if view.get_example_file() { "json" } else { "txt" });
                }
            }
            let root = self.root.clone();
            let policy = self.policy.clone();
            self.work(view, move || {
                let folder = path.parent()?;
                let allowed = if policy.preview() { policy.check_local(folder).is_ok() }
                    else { result_export::qa_directory(&root).is_ok_and(|directory| folder == directory) };
                (allowed && !path.is_dir()).then_some(path)
            }, |link, view, file| match file {
                Some(path) => link.close_with_path(path.to_string_lossy().as_ref().into()),
                None => view.set_status("无法使用该文件名或位置，请检查后重试。".into()),
            });
            return;
        }
        if text.trim().is_empty() {
            if let Some(entry) = selected.filter(|entry| entry.folder) {
                self.load(view, entry.path, None, None, 0);
            } else {
                view.set_status(if view.get_program_mode() { "请选择本机的应用程序（.exe）。" }
                    else if view.get_example_file() { "请选择一个正反例文件。" } else { "请选择一个设置文件。" }.into());
            }
            return;
        }
        let Some(path) = local_address(text.as_str(), Some(&directory)) else {
            view.set_status("文件名无效，请检查后重试。".into());
            return;
        };
        let policy = self.policy.clone();
        let root = self.root.clone();
        let program = view.get_program_mode();
        self.work(view, move || {
            if program { result_open_with::checked_program(&path) } else { checked_file(&path, &root, &policy) }
                .map_err(|error| error.to_string())
        }, |link, view, file| {
            match file {
                Ok(path) => link.close_with_path(path.to_string_lossy().as_ref().into()),
                Err(error) => view.set_status(error.into()),
            }
        });
    }

    fn close(&self) {
        self.close_with_path("".into());
    }

    fn program_reply(&self, owner: ProgramOwner, path: SharedString, error: SharedString) {
        match owner {
            ProgramOwner::Results | ProgramOwner::Applications => {
                if let Some(main) = self.main.upgrade() { main.invoke_result_program_selected(path, error); }
            }
            ProgramOwner::EditorSettings => {
                let Some(editor) = self.external_editor.upgrade().filter(|editor| editor.window().is_visible()) else { return; };
                if !path.is_empty() { editor.set_program(path); }
                if !error.is_empty() { desktop_shell::warn_owned(editor.window(), "选择程序", error.as_str()); }
                editor.invoke_focus_browse();
            }
        }
    }

    fn close_with_path(&self, path: SharedString) {
        let Some(view) = self.view.upgrade().filter(|view| view.window().is_visible()) else { return };
        let (collection, program, result_folder_revision) = {
            let state = self.session.lock().unwrap();
            if state.creating_folder { return; }
            (state.collection, state.program, state.result_folder_revision.clone())
        };
        if let Some(revision)=result_folder_revision {
            if let Some(main)=self.main.upgrade() {
                desktop_shell::hide_child_window(main.window(),view.window());
                main.set_owned_dialog_open(false);
                if !path.is_empty() {main.invoke_result_folder_selected(path,revision.into());}
                crate::finish_deferred_session_notice(&main);
            }
        } else if let Some(program) = program {
            if let (Some(main), Some(applications), Some(external_editor)) =
                (self.main.upgrade(), self.applications.upgrade(), self.external_editor.upgrade()) {
                let owner = match program {
                    ProgramOwner::Results => main.window(),
                    ProgramOwner::Applications => applications.window(),
                    ProgramOwner::EditorSettings => external_editor.window(),
                };
                desktop_shell::hide_child_window(owner, view.window());
                self.program_reply(program, path, "".into());
            }
        } else if view.get_result_copy_mode() {
            if let Some(main) = self.main.upgrade() {
                desktop_shell::hide_child_window(main.window(), view.window());
                if view.get_export_mode() { main.invoke_result_export_target(path, "".into()); }
                else { main.invoke_result_copy_path(path, "".into()); }
            }
        } else if collection {
            if let Some(examples) = self.examples.upgrade() {
                desktop_shell::hide_child_window(examples.window(), view.window());
                examples.invoke_path_result(path, "".into());
            }
        } else if view.get_example_file() {
            if let Some(editor) = self.editor.upgrade() {
                desktop_shell::hide_child_window(editor.window(), view.window());
                editor.invoke_trial_example_file_selected(path, "".into());
            }
        } else if !view.get_save_title().is_empty() {
            if let Some(export) = self.export.upgrade() {
                desktop_shell::hide_child_window(export.window(), view.window());
                export.invoke_path_result(path);
                if !export.get_busy() { export.invoke_focus_save(); }
            }
        } else if let Some(editor) = self.editor.upgrade() {
            desktop_shell::hide_child_window(editor.window(), view.window());
            editor.invoke_focus_read_legacy();
            if !path.is_empty() { editor.invoke_legacy_file_selected(path); }
        }
    }

    fn create_folder(&self, view: &ExclusionPickerWindow, name: &str) {
        let Some(folder) = self.current(view) else { return };
        if !valid_folder_name(name) || matches!(name, "." | "..") {
            view.set_status("无法新建文件夹，请检查名称或权限。".into());
            return;
        }
        let name = name.to_owned();
        let policy = self.policy.clone();
        let qa = self.root.join(if view.get_save_title().is_empty() { "files" } else { "exports" });
        self.session.lock().unwrap().creating_folder = true;
        self.work(view, move || {
            let permitted = if policy.preview() { policy.check_local(&folder).is_ok() } else { folder.starts_with(qa) };
            permitted && profile_copy::with_scan_directory(&folder, |path| fs::create_dir(path.join(name))).is_ok_and(|result| result.is_ok())
        }, |link, view, created| {
            link.session.lock().unwrap().creating_folder = false;
            if created { link.refresh(view); }
            else { view.set_status("无法新建文件夹，请检查名称或权限。".into()); }
        });
    }
}

pub(super) fn wire(main: &SearchWindow, applications: &ResultOpenWithWindow, external_editor: &super::ExternalEditorWindow,
    editor: &RuleWordListEditorWindow, export: &WordListSelectionExportWindow, examples: &WordListExamplesWindow,
    view: &ExclusionPickerWindow, create: &ExclusionNewFolderWindow, root: PathBuf, policy: Policy,
) {
    view.set_file_mode(true);
    for window in [view.window(), create.window()] {
        let _ = window.has_winit_window();
        let _ = window.with_winit_window(|native| native.set_skip_taskbar(true));
        desktop_shell::track_window_icons(window);
    }
    let link = Picker { main: main.as_weak(), applications: applications.as_weak(), external_editor: external_editor.as_weak(), editor: editor.as_weak(), export: export.as_weak(), examples: examples.as_weak(), view: view.as_weak(), create: create.as_weak(), root,
        policy: Arc::new(policy), session: Arc::default() };
    let picker = link.clone();
    main.on_pick_result_program(move || {
        let nested = picker.applications.upgrade().is_some_and(|window| window.window().is_visible());
        picker.open_program(if nested { ProgramOwner::Applications } else { ProgramOwner::Results });
    });
    let picker = link.clone();
    main.on_pick_result_folder_filter(move || picker.open_result_folder_filter());
    let picker = link.clone();
    external_editor.on_browse(move || picker.open_program(ProgramOwner::EditorSettings));
    let picker = link.clone();
    main.on_pick_result_copy(move |directory, filename| picker.open_result_copy(directory, filename));
    let picker = link.clone();
    main.on_pick_result_export_target(move |directory, title, filename, extension, filter|
        picker.open_result_export(directory, title, filename, extension, filter));
    let picker = link.clone();
    editor.on_open_legacy_settings(move || picker.open());
    let picker = link.clone();
    editor.on_open_trial_example_picker(move |save| picker.open_example(save));
    let picker = link.clone();
    examples.on_open_picker(move |save| picker.open_collection_file(save));
    let picker = link.clone();
    export.on_choose_path(move |title, name| picker.open_save(title, name));
    let picker = link.clone();
    view.on_cancel(move || picker.close());
    let picker = link.clone();
    view.window().on_close_requested(move || { picker.close(); CloseRequestResponse::KeepWindowShown });
    let picker = link.clone();
    view.on_pick_drive(move |index| {
        let path = picker.session.lock().unwrap().drives.get(index as usize).cloned();
        if let (Some(view), Some(path)) = (picker.view.upgrade(), path) { picker.load(&view, path, None, None, 0); }
    });
    let picker = link.clone();
    view.on_submit_address(move || {
        let Some(view) = picker.view.upgrade() else { return };
        let directory = picker.session.lock().unwrap().listing.as_ref().map(|listing| listing.folder.clone());
        if let Some(path) = local_address(&view.get_address(), directory.as_deref()) { picker.load(&view, path, None, None, 0); }
        else { view.set_status("请选择本机磁盘中的文件夹。".into()); }
    });
    let picker = link.clone();
    view.on_go_parent(move || {
        let Some(view) = picker.view.upgrade() else { return };
        if let Some(parent) = picker.current(&view).as_deref().and_then(Path::parent) {
            picker.load(&view, parent.to_owned(), None, None, 0);
        }
    });
    let picker = link.clone();
    view.on_refresh(move || { if let Some(view) = picker.view.upgrade() { picker.refresh(&view); } });
    let picker = link.clone();
    view.on_change_page(move |forward| { if let Some(view) = picker.view.upgrade() { picker.page(&view, forward); } });
    let picker = link.clone();
    view.on_choose_row(move |index, _, _| { if let Some(view) = picker.view.upgrade() { picker.select(&view, index); } });
    let picker = link.clone();
    view.on_activate_row(move |index, _| {
        if let Some(view) = picker.view.upgrade() {
            if picker.row(index).is_some_and(|entry| entry.blocked) {
                view.set_status("所选项目无法使用，请重新选择。".into());
                return;
            }
            if view.get_export_folder() {
                if let Some(entry) = picker.row(index) {
                    if picker.current(&view).is_some() { picker.load(&view, entry.path, None, None, 0); }
                    return;
                }
            }
            if index >= 0 { picker.select(&view, index); }
            picker.confirm(&view, view.get_active_row());
        }
    });
    let picker = link.clone();
    view.on_file_name_edited(move || {
        picker.session.lock().unwrap().manual_name = true;
        if let Some(view) = picker.view.upgrade() { view.set_status("".into()); }
    });
    let picker = link.clone();
    view.on_confirm(move || { if let Some(view) = picker.view.upgrade() { picker.confirm(&view, view.get_active_row()); } });
    let picker = link.clone();
    view.on_add_current(move || {
        if let Some(view) = picker.view.upgrade().filter(|view| view.get_export_folder()) { picker.confirm(&view, -1); }
    });
    let picker = link.clone();
    view.on_show_create(move || {
        let (Some(view), Some(create)) = (picker.view.upgrade(), picker.create.upgrade()) else { return };
        if picker.current(&view).is_none() { return; }
        create.set_folder_name("".into());
        create.set_ui_font(view.get_ui_font());
        create.set_dark(view.get_dark());
        if desktop_shell::show_window_owned_by(view.window(), view.window(), create.window()).is_ok() {
            create.invoke_focus_input();
        } else { view.set_status("无法打开新建文件夹。".into()); }
    });
    let picker = link.clone();
    create.on_cancel(move || {
        if let (Some(view), Some(create)) = (picker.view.upgrade(), picker.create.upgrade()) {
            desktop_shell::hide_child_window(view.window(), create.window());
        }
    });
    let picker = link.clone();
    create.window().on_close_requested(move || {
        if let Some(create) = picker.create.upgrade() { create.invoke_cancel(); }
        CloseRequestResponse::KeepWindowShown
    });
    let picker = link.clone();
    create.on_confirm(move || {
        if let (Some(view), Some(create)) = (picker.view.upgrade(), picker.create.upgrade()) {
            let name = create.get_folder_name();
            create.invoke_cancel();
            picker.create_folder(&view, &name);
        }
    });
    let view_ref = view.as_weak();
    view.window().on_winit_window_event(move |_, event| {
        if let (Some(view), Some(value)) = (view_ref.upgrade(), compose(event)) { view.set_composing(value); }
        EventResult::Propagate
    });
    let create_ref = create.as_weak();
    create.window().on_winit_window_event(move |_, event| {
        if let (Some(create), Some(value)) = (create_ref.upgrade(), compose(event)) { create.set_composing(value); }
        EventResult::Propagate
    });
}

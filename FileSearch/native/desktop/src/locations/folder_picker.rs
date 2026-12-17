//! Native Windows folder picker. Selecting a folder edits only the draft;
//! Scope::from_input remains the authority when the user applies it.
use super::{Result,SearchWindow,require};
use raw_window_handle::{HasWindowHandle,RawWindowHandle};
use slint::ComponentHandle;
use std::path::{Path,PathBuf};
use windows::{core::{w,HSTRING,PWSTR},Win32::{
    Foundation::HWND,
    System::Com::{CoCreateInstance,CoInitializeEx,CoUninitialize,CoTaskMemFree,CLSCTX_INPROC_SERVER,COINIT_APARTMENTTHREADED,COINIT_DISABLE_OLE1DDE},
    UI::Shell::{Common::COMDLG_FILTERSPEC,FileOpenDialog,FileSaveDialog,IFileDialog,IFileOpenDialog,IFileSaveDialog,IShellItem,
        FOLDERID_Documents, KNOWN_FOLDER_FLAG, SHGetKnownFolderPath, SHOpenFolderAndSelectItems, SHParseDisplayName,
        SHCreateItemFromParsingName,SIGDN_FILESYSPATH,FILEOPENDIALOGOPTIONS,FOS_PICKFOLDERS,FOS_ALLOWMULTISELECT,FOS_FILEMUSTEXIST,
        FOS_FORCEFILESYSTEM,FOS_PATHMUSTEXIST,FOS_NOCHANGEDIR,FOS_DONTADDTORECENT,FOS_OVERWRITEPROMPT}
}};

pub(super) fn documents_dir() -> Result<PathBuf> {
    let path = ShellPath(unsafe { SHGetKnownFolderPath(&FOLDERID_Documents, KNOWN_FOLDER_FLAG(0), None)? });
    require(!path.0.is_null(), "无法确认文档位置")?;
    Ok(PathBuf::from(unsafe { path.0.to_string()? }))
}

pub(super) fn reveal_file(window: &slint::Window, path: &Path) -> Result<()> {
    require(super::package_entry::plain(path)?.is_file(), "导出的文件不可用")?;
    let path = HSTRING::from(path.to_str().ok_or("文件名无效")?);
    with_owner(window, |_| unsafe {
        let mut item = std::ptr::null_mut();
        SHParseDisplayName(&path, None, &mut item, 0, None)?;
        require(!item.is_null(), "无法确认导出的文件")?;
        let result = SHOpenFolderAndSelectItems(item, None, 0);
        CoTaskMemFree(Some(item.cast()));
        Ok(result?)
    })
}

struct Apartment;
impl Drop for Apartment{fn drop(&mut self){unsafe{CoUninitialize();}}}
struct ShellPath(PWSTR);
impl Drop for ShellPath{fn drop(&mut self){unsafe{CoTaskMemFree(Some(self.0.0.cast()));}}}

pub(super) fn pick(ui:&SearchWindow,initial:&Path)->Result<Option<PathBuf>>{
    pick_named(ui.window(),initial,"添加查找目录","选择文件夹")
}
pub(super) fn pick_named(owner:&slint::Window,initial:&Path,title:&str,accept:&str)->Result<Option<PathBuf>>{
    pick_items(owner, initial, title, accept, FOS_PICKFOLDERS, &[]).map(|items| items.and_then(|mut paths| paths.pop()))
}

pub(super) fn pick_named_folders(owner: &slint::Window, initial: &Path, title: &str, accept: &str) -> Result<Option<Vec<PathBuf>>> {
    pick_items(owner, initial, title, accept, FOS_PICKFOLDERS | FOS_ALLOWMULTISELECT, &[])
}

pub(super) fn pick_segment_anchor(owner: &slint::Window, initial: &Path) -> Result<Option<PathBuf>> {
    pick_items(owner, initial, "选择起始文件夹", "确定", FOS_PICKFOLDERS, &[])
        .map(|items| items.and_then(|mut paths| paths.pop()))
}


pub(super) fn pick_scan_locations(ui: &SearchWindow, initial: &Path, files: bool) -> Result<Option<Vec<PathBuf>>> {
    let (title, options) = if files { ("添加文件…", FOS_FILEMUSTEXIST) } else { ("选择位置…", FOS_PICKFOLDERS) };
    pick_items(ui.window(), initial, title, "选择", options | FOS_ALLOWMULTISELECT, &[])
}

pub(super) fn pick_location_list(ui: &SearchWindow, initial: &Path) -> Result<Option<PathBuf>> {
    let filters = [
        COMDLG_FILTERSPEC { pszName: w!("位置清单（*.txt;*.lst）"), pszSpec: w!("*.txt;*.lst") },
        COMDLG_FILTERSPEC { pszName: w!("所有文件"), pszSpec: w!("*.*") },
    ];
    pick_items(ui.window(), initial, "选择位置清单", "确定", FOS_FILEMUSTEXIST, &filters)
        .map(|items| items.and_then(|mut paths| paths.pop()))
}

pub(super) fn save_location_list(ui: &SearchWindow, initial: &Path, title: &str, default_name: &str) -> Result<Option<PathBuf>> {
    save_file(ui.window(), initial, title, "确定", default_name, "txt", "文本文件")
}

pub(super) fn save_file(window: &slint::Window, initial: &Path, title: &str, accept: &str, default_name: &str,
    extension: &str, filter_name: &str) -> Result<Option<PathBuf>> {
    let label = HSTRING::from(filter_name);
    let pattern = HSTRING::from(format!("*.{extension}"));
    let filters = [COMDLG_FILTERSPEC { pszName: windows::core::PCWSTR(label.as_ptr()), pszSpec: windows::core::PCWSTR(pattern.as_ptr()) }];
    with_owner(window, |owner| unsafe {
        let dialog: IFileSaveDialog = CoCreateInstance(&FileSaveDialog, None, CLSCTX_INPROC_SERVER)?;
        let options = dialog.GetOptions()? & !FOS_OVERWRITEPROMPT;
        dialog.SetFileName(&HSTRING::from(default_name))?;
        configure(&dialog, initial, title, accept, options, &filters)?;
        dialog.SetDefaultExtension(&HSTRING::from(extension))?;
        if show(&dialog, owner)? { Ok(Some(selected_path(dialog.GetResult()?)?)) } else { Ok(None) }
    })
}

pub(super) fn pick_examples(owner:&slint::Window,initial:&Path,manifest:bool,multiple:bool)->Result<Option<Vec<PathBuf>>> {
    let filters=[COMDLG_FILTERSPEC { pszName:if manifest{w!("集合清单")}else{w!("正反例文件")}, pszSpec:w!("*.json") }];
    let title=if !manifest{"选择单条正反例文件"}else if multiple{"载入正反例集合清单"}else{"读取整批正反例清单（只核对已保存规则）"};
    let flags=if multiple && !manifest{FOS_FILEMUSTEXIST | FOS_ALLOWMULTISELECT}else{FOS_FILEMUSTEXIST};
    pick_items(owner,initial,title,"确定",flags,&filters)
}

pub(super) fn pick_rule_backup(owner:&slint::Window, initial:&Path)->Result<Option<PathBuf>> {
    let filters=[COMDLG_FILTERSPEC { pszName:w!("规则备份或内容包"), pszSpec:w!("*.json") }];
    Ok(pick_items(owner,initial,"导入规则备份","确定",FOS_FILEMUSTEXIST,&filters)?
        .and_then(|mut paths|paths.pop()))
}

pub(super) fn pick_legacy_file(owner:&slint::Window, initial:&Path)->Result<Option<PathBuf>> {
    let filters = [
        COMDLG_FILTERSPEC { pszName: w!("XML 文件"), pszSpec: w!("*.xml") },
        COMDLG_FILTERSPEC { pszName: w!("所有文件"), pszSpec: w!("*.*") },
    ];
    Ok(pick_items(owner,initial,"选择原软件的设置文件","确定",FOS_FILEMUSTEXIST,&filters)?
        .and_then(|mut paths|paths.pop()))
}

pub(super) fn pick_file_lists(owner:&slint::Window, initial:&Path)->Result<Option<Vec<PathBuf>>> {
    let filters = [
        COMDLG_FILTERSPEC { pszName: w!("文本词表"), pszSpec: w!("*.txt;*.lst") },
        COMDLG_FILTERSPEC { pszName: w!("所有文件"), pszSpec: w!("*.*") },
    ];
    pick_items(owner,initial,"选择词表","确定",FOS_FILEMUSTEXIST | FOS_ALLOWMULTISELECT,&filters)
}

pub(super) fn pick_name_word_list(owner: &slint::Window, initial: &Path) -> Result<Option<PathBuf>> {
    let filters = [
        COMDLG_FILTERSPEC { pszName: w!("文本词表"), pszSpec: w!("*.txt;*.lst;*.csv;*.tsv") },
        COMDLG_FILTERSPEC { pszName: w!("所有文件"), pszSpec: w!("*.*") },
    ];
    pick_items(owner, initial, "选择词表", "确定", FOS_FILEMUSTEXIST, &filters)
        .map(|items| items.and_then(|mut paths| paths.pop()))
}

pub(super) fn pick_body_source(owner: &slint::Window, initial: &Path, kind: i32) -> Result<Option<PathBuf>> {
    let all = COMDLG_FILTERSPEC { pszName: w!("所有文件"), pszSpec: w!("*.*") };
    let (title, filters) = match kind {
        0 => ("选择本机词表", vec![COMDLG_FILTERSPEC { pszName: w!("文本词表"), pszSpec: w!("*.txt;*.lst") }, all]),
        1 => ("选择比较样例", vec![all]),
        2 => ("选择校验清单", vec![COMDLG_FILTERSPEC { pszName: w!("校验清单"), pszSpec: w!("*.txt;*.lst") }, all]),
        _ => return Err("没有可用的正文文件选择入口".into()),
    };
    pick_items(owner, initial, title, "确定", FOS_FILEMUSTEXIST, &filters)
        .map(|items| items.and_then(|mut paths| paths.pop()))
}

fn pick_items(window: &slint::Window, initial: &Path, title: &str, accept: &str, options: FILEOPENDIALOGOPTIONS, filters: &[COMDLG_FILTERSPEC]) -> Result<Option<Vec<PathBuf>>> {
    with_owner(window, |owner| unsafe {
        let dialog: IFileOpenDialog = CoCreateInstance(&FileOpenDialog, None, CLSCTX_INPROC_SERVER)?;
        configure(&dialog, initial, title, accept, dialog.GetOptions()? | options, filters)?;
        if !show(&dialog, owner)? { return Ok(None); }
        if options.contains(FOS_ALLOWMULTISELECT) {
            let selected = dialog.GetResults()?;
            let count = selected.GetCount()?;
            require((1..=256).contains(&count), "请选择 1 至 256 个位置")?;
            let paths = (0..count).map(|index| selected.GetItemAt(index).map_err(Into::into).and_then(selected_path))
                .collect::<Result<Vec<_>>>()?;
            Ok(Some(paths))
        } else {
            Ok(Some(vec![selected_path(dialog.GetResult()?)?]))
        }
    })
}

fn with_owner<T>(window: &slint::Window, run: impl FnOnce(HWND) -> Result<T>) -> Result<T> {
    let provider=window.window_handle();
    let handle=provider.window_handle()?;
    let RawWindowHandle::Win32(handle)=handle.as_raw() else{return Err("无法确认原生窗口".into());};
    let owner=HWND(handle.hwnd.get() as *mut _);
    // The dialog runs on the owning GUI thread. On COM apartment mismatch
    // report a failure; never show a detached/unowned fallback dialog.
    unsafe{
        CoInitializeEx(None,COINIT_APARTMENTTHREADED|COINIT_DISABLE_OLE1DDE).ok()?;
        let _apartment=Apartment;
        run(owner)
    }
}

unsafe fn configure(dialog: &IFileDialog, initial: &Path, title: &str, accept: &str,
    options: FILEOPENDIALOGOPTIONS, filters: &[COMDLG_FILTERSPEC]) -> Result<()> {
    dialog.SetOptions(options | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR | FOS_DONTADDTORECENT)?;
    dialog.SetTitle(&HSTRING::from(title))?;
    dialog.SetOkButtonLabel(&HSTRING::from(accept))?;
    if !filters.is_empty() { dialog.SetFileTypes(filters)?; }
    let initial = initial.to_str().ok_or("目录编码无效")?;
    let folder: IShellItem = SHCreateItemFromParsingName(&HSTRING::from(initial), None)?;
    dialog.SetFolder(&folder)?;
    Ok(())
}

unsafe fn show(dialog: &IFileDialog, owner: HWND) -> Result<bool> {
    match dialog.Show(Some(owner)) {
        Ok(()) => Ok(true),
        Err(error) if error.code().0 == 0x800704c7u32 as i32 => Ok(false),
        Err(error) => Err(error.into()),
    }
}

fn selected_path(item: IShellItem) -> Result<PathBuf> {
    let path = ShellPath(unsafe { item.GetDisplayName(SIGDN_FILESYSPATH)? });
    require(!path.0.is_null(), "位置选择器返回空路径")?;
    let selected = unsafe { path.0.to_string()? };
    require(!selected.is_empty() && selected.encode_utf16().count() <= 32760 && !selected.contains(['\0', '\r', '\n']), "位置选择器返回无效路径")?;
    Ok(PathBuf::from(selected))
}


pub(super) fn pick_conditions(owner:&slint::Window,initial:&Path,title:&str,multiple:bool)->Result<Option<Vec<PathBuf>>>{
    let filters=[COMDLG_FILTERSPEC{pszName:w!("查找条件"),pszSpec:w!("*.json")}];
    let flags=if multiple{FOS_FILEMUSTEXIST | FOS_ALLOWMULTISELECT}else{FOS_FILEMUSTEXIST};
    pick_items(owner,initial,title,"打开",flags,&filters)
}

pub(super) fn pick_activity(owner:&slint::Window,initial:&Path)->Result<Option<PathBuf>>{
    let filters=[COMDLG_FILTERSPEC{pszName:w!("活动条件快照"),pszSpec:w!("*.fsactivity")}];
    pick_items(owner,initial,"从活动条件快照恢复多个会话","打开",FOS_FILEMUSTEXIST,&filters)
        .map(|paths|paths.and_then(|mut p|p.pop()))
}
pub(super) fn pick_index_snapshot(owner: &slint::Window, initial: &Path) -> Result<Option<PathBuf>> {
    let filters = [COMDLG_FILTERSPEC { pszName: w!("SearchTool 索引快照"), pszSpec: w!("*.flidx") }];
    pick_items(owner, initial, "检查索引快照（暂不导入）", "打开", FOS_FILEMUSTEXIST, &filters)
        .map(|items| items.and_then(|mut paths| paths.pop()))
}

pub(super) fn pick_workspace(owner:&slint::Window,initial:&Path)->Result<Option<PathBuf>>{
    let filters=[COMDLG_FILTERSPEC{pszName:w!("SearchTool 会话与工作区"),pszSpec:w!("*.fsw")}];
    pick_items(owner,initial,"导入会话或工作区文件","打开",FOS_FILEMUSTEXIST,&filters)
        .map(|paths|paths.and_then(|mut p|p.pop()))
}

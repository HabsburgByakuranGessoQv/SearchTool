use crate::{desktop_shell, finish_deferred_session_notice, folder_picker, rule_menu_ready,
    rule_workspace::Action, submit, Command, RuleWordListEditorWindow, SearchWindow, WordListExportRow,
    WordListSelectionExportWindow, WordListSelectionPreview};
use slint::{winit_030::{winit::platform::windows::WindowExtWindows, WinitWindowAccessor},
    CloseRequestResponse, ComponentHandle, LogicalSize, Model, ModelRc, SharedString, VecModel, Weak};
use std::{cell::{Cell, RefCell}, collections::VecDeque, path::{Path, PathBuf}, rc::Rc, sync::mpsc};

#[derive(Clone, Copy, PartialEq, Eq)]
enum Origin { Whole(i32), Selection(i32) }

#[derive(Default)]
struct Session {
    origin: Option<Origin>,
    queue: VecDeque<usize>,
    saved_paths: Vec<Option<PathBuf>>,
}

#[derive(Clone)]
struct Dialog {
    main: Weak<SearchWindow>,
    editor: Weak<RuleWordListEditorWindow>,
    view: Weak<WordListSelectionExportWindow>,
    full_revision: Rc<Cell<i32>>,
    session: Rc<RefCell<Session>>,
    sender: mpsc::SyncSender<Command>,
}

impl Dialog {
    fn open_whole(&self) {
        let Some(main)=self.main.upgrade() else {return};
        if !rule_menu_ready(&main) || !main.get_rule_can_export() || main.get_rule_dirty() || main.get_rule_conflict() {return;}
        let revision=self.full_revision.get().wrapping_add(1);
        self.full_revision.set(revision);
        submit(&main,&self.sender,Command::Rules(Action::OpenTextExport(revision,main.get_rule_id().to_string())));
    }

    fn show_whole(&self, revision:i32, id:SharedString, rows:ModelRc<WordListExportRow>, status:SharedString) {
        let Some(main)=self.main.upgrade() else {return};
        if self.full_revision.get()!=revision || main.get_rule_id()!=id || main.get_section()!=2 || main.get_rule_dirty()
            || main.get_owned_dialog_open() || main.get_exit_pending() || main.get_exit_preparing() {return;}
        if !status.is_empty(){main.set_status(status);return;}
        self.show(Origin::Whole(revision),rows,main.window(),main.get_dark(),main.get_ui_font());
    }

    fn show_selection(&self,revision:i32,part:WordListSelectionPreview){
        let Some(editor)=self.editor.upgrade().filter(|editor|editor.window().is_visible()) else{return};
        let rows=ModelRc::new(VecModel::from(vec![WordListExportRow{part,chosen:true,..Default::default()}]));
        self.show(Origin::Selection(revision),rows,editor.window(),editor.get_dark(),editor.get_ui_font());
    }

    fn show(&self,origin:Origin,rows:ModelRc<WordListExportRow>,owner:&slint::Window,dark:bool,font:SharedString){
        let Some(view)=self.view.upgrade() else{return};
        if view.window().is_visible(){return;}
        let Some(first)=rows.row_data(0) else{return};
        *self.session.borrow_mut()=Session{origin:Some(origin),queue:VecDeque::new(),saved_paths:vec![None;rows.row_count()]};
        view.set_ui_font(font);
        view.set_dark(dark);
        view.set_selection_only(matches!(origin,Origin::Selection(_)));
        view.set_rule_title(first.part.title);
        view.set_scope_notice(first.part.scope_notice);
        view.set_export_rows(rows);
        view.set_message("".into());
        view.set_busy(false);
        Self::refresh_actions(&view);
        view.window().set_size(LogicalSize::new(544.,441.));
        match desktop_shell::show_window_owned_by_rounded(owner,owner,view.window()){
            Ok(()) if matches!(origin,Origin::Whole(_))=>{
                if let Some(main)=self.main.upgrade(){main.set_owned_dialog_open(true);}
            }
            Ok(())=>{}
            Err(error)=>{
                let status=format!("未打开导出窗口：{error}");
                self.session.borrow_mut().origin=None;
                match origin {
                    Origin::Whole(_)=>if let Some(main)=self.main.upgrade(){main.set_status(status.into());},
                    Origin::Selection(_)=>if let Some(editor)=self.editor.upgrade(){editor.set_status(status.into());},
                }
            }
        }
    }

    fn refresh_actions(view:&WordListSelectionExportWindow){
        let rows=view.get_export_rows();
        view.set_has_save(rows.iter().any(|row|row.chosen&&!row.saved&&row.reason.is_empty()));
        view.set_has_copy(rows.iter().any(|row|(row.chosen||row.saved)&&!row.part.settings.is_empty()));
    }

    fn toggle(&self,index:i32,chosen:bool){
        let Some(view)=self.view.upgrade().filter(|view|!view.get_busy()) else{return};
        let rows=view.get_export_rows();
        if let Some(mut row)=rows.row_data(index as usize).filter(|row|!row.saved&&row.reason.is_empty()){
            row.chosen=chosen;
            rows.set_row_data(index as usize,row);
            Self::refresh_actions(&view);
        }
    }

    fn start_save(&self){
        let Some(view)=self.view.upgrade().filter(|view|view.window().is_visible()&&!view.get_busy()) else{return};
        let queue=view.get_export_rows().iter().enumerate().filter_map(|(index,row)|
            (row.chosen&&!row.saved&&row.reason.is_empty()).then_some(index)).collect::<VecDeque<_>>();
        if queue.is_empty(){return;}
        self.session.borrow_mut().queue=queue;
        view.set_message("".into());
        view.set_busy(true);
        self.request_next(&view);
    }

    fn request_next(&self,view:&WordListSelectionExportWindow){
        let index=self.session.borrow().queue.front().copied();
        let Some(index)=index else {view.set_busy(false); return};
        let rows=view.get_export_rows();
        if let Some(mut row)=rows.row_data(index){
            row.status="".into();
            let suffix=if view.get_selection_only(){"（勾选条目）"}else{""};
            let title=format!("另存{}{suffix}",row.part.kind_label);
            let name=row.part.default_name.clone();
            rows.set_row_data(index,row);
            view.invoke_choose_path(title.into(),name);
        }
    }

    fn path_result(&self,path:&str){
        let (Some(main),Some(view))=(self.main.upgrade(),self.view.upgrade()) else{return};
        let (Some(origin),Some(index))=({let state=self.session.borrow();(state.origin,state.queue.front().copied())}) else{return};
        if path.is_empty(){self.picker_stopped(None);return;}
        if !main.get_ready() || main.get_busy() || main.get_index_running() || main.get_exit_pending() || main.get_exit_preparing(){
            self.finish_item("","当前无法保存，请稍后重试。",true);
            return;
        }
        let path=PathBuf::from(path);
        let action=match origin {
            Origin::Selection(revision)=>Action::SaveSourceSelection(revision,path),
            Origin::Whole(revision)=>{
                let Some(row)=view.get_export_rows().row_data(index) else{return};
                let kind=if row.part.kind_label=="名称词表"{"Name"}else{"Content"};
                Action::SaveTextExport(revision,kind.into(),path)
            }
        };
        submit(&main,&self.sender,Command::Rules(action));
        if !main.get_busy(){self.finish_item("","后台命令无法提交，请核对连接状态。",true);}
    }

    fn saved(&self,origin:Origin,file:&str,status:&str){
        let current=self.session.borrow().origin==Some(origin);
        if current{self.finish_item(file,status,false);}
    }

    fn picker_stopped(&self,error:Option<&str>) {
        let Some(view)=self.view.upgrade().filter(|view|view.get_busy()) else{return};
        match error {
            Some(error)=>self.advance(&view,"",&format!("保存失败。{error}"),false),
            None=>self.advance(&view,"","未选择保存位置。",true),
        }
    }

    fn finish_item(&self,file:&str,status:&str,stop:bool){
        let Some(view)=self.view.upgrade().filter(|view|view.window().is_visible()&&view.get_busy()) else{return};
        self.advance(&view,file,status,stop);
    }

    fn advance(&self,view:&WordListSelectionExportWindow,file:&str,status:&str,stop:bool){
        let mut state=self.session.borrow_mut();
        let Some(index)=state.queue.pop_front() else{return};
        if stop{state.queue.clear();}
        let rows=view.get_export_rows();
        if let Some(mut row)=rows.row_data(index){
            if let Some(name)=Path::new(file).file_name(){
                row.status=format!("已保存 {}",name.to_string_lossy()).into();
                row.saved=true;
                row.chosen=false;
                state.saved_paths[index]=Some(PathBuf::from(file));
            }else {row.status=status.into();}
            rows.set_row_data(index,row);
        }
        drop(state);
        Self::refresh_actions(view);
        self.request_next(view);
    }

    fn copy(&self){
        let Some(view)=self.view.upgrade().filter(|view|!view.get_busy()) else{return};
        let contents=view.get_export_rows().iter().filter(|row|(row.chosen||row.saved)&&!row.part.settings.is_empty())
            .map(|row|format!("{}：{}",row.part.kind_label,row.part.settings)).collect::<Vec<_>>().join("\r\n");
        if contents.is_empty(){return;}
        view.set_message(if desktop_shell::copy_text(view.window(),&contents).is_ok(){"已复制匹配设置。"}else{"无法复制匹配设置，请重试。"}.into());
    }

    fn reveal(&self,index:i32){
        let Some(view)=self.view.upgrade().filter(|view|!view.get_busy()) else{return};
        if let Some(path)=self.session.borrow().saved_paths.get(index as usize).and_then(Option::as_deref){
            if folder_picker::reveal_file(view.window(),path).is_err(){view.set_message("无法打开所在位置。".into());}
        }
    }

    fn close(&self){
        let Some(view)=self.view.upgrade().filter(|view|view.window().is_visible()&&!view.get_busy()) else{return};
        let origin=std::mem::take(&mut *self.session.borrow_mut()).origin;
        match origin {
            Some(Origin::Whole(_))=>if let Some(main)=self.main.upgrade(){
                desktop_shell::hide_owned_window(&main,view.window());
                main.set_owned_dialog_open(false);
                main.set_rule_source_return(if main.get_rule_source_route() == 8 { 8 } else { 1 });
                finish_deferred_session_notice(&main);
            },
            Some(Origin::Selection(_))=>if let Some(editor)=self.editor.upgrade(){
                desktop_shell::hide_child_window(editor.window(),view.window());
                editor.invoke_focus_entry_tools();
            },
            None=>{},
        }
        view.set_export_rows(ModelRc::default());
    }
}

#[cfg(test)]
pub(super) fn verify_save_queue(main:&SearchWindow) {
    let view=WordListSelectionExportWindow::new().unwrap();
    let (sender,_)=mpsc::sync_channel(1);
    let editor=RuleWordListEditorWindow::new().unwrap();
    let link=Dialog{main:main.as_weak(),editor:editor.as_weak(),view:view.as_weak(),
        full_revision:Rc::default(),session:Rc::default(),sender};
    let picks=Rc::new(Cell::new(0));
    let calls=picks.clone();
    view.on_choose_path(move|_,_|calls.set(calls.get()+1));
    let row=WordListExportRow{chosen:true,part:WordListSelectionPreview{settings:"区分大小写".into(),..Default::default()},..Default::default()};
    for stop in [true,false] {
        view.set_export_rows(ModelRc::new(VecModel::from(vec![row.clone(),row.clone()])));
        view.set_busy(true);
        link.session.borrow_mut().queue=VecDeque::from([0,1]);
        link.session.borrow_mut().saved_paths=vec![None,None];
        let status=if stop {"未选择保存位置。"} else {"保存失败。无法打开选择窗口。"};
        link.picker_stopped((!stop).then_some("无法打开选择窗口。"));
        let first=view.get_export_rows().row_data(0).unwrap();
        assert!(first.chosen && !first.saved && first.status==status);
        assert_eq!(view.get_busy(),!stop);
        assert_eq!(picks.get(),if stop {0}else{1});
        if !stop {
            link.advance(&view,r"C:\test\正文.txt","",false);
            let second=view.get_export_rows().row_data(1).unwrap();
            assert!(second.saved && !second.chosen && second.status=="已保存 正文.txt");
            assert!(!view.get_busy() && view.get_has_save() && view.get_has_copy());
            link.toggle(0,false);
            assert!(!view.get_has_save() && view.get_has_copy());
        }
    }
}

pub(super) fn wire(main:&SearchWindow,editor:&RuleWordListEditorWindow,view:&WordListSelectionExportWindow,sender:&mpsc::SyncSender<Command>){
    let _=view.window().has_winit_window();
    let _=view.window().with_winit_window(|window|window.set_skip_taskbar(true));
    desktop_shell::track_window_icons(view.window());
    let dialog=Dialog{main:main.as_weak(),editor:editor.as_weak(),view:view.as_weak(),full_revision:Rc::default(),session:Rc::default(),sender:sender.clone()};
    let link=dialog.clone();
    main.on_open_rule_txt(move||link.open_whole());
    let link=dialog.clone();
    main.on_rule_text_export_ready(move|revision,id,rows,status|link.show_whole(revision,id,rows,status));
    let link=dialog.clone();
    view.on_show_selection(move|revision,part|link.show_selection(revision,part));
    let link=dialog.clone();
    view.on_toggle_part(move|index,chosen|link.toggle(index,chosen));
    let link=dialog.clone();
    view.on_start_save(move||link.start_save());
    let link=dialog.clone();
    view.on_path_result(move|path|link.path_result(&path));
    let link=dialog.clone();
    view.on_path_error(move|status|link.picker_stopped(Some(&status)));
    let link=dialog.clone();
    main.on_rule_text_export_saved(move|revision,file,status|link.saved(Origin::Whole(revision),&file,&status));
    let link=dialog.clone();
    main.on_rule_source_selection_saved(move|revision,file,status|link.saved(Origin::Selection(revision),&file,&status));
    let link=dialog.clone();
    view.on_copy_settings(move||link.copy());
    let link=dialog.clone();
    view.on_reveal(move|index|link.reveal(index));
    let link=dialog.clone();
    view.on_request_close(move||link.close());
    view.window().on_close_requested(move||{dialog.close();CloseRequestResponse::KeepWindowShown});
}

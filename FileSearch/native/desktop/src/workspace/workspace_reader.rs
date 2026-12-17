
//! Keep the owned reader on the UI thread. Only the existing worker owns the lease.
use crate::{desktop_shell,SearchWindow,WorkspaceReaderWindow};
use slint::{ComponentHandle,Model,ModelRc,SharedString,VecModel};
use std::{cell::Cell,rc::Rc};

fn inputs(ui:&SearchWindow,reader:&WorkspaceReaderWindow){
    ui.set_workspace_package(reader.get_workspace_package());
    ui.set_workspace_x(reader.get_workspace_x());
    ui.set_workspace_y(reader.get_workspace_y());
    ui.set_workspace_expanded(reader.get_workspace_expanded());
    ui.set_workspace_conditions_open(reader.get_workspace_conditions_open());
    ui.set_workspace_filter(reader.get_workspace_filter());
    ui.set_workspace_history(reader.get_workspace_history());
    ui.set_workspace_folder(reader.get_workspace_folder());
    ui.set_workspace_name(reader.get_workspace_name());
    ui.set_workspace_current_row(reader.get_workspace_current_row());
}

fn state(ui:&SearchWindow,reader:&WorkspaceReaderWindow){
    reader.set_ready(ui.get_ready());
    reader.set_busy(ui.get_busy());
    reader.set_scanning(ui.get_scanning());
    reader.set_index_running(ui.get_index_running());
    reader.set_workspace_status(ui.get_workspace_status());
    reader.set_workspace_loading(ui.get_workspace_loading());
    reader.set_workspace_importing(ui.get_workspace_importing());
    reader.set_workspace_folder(ui.get_workspace_folder());
    reader.set_workspace_pending_import(ui.get_workspace_pending_import());
}

fn publish(ui:&SearchWindow,reader:&WorkspaceReaderWindow,selection:bool){
    state(ui,reader);
    reader.set_workspace_active(ui.get_workspace_active());
    reader.set_workspace_current_row(ui.get_workspace_current_row());
    reader.set_workspace_summary(ui.get_workspace_summary());
    reader.set_workspace_note(ui.get_workspace_note());
    if selection && reader.window().is_visible(){return;}
    reader.set_ui_font(ui.get_ui_font());
    reader.set_dark(ui.get_dark());
    reader.set_workspace_reading(ui.get_workspace_reading());
    reader.set_workspace_package(ui.get_workspace_package());
    reader.set_workspace_entries(ui.get_workspace_entries());
    let sessions=ui.get_workspace_sessions();
    let current=sessions.iter().position(|s|!s.badge.is_empty()).map_or(-1,|i|i as i32);
    let labels=sessions.iter().map(|s|SharedString::from(format!("{} · {}",s.name,s.detail))).collect::<Vec<_>>();
    reader.set_workspace_sessions(sessions);
    reader.set_session_labels(ModelRc::new(VecModel::from(labels)));
    reader.set_session_index(current);
    reader.set_workspace_columns(ui.get_workspace_columns());
    reader.set_workspace_width(ui.get_workspace_width());
    reader.set_workspace_results(ui.get_workspace_results());
    reader.set_workspace_current_row(ui.get_workspace_current_row());
    reader.set_workspace_conditions(ui.get_workspace_conditions());
    reader.set_workspace_reusable(ui.get_workspace_reusable());
    reader.set_workspace_conditions_open(ui.get_workspace_conditions_open());
    reader.set_workspace_expanded(ui.get_workspace_expanded());
    reader.set_workspace_x(ui.get_workspace_x());
    reader.set_workspace_y(ui.get_workspace_y());
    reader.set_workspace_filter(ui.get_workspace_filter());
    reader.set_workspace_history(ui.get_workspace_history());
    reader.set_workspace_name(ui.get_workspace_name());
    reader.set_workspace_previous(ui.get_workspace_previous());
    reader.set_workspace_next(ui.get_workspace_next());
}

pub(super) fn wire(ui:&SearchWindow,reader:&WorkspaceReaderWindow){
    let closing=Rc::new(Cell::new(false));
    let owner=ui.as_weak();
    let window=reader.as_weak();
    let pending=closing.clone();
    ui.on_publish_workspace_reader(move|selection|{
        let (Some(ui),Some(reader))=(owner.upgrade(),window.upgrade()) else{return};
        if !ui.get_workspace_reading(){
            pending.set(false);
            if reader.window().is_visible(){
                desktop_shell::hide_owned_window(&ui,reader.window());
                ui.set_owned_dialog_open(false);
                publish(&ui,&reader,false);
                crate::finish_deferred_session_notice(&ui);
            }
            return;
        }
        if ui.get_section()!=13 || ui.get_exit_pending(){return;}
        publish(&ui,&reader,selection);
        if !reader.window().is_visible() && !ui.get_owned_dialog_open(){
            ui.set_owned_dialog_open(true);
            if let Err(error)=desktop_shell::show_owned_window(&ui,reader.window()){
                ui.set_owned_dialog_open(false);
                ui.set_workspace_status(format!("无法打开只读窗口，请关闭只读视图后重试：{error}").into());
            }
        }
    });
    let owner=ui.as_weak();
    let window=reader.as_weak();
    let pending=closing.clone();
    ui.on_workspace_reader_state(move||{
        let (Some(ui),Some(reader))=(owner.upgrade(),window.upgrade()) else{return};
        if !reader.window().is_visible(){return;}
        state(&ui,&reader);
        if !ui.get_busy() && pending.replace(false){
            reader.invoke_close_workspace_view();
        }
    });
    macro_rules! forward {
        ($on:ident,$invoke:ident $(,$arg:ident)*)=>{
            {
                let owner=ui.as_weak();
                let window=reader.as_weak();
                reader.$on(move|$($arg),*|{
                    let (Some(ui),Some(reader))=(owner.upgrade(),window.upgrade()) else{return};
                    if !reader.window().is_visible() || !ui.get_owned_dialog_open() || !ui.get_workspace_reading(){return;}
                    inputs(&ui,&reader);
                    ui.$invoke($($arg),*);
                    state(&ui,&reader);
                });
            }
        };
    }
    forward!(on_enter_workspace,invoke_enter_workspace);
    forward!(on_open_workspace,invoke_open_workspace,id);
    forward!(on_select_workspace_task,invoke_select_workspace_task,id);
    forward!(on_review_workspace_task,invoke_review_workspace_task);
    forward!(on_workspace_reconcile,invoke_workspace_reconcile,mode,id);
    forward!(on_activate_workspace_item,invoke_activate_workspace_item,id,mode);
    forward!(on_toggle_workspace_item,invoke_toggle_workspace_item,id);
    forward!(on_workspace_page,invoke_workspace_page,forward);
    forward!(on_filter_workspace,invoke_filter_workspace);
    forward!(on_pick_workspace_folder,invoke_pick_workspace_folder);
    forward!(on_copy_workspace,invoke_copy_workspace);
    forward!(on_save_workspace_as,invoke_save_workspace_as,id);
    forward!(on_import_workspace,invoke_import_workspace);
    forward!(on_cancel_workspace_import,invoke_cancel_workspace_import);
    forward!(on_cancel_workspace_read,invoke_cancel_workspace_read);
    let owner=ui.as_weak();
    let window=reader.as_weak();
    reader.on_close_workspace_view(move||{
        let (Some(ui),Some(reader))=(owner.upgrade(),window.upgrade()) else{return};
        if !reader.window().is_visible(){return;}
        if !ui.get_ready(){
            desktop_shell::hide_owned_window(&ui,reader.window());
            ui.set_owned_dialog_open(false);
            return;
        }
        if ui.get_busy(){
            closing.set(true);
            if ui.get_workspace_loading(){ui.invoke_cancel_workspace_read();}
            if ui.get_workspace_importing(){ui.invoke_cancel_workspace_import();}
            state(&ui,&reader);
            return;
        }
        inputs(&ui,&reader);
        ui.invoke_close_workspace_view();
        state(&ui,&reader);
    });
    let window=reader.as_weak();
    reader.window().on_close_requested(move||{
        if let Some(reader)=window.upgrade(){reader.invoke_close_workspace_view();}
        slint::CloseRequestResponse::KeepWindowShown
    });
}
#[cfg(test)]
pub(super) fn verify_presentation(ui:&SearchWindow){
    let reader=WorkspaceReaderWindow::new().unwrap();
    let rows=vec![crate::Row{key:"a".into(),name:"甲".into(),..Default::default()},
        crate::Row{key:"b".into(),name:"乙".into(),badge:"当前".into(),..Default::default()}];
    ui.set_workspace_sessions(ModelRc::new(VecModel::from(rows)));
    ui.set_workspace_reading(true);
    ui.set_workspace_current_row(7);
    ui.set_workspace_filter("采购".into());
    publish(ui,&reader,false);
    assert_eq!(reader.get_session_index(),1);
    assert_eq!(reader.get_session_labels().row_count(),2);
    assert_eq!(reader.get_workspace_current_row(),7);
    assert_eq!(reader.get_workspace_filter(),"采购");
    reader.set_workspace_filter("报销".into());
    reader.set_workspace_history(true);
    reader.set_workspace_expanded(false);
    reader.set_workspace_x(-25.);
    reader.set_workspace_y(-62.);
    inputs(ui,&reader);
    assert_eq!(ui.get_workspace_filter(),"报销");
    assert!(ui.get_workspace_history());
    assert_eq!(crate::workspace_position(ui),(-25.,-62.,false));
    ui.set_workspace_reading(false);
    ui.set_workspace_sessions(Default::default());
    publish(ui,&reader,false);
    assert_eq!(reader.get_session_index(),-1);
    assert_eq!(reader.get_session_labels().row_count(),0);
}
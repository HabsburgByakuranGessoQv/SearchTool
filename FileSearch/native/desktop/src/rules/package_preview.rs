
use super::{preview_reply, Action, Preview};
use crate::result_selection::format_count;
use crate::{desktop_shell, require, submit, task_conditions, Command, PackageChoice, PackagePreviewWindow, Result, SearchWindow};
use serde_json::Value;
use slint::{ComponentHandle, ModelRc, VecModel};
use std::{cell::RefCell, collections::BTreeSet, rc::Rc, sync::mpsc::SyncSender};
use windows::Win32::Globalization::{FindStringOrdinal, FIND_FROMSTART};

impl Preview {
    fn organized(&self, index:usize) -> bool {
        let org=&self.organization[index];
        self.capacity.is_some() && (!self.rows[index].1 || !org.group.is_empty() || !org.tags.is_empty())
    }

    fn exceeds(&self, marked:&BTreeSet<usize>) -> bool {
        self.capacity.is_some_and(|capacity|marked.iter().filter(|&&i|self.organized(i)).count()>capacity)
    }

    pub(super) fn validate_selection(&self, marked:&BTreeSet<usize>) -> Result<()> {
        require(!marked.is_empty() && marked.iter().all(|&i|i<self.rows.len()),"请选择包内不重复的规则集。")?;
        if marked.len()>self.available {
            return Err(format!("本机目前最多可再保存 {} 个规则，请减少勾选或整理已有规则。",format_count(self.available)).into());
        }
        if self.exceeds(marked) {
            return Err(format!("本机可保存的分组、标记或停用设置不足（目前还可保存 {} 项）。请减少相关规则或整理现有设置后重新导入。",format_count(self.capacity.unwrap())).into());
        }
        Ok(())
    }
}

struct Selection {
    preview: Preview,
    visible: Vec<usize>,
    batch: usize,
    sort: i32,
    selected: Option<usize>,
    pending: Option<usize>,
    preparing: bool,
    changed: bool,
    waiting: bool,
}

impl Selection {
    fn new(mut preview:Preview) -> Result<Self> {
        require(preview.available>0,"本机规则数量已满，请先整理已有规则再导入。")?;
        let visible=(0..preview.rows.len()).collect();
        preview.marked=(0..preview.available.min(preview.rows.len())).collect();
        Ok(Self{preview,visible,batch:1,sort:0,preparing:false,changed:false,waiting:false,selected:Some(0),pending:Some(0)})
    }

    fn filter(&mut self, text:&str) {
        let needle:Vec<u16>=text.encode_utf16().collect();
        let matches=|s:&str|needle.is_empty() || (!s.is_empty() && unsafe {
            FindStringOrdinal(FIND_FROMSTART,&s.encode_utf16().collect::<Vec<_>>(),&needle,true)>=0
        });
        self.visible=self.preview.rows.iter().enumerate().filter_map(|(index,(name,_))|{
            let org=&self.preview.organization[index];
            (matches(name) || matches(&org.group) || org.tags.iter().any(|tag|matches(tag))).then_some(index)
        }).collect();
        self.sort_visible();
        if self.selected.is_some_and(|i|!self.visible.contains(&i)) { self.selected=None; self.pending=None; }
    }

    fn sort_by(&mut self, column: i32) {
        if column != 1 && !(column == 2 && self.preview.capacity.is_some()) { return; }
        self.sort = if self.sort == column { -column } else { column };
        self.sort_visible();
    }

    fn sort_visible(&mut self) {
        if self.sort == 0 { return; }
        let keys: Vec<Vec<u16>> = self.preview.rows.iter().map(|(name, enabled)| {
            let text = if self.sort.abs() == 1 { name.as_str() } else if *enabled { "启用" } else { "已停用" };
            text.encode_utf16().collect()
        }).collect();
        // The view uses the current culture. Import and batch boundaries use package indices.
        self.visible.sort_by(|&a, &b| {
            let order = crate::rule_wordlist_editor::compare_wordlist_text(&keys[a], &keys[b]);
            (if self.sort < 0 { order.reverse() } else { order }).then(a.cmp(&b))
        });
    }

    fn apply(&mut self, action:i32) {
        let before = self.preparing.then(|| self.preview.marked.clone());
        let p=&mut self.preview;
        match action {
            0 => p.marked=(0..p.rows.len()).collect(),
            1 => p.marked.clear(),
            2 => {
                let first=self.batch*p.available;
                p.marked=(first..(first+p.available).min(p.rows.len())).collect();
                self.batch=(self.batch+1)%p.rows.len().div_ceil(p.available);
            }
            3 => {
                let include=self.visible.iter().any(|i|!p.marked.contains(i));
                for &i in &self.visible { if include { p.marked.insert(i); } else { p.marked.remove(&i); } }
            }
            4 => {
                let mut left=p.capacity.unwrap_or(0);
                p.marked=p.marked.iter().copied().filter(|&i|{
                    if !p.organized(i) { return true; }
                    if left==0 { return false; }
                    left-=1;
                    true
                }).collect();
            }
            _ => (),
        }
        self.changed |= before.is_some_and(|old| old != p.marked);
    }

    fn render(&self, dialog:&PackagePreviewWindow) {
        let p=&self.preview;
        let rows=self.visible.iter().map(|&index|{
            let (name,enabled)=&p.rows[index];
            PackageChoice{index:index as i32,name:name.as_str().into(),included:p.marked.contains(&index),
                state:if *enabled{"启用".into()}else{"已停用".into()}}
        }).collect::<Vec<_>>();
        let hidden=p.marked.len()-rows.iter().filter(|r|r.included).count();
        let excess=p.exceeds(&p.marked);
        let mut status=format!("已选 {} / {} 个规则",format_count(p.marked.len()),format_count(p.rows.len()));
        if hidden>0 { status.push_str(&format!("，其中 {} 个未显示",format_count(hidden))); }
        status.push_str(if excess{"；所选规则的整理设置超出当前可用容量。"}else{"。"});
        dialog.set_sort_column(self.sort);
        dialog.set_status(status.into());
        dialog.set_selected(self.selected.and_then(|i|self.visible.iter().position(|n|*n==i)).map_or(-1,|i|i as i32));
        if self.selected.is_none() { dialog.set_summary("".into()); }
        dialog.set_excess(excess);
        dialog.set_toggle_on(rows.is_empty() || rows.iter().any(|row|!row.included));
        dialog.set_can_proceed(!self.preparing && !p.marked.is_empty());
        let batches=p.rows.len().div_ceil(p.available);
        dialog.set_batch(if batches>1 { format!("选择第 {} / {batches} 批",self.batch+1).into() } else { "".into() });
        dialog.set_choices(ModelRc::new(VecModel::from(rows)));
    }

    fn summary(&self,index:usize,detail:&str) -> String {
        let Ok(value)=serde_json::from_str::<Value>(detail) else { return detail.into(); };
        let rule=&value["rule"];
        let (name,enabled)=&self.preview.rows[index];
        let mut text=name.clone();
        if !rule["nameCondition"].is_null() {
            text.push_str(if rule["nameScope"]=="FullPath" {"\n完整路径："}else{"\n名称："});
            text.push_str(&task_conditions::describe_name(&rule["nameCondition"]));
            text.push_str(if rule["nameMatchCase"]==true {"，区分大小写"}else{"，不区分大小写"});
        }
        if rule["nameOnly"]==true { text.push_str("\n仅检查名称。"); }
        else {
            text.push_str(if rule["matchCase"]==true {"\n内容区分大小写。\n"}else{"\n内容不区分大小写。\n"});
            text.push_str(&task_conditions::describe_saved_rule(&rule["condition"])
                .unwrap_or_else(|_|"部分条件无法显示，请确认后再导入。已有规则不会被替换。".into()));
        }
        if self.preview.capacity.is_some() {
            let org=&self.preview.organization[index];
            text.push_str(&format!("\n\n分组：{}\n标记：{}\n状态：{}",if org.group.is_empty(){"未分组"}else{&org.group},
                if org.tags.is_empty(){"无".into()}else{org.tags.join("、")},if *enabled{"启用"}else{"已停用"}));
        }
        text
    }
}

#[derive(Clone)]
struct Link {
    main:slint::Weak<SearchWindow>, window:slint::Weak<PackagePreviewWindow>,
    state:Rc<RefCell<Option<Selection>>>, tx:SyncSender<Command>,
}
impl Link {
    fn inspect(&self) {
        let Some(ui)=self.main.upgrade().filter(|ui|!ui.get_busy()) else {return;};
        let next=self.state.borrow_mut().as_mut().and_then(|s|s.pending.take());
        if let Some(index)=next { submit(&ui,&self.tx,Command::RulePackage(Action::Inspect(index.to_string()))); }
    }

    fn close(&self, proceed:bool) {
        let (Some(ui),Some(dialog))=(self.main.upgrade(),self.window.upgrade()) else {return;};
        if !dialog.window().is_visible() {return;}
        if proceed {
            let mut state=self.state.borrow_mut();
            let Some(s)=state.as_mut() else {return;};
            if s.preparing && !s.waiting { return; }
            if s.changed {
                s.preparing=false;
                s.waiting=false;
                s.changed=false;
                s.render(&dialog);
                dialog.set_status("选择已变化，请重新确认。".into());
                return;
            }
            if let Err(error)=s.preview.validate_selection(&s.preview.marked) {
                dialog.set_status(error.to_string().into());
                return;
            }
            s.preparing=true;
            dialog.set_can_proceed(false);
            dialog.set_status("正在准备所选规则…".into());
            s.waiting=ui.get_busy();
            if s.waiting { return; }
            let p=&s.preview;
            submit(&ui,&self.tx,Command::RulePackage(Action::Selected(p.sha.clone(),p.token.clone(),p.marked.clone())));
            if !ui.get_busy() {
                s.preparing=false;
                s.render(&dialog);
                dialog.set_status("未能提交所选规则，请稍后重试。".into());
            }
            return;
        }
        if ui.get_busy() { ui.invoke_cancel_source_read(); }
        desktop_shell::hide_child_window(ui.window(),dialog.window());
        ui.set_owned_dialog_open(false);
        dialog.set_choices(Default::default());
        dialog.set_summary("".into());
        self.state.borrow_mut().take();
        if crate::rule_menu_ready(&ui) { ui.set_rule_source_return(3); }
        crate::finish_deferred_session_notice(&ui);
    }
}

pub(crate) fn wire(ui:&SearchWindow,dialog:&PackagePreviewWindow,tx:&SyncSender<Command>) {
    desktop_shell::track_window_icons(dialog.window());
    let link=Link{main:ui.as_weak(),window:dialog.as_weak(),state:Rc::default(),tx:tx.clone()};
    let l=link.clone();
    ui.on_package_loaded(move |response|{
        let (Some(ui),Some(dialog))=(l.main.upgrade(),l.window.upgrade()) else {return;};
        if ui.get_owned_dialog_open() || ui.get_exit_pending() || dialog.window().is_visible() {return;}
        let result=(||->Result<()>{
            let response:Value=serde_json::from_str(response.as_str())?;
            let state=Selection::new(preview_reply(ui.get_rule_package_path().as_str().into(),&response)?)?;
            dialog.set_backup(state.preview.capacity.is_some());
            dialog.set_ui_font(ui.get_ui_font());
            dialog.set_dark(ui.get_dark());
            dialog.set_query("".into());
            dialog.set_summary("正在读取规则摘要…".into());
            state.render(&dialog);
            desktop_shell::show_window_owned_by(ui.window(),ui.window(),dialog.window())?;
            ui.set_owned_dialog_open(true);
            *l.state.borrow_mut()=Some(state);
            l.inspect();
            Ok(())
        })();
        if let Err(error)=result {
            ui.set_rule_status(error.to_string().into());
            ui.set_rule_package_status(error.to_string().into());
        }
    });
    let l=link.clone();
    ui.on_package_ready(move || {
        let waiting = l.state.borrow().as_ref().is_some_and(|s| s.waiting);
        if waiting { l.close(true); } else { l.inspect(); }
    });
    let l=link.clone();
    ui.on_package_prepared(move |error| {
        let (Some(ui),Some(dialog))=(l.main.upgrade(),l.window.upgrade()) else {return false;};
        if !dialog.window().is_visible() { return false; }
        let mut state=l.state.borrow_mut();
        let Some(s)=state.as_mut().filter(|s|s.preparing && !s.waiting) else {return false;};
        s.preparing=false;
        if s.changed || !error.is_empty() {
            s.render(&dialog);
            dialog.set_status(if s.changed { "选择已变化，请重新确认。".into() } else { error });
            s.changed=false;
            return false;
        }
        state.take();
        drop(state);
        desktop_shell::hide_child_window(ui.window(),dialog.window());
        ui.set_owned_dialog_open(false);
        dialog.set_choices(Default::default());
        dialog.set_summary("".into());
        true
    });
    let l=link.clone();
    ui.on_package_inspected(move |index,detail|{
        let Some(dialog)=l.window.upgrade() else {return;};
        if let Some(s)=l.state.borrow().as_ref().filter(|s|s.selected==Some(index as usize)) {
            dialog.set_summary(s.summary(index as usize,detail.as_str()).into());
        }
    });
    let l=link.clone();
    dialog.on_filter(move |query|{
        if let (Some(dialog),Some(s))=(l.window.upgrade(),l.state.borrow_mut().as_mut()){
            s.filter(query.as_str());
            s.render(&dialog);
        }
    });
    let l=link.clone();
    dialog.on_sort_by(move |column| {
        if let (Some(dialog), Some(s)) = (l.window.upgrade(), l.state.borrow_mut().as_mut()) {
            s.sort_by(column);
            s.render(&dialog);
            dialog.invoke_show_selected();
        }
    });
    let l=link.clone();
    dialog.on_action(move |action|{
        if let (Some(dialog),Some(s))=(l.window.upgrade(),l.state.borrow_mut().as_mut()){
            s.apply(action);
            s.render(&dialog);
        }
    });
    let l=link.clone();
    dialog.on_mark(move |index,checked|{
        if let (Some(dialog),Some(s))=(l.window.upgrade(),l.state.borrow_mut().as_mut()){
            if !s.visible.contains(&(index as usize)) {return;}
            let changed = if checked {s.preview.marked.insert(index as usize)} else {s.preview.marked.remove(&(index as usize))};
            s.changed |= s.preparing && changed;
            s.render(&dialog);
        }
    });
    let l=link.clone();
    dialog.on_inspect(move |row|{
        if let (Some(dialog),Some(s))=(l.window.upgrade(),l.state.borrow_mut().as_mut()){
            let Some(&index)=s.visible.get(row as usize) else {return;};
            if s.selected==Some(index) {return;}
            s.selected=Some(index);
            s.pending=Some(index);
            dialog.set_selected(row);
            dialog.set_summary("正在读取规则摘要…".into());
        }
        l.inspect();
    });
    let l=link.clone();
    dialog.on_cancel(move ||l.close(false));
    let l=link.clone();
    dialog.on_proceed(move ||l.close(true));
    dialog.window().on_close_requested(move ||{
        link.close(false);
        slint::CloseRequestResponse::KeepWindowShown
    });
}

#[test]
fn filtered_batches_preserve_package_order_and_hidden_choices() {
    let reply=serde_json::json!({"sha256":"A".repeat(64),"token":"B".repeat(64),"backup":true,
        "available":2,"organizationCapacity":1,"rows":[
            {"index":0,"name":"同名","enabled":false,"group":"","tags":[]},
            {"index":1,"name":"同名","enabled":true,"group":"甲组","tags":["ABC"]},
            {"index":2,"name":"普通","enabled":true,"group":"","tags":[]}]});
    let mut s=Selection::new(preview_reply("backup.json".into(),&reply).unwrap()).unwrap();
    assert_eq!(s.preview.marked,BTreeSet::from([0,1]));
    assert!(s.preview.validate_selection(&s.preview.marked).is_err());
    s.preview.rows[0].0 = "Zulu".into();
    s.preview.rows[1].0 = "Zulu".into();
    s.preview.rows[2].0 = "Alpha".into();
    s.preparing=true;
    s.apply(1);
    s.apply(0);
    assert!(s.changed);
    s.preparing=false;
    s.changed=false;
    s.preview.marked=BTreeSet::from([0,1]);
    s.sort_by(1);
    assert_eq!(s.visible,[2,0,1]);
    assert_eq!(s.selected,Some(0));
    s.sort_by(1);
    assert_eq!(s.visible,[0,1,2]);
    s.sort_by(2);
    let first = s.visible.clone();
    s.sort_by(2);
    assert_ne!(s.visible,first);
    assert_eq!(s.preview.marked,BTreeSet::from([0,1]));
    s.sort_by(1);
    s.filter("l");
    assert_eq!(s.visible,[2,0,1]);
    s.filter("abc");
    assert_eq!(s.visible,[1]);
    s.apply(3);
    assert_eq!(s.preview.marked,BTreeSet::from([0]));
    s.filter("甲组");
    s.apply(3);
    s.apply(4);
    assert_eq!(s.preview.marked,BTreeSet::from([0]));
    s.apply(2);
    assert_eq!(s.preview.marked,BTreeSet::from([2]));
    s.apply(0);
    assert!(s.preview.validate_selection(&s.preview.marked).is_err());
    s.apply(4);
    assert_eq!(s.preview.marked,BTreeSet::from([0,2]));
    s.preview.validate_selection(&s.preview.marked).unwrap();
    assert!(s.preview.validate_selection(&BTreeSet::from([9])).is_err());
}
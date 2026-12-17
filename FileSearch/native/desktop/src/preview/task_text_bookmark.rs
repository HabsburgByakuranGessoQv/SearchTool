//! A task bookmark holds coordinates and identities, never the document text.
//! Read the exact segment again; never apply offsets to an unrelated first page.
use super::{Source, FindLayout, Segment, Work, TaskView, DocumentLayout, WINDOWS, restore, CHARACTERS};
use crate::{State, SearchWindow, Peer, Result, preview_find, selected_context, require};
use slint::{ComponentHandle, Timer, Weak};
use std::{cell::RefCell, sync::{Arc,atomic::{AtomicBool,Ordering}}, time::Duration};

const UNCONFIRMED: &str = "原文字位置无法确认，已保留新打开的预览。";

#[derive(Clone, serde::Serialize)]
pub(crate) struct TaskText {
    source: Source,
    layout: Option<FindLayout>,
    offset: u64,
    selection: (i32,i32),
    top: Option<usize>,
    left: f32,
    vertical: f32,
    rule: Option<String>,
    find: Option<Find>,
    current_source: bool,
    origin:Option<Box<TaskText>>,
    prefix:Option<(usize,String)>,
}

#[derive(Clone, serde::Serialize)]
struct Find {
    text: String,
    match_case: bool,
    visible: bool,
    generation: i32,
    hit: Option<u64>,
}

struct PendingFind {
    revision: String,
    item: String,
    generation: i32,
    text: String,
    match_case: bool,
    session: preview_find::Session,
}

thread_local! {
    static FIND: RefCell<Option<PendingFind>> = const { RefCell::new(None) };
}

impl PendingFind {
    fn matches(&self, ui: &SearchWindow) -> bool {
        self.revision == ui.get_page_revision().as_str() && self.item == ui.get_selected().as_str() &&
            self.generation == ui.get_preview_find_generation() && self.text == ui.get_preview_find_text().as_str() &&
            self.match_case == ui.get_preview_find_case()
    }
}

pub(crate) fn take_find_session(ui: &SearchWindow) -> Option<preview_find::Session> {
    FIND.with_borrow_mut(|slot|slot.take().filter(|p|p.matches(ui)).map(|p|p.session))
}

impl TaskText {
    pub fn changing_tab(ui:&SearchWindow,mode:i32) {
        let prior=ui.get_preview_mode();
        if prior==mode {return;}
        if mode==3 {
            WINDOWS.with_borrow_mut(|w|w.behind_match=None);
        } else if prior==2 && mode==1 {
            let mut mark=Self::capture(ui);
            if let Some(find)=mark.as_mut().and_then(|m|m.find.as_mut()) {find.visible=false;}
            WINDOWS.with_borrow_mut(|w|w.behind_match=mark);
        } else if prior==1 && mode==2 {
            let Some(mark)=Self::capture(ui) else{return;};
            let revision=ui.get_page_revision().to_string();
            let weak=ui.as_weak();
            let cancel=Arc::new(AtomicBool::new(false));
            crate::arm_preview_restore(ui,cancel.clone());
            Timer::single_shot(Duration::ZERO,move||{
                let Some(ui)=weak.upgrade() else{return;};
                if cancel.load(Ordering::Acquire) || !current(&ui,&revision,&mark.source.item)
                    || ui.get_preview_mode()!=2 || !mark.still_published(&ui) {return;}
                mark.position(&ui);
            });
        }
    }

    fn still_published(&self,ui:&SearchWindow)->bool {
        if (ui.get_preview_text_anchor(),ui.get_preview_text_cursor())!=self.selection {return false;}
        WINDOWS.with_borrow(|w|w.target(ui).is_some_and(|(_,frame,_)|
            self.source==frame.source && self.offset==frame.offset && self.layout==frame.find_layout
            && self.selection==frame.selection))
    }

    fn position(&self,ui:&SearchWindow){
        let top=self.top.and_then(|byte|DocumentLayout::read_named(ui.window(),"main-preview-document")
            .map(|layout|layout.row_top(byte))).unwrap_or(self.vertical);
        ui.invoke_restore_task_text_position(top,self.left);
    }

    pub fn capture(ui: &SearchWindow) -> Option<Self> {
        if !ui.get_result_preview_enabled() || ui.get_preview_finding() ||
            ui.get_preview_visual_loading() || ui.get_preview_find_composing() || ui.get_preview_restart_required() { return None; }
        if ui.get_preview_mode()==1 {
            return WINDOWS.with_borrow(|w|w.behind_match.clone()).filter(|m|m.still_published(ui));
        }
        if ui.get_preview_mode()!=2 {return None;}
        let (_,frame,_)=WINDOWS.with_borrow(|windows|windows.target(ui))?;
        let selection=(ui.get_preview_text_anchor(),ui.get_preview_text_cursor());
        if !restore::valid_selection(&frame.text,selection) {return None;}
        let vertical=-ui.get_preview_text_view_y();
        let left=-ui.get_preview_text_view_x();
        if !vertical.is_finite() || !left.is_finite() {return None;}
        let top=DocumentLayout::read_named(ui.window(),"main-preview-document")
            .map(|layout|layout.offset(0.,vertical+1.)).filter(|&i|frame.text.is_char_boundary(i));
        let find=frame.find_layout.as_ref().filter(|l|l.rule.is_none()).map(|layout| {
            let hit=FIND.with_borrow(|slot|slot.as_ref().filter(|p|p.matches(ui))
                .and_then(|p|p.session.hit_for(&frame.source.hash,&frame.source.provider,&layout.hash)));
            Find{text:ui.get_preview_find_text().into(),match_case:ui.get_preview_find_case(),
                visible:ui.get_preview_find_open(),generation:ui.get_preview_find_generation(),hit}
        });
        let prefix=if frame.find_layout.as_ref().is_some_and(|l|l.current.is_some()){
            Some((frame.text.len(),crate::current_rules::fingerprint(&serde_json::Value::String(frame.text.to_string())).ok()?))
        } else {None};
        Some(Self{prefix,origin:None,source:frame.source,layout:frame.find_layout,offset:frame.offset,selection,top,
            left:left.max(0.),vertical:vertical.max(0.),rule:None,find,current_source:false})
    }

    #[cfg(test)]
    pub(crate) fn verify_match_tab() {
        let ui=SearchWindow::new().unwrap();
        ui.set_section(0);
        ui.set_result_preview_enabled(true);
        ui.set_page_revision("42".into());
        ui.set_selected("file".into());
        ui.set_preview_text("中😀文".into());
        ui.set_preview_mode(2);
        let frame=Segment{source:Source{job:"job".into(),item:"file".into(),sequence:7,hash:"a".repeat(64),
            provider:"text".into(),layout:"b".repeat(64)},offset:16384,text:ui.get_preview_text(),length:4,
            more:false,find_layout:None,selection:(0,0),rule_ranges:Arc::from([])};
        super::publish("42".into(),Some(frame.clone()),None);
        let (sender, _receiver) = std::sync::mpsc::sync_channel(1);
        super::restore::start(usize::MAX,&ui,&sender);
        assert!(crate::task_navigation::Position::capture(&ui).text.is_some());
        Self::changing_tab(&ui,1);
        ui.set_preview_mode(1);
        super::restore::start(usize::MAX,&ui,&sender);
        let hidden=Self::capture(&ui).unwrap();
        assert_eq!((hidden.offset,hidden.source.sequence),(16384,7));
        ui.set_selected("other".into());
        assert!(Self::capture(&ui).is_none());
        ui.set_selected("file".into());
        ui.set_page_revision("43".into());
        assert!(Self::capture(&ui).is_none());
        ui.set_page_revision("42".into());
        let mut changed=frame;
        changed.source.hash="c".repeat(64);
        super::publish("42".into(),Some(changed),None);
        assert!(Self::capture(&ui).is_none());
        super::publish("42".into(),None,None);
    }

    pub fn current_origin(ui:&SearchWindow)->Option<Box<Self>> {
        if ui.get_preview_current_note().is_empty() {return None;}
        Self::capture(ui).filter(|v|v.prefix.is_some()).map(Box::new)
    }

    pub fn bind(&mut self, state:&State) -> bool {
        let Some(basis)=&state.preview_basis else {return false;};
        if state.job.as_deref()!=Some(&self.source.job) || self.source.item!=basis.item ||
            self.source.sequence!=basis.sequence {return false;}
        self.rule=basis.scope_id().map(str::to_owned);
        self.current_source=basis.find_current_source;
        if let Some(layout)=&self.layout {
            if let Some(rule)=&layout.rule {return rule==&self.rule;}
            if let Some(find)=&mut self.find {
                self.origin=basis.return_view.clone();
                if let Some((_,session))=basis.find.as_ref().filter(|(generation,_)|*generation==find.generation) {
                    find.hit=session.hit_for(&self.source.hash,&self.source.provider,&layout.hash);
                }
            }
        }
        true
    }

    fn verified_frame(&self, reply:&serde_json::Value) -> Option<Segment> {
        let mut frame=Segment::from_reply(self.source.clone(),self.layout.clone(),self.offset,reply,CHARACTERS)?;
        if frame.offset!=self.offset || !restore::valid_selection(&frame.text,self.selection) ||
            self.top.is_some_and(|byte|!frame.text.is_char_boundary(byte)) {return None;}
        if let Some((len,digest))=&self.prefix {
            let text=frame.text.get(..*len)?;
            if crate::current_rules::fingerprint(&serde_json::Value::String(text.to_owned())).ok()?.as_str()!=digest {return None;}
            if frame.text.len()>*len {
                let length=text.encode_utf16().count() as u64;
                frame.text=text.into();
                frame.length=length;
                frame.more=true;
            }
        }
        frame.selection=self.selection;
        Some(frame)
    }

    pub fn restore(self, state:&mut State, peer:&mut Peer, weak:&Weak<SearchWindow>, cancel:Arc<AtomicBool>, match_tab:bool) -> Result<()> {
        let source=&self.source;
        let revision=state.page_revision.to_string();
        let basis=state.preview_basis.as_mut().ok_or(UNCONFIRMED)?;
        let mark=self.layout.as_ref().and_then(|l|l.current.as_ref());
        let origin=self.origin.as_deref();
        let needs_current=mark.is_some() || origin.is_some();
        require(state.job.as_deref()==Some(&source.job) && basis.item==source.item &&
            basis.sequence==source.sequence && (if needs_current {basis.use_current() && self.current_source}
                else {basis.can_find() && basis.find_current_source==self.current_source}),UNCONFIRMED)?;
        let index=basis.scope_index(self.rule.as_deref()).ok_or(UNCONFIRMED)?;
        require(!cancel.load(Ordering::Acquire),UNCONFIRMED)?;
        let mut session=None;
        let mut navigation=None;
        let mut restored=None;
        if let Some(origin)=origin {
            let prior=origin.layout.as_ref().and_then(|l|l.current.as_ref()).ok_or(UNCONFIRMED)?;
            require(origin.source.job==source.job && origin.source.item==source.item && origin.source.sequence==source.sequence &&
                origin.source.hash.eq_ignore_ascii_case(&source.hash) && origin.source.provider==source.provider &&
                origin.rule==self.rule && self.find.is_some(),UNCONFIRMED)?;
            let target=crate::current_rules::Target{request:state.frozen_request.as_ref().ok_or(UNCONFIRMED)?,
                job:&source.job,item:&source.item,sequence:source.sequence,rule:self.rule.as_deref()};
            let fresh=target.restore(prior,|op,payload|peer.read_selected_hit(op,payload,&cancel))?;
            require(fresh.source()==(source.hash.as_str(),source.provider.as_str()),UNCONFIRMED)?;
            let request=Work::page_request(&origin.source,origin.offset,origin.layout.as_ref());
            origin.verified_frame(&peer.read_selected_hit("preview",request,&cancel)?).ok_or(UNCONFIRMED)?;
            restored=Some(fresh);
        }
        if let Some(layout)=&self.layout {
            if let Some(mark)=mark {
                require(layout.rule.as_ref()==Some(&self.rule) && layout.anchor==mark.anchor,UNCONFIRMED)?;
                let target=crate::current_rules::Target{request:state.frozen_request.as_ref().ok_or(UNCONFIRMED)?,
                    job:&source.job,item:&source.item,sequence:source.sequence,rule:self.rule.as_deref()};
                let fresh=target.restore(mark,|op,payload|peer.read_selected_hit(op,payload,&cancel))?;
                require(fresh.source()==(source.hash.as_str(),source.provider.as_str()),UNCONFIRMED)?;
                restored=Some(fresh);
            } else if let Some(rule)=&layout.rule {
                require(rule==&self.rule,UNCONFIRMED)?;
                let item=state.items.iter().find(|i|i.id==source.item).or_else(||state.selection.item(&source.item)).ok_or(UNCONFIRMED)?;
                let request=basis.context_for_scope(&source.job,item,index)?;
                require(request.source.0.eq_ignore_ascii_case(&source.hash) && request.source.1==source.provider,UNCONFIRMED)?;
                navigation=Some(selected_context::Navigation::restore(&request,layout.anchor.ok_or(UNCONFIRMED)?,
                    &layout.hash,&layout.coverage,|op,payload|peer.read_selected_hit(op,payload,&cancel))?);
            } else if let Some(find)=&self.find {
                if let Some(hit)=find.hit {
                    let query=preview_find::Query{job:&source.job,item:&source.item,sequence:source.sequence,
                        text:&find.text,backward:false,match_case:find.match_case,current_source:self.current_source};
                    session=Some(preview_find::Session::confirm(query,&source.hash,&source.provider,&layout.hash,
                        &layout.coverage,hit,|payload|peer.read_preview_find("findInFile",payload,&cancel))?);
                }
            }
        }
        let mut request=Work::page_request(source,self.offset,self.layout.as_ref());
        if self.current_source && mark.is_none() {request["currentSource"]=serde_json::Value::Bool(true);}
        let reply=peer.read_selected_hit("preview",request,&cancel)?;
        let frame=self.verified_frame(&reply).ok_or(UNCONFIRMED)?;
        require(!cancel.load(Ordering::Acquire),UNCONFIRMED)?;
        basis.select_scope(index)?;
        if restored.is_some() {basis.return_view=self.origin.clone();basis.current=restored;basis.find_current_source=true;}
        let display=basis.display();
        let directions=navigation.as_ref().map(selected_context::Navigation::directions)
            .or_else(||basis.current.as_ref().map(crate::current_rules::Session::directions)).unwrap_or((true,true));
        let pair=navigation.as_ref().and_then(selected_context::Navigation::pair)
            .or_else(||basis.current.as_ref().and_then(crate::current_rules::Session::pair));
        let displayed=self.layout.as_ref().and_then(|l|l.anchor).is_some_and(|a|a.displayed);
        if let Some(nav)=navigation {state.preview_hit_navigation=Some((source.item.clone(),revision.clone(),index as i32,nav));}
        let task=TaskView::capture(state);
        crate::post(weak,move|ui|{
            if cancel.load(Ordering::Acquire) || !current(&ui,&revision,&frame.source.item) {return;}
            crate::render_preview_basis(&ui,Some(display));
            crate::set_hit_directions(&ui,directions);
            ui.set_preview_basis_index(index as i32);
            ui.set_preview_find_source(true);
            ui.invoke_restore_task_preview(if match_tab {1}else{2},0);
            ui.set_preview_text(frame.text.clone());
            ui.set_preview_note(if self.layout.as_ref().is_some_and(|l|l.coverage=="Partial") {
                "已恢复已读取范围中的原文位置，其余内容尚未确认。"
            } else {"已恢复原文位置。"}.into());
            ui.invoke_select_preview_text(self.selection.0,self.selection.1);
            super::publish(revision.clone(),Some(frame.clone()),task);
            super::show_pair(&ui,pair,displayed);
            if match_tab {
                WINDOWS.with_borrow_mut(|w|w.behind_match=Some(self.clone()));
            }
            let weak=ui.as_weak();
            Timer::single_shot(Duration::from_millis(32),move||{
                let Some(ui)=weak.upgrade() else {return;};
                if cancel.load(Ordering::Acquire) || ui.get_preview_find_composing() ||
                    !current(&ui,&revision,&frame.source.item) || ui.get_preview_mode()!=(if match_tab {1}else{2}) ||
                    ui.get_preview_text()!=frame.text || ui.get_preview_finding() ||
                    (ui.get_preview_text_anchor(),ui.get_preview_text_cursor())!=self.selection {return;}
                if let Some(find)=&self.find {
                    ui.set_preview_find_text(find.text.as_str().into());
                    ui.set_preview_find_case(find.match_case);
                    ui.set_preview_find_open(find.visible);
                    if let Some(session)=session {
                        let find=find.clone();
                        let w=ui.as_weak();
                        let id=frame.source.item.clone();
                        let page=revision.clone();
                        Timer::single_shot(Duration::ZERO,move||{
                            let Some(ui)=w.upgrade() else {return;};
                            if cancel.load(Ordering::Acquire) || ui.get_preview_find_composing() ||
                                !current(&ui,&page,&id) || ui.get_preview_finding() || ui.get_preview_find_text()!=find.text.as_str() ||
                                ui.get_preview_find_case()!=find.match_case || ui.get_preview_find_open()!=find.visible {return;}
                            FIND.with_borrow_mut(|slot|*slot=Some(PendingFind{revision:page,item:id,
                                generation:ui.get_preview_find_generation(),text:find.text,match_case:find.match_case,session}));
                        });
                    }
                }
                if !match_tab {self.position(&ui);}
            });
        });
        Ok(())
    }
}

fn current(ui:&SearchWindow, revision:&str, id:&str)->bool {
    ui.get_page_revision()==revision && ui.get_selected()==id && ui.get_section()==0 &&
        ui.get_result_preview_enabled() && !ui.get_exit_pending() && !ui.get_exit_preparing()
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn task_text_rejects_wrong_segment_source_layout_and_split_unicode_selection() {
        let source=Source{job:"job".into(),item:"file".into(),sequence:1,hash:"a".repeat(64),
            provider:"text".into(),layout:"b".repeat(64)};
        let mut mark=TaskText{source,layout:None,offset:16384,selection:(3,7),top:Some(3),left:0.,vertical:0.,
            rule:None,find:None,current_source:false,origin:None,prefix:None};
        let reply=json!({"offset":16384,"text":"中😀文","hasMore":false,"contentStatus":"Available",
            "contentSourceHash":"A".repeat(64),"contentProvider":"text","contentLayoutHash":"B".repeat(64),"sourceChanged":false});
        assert_eq!(mark.verified_frame(&reply).unwrap().selection,(3,7));
        for (key,value) in [("offset",json!(0)),("contentSourceHash",json!("c".repeat(64))),
            ("contentLayoutHash",json!("d".repeat(64))),("partialReadBoundary",json!(true)),("sourceChanged",json!(true))] {
            let mut other=reply.clone(); other[key]=value;
            assert!(mark.verified_frame(&other).is_none());
        }
        mark.selection=(3,5);
        assert!(mark.verified_frame(&reply).is_none());
    }
}

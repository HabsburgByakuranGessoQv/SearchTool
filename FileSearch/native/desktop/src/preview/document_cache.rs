
use crate::{desktop_preferences, grouped_count, post, require, submit, Command, Peer, Result, SearchWindow, SettingsWindow};
use serde_json::{json, Value};
use slint::ComponentHandle;
use std::{path::Path,sync::mpsc::SyncSender,time::{Duration,Instant}};

const MEMORY: &str = "documentParseCacheEnabled";
const DISK: &str = "documentParseCachePersistent";
const INVALID: &str = "文档解析缓存状态无效。";

fn flag(value:&Value, key:&str) -> Result<bool> {
    value[key].as_bool().ok_or_else(||INVALID.into())
}

fn validate(value:&Value, memory:Option<bool>) -> Result<()> {
    let disk=memory.is_some();
    let available=flag(value,"available")?;
    let capacity=value["capacityBytes"].as_u64().ok_or(INVALID)?;
    require((1..=if disk {256<<20} else {64<<20}).contains(&capacity)
        && flag(value,"enabled")? == (available && flag(value,"configuredEnabled")? && memory.unwrap_or(true))
        && value["configuredEnabled"].is_boolean(),INVALID)?;
    let saved=value.get("persistedEnabled").ok_or(INVALID)?;
    let notice=value.get("notice").ok_or(INVALID)?;
    require((saved.is_boolean() || saved.is_null()) && (notice.as_str().is_some_and(|s|(1..=1024).contains(&s.encode_utf16().count()))
        || (notice.is_null() && !saved.is_null() && (!disk || available))),INVALID)?;
    let metric=|name:&str,limit:u64|value.get(name).is_some_and(|v|if available {v.as_u64().is_some_and(|n|n<=limit)} else {v.is_null()});
    require(metric("entries",if disk {64}else{32}) && if disk {metric("storedBytes",1<<31)}
        else {metric("retainedBytes",capacity) && metric("hits",i64::MAX as u64) && metric("misses",i64::MAX as u64)},INVALID)?;
    if !disk && !value["persistence"].is_null() {validate(&value["persistence"],Some(flag(value,"enabled")?))?;}
    Ok(())
}

fn applied(value:&Value) -> bool {
    let Some(saved)=value["persistedEnabled"].as_bool() else {return false;};
    if value["available"]!=true || value["enabled"]!=saved {return false;}
    let disk=&value["persistence"];
    if disk.is_null() {return true;}
    let Some(keep)=disk["persistedEnabled"].as_bool() else {return false;};
    let expected=saved && keep;
    disk["configuredEnabled"]==expected && (!expected || (disk["available"]==true && disk["enabled"]==true))
}

fn describe(value:&Value) -> (String,String) {
    let mib=|v:&Value|v.as_u64().unwrap_or_default() as f64/1048576.;
    let mut summary=if value["available"]==true {
        format!("本次已{}，保留 {} 项。内存估算 {:.1} / {:.0} MiB，已复用 {} 次。",
            if value["enabled"]==true {"启用"}else{"停用"},value["entries"],mib(&value["retainedBytes"]),
            mib(&value["capacityBytes"]),grouped_count(value["hits"].as_u64().unwrap_or_default()))
    } else {"本次缓存不可用，按原方式读取文档。".into()};
    if value["persistedEnabled"].is_boolean() && (value["available"]!=true || value["enabled"]!=value["persistedEnabled"]) {
        summary.push_str(" 已保存开关尚未在后台确认，可点“应用已保存开关”。");
    }
    if let Some(notice)=value["notice"].as_str() {summary.push(' ');summary.push_str(notice);}
    let disk=&value["persistence"];
    if disk.is_null() {return (summary,"当前后台未提供持久缓存状态。".into());}
    let mut status=if disk["available"]==true {
        format!("磁盘保留 {} 项，密文 {:.1} / {:.0} MiB。",disk["entries"],mib(&disk["storedBytes"]),mib(&disk["capacityBytes"]))
    } else {"磁盘占用暂时无法确认。".into()};
    status.push_str(if disk["enabled"]==true {" 跨重启复用已启用。"}else if disk["configuredEnabled"]==true {
        " 跨重启复用暂不可用，普通读取仍可继续。"
    } else {" 跨重启复用已停用；此前记录仍保留。"});
    if disk["persistedEnabled"]==true && value["persistedEnabled"]==false {
        status.push_str(" 已保存跨重启选项，需启用文档复用后生效。");
    }
    if !applied(value) {status.push_str(" 保存值与后台状态尚未全部确认，可应用已保存开关。");}
    if let Some(notice)=disk["notice"].as_str() {status.push(' ');status.push_str(notice);}
    (summary,status)
}

pub(crate) struct Work {
    window:slint::Weak<SettingsWindow>, action:i32, requested:bool,
}

impl Work {
    pub(crate) fn run(self,peer:&mut Peer,data:&Path,weak:&slint::Weak<SearchWindow>) {
        let Self {window,action,mut requested}=self;
        let deadline=Instant::now()+Duration::from_secs(10);
        let mut committed=false;
        let result=(||->Result<Value>{
            if matches!(action,3|5) {
                let current=peer.parse_cache_control("documentParseCacheState",json!({}),deadline)?;
                validate(&current,None)?;
                requested=flag(&current,"persistedEnabled")?;
            }
            if matches!(action,1|2) {
                let key=if action==1 {MEMORY}else{DISK};
                desktop_preferences::update(data,|fields|{
                    for (name,value) in fields.iter() {
                        for known in [MEMORY,DISK] {
                            if name.eq_ignore_ascii_case(known) {require(name==known && value.is_boolean(),"请先检查或恢复本机设置。")?;}
                        }
                    }
                    fields.insert(key.into(),json!(requested));
                    Ok(true)
                })?;
                committed=true;
            }
            let (rpc,payload)=match action {
                0=>("documentParseCacheState",json!({})),
                1|3|5=>("documentParseCacheApply",json!({"enabled":requested})),
                2=>("documentParseCachePersist",json!({"enabled":requested})),
                4=>("documentParseCacheClear",json!({})),
                _=>return Err(INVALID.into()),
            };
            let value=peer.parse_cache_control(rpc,payload,deadline)?;
            validate(&value,None)?;
            Ok(value)
        })().map_err(|e|e.to_string());
        post(weak,move |_|{
            let Some(dialog)=window.upgrade() else {return;};
            dialog.set_cache_busy(false);
            match result {
                Ok(value)=>{
                    let disk=&value["persistence"];
                    let saved=value["persistedEnabled"].as_bool();
                    let keep=disk["persistedEnabled"].as_bool();
                    dialog.set_cache_enabled(saved.unwrap_or(value["enabled"]==true));
                    dialog.set_cache_persistent(keep.unwrap_or(disk["configuredEnabled"]==true));
                    dialog.set_cache_can_save(saved.is_some());
                    dialog.set_cache_can_persist(keep.is_some());
                    dialog.set_cache_can_apply(saved.is_some());
                    dialog.set_cache_can_clear(value["entries"].as_u64().unwrap_or(0)>0 || !disk.is_null());
                    if action==5 && applied(&value) && saved==Some(requested) {
                        dialog.set_appearance_status("已恢复默认设置，原文件已保存在数据目录。".into());
                    }
                    let (mut status,disk_status)=describe(&value);
                    if action==4 {status.insert_str(0,"已清空此前保留的解析内容；并行读取可产生新缓存。 ");}
                    if matches!(action,1..=3) && (!applied(&value) || (if action==2 {keep}else{saved})!=Some(requested)) {
                        status.insert_str(0,if committed {"开关已保存，但后台尚未采用该设置。 "}else{"后台开关仍未确认，请刷新查看。 "});
                    }
                    dialog.set_cache_status(status.into());
                    dialog.set_cache_disk_status(disk_status.into());
                }
                Err(error)=>{
                    if !committed && action==1 {dialog.set_cache_enabled(!requested);}
                    if !committed && action==2 {dialog.set_cache_persistent(!requested);}
                    dialog.set_cache_can_save(false);
                    dialog.set_cache_can_persist(false);
                    dialog.set_cache_can_clear(false);
                    dialog.set_cache_can_apply(false);
                    let prefix=if committed {"开关已保存，后台状态未确认，点刷新核对，未重复提交。"}
                        else if action==0 {"暂时无法读取缓存状态。"}else{"设置或后台操作未全部确认，点刷新核对，未重复提交。"};
                    dialog.set_cache_status(format!("{prefix} {}",error.chars().take(512).collect::<String>()).into());
                    dialog.set_cache_disk_status("磁盘占用暂时无法确认。".into());
                }
            }
        });
    }
}

pub(super) fn wire(main:&SearchWindow,settings:&SettingsWindow,tx:&SyncSender<Command>) {
    let (main,dialog,tx)=(main.as_weak(),settings.as_weak(),tx.clone());
    settings.on_cache_action(move |action,requested|{
        let (Some(ui),Some(settings))=(main.upgrade(),dialog.upgrade()) else{return;};
        if settings.get_cache_busy() {return;}
        if ui.get_ready() && !ui.get_busy() && !ui.get_index_running() && !ui.get_exit_pending() {
            submit(&ui,&tx,Command::ParseCache(Work{window:dialog.clone(),action,requested}));
            if ui.get_busy() {
                settings.set_cache_busy(true);
                settings.set_cache_status("正在核对缓存状态…".into());
                return;
            }
        }
        if action==1 {settings.set_cache_enabled(!requested);}
        if action==2 {settings.set_cache_persistent(!requested);}
        settings.set_cache_status("后台正忙，操作未提交，请稍后刷新。".into());
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fixture()->Value {
        json!({"available":true,"configuredEnabled":true,"enabled":true,"persistedEnabled":true,
            "entries":32,"retainedBytes":67108864,"capacityBytes":67108864,"hits":1234,"misses":1,"notice":null,
            "persistence":{"available":true,"configuredEnabled":false,"enabled":false,"persistedEnabled":false,
                "entries":64,"storedBytes":2147483648u64,"capacityBytes":268435456,"notice":null}})
    }

    #[test]
    fn memory_and_persistence_require_independent_confirmation() {
        let mut state=fixture();
        validate(&state,None).unwrap();
        assert!(applied(&state));
        assert!(describe(&state).0.contains("1,234"));
        state["persistence"]["persistedEnabled"]=true.into();
        assert!(!applied(&state));
        state["configuredEnabled"]=false.into();
        state["persistedEnabled"]=false.into();
        state["enabled"]=false.into();
        validate(&state,None).unwrap();
        assert!(applied(&state));
        assert!(describe(&state).1.contains("需启用文档复用后生效"));
        state["persistence"]["enabled"]=true.into();
        assert!(validate(&state,None).is_err());
    }

    #[test]
    fn reject_inconsistent_statistics_and_unexplained_unknowns() {
        for (key,value) in [("entries",json!(33)),("hits",Value::Null),("misses",json!(-1)),
            ("capacityBytes",json!(0)),("retainedBytes",json!(67108865)),("persistedEnabled",Value::Null)] {
            let mut state=fixture();
            state[key]=value;
            assert!(validate(&state,None).is_err());
        }
        let mut state=fixture();
        state["persistence"]["storedBytes"]=json!(2147483649u64);
        assert!(validate(&state,None).is_err());
        state["persistence"]=Value::Null;
        state["available"]=false.into();
        state["enabled"]=false.into();
        for key in ["entries","hits","misses","retainedBytes"] {state[key]=Value::Null;}
        validate(&state,None).unwrap();
        assert!(!applied(&state));
    }
}
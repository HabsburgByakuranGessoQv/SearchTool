//! Startup-only recovery surface. It deliberately has no Peer, worker or
//! search-window references: repair a pointer and close before any Host launch.
use super::{data_location::{Recovery,Pending},desktop_shell,evidence,system_font,DataRecoveryWindow,Result,Row};
use serde_json::json;
use slint::{ComponentHandle,ModelRc,VecModel};
use std::{path::Path,rc::Rc};

pub(super) fn run_migration(root:&Path,pending:Pending,reason:&str)->Result<()>{
    let ui=DataRecoveryWindow::new()?;
    desktop_shell::track_window_icons(ui.window());
    ui.set_ui_font(system_font::select().family.into());
    ui.set_heading("迁移尚未生效".into());
    ui.set_introduction("原数据与复制后的数据均保留。本次未启动业务后台，不会自动改用另一处位置。".into());
    ui.set_reason(reason.into());
    ui.set_choices_title("选择下一次启动的位置".into());
    ui.set_confirmation_note("重试必须通过原副本校验；已经尝试启动的新位置须确认后台空闲后才能返回原数据。确认前备份未决迁移配置。".into());
    ui.set_confirm_text("确认恢复操作".into());
    let choices=pending.recovery_choices(root);
    ui.set_recoverable(!choices.is_empty());
    ui.set_choices(ModelRc::new(VecModel::from(choices.iter().map(|(key,name,path)|Row{
        key:key.clone().into(),name:name.clone().into(),detail:path.display().to_string().into(),badge:"".into(),
    }).collect::<Vec<_>>())));
    if choices.is_empty(){ui.set_status("没有可以确认身份的数据位置。请保留原数据和配置。".into());}
    evidence(root,"data-migration-recovery-open",&json!({"attempted":pending.attempted(),"choices":choices.iter().map(|(key,_,_)|key).collect::<Vec<_>>(),"hostStarted":false}))?;
    let weak=ui.as_weak();let owned=root.to_owned();
    ui.on_repair(move|action|{
        let Some(ui)=weak.upgrade()else{return;};
        if ui.get_repaired()||!ui.get_recoverable(){return;}
        match pending.recover(&owned,action.as_str()){
            Ok(backup)=>{
                ui.set_repaired(true);
                let logged=evidence(&owned,"data-migration-recovered",&json!({"action":action.as_str(),"backup":backup,"hostStarted":false})).is_ok();
                ui.set_status(format!("恢复选择已保存，请关闭后重新打开软件。原配置备份：{}。{}",backup.display(),
                    if logged{""}else{"验收记录写入失败。"}).into());
            },
            Err(e)=>{
                let message=format!("未恢复：{e}。原数据及副本保留。");
                let _=evidence(&owned,"data-migration-recovery-refused",&json!({"reason":message,"hostStarted":false}));
                ui.set_recoverable(false);ui.set_status(message.into());
            }
        }
    });
    ui.on_finish(||{let _=slint::quit_event_loop();});
    ui.run()?;
    if ui.get_repaired(){Ok(())}else{
        let _=evidence(root,"data-migration-recovery-cancelled",&json!({"hostStarted":false}));
        Err("未决迁移保持不变，未启动后台".into())
    }
}

pub(super) fn run(root:&Path,reason:&str)->Result<()>{
    let ui=DataRecoveryWindow::new()?;
    desktop_shell::track_window_icons(ui.window());
    ui.set_ui_font(system_font::select().family.into());
    ui.set_reason(reason.into());
    let recovery=match Recovery::inspect(root){
        Ok(recovery)=>{
            let rows=recovery.choices().iter().map(|(selection,path)|Row{
                key:selection.label().into(),
                name:if selection.label()=="data"{"原数据空间".into()}else{selection.label().into()},
                detail:path.display().to_string().into(),badge:"".into(),
            }).collect::<Vec<_>>();
            evidence(root,"data-recovery-open",&json!({"recoverable":true,"choices":recovery.choices().iter().map(|(s,_)|s.label()).collect::<Vec<_>>(),"hostStarted":false}))?;
            ui.set_choices(ModelRc::new(VecModel::from(rows)));
            ui.set_recoverable(true);
            Some(Rc::new(recovery))
        },
        Err(e)=>{
            let message=format!("无法安全恢复：{e}。请保留当前数据与配置。");
            evidence(root,"data-recovery-open",&json!({"recoverable":false,"reason":message,"hostStarted":false}))?;
            ui.set_status(message.into());None
        }
    };
    let weak=ui.as_weak();let owned=root.to_owned();
    ui.on_repair(move|label|{
        let Some(ui)=weak.upgrade()else{return;};
        if ui.get_repaired()||!ui.get_recoverable(){return;}
        let Some(recovery)=recovery.as_ref()else{return;};
        match recovery.repair(&owned,label.as_str()){
            Ok(backup)=>{
                ui.set_repaired(true);
                let logged=evidence(&owned,"data-recovery-repaired",&json!({"selection":label.as_str(),"backup":backup,"hostStarted":false})).is_ok();
                ui.set_status(format!("已恢复启动位置。原配置备份：{}。请关闭后重新打开软件。{}",backup.display(),
                    if logged{""}else{"（开发验收记录写入失败）"}).into());
            },
            Err(e)=>{
                let message=format!("未恢复：{e}");
                let _=evidence(&owned,"data-recovery-rejected",&json!({"reason":message,"hostStarted":false}));
                // A failed optimistic transaction may leave a preserved
                // backup or stage. Require fresh observation next launch.
                ui.set_recoverable(false);ui.set_status(message.into());
            }
        }
    });
    ui.on_finish(||{let _=slint::quit_event_loop();});
    ui.run()?;
    if ui.get_repaired(){Ok(())}else{
        let _=evidence(root,"data-recovery-cancelled",&json!({"hostStarted":false}));
        Err("启动位置未恢复，未启动后台".into())
    }
}

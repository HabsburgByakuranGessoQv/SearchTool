use super::{data_location::{self,Pending},field,history_tasks::History,owned_client,package_entry,preview_entry,profile_copy,require,Result};
use serde_json::{json,Value};
use std::{ffi::OsString,path::Path};

pub(super) fn run(args:&[OsString])->Result<()>{
    let command=args.first().and_then(|value|value.to_str());
    let receipt=match (command,args.len()){
        (Some("--import-wpf-data"),3)=>{
            let name=args[2].to_str().ok_or("旧数据副本名称无效")?;
            let source=Path::new(&args[1]);
            require(source.is_absolute(),"请输入旧版数据的完整本机路径")?;
            let entry=preview_entry::open()?;
            data_location::prepare_wpf_import(&entry.root,source,name,&entry.protected)?
        },
        (Some("--finish-data-upgrade"),1)=>{
            let entry=preview_entry::open()?;
            finish(&entry)?
        },
        (Some("--recover-data-upgrade"),2)=>{
            let action=args[1].to_str().ok_or("恢复操作无效")?;
            require(matches!(action,"restore"|"retry"),"请选择 restore 或 retry")?;
            let entry=preview_entry::open()?;
            let pending=Pending::inspect(&entry.root)?.ok_or("当前没有未决的数据升级")?;
            let backup=pending.recover(&entry.root,action)?;
            json!({"mode":"recover-data-upgrade","action":action,"backup":backup})
        },
        _=>return Err("不支持此数据升级命令或命令参数".into()),
    };
    println!("{}",receipt);
    Ok(())
}

pub(super) fn finish(entry:&preview_entry::Entry)->Result<Value>{
    let root=&entry.root;
    let pending=Pending::inspect(root)?.ok_or("当前没有未决的数据升级")?;
    let (_,target)=pending.target(root)?;
    let data=&target.path;
    let pending=pending.begin(root,data)?;
    let endpoint=package_entry::endpoint(data)?;
    let mut peer=owned_client::launch_with_mode(&entry.package.join("core/Search.CoreHost.exe"),data,
        &format!(r"\\.\pipe\{endpoint}"),&root.join("desktop-host"),Some(&entry.runtime),false)?;
    let history=(||->Result<Vec<String>>{
        require(peer.call("ping",json!({}))?==true,"升级副本后台未就绪")?;
        let view=History::default().read(0,"",|request|peer.call("history",request))?;
        view.proof.as_array().ok_or("升级历史无效")?.iter()
            .map(|job|field(job,"id").map(str::to_owned)).collect()
    })();
    let exit=peer.close(data);
    let (ids,exit)=match (history,exit){
        (Ok(ids),Ok(exit))=>(ids,exit),
        (Err(error),Ok(_))=>return Err(error),
        (Ok(_),Err(error))=>return Err(format!("升级后台退出未确认，保留未决记录：{error}").into()),
        (Err(error),Err(close))=>return Err(format!("升级副本读取失败：{error}。后台退出未确认：{close}").into()),
    };
    let _idle=profile_copy::reserve_idle(data)?;
    pending.confirm(root,data)?;
    Ok(json!({"mode":"finish-data-upgrade","state":"active","target":data,
        "historyCount":ids.len(),"historyIds":ids,"hostPid":exit["pid"],
        "writerLockReleased":exit["writerLockReleased"],"endpointAbsent":exit["endpointAbsent"]}))
}

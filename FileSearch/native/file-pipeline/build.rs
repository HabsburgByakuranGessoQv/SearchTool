fn desktop_binding(production:bool)->Option<(String,u64,u64)> {
    let keys=["SEARCHTOOL_PORTABLE_LAYOUT","SEARCHTOOL_DESKTOP_XZ_SHA256",
        "SEARCHTOOL_DESKTOP_XZ_BYTES","SEARCHTOOL_DESKTOP_PE_BYTES"];
    for key in keys { println!("cargo:rerun-if-env-changed={key}"); }
    if keys.iter().all(|k|std::env::var_os(k).is_none()){return None;}
    let [layout,digest,xz,pe]=keys.map(|k|std::env::var(k).expect("Incomplete desktop binding"));
    assert!(production && layout=="2","Unexpected portable layout");
    assert!(digest.len()==64 && digest.bytes().all(|b|b.is_ascii_digit()||(b'A'..=b'F').contains(&b)),
        "Expected uppercase desktop XZ SHA256");
    let size=|s:String| {
        let n=s.parse::<u64>().expect("Invalid desktop size");
        assert!((1..=64*1024*1024).contains(&n) && s==n.to_string(),"Desktop size out of bounds");
        n
    };
    Some((digest,size(xz),size(pe)))
}

fn main(){
    // Generated source, not a runtime environment variable or a writable
    // manifest next to the EXE. Default builds deliberately carry no anchor.
    println!("cargo:rerun-if-env-changed=SEARCHTOOL_RELEASE_ANCHOR");
    println!("cargo:rerun-if-env-changed=SEARCHTOOL_PREVIEW_EXE_SHA256");
    println!("cargo:rerun-if-env-changed=SEARCHTOOL_PRODUCTION_DATA");
    println!("cargo:rerun-if-env-changed=SEARCHTOOL_GUI_LAUNCHER");
    println!("cargo:rerun-if-env-changed=SEARCHTOOL_COMMAND_LAUNCHER_SHA256");
    println!("cargo:rerun-if-env-changed=SEARCHTOOL_RELEASE_ICON_RESOURCE");
    println!("cargo:rustc-check-cfg=cfg(searchtool_gui_launcher)");
    let anchor=std::env::var("SEARCHTOOL_RELEASE_ANCHOR").ok();
    if let Some(value)=&anchor{
        let fields=value.split(':').collect::<Vec<_>>();
        assert!(fields.len()==4&&fields[0]=="v1"&&fields[1..].iter().all(|s|
            s.len()==64&&s.bytes().all(|b|b.is_ascii_digit()||(b'A'..=b'F').contains(&b))),
            "Invalid explicit release anchor; use v1:LAYOUT:IMAGE:DECODER (uppercase SHA256)");
    }
    let preview=std::env::var("SEARCHTOOL_PREVIEW_EXE_SHA256").ok();
    let production=std::env::var("SEARCHTOOL_PRODUCTION_DATA").as_deref()==Ok("1");
    let gui=std::env::var("SEARCHTOOL_GUI_LAUNCHER").as_deref()==Ok("1");
    let command_launcher=std::env::var("SEARCHTOOL_COMMAND_LAUNCHER_SHA256").ok();
    assert!(!production||preview.is_some(),"Production data requires a bound desktop executable");
    if let Some(value)=&preview{
        assert!(anchor.is_some()&&value.len()==64&&value.bytes().all(|b|b.is_ascii_digit()||(b'A'..=b'F').contains(&b)),
            "Preview executable needs an explicit release anchor and SHA256");
    }
    let mut generated=match anchor{
        Some(value)=>format!("const EMBEDDED_RELEASE_ANCHOR:Option<&str>=Some({value:?});"),
        None=>"const EMBEDDED_RELEASE_ANCHOR:Option<&str>=None;".to_owned()
    };
    generated.push_str(&match preview{
        Some(value)=>format!("const EMBEDDED_PREVIEW_SHA256:Option<&str>=Some({value:?});"),
        None=>"const EMBEDDED_PREVIEW_SHA256:Option<&str>=None;".to_owned()
    });
    generated.push_str(&format!("const PRODUCTION_DATA:bool={production};"));
    let desktop=desktop_binding(production);
    generated.push_str(&format!("const EMBEDDED_DESKTOP_XZ:Option<(&str,u64,u64)>={desktop:?};"));
    if gui {
        assert!(production, "GUI launcher requires the production desktop.");
        println!("cargo:rustc-cfg=searchtool_gui_launcher");
    }
    if let Some(hash)=&command_launcher {
        assert!(gui && hash.len()==64 && hash.bytes().all(|b|b.is_ascii_digit()||(b'A'..=b'F').contains(&b)),
            "The GUI launcher requires the exact command launcher digest.");
    }
    generated.push_str(&match command_launcher {
        Some(hash)=>format!("const EMBEDDED_COMMAND_LAUNCHER_SHA256:Option<&str>=Some({hash:?});"),
        None=>"const EMBEDDED_COMMAND_LAUNCHER_SHA256:Option<&str>=None;".to_owned()
    });
    std::fs::write(std::path::PathBuf::from(std::env::var_os("OUT_DIR").unwrap()).join("release_anchor.rs"),generated).unwrap();
    println!("cargo:rerun-if-changed=compact-launcher.manifest");
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref()==Ok("windows") &&
        std::env::var("CARGO_CFG_TARGET_ENV").as_deref()==Ok("msvc"){
        let path=std::path::PathBuf::from(std::env::var_os("CARGO_MANIFEST_DIR").unwrap()).join("compact-launcher.manifest");
        println!("cargo:rustc-link-arg-bin=searchtool-compact-launcher=/MANIFEST:EMBED");
        println!("cargo:rustc-link-arg-bin=searchtool-compact-launcher=/MANIFESTINPUT:{}",path.display());
        if let Some(icon)=std::env::var_os("SEARCHTOOL_RELEASE_ICON_RESOURCE") {
            let icon=std::path::Path::new(&icon);
            println!("cargo:rerun-if-changed={}",icon.display());
            println!("cargo:rustc-link-arg-bin=searchtool-compact-launcher={}",icon.display());
        }
    }
}

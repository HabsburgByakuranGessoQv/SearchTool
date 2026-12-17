fn write_font_sample() {
    use std::collections::BTreeSet;
    // Include all BMP CJK characters in the current actual UI and Rust labels,
    // as well as representative document content. Arbitrary document coverage
    // is still the platform renderer's responsibility.
    let mut sample = BTreeSet::new();
    let mut collect = |text: &str| {
        sample.extend(text.chars().filter(|c| ('\u{3400}'..='\u{9fff}').contains(c)).map(|c| c as u16));
    };
    collect("中文文档检索测试保存设置原文");
    for path in [
        "ui/main.slint",
        "src/main.rs",
        "src/rules/rule_workspace.rs",
        "src/rules/rule_source.rs",
        "src/results/result_page.rs",
        "src/index/index_workspace.rs",
        "src/package_entry.rs",
        "src/search/search_scope.rs",
        "src/locations/folder_picker.rs",
        "src/workspace/data_location.rs",
        "src/workspace/startup_recovery.rs",
        "src/workspace/profile_copy.rs",
        "src/workspace/migration_activation.rs",
        "src/preview_entry.rs",
        "src/search/scan_conditions.rs",
        "src/search/condition_settings.rs",
        "src/results/result_selection.rs",
        "src/results/result_query.rs",
        "src/export/result_export.rs",
        "src/export/result_report.rs",
        "src/export/report_transfer.rs",
        "src/export/result_copies.rs",
        "src/export/zip_stream.rs",
        "src/export/copy_layout.rs",
        "src/export/report_source.rs",
        "src/export/report_keywords.rs",
        "src/rules/rule_organization.rs",
        "src/tasks/history_tasks.rs"
    ] {
        println!("cargo:rerun-if-changed={path}");
        collect(&std::fs::read_to_string(path).unwrap());
    }
    let sample: Vec<_> = sample.into_iter().collect();
    let out = std::path::PathBuf::from(std::env::var_os("OUT_DIR").unwrap());
    std::fs::write(out.join("font_sample.rs"), format!("&{sample:?}")).unwrap();
}

fn main(){
    write_font_sample();
    if std::env::var("PROFILE").as_deref() == Ok("release") && std::env::var("CARGO_CFG_TARGET_ENV").as_deref() == Ok("msvc") {
        let features = std::env::var("CARGO_CFG_TARGET_FEATURE").unwrap_or_default();
        assert!(features.split(',').any(|feature| feature == "crt-static"),
            "Windows Release needs the static CRT. Build from the desktop crate or add -C target-feature=+crt-static to RUSTFLAGS.");
    }
    println!("cargo:rerun-if-env-changed=SEARCHTOOL_PREVIEW_RUNTIME");
    println!("cargo:rerun-if-env-changed=SEARCHTOOL_PRODUCTION_DATA");
    println!("cargo:rerun-if-env-changed=SEARCHTOOL_RELEASE_ICON_RESOURCE");
    println!("cargo:rustc-check-cfg=cfg(searchtool_production_desktop)");
    let anchor=std::env::var("SEARCHTOOL_PREVIEW_RUNTIME").ok();
    let production=std::env::var("SEARCHTOOL_PRODUCTION_DATA").as_deref()==Ok("1");
    assert!(!production||anchor.is_some(),"Production data requires a bound runtime");
    if production {
        println!("cargo:rustc-cfg=searchtool_production_desktop");
    }
    if std::env::var("CARGO_CFG_TARGET_ENV").as_deref()==Ok("msvc") {
        if let Some(icon)=std::env::var_os("SEARCHTOOL_RELEASE_ICON_RESOURCE") {
            let icon=std::path::Path::new(&icon);
            println!("cargo:rerun-if-changed={}",icon.display());
            println!("cargo:rustc-link-arg-bin=searchtool-native-desktop={}",icon.display());
        }
    }
    if let Some(value)=&anchor{
        let parts=value.split(':').collect::<Vec<_>>();
        assert!(parts.len()==4&&parts[0]=="v1"&&parts[1..].iter().all(|s|
            s.len()==64&&s.bytes().all(|b|b.is_ascii_digit()||(b'A'..=b'F').contains(&b))),"Invalid preview runtime anchor");
    }
    let mut text=match anchor{
        Some(value)=>format!("const PREVIEW_RUNTIME:Option<&str>=Some({value:?});"),
        None=>"const PREVIEW_RUNTIME:Option<&str>=None;".into(),
    };
    text.push_str(&format!("const PRODUCTION_DATA:bool={production};"));
    std::fs::write(std::path::PathBuf::from(std::env::var_os("OUT_DIR").unwrap()).join("preview_runtime.rs"),text).unwrap();
    slint_build::compile("ui/main.slint").expect("Slint main window");
}

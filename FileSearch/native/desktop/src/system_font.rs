//! Pick an existing Windows font by actual glyph coverage, not a guessed name.
//! No font files are copied, installed, embedded or downloaded.
use std::ffi::c_void;
type Handle = *mut c_void;

#[link(name="gdi32")]
extern "system" {
    fn CreateCompatibleDC(dc:Handle)->Handle;
    fn DeleteDC(dc:Handle)->i32;
    fn CreateFontW(height:i32,width:i32,escapement:i32,orientation:i32,weight:i32,
        italic:u32,underline:u32,strike:u32,charset:u32,out_precision:u32,clip_precision:u32,
        quality:u32,pitch:u32,face:*const u16)->Handle;
    fn SelectObject(dc:Handle,object:Handle)->Handle;
    fn DeleteObject(object:Handle)->i32;
    fn GetTextFaceW(dc:Handle,n:i32,face:*mut u16)->i32;
    fn GetGlyphIndicesW(dc:Handle,text:*const u16,count:i32,glyphs:*mut u16,flags:u32)->u32;
}

pub(crate) struct FontChoice { pub family:String,pub covered:usize,pub required:usize }

const FONT_SAMPLE: &[u16] = include!(concat!(env!("OUT_DIR"), "/font_sample.rs"));

#[test]
fn font_sample_matches_original_sources() {
    let base = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("src");
    let mut text = String::from("中文文档检索测试保存设置原文");
    for path in [
        "../ui/main.slint",
        "main.rs",
        "rules/rule_workspace.rs",
        "rules/rule_source.rs",
        "results/result_page.rs",
        "index/index_workspace.rs",
        "package_entry.rs",
        "search/search_scope.rs",
        "locations/folder_picker.rs",
        "workspace/data_location.rs",
        "workspace/startup_recovery.rs",
        "workspace/profile_copy.rs",
        "workspace/migration_activation.rs",
        "preview_entry.rs",
        "search/scan_conditions.rs",
        "search/condition_settings.rs",
        "results/result_selection.rs",
        "results/result_query.rs",
        "export/result_export.rs",
        "export/result_report.rs",
        "export/report_transfer.rs",
        "export/result_copies.rs",
        "export/zip_stream.rs",
        "export/copy_layout.rs",
        "export/report_source.rs",
        "export/report_keywords.rs",
        "rules/rule_organization.rs",
        "tasks/history_tasks.rs"
    ] {
        text.push_str(&std::fs::read_to_string(base.join(path)).unwrap());
    }
    let original: std::collections::BTreeSet<_> = text.chars()
        .filter(|c| ('\u{3400}'..='\u{9fff}').contains(c)).map(|c| c as u16).collect();
    assert!(FONT_SAMPLE.iter().copied().eq(original));
}

pub(crate) fn select()->FontChoice{
    let sample = FONT_SAMPLE;
    let mut best=FontChoice{family:"Segoe UI".into(),covered:0,required:sample.len()};
    unsafe{
        let dc=CreateCompatibleDC(std::ptr::null_mut());
        if dc.is_null(){return best;}
        for family in ["Microsoft YaHei UI","Microsoft YaHei","DengXian","SimSun","SimHei","Noto Sans SC",
            "Microsoft JhengHei UI","Microsoft JhengHei","Arial Unicode MS","Yu Gothic UI","MS Gothic","Segoe UI"] {
            let name:Vec<_>=family.encode_utf16().chain(Some(0)).collect();
            let font=CreateFontW(-16,0,0,0,400,0,0,0,1,0,0,0,0,name.as_ptr());
            if font.is_null(){continue;}
            let previous=SelectObject(dc,font);
            if previous.is_null()||previous as isize == -1 {DeleteObject(font);continue;}
            let mut face=[0u16;128];
            let length=GetTextFaceW(dc,face.len() as i32,face.as_mut_ptr());
            let mut glyphs=vec![u16::MAX;sample.len()];
            let result=GetGlyphIndicesW(dc,sample.as_ptr(),sample.len() as i32,glyphs.as_mut_ptr(),1);
            SelectObject(dc,previous);DeleteObject(font);
            if length<=0||result==u32::MAX{continue;}
            let end=face.iter().position(|&c|c==0).unwrap_or(face.len());
            let actual=String::from_utf16_lossy(&face[..end]);
            let covered=glyphs.iter().filter(|&&g|g!=u16::MAX&&g!=0).count();
            if covered>best.covered || best.covered==0&&family=="Segoe UI" {
                best=FontChoice{family:actual,covered,required:sample.len()};
            }
            if best.covered==best.required{break;}
        }
        DeleteDC(dc);
    }
    best
}

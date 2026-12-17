
//! Shared by the bound launcher and the desktop. Disk checks happen in the desktop.
use std::{ffi::OsString, path::PathBuf};

#[derive(Debug, PartialEq, Eq, Clone, Copy)]
pub enum Kind { File, Folder, Workspace }

#[derive(Debug, Default)]
pub struct Request {
    pub data: Option<PathBuf>,
    pub background: bool,
    pub target: Option<(Kind, PathBuf)>,
}

fn local(value: &str) -> Result<PathBuf, &'static str> {
    let b = value.as_bytes();
    if b.len() < 3 || !b[0].is_ascii_alphabetic() || b[1] != b':' || !matches!(b[2], b'\\' | b'/')
        || value.encode_utf16().count() > 32767
        || value[3..].chars().any(|c| c.is_control() || r#"":<>|?*"#.contains(c))
        || value[3..].split(['/', '\\']).any(|s| s.ends_with(['.', ' ']))
    {
        return Err("请选择完整的本机文件或文件夹路径。");
    }
    Ok(PathBuf::from(value.replace('/', "\\")))
}

pub fn parse(args: &[OsString]) -> Result<Request, &'static str> {
    let mut request = Request::default();
    let mut it = args.iter();
    let invalid = "启动参数不正确，请直接打开软件重试。";
    while let Some(arg) = it.next() {
        let flag = arg.to_str().ok_or(invalid)?;
        let mut next = || {
            let value = it.next().and_then(|s| s.to_str()).ok_or(invalid)?;
            // Explorer appends "\\." to avoid quoting a final drive separator.
            let value = if flag == "--scan-folder" && value.ends_with(r"\.") && value.encode_utf16().count() <= 32767 {
                &value[..value.len() - 1]
            } else { value };
            local(value)
        };
        let item = match flag {
            "--background" if !request.background => { request.background = true; continue; }
            "--data" if request.data.is_none() => { request.data = Some(next()?); continue; }
            "--scan-folder" => (Kind::Folder, next()?),
            "--scan-file" => (Kind::File, next()?),
            "--open-workspace" => (Kind::Workspace, next()?),
            _ if args.len() == 1 && !flag.starts_with("--") => (Kind::Workspace, local(flag)?),
            _ => return Err(invalid),
        };
        if item.0 == Kind::Workspace && !item.1.extension().is_some_and(|e| e.eq_ignore_ascii_case("fsw")) {
            return Err("请选择 .fsw 会话文件。");
        }
        if request.target.replace(item).is_some() { return Err(invalid); }
    }
    if request.background && request.target.is_some() {
        return Err("带入位置或会话时请直接打开软件，不能同时使用后台启动参数。");
    }
    Ok(request)
}

#[cfg(test)]
mod tests {
    use super::*;
    fn read(args: &[&str]) -> Result<Request, &'static str> {
        parse(&args.iter().map(OsString::from).collect::<Vec<_>>())
    }
    #[test]
    fn one_local_target_and_optional_profile() {
        for (flag, kind) in [("--scan-file", Kind::File), ("--scan-folder", Kind::Folder), ("--open-workspace", Kind::Workspace)] {
            let r = read(&[flag, "D:/目录 甲/测试.FSW", "--data", "D:/data"]).unwrap();
            assert_eq!(r.target, Some((kind, r"D:\目录 甲\测试.FSW".into())));
            assert_eq!(r.data, Some(r"D:\data".into()));
        }
        assert_eq!(read(&["D:/1.fsw"]).unwrap().target.unwrap().0, Kind::Workspace);
        assert!(read(&["--background"]).unwrap().background);
        for path in [r"D:\.", r"D:\\.", r"D:\目录 甲\."] {
            assert_eq!(read(&["--scan-folder", path]).unwrap().target.unwrap().1,
                PathBuf::from(if path.contains('甲') { r"D:\目录 甲" } else { r"D:\" }));
            assert!(read(&["--scan-file", path]).is_err());
        }
    }
    #[test]
    fn never_accept_ambiguous_or_nonlocal_launches() {
        for args in [vec!["--scan-file"], vec!["--background","--scan-file","C:/a"],
            vec!["--scan-folder","D:/","--scan-file","C:/b"], vec!["--data","D:/","--data","C:/"],
            vec!["--open-workspace","C:/a.zip"],vec!["--desktop-mcp-bridge","C:/a.exe"]] {
            assert!(read(&args).is_err());
        }
        for path in ["x",r"\\host\share",r"\\?\C:\test","C:rel","C:/../a","C:/a:b","D:/a\nb","D:/*.txt"] {
            assert!(read(&["--scan-file",path]).is_err());
        }
        assert!(read(&["--scan-file",&format!("D:/{}", "😀".repeat(16383))]).is_err());
    }
}

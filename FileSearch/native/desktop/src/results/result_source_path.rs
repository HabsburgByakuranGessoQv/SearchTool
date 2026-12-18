use serde_json::Value;
use std::path::Path;

pub(super) fn member_display_path(row: &Value) -> Option<String> {
    let archive = &row["archiveMember"];
    if let (Some(container), Some(member)) = (archive["containerPath"].as_str(), archive["entryName"].as_str()) {
        return Some(format!("{container}\\{}", member.replace('/', "\\")));
    }

    let attachment = &row["mailAttachment"];
    let source = attachment["messagePath"].as_str()?;
    let name = row["name"].as_str();
    let extension = Path::new(source).extension().and_then(|ext| ext.to_str()).unwrap_or_default();
    let leaf = |name: &str| name.rsplit(['/', '\\']).next().filter(|name| !name.is_empty()).map(str::to_owned);
    if extension.eq_ignore_ascii_case("pst") || extension.eq_ignore_ascii_case("mbox") {
        let part = attachment["partIndex"].as_u64()?;
        let label = format!("第 {} 封邮件", part / 256 + 1);
        if extension.eq_ignore_ascii_case("pst") {
            let attachment_name = attachment["name"].as_str()?;
            let (node, saved_name) = attachment_name.strip_prefix(&format!("{label} / NID "))?.split_once(" / ")?;
            let name = name.map(str::to_owned).or_else(|| leaf(saved_name))?;
            return Some(format!("{source}\\{label}\\NID {node}\\{name}"));
        }
        let name = name.map(str::to_owned).or_else(|| {
            let saved_name = attachment["name"].as_str()?.strip_prefix(&format!("{label} / "))?;
            leaf(saved_name)
        })?;
        return Some(format!("{source}\\{label}\\{name}"));
    }
    let name = name.map(str::to_owned).or_else(|| leaf(attachment["name"].as_str()?))?;
    Some(format!("{source}\\{name}"))
}

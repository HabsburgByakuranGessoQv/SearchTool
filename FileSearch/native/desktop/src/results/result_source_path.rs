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

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn historical_container_observations_match_saved_result_labels() {
        let archive = json!({"archiveMember":{"containerPath":r"C:\inputs\archive.zip","entryName":"docs/contract.txt"}});
        assert_eq!(member_display_path(&archive).as_deref(), Some(r"C:\inputs\archive.zip\docs\contract.txt"));
        for (source, saved, displayed, expected) in [
            (r"C:\inputs\source.EML", "docs/ notice.txt", " notice.txt", r"C:\inputs\source.EML\ notice.txt"),
            (r"C:\inputs\source.mbox", "第 2 封邮件 / docs/ notice.txt", " notice.txt", r"C:\inputs\source.mbox\第 2 封邮件\ notice.txt"),
            (r"C:\inputs\source.pst", "第 2 封邮件 / NID 8a / notice.txt", "notice.txt", r"C:\inputs\source.pst\第 2 封邮件\NID 8a\notice.txt"),
        ] {
            let mut row = json!({"mailAttachment":{"messagePath":source,"partIndex":257,"name":saved}});
            assert_eq!(member_display_path(&row).as_deref(), Some(expected));
            row["name"] = json!(displayed);
            assert_eq!(member_display_path(&row).as_deref(), Some(expected));
        }
    }
}

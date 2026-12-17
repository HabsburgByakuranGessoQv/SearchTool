//! Formatting of the frozen request, independent of the editable search form.
use serde_json::Value;
use std::path::Path;
use chrono::{Local, Timelike};

pub(crate) fn name_label(value: &Value) -> String {
    let text = value["text"].as_str().unwrap_or_default();
    let count = value["children"].as_array().map_or(0, Vec::len);
    match value["type"].as_str() {
        Some("Contains") => format!("包含“{text}”"),
        Some("StartsWith") => format!("以“{text}”开头"),
        Some("EndsWith") => format!("以“{text}”结尾"),
        Some("Equals") => format!("与“{text}”相同"),
        Some("Pattern") => format!("名称样式（{} 段）", value["parts"].as_array().map_or(0, Vec::len)),
        Some("NoExtension") => "没有扩展名".into(),
        Some("All") => format!("同时满足 {count} 项"),
        Some("Any") => format!("任意满足 {count} 项"),
        Some("Not") => "不满足所选条件".into(),
        Some("WordList") => {
            let path = Path::new(value["wordList"]["path"].as_str().unwrap_or_default());
            format!("词表：{}", path.file_name().and_then(|name| name.to_str()).unwrap_or(""))
        }
        _ => "名称条件".into(),
    }
}


pub(crate) fn describe_name(condition: &Value) -> String {
    if let Some(path) = condition["wordList"]["path"].as_str() {
        let name = std::path::Path::new(path).file_name().and_then(|name| name.to_str()).unwrap_or(path);
        let source = &condition["wordListSource"];
        let snapshot = match (source["entries"].as_u64(), source["encoding"].as_str()) {
            (Some(entries), Some(encoding)) => {
                let changed = if source["changedSincePreview"] == true { " · 与预览时不同" } else { "" };
                format!(" · {entries} 条 · {encoding}{changed}")
            }
            _ => " · 开始扫描时读取".into(),
        };
        let mode = if condition["wordList"]["matchWholeName"] == true { "匹配完整名称" } else { "名称中出现" };
        return format!("本地词表：{name}{snapshot}，{mode}；英文分号（;）可分隔名称条件。");
    }
    let mut description = match condition["type"].as_str() {
        Some(kind @ ("All" | "Any" | "Not")) => {
            let relation = match kind { "All" => "同时满足", "Any" => "任意满足", _ => "不满足" };
            let children = condition["children"].as_array().into_iter().flatten()
                .map(describe_name).collect::<Vec<_>>().join("；");
            format!("{relation}［{children}］")
        }
        Some("Pattern") => {
            let parts = condition["parts"].as_array().into_iter().flatten().map(|part| {
                match part["type"].as_str() {
                    Some("Text") => format!("文字“{}”", part["text"].as_str().unwrap_or_default()),
                    Some("AnyText") => "任意长度".into(),
                    Some("OneCharacter") => "一个字符".into(),
                    Some("LegacyCharacter") => "一个字符位置".into(),
                    Some("LegacyWordStart") => "词语开头".into(),
                    Some("LegacyWordEnd") => "词语结尾".into(),
                    _ => "未知样式".into(),
                }
            }).collect::<Vec<_>>().join(" → ");
            let start = if condition["fromStart"] == true { "从开头" } else { "任意起点" };
            let end = if condition["toEnd"] == true { "到结尾" } else { "任意终点" };
            format!("名称样式：{parts}（{start}，{end}）")
        }
        _ => name_label(condition),
    };
    if condition["wholeWords"] == true { description.push_str("，完整词语"); }
    description
}


// The caller will add the remaining WPF condition sections before exposing the popup.
pub(super) fn location_lines(request: &Value) -> Result<String, &'static str> {
    let paths = |key: &str| -> Result<Vec<&str>, &'static str> {
        request[key].as_array().ok_or("任务位置无效")?.iter()
            .map(|value| value.as_str().ok_or("任务位置无效")).collect()
    };
    let roots = paths("roots")?;
    let excluded = paths("excludedRoots")?;
    let target = match request["target"].as_str().unwrap_or("Files") {
        "Files" => "仅文件", "Folders" => "仅文件夹", "FilesAndFolders" => "文件和文件夹",
        _ => return Err("查找对象无效"),
    };
    let recursive = request["includeSubfolders"].as_bool().unwrap_or(true);
    let scope = &request["resultScope"];
    let mut lines = if scope.is_null() {
        let mut lines = vec!["扫描位置".to_string()];
        lines.extend(roots.iter().map(|path| format!("  {path}")));
        lines
    } else {
        let name = match scope["kind"].as_str() {
            Some("All") => "所选视图的全部结果", Some("Filtered") => "筛选后结果",
            Some("Selected") => "已选项目", _ => return Err("结果范围无效"),
        };
        let count = scope["count"].as_u64().filter(|count| *count > 0).ok_or("结果范围无效")?;
        vec![format!("查找范围：{name} · {}项", grouped(count))]
    };
    lines.push(format!("查找对象：{target}"));
    if scope.is_null() { lines.push(format!("包含子文件夹：{}", if recursive { "是" } else { "否" })); }
    lines.push("不扫描的位置".to_string());
    if excluded.is_empty() { lines.push("  无".to_string()); }
    else { lines.extend(excluded.iter().map(|path| format!("  {path}"))); }
    Ok(lines.join("\n"))
}

fn grouped(number: u64) -> String {
    let value = number.to_string();
    let mut result = String::new();
    for (index, digit) in value.chars().enumerate() {
        if index > 0 && (value.len() - index) % 3 == 0 { result.push(','); }
        result.push(digit);
    }
    result
}

fn attributes(value: &Value) -> Result<u64, &'static str> {
    if value.is_null() { return Ok(0); }
    if let Some(number) = value.as_u64() { return Ok(number); }
    let mut result = 0;
    for name in value.as_str().ok_or("文件属性无效")?.split(',').map(str::trim) {
        result |= match name {
            "None" => 0, "ReadOnly" => 1, "Hidden" => 2, "System" => 4, "Archive" => 32,
            "SparseFile" => 512, "Compressed" => 2048, "NotContentIndexed" => 8192,
            "Encrypted" => 16384, _ => return Err("文件属性无效"),
        };
    }
    Ok(result)
}

fn date_value(value: &Value, end: bool, additional: bool) -> Result<String, &'static str> {
    let text = value.as_str().ok_or("日期条件无效")?;
    let local = chrono::DateTime::parse_from_rfc3339(text).map_err(|_| "日期条件无效")?.with_timezone(&Local);
    if end && local.hour() == 23 && local.minute() == 59 && local.second() == 59 && local.nanosecond() == 999_999_900 {
        return Ok(format!("{}（含当天）", local.format("%Y-%m-%d")));
    }
    if (!end || additional) && local.hour() == 0 && local.minute() == 0 && local.second() == 0 && local.nanosecond() == 0 {
        return Ok(local.format("%Y-%m-%d").to_string());
    }
    let fraction = format!("{:07}", local.nanosecond() / 100);
    let fraction = fraction.trim_end_matches('0');
    Ok(format!("{}{}{}", local.format("%Y-%m-%d %H:%M:%S"), if fraction.is_empty() { "" } else { "." }, fraction))
}

fn date_range(request: &Value, start: &str, end: &str, additional: bool) -> Result<String, &'static str> {
    let mut bounds = Vec::new();
    if !request[start].is_null() { bounds.push(format!("自 {}", date_value(&request[start], false, additional)?)); }
    if !request[end].is_null() { bounds.push(format!("至 {}", date_value(&request[end], true, additional)?)); }
    Ok(if bounds.is_empty() { "不限".into() } else { bounds.join("，") })
}

pub(super) fn rule_lines(condition: &Value) -> Result<String, &'static str> {
    Ok(render_rule(condition, 1)?.join("\n"))
}

/// WPF limits the displayed prefix in UTF-16 code units, before the notice.
pub(super) fn preview_prefix(mut text:String,notice:&str)->String{
    let mut units=0;
    if let Some((i,_))=text.char_indices().find(|(_,c)|{units+=c.len_utf16();units>64_000}){
        text.truncate(i);
        text.push('\n');
        text.push_str(notice);
    }
    text
}

pub(super) fn describe_saved_rule(condition: &Value) -> Result<String, &'static str> {
    // Only generated line breaks use Windows newlines. Literal words retain their whitespace.
    let mut text = render_rule(condition, 0)?.join("\r\n");
    text.truncate(text.trim_end().len());
    Ok(text)
}

fn render_rule(condition: &Value, base: usize) -> Result<Vec<String>, &'static str> {
    fn append(condition: &Value, depth: usize, base: usize, lines: &mut Vec<String>) -> Result<(), &'static str> {
        if depth > 32 || !condition.is_object() { return Err("规则条件无效"); }
        let indent = "  ".repeat(base + depth - 1);
        let kind = condition["type"].as_str().unwrap_or("Words");
        if kind == "FileHash" {
            let hash = &condition["fileHash"];
            if hash.is_null() { lines.push(format!("{indent}文件校验：来源未记录")); return Ok(()); }
            let algorithms = hash["algorithms"].as_array().ok_or("文件校验算法无效")?.iter().map(|algorithm| {
                match algorithm.as_str() {
                    Some("Md5") => Ok("MD5"), Some("Sha1") => Ok("SHA-1"),
                    Some("Sha256") => Ok("SHA-256"), Some("Sha512") => Ok("SHA-512"),
                    _ => Err("文件校验算法无效"),
                }
            }).collect::<Result<Vec<_>, _>>()?;
            let count = hash["values"].as_array().ok_or("文件校验值无效")?.len();
            let source = if hash["reference"].is_null() { format!("{count} 项校验值") } else {
                let path = hash["reference"]["path"].as_str().ok_or("文件校验来源无效")?;
                let name = path.rsplit(['\\', '/']).next().filter(|name| !name.is_empty()).ok_or("文件校验来源无效")?;
                format!("{name} · {}", if hash["snapshot"].is_null() { "开始扫描时读取".to_string() } else { format!("{count} 项") })
            };
            lines.push(format!("{indent}文件校验：{} · {source}", algorithms.join("、")));
            return Ok(());
        }
        if !condition["fileHash"].is_null() { return Err("文件校验条件无效"); }
        let filename = condition["includeFileName"] == true;
        let folder = condition["includeFolderPath"] == true;
        if filename || folder {
            lines.push(format!("{indent}查找范围：正文{}{}", if filename { "、文件名" } else { "" },
                if folder { "、所在文件夹" } else { "" }));
        }
        if let Some(range) = condition.get("bodyLines").filter(|v| !v.is_null()) {
            let first = range["first"].as_u64().filter(|n| *n > 0).ok_or("行范围无效")?;
            match range["last"].as_u64() {
                Some(last) if last >= first => lines.push(format!("{indent}正文从第 {first} 行至第 {last} 行")),
                Some(_) => return Err("行范围无效"),
                None if range["last"].is_null() => lines.push(format!("{indent}正文从第 {first} 行起")),
                None => return Err("行范围无效"),
            }
        }
        if condition["bodyLineByLine"] == true { lines.push(format!("{indent}逐行判断")); }
        let all = condition["requireAll"] == true;
        let whole = condition["wholeWords"] == true;
        if kind == "FuzzyText" {
            let fuzzy = &condition["fuzzyText"];
            let text = fuzzy["text"].as_str().ok_or("近似文字无效")?;
            let degree = if fuzzy["legacyLikeProfile"].is_null() {
                match fuzzy["level"].as_str().unwrap_or("Similar") {
                    "VerySimilar" => "非常相似", "Similar" => "类似", "Approximate" => "近似",
                    _ => return Err("相似程度无效"),
                }.to_string()
            } else {
                format!("旧版相似方式，{}", match fuzzy["legacyLikeProfile"].as_i64() {
                    Some(0) => "较严格", Some(1) => "适中", Some(2) => "较宽松", _ => return Err("相似程度无效"),
                })
            };
            lines.push(format!("{indent}近似文字（{degree}{}）：", if whole { "，完整词语" } else { "" }));
            lines.push(format!("{indent}  “{text}”"));
            return Ok(());
        }
        if kind == "VisualPattern" {
            let pattern = &condition["visualPattern"];
            let description = if pattern.is_null() { "可视样式 · 请填写片段".to_string() } else {
                let parts = pattern["parts"].as_array().ok_or("可视样式无效")?.iter().map(|part| {
                    let label = match part["kind"].as_str() {
                        Some("Literal") => format!("「{}」", part["text"].as_str().ok_or("可视样式无效")?),
                        Some("Digit") => "数字 0–9".into(), Some("LatinLetter") => "英文字母".into(),
                        Some("LatinOrDigit") => "英文字母或数字".into(), Some("HorizontalSpace") => "空格或制表符".into(),
                        Some("Character") => "任意非换行字符".into(), Some("LineBreak") => "换行".into(),
                        Some("DecimalDigit") => "多语言数字".into(), _ => return Err("可视样式无效"),
                    };
                    let min = part["minimum"].as_u64().ok_or("可视样式无效")?;
                    let max = part["maximum"].as_u64().filter(|max| *max >= min).ok_or("可视样式无效")?;
                    Ok(if min == 1 && max == 1 { label } else if min == max {
                        format!("{label} ×{min}")
                    } else { format!("{label} ×{min}–{max}") })
                }).collect::<Result<Vec<_>, &'static str>>()?;
                format!("{} · {}", if pattern["acrossLines"] == true { "跨行样式" } else { "单行样式" }, parts.join(" → "))
            };
            lines.push(format!("{indent}{description}"));
            return Ok(());
        }
        if !condition["wordList"].is_null() {
            let path = condition["wordList"]["path"].as_str().ok_or("词表来源无效")?;
            let name = path.rsplit(['\\', '/']).next().filter(|name| !name.is_empty()).ok_or("词表来源无效")?;
            let snapshot = &condition["wordListSource"];
            let source = if snapshot.is_null() { "开始扫描时读取".to_string() } else {
                format!("{} 条 · {}{}", snapshot["entries"].as_u64().ok_or("词表来源无效")?,
                    snapshot["encoding"].as_str().ok_or("词表来源无效")?,
                    if snapshot["changedSincePreview"] == true { " · 与预览时不同" } else { "" })
            };
            lines.push(format!("{indent}{}：{name} · {source} · 每行按原文作为词条{}",
                if all { "词表全部词" } else { "词表任意词" }, if whole { "，完整词语" } else { "" }));
            return Ok(());
        }
        let label = match kind {
            "All" => "同时满足".to_string(), "Any" => "满足其中之一".to_string(),
            "Not" => "不满足".to_string(),
            "LegacyMatchedRows" => format!("{}（仅统计符合条件的命中）", if all { "每行都满足" } else { "任意一行满足" }),
            "LegacyWordPattern" => "词内可变文字".to_string(),
            "Near" => format!("两段文字最多相隔 {} 个字符{}", condition["maximumGap"].as_u64().ok_or("间隔无效")?,
                if condition["separateNearTerms"] == true { "，不能重叠" } else { "" }),
            "LineRange" => {
                let range = &condition["lineRange"];
                if range.is_null() { "限定分支行 · 请填写范围".to_string() }
                else {
                    let first = range["first"].as_u64().filter(|n| *n > 0).ok_or("行范围无效")?;
                    match range["last"].as_u64() {
                        Some(last) if last >= first => format!("正文第 {first} 至 {last} 行"),
                        Some(_) => return Err("行范围无效"),
                        None if range["last"].is_null() => format!("正文第 {first} 行起"),
                        None => return Err("行范围无效"),
                    }
                }
            },
            "Words" => match (all, whole) {
                (true, true) => "包含全部完整词语", (false, true) => "包含任意一个完整词语",
                (true, false) => "包含全部词", (false, false) => "包含任意一个词",
            }.to_string(),
            _ => return Err("此规则类型的摘要尚未准备好"),
        };
        lines.push(format!("{indent}{label}："));
        if matches!(kind, "Words" | "LegacyWordPattern" | "Near") {
            for word in condition["words"].as_array().ok_or("规则词语无效")? {
                let word = word.as_str().ok_or("规则词语无效")?;
                let label = if word.trim().is_empty() { format!("空白词（{}个字符）", word.encode_utf16().count()) }
                    else {
                        let boundary = match (word.starts_with(char::is_whitespace), word.ends_with(char::is_whitespace)) {
                            (true, true) => "（首尾有空白）", (true, false) => "（开头有空白）",
                            (false, true) => "（末尾有空白）", _ => "",
                        };
                        format!("{boundary}“{word}”")
                    };
                lines.push(format!("{indent}  {label}"));
            }
        } else {
            for child in condition["children"].as_array().ok_or("规则子项无效")? {
                append(child, depth + 1, base, lines)?;
            }
        }
        Ok(())
    }
    let mut lines = Vec::new();
    append(condition, 1, base, &mut lines)?;
    Ok(lines)
}

fn folder_lines(filter: &Value) -> Result<String, &'static str> {
    if filter.is_null() { return Ok(String::new()); }
    let mut leaves = Vec::new();
    let mut items = vec![filter];
    if let Some(required) = filter["required"].as_array() { items.extend(required); }
    else if !filter["required"].is_null() { return Err("目录条件无效"); }
    if items.len() > 33 { return Err("目录条件无效"); }
    for (index, item) in items.into_iter().enumerate() {
        if index > 0 && !item["required"].is_null() &&
            item["required"].as_array().is_none_or(|required| !required.is_empty()) { return Err("目录条件无效"); }
        let (mode, label) = match item["mode"].as_str().unwrap_or("PlainText") {
            "PlainText" => ("PlainText", "普通文字"), "RegularExpression" => ("RegularExpression", "有界正则"),
            "Boolean" => ("Boolean", "布尔子集"), _ => return Err("目录条件无效"),
        };
        let parts = |key: &str| -> Result<Vec<String>, &'static str> {
            let mut result = Vec::new();
            for value in item[key].as_array().ok_or("目录条件无效")? {
                let text = value.as_str().filter(|text| !text.is_empty()).ok_or("目录条件无效")?;
                let text = if mode == "PlainText" { text.replace('/', "\\") } else { text.to_string() };
                if !result.contains(&text) { result.push(text); }
            }
            Ok(result)
        };
        let included = parts("included")?;
        let excluded = parts("excluded")?;
        if included.is_empty() && excluded.is_empty() { continue; }
        let leaf = (label, item["matchCase"] == true, included, excluded);
        if !leaves.contains(&leaf) { leaves.push(leaf); }
    }
    if leaves.is_empty() { return Ok(String::new()); }
    let mut lines = vec![format!("所在目录条件（{}组同时满足）", leaves.len())];
    for (index, (mode, case, included, excluded)) in leaves.iter().enumerate() {
        lines.push(format!("  第{}组：{mode}，{}大小写", index + 1, if *case { "区分" } else { "不区分" }));
        for (label, parts) in [("包含任一", included), ("不含任何", excluded)] {
            if !parts.is_empty() {
                lines.push(format!("  {label}：{}", parts.iter().map(|part| format!("“{part}”")).collect::<Vec<_>>().join("、")));
            }
        }
    }
    Ok(lines.join("\n"))
}

// Assemble only requests whose fields are accounted for; unknown cases must not be
// displayed as a complete frozen summary.
pub(super) fn describe(request: &Value) -> Result<String, &'static str> {
    let location = location_lines(request)?;
    let mut location = location.lines();
    let mut output = Vec::new();
    for line in location.by_ref() {
        output.push(line.to_string());
        if line.starts_with("查找对象：") { break; }
    }
    let execution = &request["execution"];
    let speed = if execution.is_null() { "均衡" } else {
        let (speed, workers, priority) = match execution["mode"].as_str().unwrap_or("Balanced") {
            "Balanced" => ("均衡", 4, "Normal"), "LowResource" => ("少占资源", 1, "Low"),
            "HighThroughput" => ("优先速度", 8, "Elevated"), _ => return Err("扫描速度无效"),
        };
        if execution["parallelFiles"].as_u64().unwrap_or(4) != workers ||
            execution["priority"].as_str().unwrap_or("Normal") != priority { return Err("扫描速度无效"); }
        speed
    };
    output.push(format!("扫描速度：{speed}"));
    output.push(format!("检查安排：{}", match request["processingStrategy"].as_str().unwrap_or("MultiPhase") {
        "MultiPhase" => "边找边查", "Immediate" => "找到即查", "Deferred" => "先列文件再查",
        _ => return Err("检查安排无效"),
    }));
    if request["deferMatchCounts"] == true { output.push("先找文件，按需统计".into()); }
    if request["readUnknownAsText"] == true { output.push("尝试读取其他文件的文字：是".into()); }
    if !request["converterReaders"].is_null() {
        let plans = request["converterReaders"]["plans"].as_array().ok_or("转换器选择无效")?;
        let extensions = plans.iter().map(|plan| plan["extension"].as_str().ok_or("转换器选择无效"))
            .collect::<Result<Vec<_>, _>>()?;
        if extensions.is_empty() { return Err("转换器选择无效"); }
        output.push(format!("外部转换器：已选择 {}；目前仅保存选择，尚不能用于查找。", extensions.join("、")));
    }
    if !request["filterReaders"].is_null() {
        let modules = request["filterReaders"]["modules"].as_array().ok_or("系统文档读取选择无效")?;
        let mut extensions = Vec::new();
        for module in modules {
            let extension = module["extension"].as_str().ok_or("系统文档读取选择无效")?;
            if !extensions.contains(&extension) { extensions.push(extension); }
        }
        if extensions.is_empty() { return Err("系统文档读取选择无效"); }
        output.push(format!("系统文档读取：已选择 {}；目前仅保存选择，尚不能用于查找。", extensions.join("、")));
    }
    if !request["documentReaders"].is_null() {
        let mut extensions = request["documentReaders"]["disabledExtensions"].as_array().ok_or("文档读取选择无效")?
            .iter().map(|value| value.as_str().map(str::to_ascii_lowercase).ok_or("文档读取选择无效"))
            .collect::<Result<Vec<_>, _>>()?;
        extensions.sort(); extensions.dedup();
        if !extensions.is_empty() { output.push(format!("停用文档转换（优先直接读取源文字）：{}", extensions.join(";"))); }
    }
    match request["compressedDocumentMode"].as_str().unwrap_or("ExtractedText") {
        "ExtractedText" => {},
        "RawTextParts" => output.push("压缩文档：查找原始内容，可能包含格式标记。".into()),
        "Deep" => {
            output.push("压缩文档：先查正文，未满足时再查原始内容；不合并两次的规则、位置或次数。".into());
            output.push("此读取方式尚不能用于查找；当前只保留载入的条件。".into());
        },
        _ => return Err("此读取方式的完整摘要尚未准备好"),
    }
    match request["textLineEndings"].as_str().unwrap_or("All") {
        "All" => {}, "WindowsOnly" => output.push("文字换行：仅 Windows".into()),
        "WindowsAndLf" => output.push("文字换行：Windows 和 LF".into()),
        "WindowsAndCr" => output.push("文字换行：Windows 和 CR".into()),
        _ => return Err("文字换行方式无效"),
    }
    let encoding = match request["textEncoding"].as_str().unwrap_or("Automatic") {
        "Automatic" => None, "Utf8" => Some("UTF-8"), "Utf16LittleEndian" => Some("UTF-16（小端）"),
        "Utf16BigEndian" => Some("UTF-16（大端）"), "Utf32LittleEndian" => Some("UTF-32（小端）"),
        "Utf32BigEndian" => Some("UTF-32（大端）"), "Gb18030" => Some("中文（GB18030）"),
        "Windows1252" => Some("西欧（Windows-1252）"), "LegacySevenBit" => Some("旧文本（7 位）"),
        _ => return Err("文字编码无效"),
    };
    if let Some(encoding) = encoding { output.push(format!("文字编码：{encoding}")); }
    for (key, suffix, min, max) in [("cpuLimitPercent", "%", 10, 100), ("readLimitMegabytesPerSecond", " MB/s", 1, 1024)] {
        if !execution[key].is_null() {
            let limit = execution[key].as_u64().filter(|n| *n >= min && *n <= max).ok_or("扫描速度限制无效")?;
            output.push(format!("{}：{limit}{suffix}", if key == "cpuLimitPercent" { "处理器用量上限" } else { "读取速度上限" }));
        }
    }
    if request["resultScope"].is_null() { output.push(location.next().ok_or("任务位置无效")?.to_string()); }
    if request["searchArchives"] == true {
        output.push("检查压缩包内文件（ZIP/JAR/TAR/GZIP/7Z/RAR/BZIP2/XZ）：是".into());
        output.push(if request["expandCompoundTar"] == true { "  展开 TAR 压缩包" } else { "  TAR 压缩包按原记录方式处理" }.into());
    }
    if request["searchMailAttachments"] == true { output.push("检查邮件附件：是".into()); }
    output.extend(location.map(str::to_string));
    let full = match request["nameScope"].as_str().unwrap_or("Name") {
        "Name" => false, "FullPath" => true, _ => return Err("名称范围无效"),
    };
    let name = if !request["nameCondition"].is_null() { describe_name(&request["nameCondition"]) }
        else { request["nameContains"].as_str().filter(|name| !name.is_empty())
            .map(|name| format!("包含“{name}”")).unwrap_or_else(|| "不限".into()) };
    output.push(format!("{}：{name}", if full { "完整路径" } else { "文件名" }));
    let types = request["extensions"].as_array().ok_or("文件类型无效")?.iter().map(|value| {
        value.as_str().map(|value| if value.is_empty() { "无扩展名" } else { value }).ok_or("文件类型无效")
    }).collect::<Result<Vec<_>, _>>()?;
    output.push(format!("类型：{}", if types.is_empty() { "不限".into() } else { types.join("、") }));
    let mut sizes = Vec::new();
    for (key, prefix) in [("minimumBytes", "至少"), ("maximumBytes", "最多")] {
        if !request[key].is_null() {
            let value = request[key].as_u64().ok_or("文件大小条件无效")?;
            sizes.push(format!("{prefix} {} 字节", grouped(value)));
        }
    }
    output.push(format!("大小：{}", if sizes.is_empty() { "不限".into() } else { sizes.join("，") }));
    let date_kind = match request["dateKind"].as_str().unwrap_or("Modified") {
        "Modified" => { output.push(format!("修改时间：{}", date_range(request, "modifiedAfter", "modifiedBefore", false)?)); "Modified" },
        "Created" => "Created", "Accessed" => "Accessed", _ => return Err("日期类型无效"),
    };
    let case = request["matchCase"].as_bool().unwrap_or(false);
    output.push(format!("{}区分大小写：{}", if full { "路径" } else { "文件名" }, if case { "是" } else { "否" }));
    let rules = request["selectedRules"].as_array().ok_or("规则列表无效")?;
    let has_content = !request["content"].is_null();
    let groups = rules.len() + usize::from(has_content);
    if groups == 0 { output.push("查找内容：不限".into()); }
    if groups > 1 {
        output.push(format!("多组条件：{}", if request["requireContentAndAnyRule"] == true { "本次查找必须满足，并满足任一规则集" }
            else if request["ruleRelation"] == "All" { "全部满足" } else { "满足其中之一" }));
    }
    if has_content {
        let condition = &request["content"];
        if condition["type"] == "FileHash" { output.push("本次文件校验".into()); }
        else { output.push(format!("本次查找（区分大小写：{}）", if request["contentMatchCase"].as_bool().unwrap_or(case) { "是" } else { "否" })); }
        output.push(rule_lines(condition)?);
    }
    for rule in rules {
        let name = rule["name"].as_str().ok_or("规则名称无效")?;
        let condition = &rule["condition"];
        let suffix = if rule["nameOnly"] == true { "（仅名称条件）".to_string() }
            else if condition["type"] == "FileHash" { "（文件校验）".to_string() }
            else { format!("（区分大小写：{}）", if rule["matchCase"] == true { "是" } else { "否" }) };
        output.push(format!("规则集：{name}{suffix}"));
        if !rule["nameCondition"].is_null() {
            let scope = match rule["nameScope"].as_str().unwrap_or("Name") {
                "Name" => "名称", "FullPath" => "完整路径", _ => return Err("规则名称范围无效"),
            };
            output.push(format!("  {scope}：{}，{}", describe_name(&rule["nameCondition"]),
                if rule["nameMatchCase"] == true { "区分大小写" } else { "不区分大小写" }));
        }
        if rule["nameOnly"] != true { output.push(rule_lines(condition)?); }
    }
    let folder = folder_lines(&request["folderFilter"])?;
    if !folder.is_empty() { output.push(folder); }
    if !request["recentDays"].is_null() {
        let days = request["recentDays"].as_u64().ok_or("日期范围无效")?;
        output.push(format!("日期范围：最近 {days} 天（含今天，开始时固定）"));
    }
    if !request["customDateRange"].is_null() { output.push("日期范围：自定义时点（开始时固定）".into()); }
    if !request["datePeriod"].is_null() {
        let label = match request["datePeriod"].as_str() {
            Some("Today") => "今天", Some("ThisWeek") => "本周", Some("ThisMonth") => "本月",
            Some("ThisYear") => "本年", _ => return Err("日期范围无效"),
        };
        output.push(format!("日期范围：{label}（开始时固定）"));
    }
    if date_kind != "Modified" {
        output.push(format!("{}：{}", if date_kind == "Created" { "创建时间" } else { "访问时间" },
            date_range(request, "dateAfter", "dateBefore", true)?));
    }
    let required = attributes(&request["requiredAttributes"])?;
    let excluded = attributes(&request["excludedAttributes"])?;
    if (required | excluded) & !0x6a27 != 0 { return Err("文件属性无效"); }
    let mut labels = Vec::new();
    for (bit, label) in [(1, "只读"), (2, "隐藏"), (4, "系统"), (32, "归档"), (2048, "文件系统压缩"),
        (16384, "文件系统加密"), (512, "稀疏"), (8192, "不允许内容索引")] {
        if required & bit != 0 { labels.push(label.to_string()); }
        else if excluded & bit != 0 { labels.push(if bit == 8192 { "允许内容索引".into() } else { format!("非{label}") }); }
    }
    if !labels.is_empty() { output.push(format!("文件属性：{}", labels.join("、"))); }
    Ok(output.join("\n"))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn frozen_locations_are_read_from_the_request_and_bad_scope_is_rejected() {
        let request = json!({"roots":["C:\\source"], "excludedRoots":["C:\\source\\skip"],
            "target":"FilesAndFolders", "includeSubfolders":false});
        assert_eq!(location_lines(&request).unwrap(), "扫描位置\n  C:\\source\n查找对象：文件和文件夹\n包含子文件夹：否\n不扫描的位置\n  C:\\source\\skip");
        let mut scoped = request; scoped["resultScope"] = json!({"kind":"Selected","count":1200});
        assert!(location_lines(&scoped).unwrap().starts_with("查找范围：已选项目 · 1,200项\n查找对象：文件和文件夹\n不扫描的位置"));
    }

    #[test]
    fn rule_text_preserves_grouping_and_word_boundaries() {
        let condition = json!({"type":"All", "children":[
            {"type":"Words", "wholeWords":true, "words":[" word", " "]},
            {"type":"Not", "children":[{"type":"Words", "requireAll":true, "words":["other"]}]}
        ]});
        assert_eq!(rule_lines(&condition).unwrap(),
            "  同时满足：\n    包含任意一个完整词语：\n      （开头有空白）“ word”\n      空白词（1个字符）\n    不满足：\n      包含全部词：\n        “other”");
        assert!(rule_lines(&json!({"type":"unknown"})).is_err());
    }

    #[test]
    fn rule_hash_and_line_range_match_frozen_descriptions() {
        let hash = json!({"type":"FileHash", "fileHash":{"algorithms":["Md5","Sha256"],
            "values":["a","b"], "reference":{"path":"C:\\qa\\hashes.txt"}, "snapshot":{}}});
        assert_eq!(rule_lines(&hash).unwrap(), "  文件校验：MD5、SHA-256 · hashes.txt · 2 项");
        let range = json!({"type":"LineRange", "lineRange":{"first":3,"last":5},
            "children":[{"type":"Words","words":["term"]}]});
        assert_eq!(rule_lines(&range).unwrap(), "  正文第 3 至 5 行：\n    包含任意一个词：\n      “term”");
    }

    #[test]
    fn fuzzy_and_visual_rules_match_frozen_descriptions() {
        let fuzzy = json!({"type":"FuzzyText", "wholeWords":true,
            "fuzzyText":{"text":"example", "legacyLikeProfile":1}});
        assert_eq!(rule_lines(&fuzzy).unwrap(), "  近似文字（旧版相似方式，适中，完整词语）：\n    “example”");
        let visual = json!({"type":"VisualPattern", "visualPattern":{"acrossLines":false,"parts":[
            {"kind":"Literal","text":"ID","minimum":1,"maximum":1},
            {"kind":"Digit","text":"","minimum":2,"maximum":4}]}});
        assert_eq!(rule_lines(&visual).unwrap(), "  单行样式 · 「ID」 → 数字 0–9 ×2–4");
    }

    #[test]
    fn word_list_uses_frozen_snapshot_without_reading_source() {
        let condition = json!({"type":"WordList", "requireAll":true, "wholeWords":true,
            "wordList":{"path":"C:\\qa\\words.txt"},
            "wordListSource":{"entries":3,"encoding":"UTF-8","changedSincePreview":true}});
        assert_eq!(rule_lines(&condition).unwrap(), "  词表全部词：words.txt · 3 条 · UTF-8 · 与预览时不同 · 每行按原文作为词条，完整词语");
    }

    #[test]
    fn ordinary_request_follows_frozen_summary_order() {
        let request = json!({"roots":["C:\\qa"],"excludedRoots":[],"includeSubfolders":true,
            "extensions":[],"content":{"type":"Words","words":["needle"]},"selectedRules":[]});
        assert_eq!(describe(&request).unwrap(), "扫描位置\n  C:\\qa\n查找对象：仅文件\n扫描速度：均衡\n检查安排：边找边查\n包含子文件夹：是\n不扫描的位置\n  无\n文件名：不限\n类型：不限\n大小：不限\n修改时间：不限\n文件名区分大小写：否\n本次查找（区分大小写：否）\n  包含任意一个词：\n    “needle”");
        let mut advanced = request; advanced["modifiedAfter"] = json!("invalid-date");
        assert!(describe(&advanced).is_err());
    }

    #[test]
    fn request_reports_execution_limits_and_size_in_wpf_order() {
        let request = json!({"roots":["C:\\qa"],"excludedRoots":[],"extensions":[],"selectedRules":[],
            "execution":{"mode":"LowResource","parallelFiles":1,"priority":"Low","cpuLimitPercent":30,"readLimitMegabytesPerSecond":8},
            "minimumBytes":1024,"maximumBytes":2000000});
        let text = describe(&request).unwrap();
        assert!(text.contains("扫描速度：少占资源\n检查安排：边找边查\n处理器用量上限：30%\n读取速度上限：8 MB/s\n包含子文件夹：是"));
        assert!(text.contains("大小：至少 1,024 字节，最多 2,000,000 字节"));
    }

    #[test]
    fn name_conditions_and_rule_names_use_the_shared_description() {
        let request = json!({"roots":["C:\\qa"],"excludedRoots":[],"extensions":[],
            "nameCondition":{"type":"StartsWith","text":"draft"},
            "selectedRules":[{"name":"report", "nameOnly":true, "nameScope":"FullPath",
                "nameMatchCase":true, "nameCondition":{"type":"EndsWith","text":".txt"}}]});
        let text = describe(&request).unwrap();
        assert!(text.contains("文件名：以“draft”开头"));
        assert!(text.contains("规则集：report（仅名称条件）\n  完整路径：以“.txt”结尾，区分大小写"));
    }

    #[test]
    fn reader_selections_show_saved_intent_without_executing_it() {
        let request = json!({"roots":["C:\\qa"],"excludedRoots":[],"extensions":[],"selectedRules":[],
            "converterReaders":{"plans":[{"extension":".a"},{"extension":".b"}]},
            "filterReaders":{"modules":[{"extension":".x"},{"extension":".x"}]},
            "documentReaders":{"disabledExtensions":[".DOCX",".pdf",".docx"]},"compressedDocumentMode":"Deep"});
        let text = describe(&request).unwrap();
        assert!(text.contains("外部转换器：已选择 .a、.b；目前仅保存选择，尚不能用于查找。\n系统文档读取：已选择 .x；目前仅保存选择，尚不能用于查找。\n停用文档转换（优先直接读取源文字）：.docx;.pdf\n压缩文档：先查正文"));
        assert!(text.contains("此读取方式尚不能用于查找；当前只保留载入的条件。"));
    }

    #[test]
    fn folder_groups_follow_the_frozen_contract() {
        let filter = json!({"included":["a/b","a/b"],"excluded":[],"required":[
            {"included":[],"excluded":["draft"],"matchCase":true,"mode":"Boolean"}]});
        assert_eq!(folder_lines(&filter).unwrap(), "所在目录条件（2组同时满足）\n  第1组：普通文字，不区分大小写\n  包含任一：“a\\b”\n  第2组：布尔子集，区分大小写\n  不含任何：“draft”");
    }

    #[test]
    fn scoped_request_and_attributes_keep_original_order() {
        let request = json!({"roots":[],"excludedRoots":[],"extensions":[],"selectedRules":[],
            "resultScope":{"kind":"Filtered","count":1234},"dateKind":"Created","datePeriod":"ThisWeek",
            "requiredAttributes":"ReadOnly, Hidden","excludedAttributes":"Archive, NotContentIndexed"});
        let text = describe(&request).unwrap();
        assert!(text.starts_with("查找范围：筛选后结果 · 1,234项\n查找对象：仅文件"));
        assert!(!text.contains("包含子文件夹"));
        assert!(text.ends_with("日期范围：本周（开始时固定）\n创建时间：不限\n文件属性：只读、隐藏、非归档、允许内容索引"));
    }

    #[test]
    fn frozen_date_bounds_use_local_time_and_include_the_last_tick() {
        use chrono::TimeZone;
        let start = Local.with_ymd_and_hms(2026, 2, 3, 0, 0, 0).single().unwrap().to_rfc3339();
        let end = Local.with_ymd_and_hms(2026, 2, 3, 23, 59, 59).single().unwrap()
            .with_nanosecond(999_999_900).unwrap().to_rfc3339();
        let request = json!({"modifiedAfter":start,"modifiedBefore":end});
        assert_eq!(date_range(&request, "modifiedAfter", "modifiedBefore", false).unwrap(),
            "自 2026-02-03，至 2026-02-03（含当天）");
    }
}


#[test]
fn preview_prefix_preserves_surrogate_pairs_and_notice_boundary(){
    let exact=format!("{}𠀀","词".repeat(63_998));
    assert_eq!(preview_prefix(exact.clone(),"略"),exact);
    assert_eq!(preview_prefix(format!("{exact}甲"),"略"),format!("{exact}\n略"));
    let prefix="词".repeat(63_999);
    assert_eq!(preview_prefix(format!("{prefix}𠀀乙"),"略"),format!("{prefix}\n略"));
}

/// PortableSearchCaption.Describe uses only the request that produced the page.
pub(super) fn portable_caption(request: &Value) -> String {
    fn short(value: &str) -> String {
        if value.trim().is_empty() { return "（空白）".into(); }
        let mut runes = value.chars();
        let mut s: String = runes.by_ref().take(44).map(|c| {
            if c.is_control() || matches!(c,'\u{2028}'|'\u{2029}') || super::copy_layout::is_format_character(c) {
                ' '
            } else { c }
        }).collect();
        if runes.next().is_some() { s.push('…'); }
        if s.trim().is_empty() { "（空白）".into() } else { s.trim().to_owned() }
    }
    fn sample(node: &Value, name: bool) -> Option<&str> {
        if let Some(path) = node["wordList"]["path"].as_str() {
            return path.rsplit(['/', '\\']).next();
        }
        if name {
            if let Some(text) = node["text"].as_str().filter(|s| !s.is_empty()) { return Some(text); }
            if let Some(part) = node["parts"].as_array().and_then(|a| a.iter().find(|p| p["type"] == "Text")) {
                if let Some(text) = part["text"].as_str() { return Some(text); }
            }
        } else if let Some(text) = node["fuzzyText"]["text"].as_str().or_else(|| node["words"][0].as_str()) {
            return Some(text);
        }
        node["children"].as_array().and_then(|a| a.iter().find_map(|child| sample(child, name).filter(|s| !s.is_empty())))
            .or_else(|| (name && node["type"] == "NoExtension").then_some("无扩展名"))
    }
    let mut parts = Vec::new();
    let name = if request["nameCondition"].is_null() { request["nameContains"].as_str() }
        else { sample(&request["nameCondition"], true) };
    if let Some(text) = name.filter(|s| !s.is_empty()) {
        parts.push(format!("{} {}", if request["nameScope"] == "FullPath" { "路径" } else { "名称" }, short(text)));
    }
    if let Some(text) = sample(&request["content"], false).filter(|s| !s.is_empty()) {
        parts.push(format!("内容 {}", short(text)));
    }
    if let Some(rules) = request["selectedRules"].as_array().filter(|r| !r.is_empty()) {
        let mut label = format!("规则 {}", short(rules[0]["name"].as_str().unwrap_or_default()));
        if rules.len() > 1 { label.push_str(&format!(" 等 {} 个", rules.len())); }
        parts.push(label);
    }
    if !parts.is_empty() { return parts.join(" · "); }
    if let Some(ext) = request["extensions"][0].as_str() {
        return if ext.is_empty() { "无扩展名".into() } else { format!("类型 {}", short(ext)) };
    }
    if !request["resultScope"].is_null() { return "在已有结果中查找".into(); }
    request["roots"][0].as_str().map(|s| format!("位置 {}", short(s))).unwrap_or_else(|| "全部文件".into())
}

#[test]
fn portable_captions_hide_controls_and_count_unicode_scalars() {
    use serde_json::json;
    let request = json!({"nameScope":"FullPath","nameContains":"忽略",
        "nameCondition":{"children":[{"parts":[{"type":"Text","text":"合\u{202e}同"}]}]},
        "content":{"children":[{"wordList":{"path":r"D:\资料\项目.txt"}}]},
        "selectedRules":[{"name":"编号\n一"},{"name":"编号二"}]});
    assert_eq!(portable_caption(&request), "路径 合 同 · 内容 项目.txt · 规则 编号 一 等 2 个");
    assert_eq!(portable_caption(&json!({"extensions":[""]})), "无扩展名");
    assert_eq!(portable_caption(&json!({"resultScope":{},"roots":["x"]})), "在已有结果中查找");
    assert_eq!(portable_caption(&json!({"content":{"fuzzyText":{"text":"😀".repeat(45)}}})),
        format!("内容 {}…", "😀".repeat(44)));
    assert_eq!(portable_caption(&json!({"roots":["\u{200d}"]})), "位置 （空白）");
}

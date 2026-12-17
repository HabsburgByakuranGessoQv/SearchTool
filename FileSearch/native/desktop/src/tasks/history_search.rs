//! Bounded search of immutable history summaries and saved request fields.
use super::{require, Result};
use serde_json::Value;
use windows::Win32::Globalization::{FindStringOrdinal, FIND_FROMSTART};

pub(super) fn terms(query: &str, conditions: bool) -> Result<Vec<Vec<u16>>> {
    require(query.encode_utf16().count() <= 256 && !query.chars().any(|c| c.is_control() || matches!(c, '\u{2028}' | '\u{2029}')),
        "历史查找最多256个字符，不含换行或控制字符。")?;
    let terms: Vec<Vec<u16>> = query.split_whitespace().map(|s| s.encode_utf16().collect()).collect();
    require(!conditions || terms.len() <= 32, "保存条件文字最多查找32个非空词。")?;
    Ok(terms)
}

struct Matcher<'a> {
    terms: &'a [Vec<u16>], found: Vec<bool>, fields: usize, nodes: usize, characters: usize,
    page_characters: &'a mut usize, bounded: bool,
}
impl<'a> Matcher<'a> {
    fn new(terms: &'a [Vec<u16>], page_characters: &'a mut usize, bounded: bool) -> Self {
        Self { terms, found: vec![false; terms.len()], fields: 0, nodes: 0, characters: 0, page_characters, bounded }
    }
    fn add(&mut self, value: Option<&str>) -> Result<()> {
        let Some(value) = value else { return Ok(()) };
        let text: Vec<u16> = value.encode_utf16().collect();
        self.fields += 1;
        self.characters = self.characters.checked_add(text.len()).ok_or("保存条件文字超过预算")?;
        *self.page_characters = self.page_characters.checked_add(text.len()).ok_or("保存条件文字超过预算")?;
        require(!self.bounded || (self.fields <= 32768 && text.len() <= 1024 * 1024 && self.characters <= 2 * 1024 * 1024),
            "保存条件结构不完整或超过有界文字遍历预算，未采用部分历史查找结果。")?;
        require(!self.bounded || *self.page_characters <= 16 * 1024 * 1024,
            "本页保存条件文字超过16MiB查找预算，未采用部分结果；可使用位置模式查找。")?;
        for (found, term) in self.found.iter_mut().zip(self.terms) {
            if !*found && unsafe { FindStringOrdinal(FIND_FROMSTART, &text, term, true) } >= 0 { *found = true; }
        }
        Ok(())
    }
    fn string(&mut self, value: &Value) -> Result<()> {
        require(value.is_null() || value.is_string(), "保存条件文字无效")?;
        self.add(value.as_str())
    }
    fn strings(&mut self, value: &Value) -> Result<()> {
        let values = value.as_array().ok_or("保存条件文字列表无效")?;
        require(values.len() <= 32768, "保存条件文字列表超过预算")?;
        for value in values { self.add(Some(value.as_str().ok_or("保存条件文字无效")?))?; }
        Ok(())
    }
    fn node(&mut self, value: &Value, depth: usize) -> Result<bool> {
        if value.is_null() { return Ok(false); }
        self.nodes += 1;
        require(value.is_object() && depth <= 32 && self.nodes <= 32768, "保存条件结构不完整或超过有界文字遍历预算，未采用部分历史查找结果。")?;
        Ok(true)
    }
    fn children<'b>(&self, value: &'b Value, key: &str) -> Result<&'b Vec<Value>> {
        let values = value[key].as_array().ok_or("保存条件子项无效")?;
        require(values.len() <= 32768, "保存条件子项超过预算")?;
        Ok(values)
    }
    fn path(&mut self, value: &Value) -> Result<()> {
        if !value.is_null() { require(value.is_object(), "保存条件来源无效")?; self.string(&value["path"])?; }
        Ok(())
    }
    fn name(&mut self, value: &Value, depth: usize) -> Result<()> {
        if !self.node(value, depth)? { return Ok(()); }
        self.add(Some(value["text"].as_str().ok_or("名称条件文字无效")?))?;
        self.path(&value["wordList"])?; self.path(&value["wordListSource"])?;
        for part in self.children(value, "parts")? { self.add(Some(part["text"].as_str().ok_or("名称条件文字无效")?))?; }
        for child in self.children(value, "children")? { require(!child.is_null(), "名称子条件无效")?; self.name(child, depth + 1)?; }
        Ok(())
    }
    fn body(&mut self, value: &Value, depth: usize) -> Result<()> {
        if !self.node(value, depth)? { return Ok(()); }
        self.strings(&value["words"])?; self.path(&value["wordList"])?; self.path(&value["wordListSource"])?;
        if !value["fuzzyText"].is_null() { self.string(&value["fuzzyText"]["text"])?; }
        if !value["fileHash"].is_null() {
            let hash = &value["fileHash"]; self.strings(&hash["values"])?; self.path(&hash["reference"])?; self.path(&hash["snapshot"])?;
        }
        if !value["visualPattern"].is_null() {
            for part in self.children(&value["visualPattern"], "parts")? { self.add(Some(part["text"].as_str().ok_or("图案条件文字无效")?))?; }
        }
        for child in self.children(value, "children")? { require(!child.is_null(), "内容子条件无效")?; self.body(child, depth + 1)?; }
        Ok(())
    }
    fn folder(&mut self, value: &Value, depth: usize) -> Result<()> {
        if !self.node(value, depth)? { return Ok(()); }
        self.strings(&value["included"])?; self.strings(&value["excluded"])?;
        if !value["required"].is_null() {
            let children = self.children(value, "required")?; require(children.len() <= 33, "目录条件超过预算")?;
            for child in children { require(!child.is_null(), "目录子条件无效")?; self.folder(child, depth + 1)?; }
        }
        Ok(())
    }
    fn matches(&self) -> bool { self.found.iter().all(|found| *found) }
}

pub(super) fn titled(id: &str, location: &str, topic: &str, terms: &[Vec<u16>]) -> Result<bool> {
    let mut budget = 0;
    let mut matcher = Matcher::new(terms, &mut budget, false);
    for text in [id, location, topic] { matcher.add(Some(text))?; }
    Ok(matcher.matches())
}

pub(super) fn summary(id: &str, location: &str, terms: &[Vec<u16>]) -> Result<bool> {
    let mut budget = 0; let mut matcher = Matcher::new(terms, &mut budget, false);
    matcher.add(Some(id))?; matcher.add(Some(location))?; Ok(matcher.matches())
}

pub(super) fn saved(id: &str, request: &Value, terms: &[Vec<u16>], conditions: bool, page_budget: &mut usize) -> Result<bool> {
    require(request.is_object() && !terms.is_empty() && (!conditions || terms.len() <= 32), "保存条件查找参数无效")?;
    for key in ["roots", "excludedRoots"] {
        let paths = request[key].as_array().ok_or("保存位置无效")?;
        require(paths.len() <= 256 && paths.iter().all(|p| p.as_str().is_some_and(|s| s.encode_utf16().count() <= 32768)), "保存位置超过预算")?;
    }
    let mut matcher = Matcher::new(terms, page_budget, conditions);
    matcher.add(Some(id))?; matcher.strings(&request["roots"])?; matcher.strings(&request["excludedRoots"])?;
    if conditions {
        matcher.string(&request["nameContains"])?; matcher.strings(&request["extensions"])?;
        matcher.name(&request["nameCondition"], 0)?; matcher.body(&request["content"], 0)?; matcher.folder(&request["folderFilter"], 0)?;
        let rules = request["selectedRules"].as_array().ok_or("保存规则无效")?; require(rules.len() <= 256, "保存规则超过预算")?;
        for rule in rules {
            matcher.add(Some(rule["id"].as_str().ok_or("保存规则身份无效")?))?;
            matcher.add(Some(rule["name"].as_str().ok_or("保存规则名称无效")?))?;
            matcher.name(&rule["nameCondition"], 0)?; matcher.body(&rule["condition"], 0)?;
        }
    }
    Ok(matcher.matches())
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn terms_match_across_fields_and_use_ordinal_case_insensitivity() {
        let query = terms(" id-1  FOLDER ", false).unwrap();
        assert!(summary("ID-123", "C:\\folder\\file", &query).unwrap());
        assert!(!summary("ID-123", "C:\\other", &query).unwrap());
        assert!(terms("bad\nquery", false).is_err());
        assert!(terms(&"x".repeat(257), false).is_err());
    }

    #[test]
    fn saved_search_obeys_scope_and_fails_closed_on_bad_structure() {
        let request = json!({"roots":["C:\\folder"],"excludedRoots":[],"extensions":["txt"],"nameContains":"secret", "nameCondition":null,"content":null,"folderFilter":null,"selectedRules":[]});
        let query = terms("folder secret", true).unwrap();
        assert!(!saved("job", &request, &query, false, &mut 0).unwrap());
        assert!(saved("job", &request, &query, true, &mut 0).unwrap());
        let mut invalid = request.clone(); invalid["roots"] = json!(null);
        assert!(saved("job", &invalid, &query, true, &mut 0).is_err());
        let mut exhausted = 16 * 1024 * 1024;
        assert!(saved("job", &request, &query, true, &mut exhausted).is_err());
    }
}

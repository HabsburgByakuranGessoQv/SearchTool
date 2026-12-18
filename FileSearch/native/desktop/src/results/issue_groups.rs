use crate::{count, require, Result};
use serde_json::Value;

pub(super) const NAMES: [&str; 8] = ["Partial", "Unreadable", "NotScanned", "Other", "AccessBlocked", "SourceMissing", "UnsupportedFormat", "UnknownReadFailure"];

#[derive(Clone, Debug, PartialEq, Eq)]
pub(super) struct Counts {
    pub values: [u64; 8],
}

pub(super) struct Snapshot {
    pub job: String,
    pub boundary: u64,
    pub revision: String,
    pub counts: Counts,
}

impl Counts {
    pub fn parse(response: &Value, job: &str, boundary: u64, expected_issues: u64) -> Result<Self> {
        require(boundary <= i64::MAX as u64 && expected_issues <= i64::MAX as u64, "问题分类范围无效。")?;
        require(response["jobId"] == job && count(response, "boundary")? == boundary, "问题分类任务或范围已变化。")?;
        let failures = &response["readFailures"];
        let values = [count(response, "partial")?, count(response, "unreadable")?, count(response, "notScanned")?,
            count(response, "other")?, count(failures, "accessBlocked")?, count(failures, "sourceMissing")?,
            count(failures, "unsupportedFormat")?, count(failures, "unknown")?];
        require(values.iter().all(|value| *value <= i64::MAX as u64), "问题分类数量无效。")?;
        let total = values[..4].iter().try_fold(0u64, |sum, value| sum.checked_add(*value)).ok_or("问题分类数量溢出。")?;
        let unreadable = values[4..].iter().try_fold(0u64, |sum, value| sum.checked_add(*value)).ok_or("读取原因数量溢出。")?;
        require(total <= boundary && total == expected_issues && unreadable == values[1], "问题分类数量与任务记录不一致，请刷新后重试。")?;
        Ok(Self { values })
    }
}

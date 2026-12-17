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

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn validates_identity_boundary_totals_and_failure_breakdown() {
        let mut response = json!({"jobId":"job","boundary":20,"partial":2,"unreadable":3,"notScanned":1,"other":0,
            "readFailures":{"accessBlocked":1,"sourceMissing":1,"unsupportedFormat":0,"unknown":1}});
        assert_eq!(Counts::parse(&response, "job", 20, 6).unwrap().values, [2,3,1,0,1,1,0,1]);
        assert!(Counts::parse(&response, "other", 20, 6).is_err());
        assert!(Counts::parse(&response, "job", 19, 6).is_err());
        assert!(Counts::parse(&response, "job", 20, 7).is_err());
        response["readFailures"]["unknown"] = json!(2);
        assert!(Counts::parse(&response, "job", 20, 6).is_err());
    }
}

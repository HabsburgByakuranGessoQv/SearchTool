use super::{count, field, package_entry::Digest, require, Peer, Result, State};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

const BATCH_SIZE: usize = 256;
const INVALID: &str = "结果范围无效或不完整，请重新选择。";

#[derive(Clone, Copy, Eq, PartialEq, Serialize)]
pub(super) enum Kind {
    All,
    Filtered,
    Selected,
}

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Member {
    item_id: String,
    sequence: u64,
}

#[derive(Serialize, Deserialize)]
pub(super) struct Draft {
    definition: Value,
    members: Vec<Member>,
    fingerprint: String,
}

#[derive(Serialize, Deserialize)]
pub(super) enum Snapshot {
    Draft(Draft),
    Sealed(Value),
}

impl Snapshot {
    pub(super) fn reference(&self, command: &str) -> Value {
        match self {
            Self::Draft(draft) => draft.reference(command),
            Self::Sealed(reference) => reference.clone(),
        }
    }

    pub(super) fn label(&self) -> Result<String> {
        label(&self.reference("draft"))
    }
}

impl Draft {
    pub(super) fn capture(kind: Kind, state: &State, peer: &mut Peer) -> Result<Self> {
        let job = state.job.as_deref().ok_or(INVALID)?;
        let boundary = state.boundary.filter(|n| *n > 0).ok_or(INVALID)?;
        let displayed_total = state.total.ok_or(INVALID)?;
        let query = state.query.request(job, Some(boundary), None, 1);
        let mut members = Vec::new();
        let population = match kind {
            Kind::Filtered => displayed_total,
            Kind::Selected => {
                members.extend(state.selection.scope_members().map(|(id, sequence)| Member {
                    item_id: id.to_owned(), sequence,
                }));
                require(members.iter().all(|member| (1..=boundary).contains(&member.sequence)), INVALID)?;
                members.sort_unstable_by(|left, right| left.item_id.encode_utf16().cmp(right.item_id.encode_utf16()));
                members.len() as u64
            }
            Kind::All if query["filter"].is_null() && query["extensions"] == json!([]) && query["folders"].is_null() &&
                query["ruleIds"].is_null() && query["range"].is_null() && query["textFilters"].is_null() && query["issueGroup"].is_null() && !state.query.has_marks() => displayed_total,
            Kind::All => {
                let response = peer.call("page", json!({ "jobId": job, "boundary": boundary,
                    "view": state.query.view(), "sort": "sequence", "pageSize": 1 }))?;
                require(count(&response, "boundary")? == boundary, INVALID)?;
                count(&response, "total")?
            }
        };
        require(population > 0, "此范围没有可查找的项目。")?;
        Self::from_snapshot(peer,kind,job,boundary,population,&query,members)
    }

    pub(super) fn export<'a>(peer:&mut Peer, kind:Kind, query:&Value, population:u64,
        selection:impl Iterator<Item=(&'a str,u64)>)->Result<Self> {
        let job=field(query,"jobId")?;
        let boundary=count(query,"boundary")?;
        require(boundary>0 && population>0,INVALID)?;
        let mut members=Vec::new();
        if kind==Kind::Selected {
            for (item_id,sequence) in selection {
                require(!item_id.is_empty() && (1..=boundary).contains(&sequence),INVALID)?;
                members.push(Member{item_id:item_id.to_owned(),sequence});
            }
            members.sort_unstable_by(|a,b|a.item_id.encode_utf16().cmp(b.item_id.encode_utf16()));
            require(members.len() as u64==population &&
                members.windows(2).all(|pair|pair[0].item_id!=pair[1].item_id),INVALID)?;
        }
        Self::from_snapshot(peer,kind,job,boundary,population,query,members)
    }

    fn from_snapshot(peer:&mut Peer,kind:Kind,job:&str,boundary:u64,population:u64,
        query:&Value,members:Vec<Member>)->Result<Self> {
        let mut definition = json!({
            "sourceJobId": job, "boundary": boundary, "kind": kind, "count": population,
            "view": if kind == Kind::Selected { "All" } else { field(query,"view")? },
            "filter": if kind == Kind::Filtered { query["filter"].clone() } else { Value::Null },
            "extensions": if kind == Kind::Filtered { query["extensions"].clone() } else { json!([]) },
            "folders": if kind == Kind::Filtered && !query["folders"].is_null() { query["folders"].clone() } else { json!([]) }, "ruleIds": []
        });
        if kind == Kind::Filtered && !query["annotationFilter"].is_null() {
            require(query["annotationFilter"]["boundary"].as_u64().is_some(), INVALID)?;
            definition["annotationFilter"] = query["annotationFilter"].clone();
        }
        if kind == Kind::Filtered {
            copy_advanced_filters(&mut definition, query);
        }
        // Canonical JSON and Unicode casing belong to the shared Host contract.
        let seed = peer.call("resultScopeSeed", definition.clone())?;
        let seed = seed.as_str().ok_or(INVALID)?;
        let fingerprint = fingerprint(seed, &members)?;
        Ok(Self { definition, members, fingerprint })
    }

    pub(super) fn reference(&self, id: &str) -> Value {
        json!({"id": id, "sourceJobId": self.definition["sourceJobId"], "boundary": self.definition["boundary"],
            "kind": self.definition["kind"], "count": self.definition["count"], "fingerprint": self.fingerprint})
    }

    pub(super) fn publish_cancellable(&self,peer:&mut Peer,command:&str,cancel:&std::sync::atomic::AtomicBool)->Result<Value>{
        let check=||require(!cancel.load(std::sync::atomic::Ordering::Acquire),"已取消准备结果范围。");
        check()?;
        let expected = self.reference(command);
        let population = count(&expected, "count")?;
        let first = peer.call("beginResultScope", json!({ "commandId": command, "definition": self.definition,
            "fingerprint": self.fingerprint }))?;
        let (stored, sealed) = progress(&first, &expected, population)?;
        if self.members.is_empty() || sealed {
            require(stored == population, INVALID)?;
        } else {
            for (batch, members) in self.members.chunks(BATCH_SIZE).enumerate() {
                check()?;
                let start = batch * BATCH_SIZE;
                let appended = peer.call("appendResultScope", json!({ "commandId": command,
                    "startOrdinal": start, "members": members }))?;
                let (stored, _) = progress(&appended, &expected, population)?;
                require(stored >= (start + members.len()) as u64, INVALID)?;
            }
        }
        check()?;
        let sealed = peer.call("sealResultScope", json!({ "commandId": command }))?;
        require(sealed == expected, INVALID)?;
        Ok(sealed)
    }
}

fn copy_advanced_filters(definition:&mut Value, query:&Value) {
    for key in ["ruleIds","range","textFilters","issueGroup"] {
        if !query[key].is_null(){definition[key]=query[key].clone();}
    }
}

fn text_filter_definition(job:&str,filter:&super::result_query::TextFilter)->Value {
    // The seed only normalizes this definition; it does not create a scope.
    json!({"sourceJobId":job,"boundary":1,"kind":"Filtered","view":"Found","count":1,
        "extensions":[],"folders":[],"ruleIds":[],"textFilters":[filter]})
}

pub(super) fn text_filter_seed(peer:&mut Peer,job:&str,filter:&super::result_query::TextFilter)->Result<String> {
    let response=peer.call("resultScopeSeed",text_filter_definition(job,filter))?;
    let seed=response.as_str().ok_or(INVALID)?;
    require(seed.len()==64 && seed.bytes().all(|c|c.is_ascii_digit()||(b'A'..=b'F').contains(&c)),INVALID)?;
    Ok(seed.to_owned())
}

fn progress(value: &Value, expected: &Value, population: u64) -> Result<(u64, bool)> {
    let stored = count(value, "storedCount")?;
    let sealed = value["sealed"].as_bool().ok_or(INVALID)?;
    require(&value["scope"] == expected && stored <= population && (!sealed || stored == population), INVALID)?;
    Ok((stored, sealed))
}

pub(super) fn label(reference: &Value) -> Result<String> {
    let name = match field(reference, "kind")? {
        "All" => "所选视图的全部结果",
        "Filtered" => "筛选后结果",
        "Selected" => "已选项目",
        _ => return Err(INVALID.into()),
    };
    Ok(format!("{name} · {}项", formatted_count(count(reference, "count")?)))
}

pub(super) fn formatted_count(value: u64) -> String {
    let text = value.to_string();
    let mut formatted = String::new();
    for (index, digit) in text.chars().enumerate() {
        if index > 0 && (text.len() - index) % 3 == 0 { formatted.push(','); }
        formatted.push(digit);
    }
    formatted
}

fn fingerprint(seed: &str, members: &[Member]) -> Result<String> {
    require(seed.len() == 64 && seed.bytes().all(|b| b.is_ascii_digit() || (b'A'..=b'F').contains(&b)), INVALID)?;
    let mut digest = seed.to_owned();
    for (batch, members) in members.chunks(BATCH_SIZE).enumerate() {
        let mut previous = [0; 32];
        for (index, byte) in previous.iter_mut().enumerate() {
            *byte = u8::from_str_radix(&digest[index * 2..index * 2 + 2], 16)?;
        }
        let mut hash = Digest::new()?;
        hash.update(&previous)?;
        hash.update(&((batch * BATCH_SIZE) as u64).to_le_bytes())?;
        for member in members {
            let id = member.item_id.as_bytes();
            hash.update(&(id.len() as u64).to_le_bytes())?;
            hash.update(id)?;
            hash.update(&member.sequence.to_le_bytes())?;
        }
        digest = hash.finish()?;
    }
    Ok(digest)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn text_filter_seed_is_an_isolated_filtered_definition() {
        let filter=super::super::result_query::TextFilter::from_input(0,1,"ä\n合同").unwrap();
        let definition=text_filter_definition("job",&filter);
        assert_eq!(definition["sourceJobId"],"job");
        assert_eq!(definition["kind"],"Filtered");
        assert_eq!(definition["textFilters"],json!([{"field":"Name","relation":"All","terms":["ä","合同"]}]));
        assert_eq!(definition["ruleIds"],json!([]));
    }

    #[test]
    fn filtered_scope_preserves_advanced_query_values() {
        use super::super::result_query::{Advanced,Draft,Query,Range,TextFilter};
        let query=Query::parse(Draft {view:1,advanced:Advanced {rule_ids:vec!["rule-a".into()],
            range:Some(Range {minimum_hits:Some(1),..Default::default()}),
            text_filters:vec![TextFilter {field:"Folder".into(),relation:"Exclude".into(),terms:vec!["临时".into()]}]},..Default::default()}).unwrap();
        let page=query.request("job",Some(8),None,50);
        let mut definition=json!({"ruleIds":[]});
        copy_advanced_filters(&mut definition,&page);
        for key in ["ruleIds","range","textFilters"] {assert_eq!(definition[key],page[key]);}
    }

    #[test]
    fn filtered_issue_scope_retains_the_chosen_group() {
        use super::super::result_query::{Draft,Query};
        let query=Query::parse(Draft {view:3,issue_group:Some(3),..Default::default()}).unwrap();
        let page=query.request("job",Some(8),None,50);
        let mut definition=json!({"ruleIds":[]});
        copy_advanced_filters(&mut definition,&page);
        assert_eq!(definition["issueGroup"],"NotScanned");
    }

    #[test]
    fn selected_scope_matches_the_wire_hash_across_batches() -> Result<()> {
        let seed = "A5".repeat(32);
        let mut members = (0..256).map(|index| Member {
            item_id: format!("item-{index:03}"), sequence: index + 1,
        }).collect::<Vec<_>>();
        members.push(Member { item_id: "文件-末尾".into(), sequence: 300 });
        assert_eq!(fingerprint(&seed, &members)?, "7C8E3F21AB80D7076D887BACFB8F9A134CAB9CCD24BA56552FA0521D9090EDD6");
        assert_eq!(fingerprint(&seed, &[])?, seed);
        assert!(fingerprint(&seed.to_lowercase(), &members).is_err());
        Ok(())
    }
}

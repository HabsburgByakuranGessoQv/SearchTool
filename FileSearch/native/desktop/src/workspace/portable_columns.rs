
//! Read-only workspace columns. A saved layout never changes the live results table.
use super::{Value,Result,field,require,count};
use crate::result_scope::formatted_count;
use std::collections::{BTreeMap,BTreeSet};

const IDS:[&str;14]=["record","name","type","folder","size","count","rule","state","modified","created","accessed","sequence","annotationMark","annotationNote"];
const TITLES:[&str;14]=["记录","名称","类型","保存位置","大小","命中次数","规则","结论","修改时间","创建时间","访问时间","版本","处理标记","备注"];
const WIDTH:[f32;14]=[86.,170.,76.,320.,90.,90.,140.,76.,145.,145.,145.,78.,92.,240.];

#[derive(Clone,Copy,Debug)]
pub(crate) enum Width {Pixel(f32),Auto,Cells,Header,Star(f32)}

#[derive(Clone)]
pub(super) struct Layout{
    columns:Vec<(usize,Width)>,
    pub offset:f32,pub details:bool,
}
impl Default for Layout{
    fn default()->Self{Self{columns:(1..=8).map(|n|(n,Width::Pixel(WIDTH[n]))).collect(),offset:0.,details:true}}
}
impl Layout{
    pub fn parse(v:&Value,job:&str,boundary:u64)->Result<Self>{
        let invalid="保存布局无效，使用默认列。";
        let version=count(v,"version")?;
        require(v["kind"]=="filesearch.saved-view" && (version==2 || (version==1 && v["pageFirst"].is_null())) &&
            v["jobId"]==job && v["boundary"]==boundary && serde_json::to_vec(v)?.len()<=256*1024 &&
            ["windowWidth","windowHeight"].iter().all(|k|v[*k].as_f64().is_some_and(|x|(1.0..=32768.).contains(&x))) &&
            v["horizontalOffset"].as_f64().is_some_and(|x|(0.0..=10000000.).contains(&x)) &&
            v["selected"].as_array().is_some_and(|a|a.len()<=4096) && v.get("active").is_some(),invalid)?;
        require(v.as_object().is_some_and(|fields|fields.keys().all(|k|matches!(k.as_str(),
            "kind"|"version"|"jobId"|"boundary"|"windowWidth"|"windowHeight"|"columns"|
            "detailsVisible"|"horizontalOffset"|"selected"|"active"|"pageFirst"))),invalid)?;
        let member=|item:&Value|super::valid_id(item["itemId"].as_str().unwrap_or_default()) &&
            item["sequence"].as_u64().is_some_and(|n|(1..=boundary).contains(&n));
        let mut selected=BTreeSet::new();
        for item in v["selected"].as_array().ok_or(invalid)? {
            require(member(item) && selected.insert(field(item,"itemId")?),invalid)?;
        }
        for item in [&v["active"],&v["pageFirst"]] {require(item.is_null() || member(item),invalid)?;}
        let list=v["columns"].as_array().ok_or(invalid)?;
        require(list.len()==10,invalid)?;
        let mut columns=Vec::new();
        let mut seen=BTreeSet::new();
        for c in list{
            require(c.as_object().is_some_and(|fields|fields.len()==4),invalid)?;
            let i=IDS.iter().position(|name|c["id"]==*name).ok_or(invalid)?;
            let w=c["width"].as_f64().ok_or(invalid)?;
            let visible=c["visible"].as_bool().ok_or(invalid)?;
            require((1..=10).contains(&i)&&seen.insert(i)&&w>0.&&w<=10000.&&(i!=1||visible),invalid)?;
            let width=match field(c,"unit")?{
                "Pixel"=>Width::Pixel(w as f32),
                "Star"=>Width::Star((w as f32).max(f32::MIN_POSITIVE)),
                "Auto"=>Width::Auto,
                "SizeToCells"=>Width::Cells,
                "SizeToHeader"=>Width::Header,
                _=>return Err(invalid.into()),
            };
            if visible{columns.push((i,width));}
        }
        Ok(Self{columns,offset:v["horizontalOffset"].as_f64().unwrap() as f32,details:v["detailsVisible"].as_bool().ok_or(invalid)?})
    }
    pub fn columns(&self,annotations:bool)->Vec<(usize,String,Width)>{
        std::iter::once((0,Width::Pixel(WIDTH[0]))).chain(self.columns.iter().copied())
            .chain((12..14).filter(|_|annotations).map(|i|(i,Width::Pixel(WIDTH[i]))))
            .chain(std::iter::once((11,Width::Pixel(WIDTH[11]))))
            .map(|(i,width)|(i,TITLES[i].into(),width)).collect()
    }
}

// Measure only the current page. Star shares are applied to leftover space by Slint on resize.
pub(crate) fn measure(columns:Vec<(usize,String,Width)>,rows:&[(String,bool,Vec<String>)],
    mut width_of:impl FnMut(&str,bool)->f32)->(f32,Vec<crate::WorkspaceColumn>){
    let total=columns.iter().map(|c|match c.2 {Width::Star(w)=>w,_=>0.}).sum::<f32>();
    let mut left=0.;
    let mut prior=0.;
    let columns=columns.into_iter().map(|(field,title,width)|{
        let header=if matches!(width,Width::Header|Width::Auto){width_of(&title,true)+16.}else{0.};
        let cells=if matches!(width,Width::Cells|Width::Auto){
            rows.iter().filter_map(|row|row.2.get(field)).map(|s|width_of(s,false)+12.).fold(0.,f32::max)
        }else{0.};
        let extent=match width{Width::Pixel(w)=>w,_=>header.max(cells)}.max(20.);
        let share=match width{Width::Star(w)=>w/total,_=>0.};
        let column=crate::WorkspaceColumn{field:field as i32,title:title.into(),offset:left,extent,prior,share};
        left+=extent;prior+=share;
        column
    }).collect();
    (left,columns)
}

#[derive(Default)]
pub(super) struct Rules(BTreeMap<String,(String,bool)>);
impl Rules{
    pub fn new(request:&Value)->Self{
        let mut rules=BTreeMap::new();
        rules.insert(String::new(),("正文".into(),request["content"]["type"]=="LegacyMatchedRows"));
        for rule in request["selectedRules"].as_array().into_iter().flatten(){
            if let (Some(id),Some(name))=(rule["id"].as_str(),rule["name"].as_str()){
                rules.entry(id.into()).or_insert_with(||(name.into(),rule["condition"]["type"]=="LegacyMatchedRows"));
            }
        }
        Self(rules)
    }
    pub fn cells(&self,item:&Value,role:&str,annotation:Option<&crate::result_annotations::Entry>)->Result<Vec<String>>{
        let dir=item["isDirectory"]==true;
        let matched=item["match"]=="Matched";
        let mut names=Vec::new();let mut distinct=BTreeSet::new();
        let mut incomplete=false;let mut legacy=false;
        for rule in item["ruleResults"].as_array().ok_or("缺少规则记录")?{
            let id=field(rule,"ruleId")?;
            let spec=self.0.get(id);
            if rule["countComplete"]!=true{incomplete=true;legacy|=spec.is_some_and(|r|r.1);}
            if rule["match"]=="Matched"{
                let name=spec.map_or(id,|r|r.0.as_str());
                if distinct.insert(name){names.push(name);}
            }
        }
        let n=count(item,"matchCount")?;
        let complete=item["countComplete"]==true;
        let sheet=item["provider"]=="document:segments-v1" && item["layoutV2"]!=true &&
            matches!(item["extension"].as_str(),Some(".xlsx"|".xlsm"|".xltx"|".xltm"|".xls"|".xlt"|".ods"));
        let hits=if dir||item["provider"]=="文件校验"||item["coverage"]=="Excluded"{"—".into()}
            else if item["provider"]=="名称条件"{if matched{"名称".into()}else{"—".into()}}
            else if item["changedDuringRead"]==true || complete&&incomplete || legacy&&n==0 || sheet&&n>0{"未确定".into()}
            else if item["deferred"]==true{"未统计".into()}
            else if complete{formatted_count(n)}else if n>0{format!("{}+",formatted_count(n))}else{"未确定".into()};
        let time=|k:&str|item[k].as_str().and_then(|v|super::time(v).ok())
            .map(|t|t.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M").to_string()).unwrap_or_else(||"—".into());
        let note=annotation.map_or("",|a|a.note());
        let mut preview=String::new();let mut length=0;
        for ch in note.chars(){length+=ch.len_utf16();if length>150{preview.push('…');break;}preview.push(ch);}
        Ok(vec![role.into(),field(item,"name")?.into(),if dir{"文件夹".into()}else{field(item,"extension")?.into()},
            field(item,"displayPath")?.into(),if dir{"—".into()}else{format!("{} 字节",formatted_count(count(item,"size")?))},
            hits,names.join("、"),if matched{"符合"}else if item["match"]=="NotMatched"{"不符合"}else{"待确认"}.into(),
            time("modified"),time("createdUtc"),time("accessedUtc"),count(item,"sequence")?.to_string(),
            annotation.map_or_else(String::new,|a|a.label().to_owned()),preview,
            if item["legacyMailName"]==true{"legacy".into()}else{String::new()}])
    }
}


#[cfg(test)]
mod tests{
    use super::*;
    use serde_json::json;
    #[test]
    fn saved_measurement_distinguishes_header_cells_auto_and_weighted_columns(){
        let columns=vec![(0,"标题".into(),Width::Header),(1,"B".into(),Width::Cells),
            (2,"C".into(),Width::Auto),(3,"D".into(),Width::Star(1.)),
            (4,"E".into(),Width::Pixel(70.)),(5,"F".into(),Width::Star(3.))];
        let rows=vec![("item".into(),false,vec!["ignored".into(),"abc".into(),"文档".into()])];
        let (width,measured)=measure(columns,&rows,|text,header|{
            text.chars().count() as f32 * if header {16.} else {12.}
        });
        assert_eq!(measured.iter().map(|m|m.extent).collect::<Vec<_>>(),[48.,48.,36.,20.,70.,20.]);
        assert_eq!(width,242.);
        assert_eq!(measured[3].share,0.25);
        assert_eq!(measured[4].prior,0.25);
        assert_eq!(measured[5].offset,222.);
        assert_eq!(measured[5].share,0.75);
    }
    #[test]
    fn restored_columns_preserve_order_hidden_fields_and_version(){
        let mut v=json!({"kind":"filesearch.saved-view","version":2,"jobId":"job","boundary":7,
            "windowWidth":980,"windowHeight":630,"horizontalOffset":123,"detailsVisible":false,"selected":[],"active":null,
            "columns":(1..=10).rev().map(|i|json!({"id":IDS[i],"width":100,"visible":i!=4,"unit":"Pixel"})).collect::<Vec<_>>()});
        let layout=Layout::parse(&v,"job",7).unwrap();
        let cols=layout.columns(true);
        assert_eq!(cols.iter().map(|c|c.0).collect::<Vec<_>>(),[0,10,9,8,7,6,5,3,2,1,12,13,11]);
        assert!(!layout.details);assert_eq!(layout.offset,123.);
        assert!(Layout::parse(&v,"job",6).is_err());
        let mut bad=v.clone();
        bad["extra"]=json!(true);
        assert!(Layout::parse(&bad,"job",7).is_err());
        let mut bad=v.clone();
        bad["columns"][0]["extra"]=json!(1);
        assert!(Layout::parse(&bad,"job",7).is_err());
        let mut bad=v.clone();
        bad["selected"]=json!([{"itemId":"same","sequence":2},{"itemId":"same","sequence":5}]);
        assert!(Layout::parse(&bad,"job",7).is_err());
        for key in ["active","pageFirst"]{
            let mut bad=v.clone();
            bad[key]=json!({"itemId":"x","sequence":8});
            assert!(Layout::parse(&bad,"job",7).is_err());
        }
        v["columns"][9]["visible"]=json!(false);
        assert!(Layout::parse(&v,"job",7).is_err());
    }
    #[test]
    fn contradictory_deferred_and_incomplete_totals_do_not_imply_zero(){
        let rules=Rules::new(&json!({"selectedRules":[{"id":"r","name":"中文规则"}]}));
        let mut item=json!({"name":"x","displayPath":"x","match":"Matched","sequence":2,"extension":"","size":4,
            "ruleResults":[{"ruleId":"r","match":"Matched","countComplete":false}],"countComplete":true,"matchCount":0});
        let cells=|i:&Value|rules.cells(i,"历史记录",None).unwrap();
        assert_eq!(cells(&item)[5],"未确定");
        assert_eq!(cells(&item)[6],"中文规则");
        item["countComplete"]=json!(false);item["deferred"]=json!(true);
        assert_eq!(cells(&item)[5],"未统计");
        item["deferred"]=json!(false);item["matchCount"]=json!(1001);
        assert_eq!(cells(&item)[5],"1,001+");
    }
}

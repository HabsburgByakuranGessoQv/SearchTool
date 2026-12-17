//! Candidate literal matching component. It does not interpret complete rules,
//! alter Unicode case semantics, or read files. Offsets are original UTF-16.
//! A cancelled scan is terminal and cannot publish an apparently complete result.
use std::collections::BTreeMap;
use std::sync::Arc;
mod index_pairs;
#[cfg(any(feature="root-prefilter-experiment",test))]
mod root_prefilter;

pub const MAX_WORDS: usize = 1024;
pub const MAX_WORD_UNITS: usize = 4096;
pub const MAX_PATTERN_UNITS: usize = 65_536;
pub const MAX_EVIDENCE: usize = 10_000;
pub const MAX_CHUNK: usize = 65_536;
const MAX_DENSE_CELLS: usize = 4_194_304;
// Large dense tables benefit from eliminating a dependent metadata
// load; compact/sparse workloads do not consistently benefit. Keep
// the measured selection conservative (a 4 MiB transition table).
const PACKED_DENSE_MIN_CELLS:usize=1_048_576;
// A trie can have 65,537 states (root included) and at most 1,024
// different terminal spans at one position. Both fit one u32 cell.
const STATE_BITS:u32=17;
const STATE_MASK:u32=(1<<STATE_BITS)-1;
#[inline]
fn transition(state:u32,hits:u16)->u32{
    debug_assert!(state as usize<=MAX_PATTERN_UNITS&&hits as usize<=MAX_WORDS);
    state|((hits as u32)<<STATE_BITS)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Error { Invalid, Limit, Cancelled, Overflow }
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Default)]
pub struct Hit { pub offset: u64, pub length: u64 }

struct Dense {
    alphabet: Box<[u16]>,
    width: usize,
    transitions: Box<[u32]>,
    packed:bool,
}
// The compiler and matcher share the same contiguous state layout.
#[derive(Default)]
struct State {
    failure:u32,suffix:u32,edge_start:u32,edge_len:u32,
    depth:u16,head:u16,hits:u16,word_start:u16,word_len:u16,
}
struct Edge{unit:u16,next:u32}
#[inline]
fn direct(states:&[State],edges:&[Edge],root:Option<&[u32]>,state:usize,unit:u16)->Option<u32>{
    if state==0{
        if let Some(row)=root{
            let next=row[unit as usize];return (next!=0).then_some(next);
        }
    }
    let n=&states[state];
    let row=&edges[n.edge_start as usize..(n.edge_start+n.edge_len) as usize];
    match row{
        []=>None,
        [one]=>if one.unit==unit{Some(one.next)}else{None},
        _=>row.binary_search_by_key(&unit,|e|e.unit).ok().map(|i|row[i].next)
    }
}
pub struct Program {
    states: Box<[State]>,
    edges: Box<[Edge]>,
    word_ids: Box<[u16]>,
    root_dispatch: Option<Box<[u32]>>,
    words: usize,
    dense: Option<Dense>,
    terminals: Box<[u32]>,
    #[cfg(feature="root-prefilter-experiment")]
    root_filter:Option<root_prefilter::RootFilter>,
}
impl Program {
    pub fn compile(words: &[&[u16]]) -> Result<Arc<Self>, Error> {
        Self::compile_with_budget(words, MAX_DENSE_CELLS)
    }
    fn compile_with_budget(words: &[&[u16]], budget: usize) -> Result<Arc<Self>, Error> {
        if words.is_empty() || words.len() > MAX_WORDS { return Err(Error::Invalid); }
        let mut units=0usize;
        let mut alphabet_bits=[0u64;1024];
        for word in words {
            if word.is_empty() || word.len()>MAX_WORD_UNITS { return Err(Error::Invalid); }
            units=units.checked_add(word.len()).ok_or(Error::Overflow)?;
            if units>MAX_PATTERN_UNITS {return Err(Error::Limit);}
            for &unit in *word {alphabet_bits[unit as usize>>6]|=1u64<<(unit&63);}
        }
        // Each common prefix is a contiguous range of lexicographically
        // sorted input IDs. Expand ranges breadth-first, directly emitting
        // final ordered edge rows. No recursion, per-node maps or temporary
        // child vectors; total range traversal is bounded by input units.
        // Original IDs are the tie-breaker, retaining the first word ID.
        let mut ids:Vec<usize>=(0..words.len()).collect();
        ids.sort_unstable_by(|&a,&b|words[a].cmp(words[b]).then(a.cmp(&b)));
        // In sorted order, only the suffix after the LCP with the previous
        // word creates new states. Reserve exactly that many, not the
        // pessimistic total input length or a doubled Vec capacity.
        let mut state_count=1usize;
        let mut previous:&[u16]=&[];
        for &id in &ids{
            let word=words[id];
            let common=previous.iter().zip(word).take_while(|(a,b)|a==b).count();
            state_count+=word.len()-common;previous=word;
        }
        let mut states=Vec::with_capacity(state_count);states.push(State::default());
        let mut ranges=Vec::with_capacity(state_count);ranges.push((0u16,words.len() as u16));
        let mut edges=Vec::with_capacity(state_count-1);
        let mut word_ids=Vec::with_capacity(words.len());
        let mut state=0;
        while state<states.len(){
            let (lo,hi)=ranges[state];let mut i=lo as usize;let hi=hi as usize;
            let depth=states[state].depth as usize;
            let word_start=word_ids.len();
            while i<hi&&words[ids[i]].len()==depth{
                word_ids.push(ids[i] as u16);i+=1;
            }
            states[state].word_start=word_start as u16;
            states[state].word_len=(word_ids.len()-word_start) as u16;
            let edge_start=edges.len();
            while i<hi{
                let from=i;let unit=words[ids[i]][depth];i+=1;
                while i<hi&&words[ids[i]][depth]==unit{i+=1;}
                let next=states.len();
                states.push(State{depth:(depth+1) as u16,..State::default()});
                ranges.push((from as u16,i as u16));
                edges.push(Edge{unit,next:next as u32});
            }
            states[state].edge_start=edge_start as u32;
            states[state].edge_len=(edges.len()-edge_start) as u32;
            state+=1;
        }
        debug_assert_eq!(states.len(),state_count);
        debug_assert_eq!(edges.len(),state_count-1);
        drop(ranges);drop(ids);
        #[cfg(feature="root-prefilter-experiment")]
        let root_filter=if states[0].edge_len<=3{
            let first:Vec<_>=edges[..states[0].edge_len as usize].iter().map(|e|e.unit).collect();
            root_prefilter::RootFilter::new(&first)
        }else{None};
        let root_dispatch=if states[0].edge_len>32{
            let mut row=vec![0u32;65536].into_boxed_slice();
            for e in &edges[..states[0].edge_len as usize]{row[e.unit as usize]=e.next;}
            Some(row)
        }else{None};
        // BFS state order is fixed by construction. All child rows already
        // exist; failure and suffix links strictly decrease depth.
        let mut terminals=vec![0u32];
        for state in 0..states.len(){
            if state!=0{
                let suffix=states[state].suffix as usize;
                let tail=states[suffix].hits;
                if states[state].word_len==0{
                    states[state].head=states[suffix].head;states[state].hits=tail;
                }else{
                    states[state].head=terminals.len() as u16;states[state].hits=tail+1;
                    terminals.push(state as u32);
                }
            }
            let start=states[state].edge_start as usize;
            let end=start+states[state].edge_len as usize;
            if state==0{continue;} // root children have failure/suffix zero
            for e in &edges[start..end]{
                let mut f=states[state].failure as usize;
                let target=loop{
                    if let Some(next)=direct(&states,&edges,root_dispatch.as_deref(),f,e.unit){break next;}
                    if f==0{break 0;} f=states[f].failure as usize;
                };
                let child=e.next as usize;
                states[child].failure=target;
                states[child].suffix=if states[target as usize].word_len==0{states[target as usize].suffix}else{target};
            }
        }
        let width=alphabet_bits.iter().map(|n|n.count_ones() as usize).sum::<usize>();
        let dense=if width<usize::from(u16::MAX)&&states.len().checked_mul(width).is_some_and(|n|n<=budget){
            let mut alphabet=vec![u16::MAX;65536].into_boxed_slice();
            let mut next=0u16;
            for (word,&bits) in alphabet_bits.iter().enumerate(){
                let mut bits=bits;
                while bits!=0{
                    let unit=word*64+bits.trailing_zeros() as usize;
                    alphabet[unit]=next;next+=1;bits&=bits-1;
                }
            }
            let mut table=vec![0u32;states.len()*width].into_boxed_slice();
            let packed=cfg!(feature="packed-dense-experiment")&&table.len()>=PACKED_DENSE_MIN_CELLS;
            // One contiguous copy of the failure row, followed by direct
            // edge overrides, replaces a hash lookup for every cell.
            for (state,n) in states.iter().enumerate(){
                let base=state*width;
                if state!=0{
                    let from=n.failure as usize*width;
                    table.copy_within(from..from+width,base);
                }
                for e in &edges[n.edge_start as usize..(n.edge_start+n.edge_len) as usize]{
                    table[base+alphabet[e.unit as usize] as usize]=if packed{
                        transition(e.next,states[e.next as usize].hits)
                    }else{e.next};
                }
            }
            Some(Dense{alphabet,width,transitions:table,packed})
        }else{None};
        let root_dispatch=if dense.is_none(){root_dispatch}else{None};
        let edges=if dense.is_some(){Box::default()}else{edges.into_boxed_slice()};
        Ok(Arc::new(Self{states:states.into_boxed_slice(),edges,
            word_ids:word_ids.into_boxed_slice(),root_dispatch,words:words.len(),dense,
            terminals:terminals.into_boxed_slice(),
            #[cfg(feature="root-prefilter-experiment")]
            root_filter}))
    }
    #[inline]
    fn next(&self,mut state:usize,unit:u16)->usize {
        if let Some(d)=&self.dense {
            debug_assert!(!d.packed);
            let id=d.alphabet[unit as usize];
            if id==u16::MAX{0}else{d.transitions[state*d.width+id as usize] as usize}
        }else{
            loop{
                if let Some(next)=direct(&self.states,&self.edges,self.root_dispatch.as_deref(),state,unit){return next as usize;}
                if state==0{return 0;}
                state=self.states[state].failure as usize;
            }
        }
    }
    #[inline]
    fn packed_next(&self,state:usize,unit:u16)->u32{
        let d=self.dense.as_ref().expect("packed dense program");
        debug_assert!(d.packed);
        let id=d.alphabet[unit as usize];
        if id==u16::MAX{0}else{d.transitions[state*d.width+id as usize]}
    }
    pub fn word_count(&self)->usize {self.words}
    pub fn scan(self:&Arc<Self>,cap:usize)->Result<Scan,Error>{
        if cap>MAX_EVIDENCE{return Err(Error::Limit);}
        Ok(Scan{program:self.clone(),state:0,units:0,count:0,flags:vec![false;self.words],
            evidence:BTreeMap::new(),last:Hit::default(),cap,failed:None,
            unseen:(0..self.terminals.len() as u16).collect()})
    }
}
pub struct Scan {
    program:Arc<Program>,state:usize,units:u64,count:u64,flags:Vec<bool>,
    evidence:BTreeMap<Hit,u32>,last:Hit,cap:usize,failed:Option<Error>,
    // Only terminal slots, at most MAX_WORDS+1, not one entry per trie node.
    unseen:Vec<u16>,
}
#[derive(Debug,PartialEq,Eq)]
pub struct Summary {
    pub units:u64,pub count:u64,pub found:Vec<bool>,pub evidence:Vec<Hit>,
    // A partial source is never certified complete by this component.
    pub source_complete:bool,
}
impl Scan {
    // Successor with path compression: a seen terminal points only to an
    // unseen (or zero) shorter terminal on its suffix chain.
    #[inline]
    fn unseen_slot(&mut self,slot:usize)->usize{
        let mut r=slot;
        while self.unseen[r] as usize!=r{r=self.unseen[r] as usize;}
        let mut i=slot;
        while i!=r{let next=self.unseen[i] as usize;self.unseen[i]=r as u16;i=next;}
        r
    }
    pub fn cancel(&mut self){self.failed=Some(Error::Cancelled);}
    pub fn push(&mut self,chunk:&[u16],mut cancelled:impl FnMut()->bool)->Result<(),Error>{
        if let Some(e)=self.failed{return Err(e);}
        if chunk.len()>MAX_CHUNK{return Err(Error::Limit);}
        if cancelled(){self.cancel();return Err(Error::Cancelled);}
        let end=self.units.checked_add(chunk.len() as u64).ok_or(Error::Overflow)?;
        #[cfg(feature="root-prefilter-experiment")]
        let chunk={
            let skipped=if self.state==0&&chunk.len()>=64{
                if let Some(filter)=self.program.root_filter{
                    match filter.skip_prefix(chunk,&mut cancelled){
                        Ok(n)=>n,
                        Err(e)=>{self.cancel();return Err(e);}
                    }
                }else{0}
            }else{0};
            self.units+=skipped as u64;
            &chunk[skipped..]
        };
        // Select once per bounded feed, not once per input character.
        if cfg!(feature="packed-dense-experiment")&&self.program.dense.as_ref().is_some_and(|d|d.packed){
            self.push_chunk::<true>(chunk,&mut cancelled)?;
        }else{
            self.push_chunk::<false>(chunk,&mut cancelled)?;
        }
        self.units=end;
        Ok(())
    }
    fn push_chunk<const PACKED:bool>(&mut self,chunk:&[u16],cancelled:&mut impl FnMut()->bool)->Result<(),Error>{
        for (i,&unit) in chunk.iter().enumerate(){
            if i%1024==0&&cancelled(){self.cancel();return Err(Error::Cancelled);}
            // Dense transitions include the exact output cardinality,
            // avoiding a second dependent metadata load on nonmatches.
            // The terminal chain is visited only when it has an output.
            let (head,hits)=if PACKED{
                let cell=self.program.packed_next(self.state,unit);
                self.state=(cell&STATE_MASK) as usize;
                let hits=cell>>STATE_BITS;
                if hits==0{continue;}
                (self.program.states[self.state].head as usize,hits)
            }else{
                self.state=self.program.next(self.state,unit);
                let n=&self.program.states[self.state];
                if n.hits==0{continue;}
                (n.head as usize,n.hits as u32)
            };
            let Some(count)=self.count.checked_add(hits as u64) else {
                self.failed=Some(Error::Overflow);return Err(Error::Overflow);
            };
            self.count=count;
            let mut slot=self.unseen_slot(head);
            while slot!=0{
                let terminal=&self.program.states[self.program.terminals[slot] as usize];
                for &id in &self.program.word_ids[terminal.word_start as usize..(terminal.word_start+terminal.word_len) as usize]{self.flags[id as usize]=true;}
                let next=self.program.states[terminal.suffix as usize].head as usize;
                let next=self.unseen_slot(next);
                self.unseen[slot]=next as u16;
                slot=next;
            }
            if self.cap==0{continue;}
            let mut node=self.program.terminals[head];
            while node!=0 {
                let n=&self.program.states[node as usize];
                let hit=Hit{offset:self.units+i as u64+1-n.depth as u64,length:n.depth as u64};
                // At a fixed end position, suffix lengths strictly decrease,
                // so starts strictly increase. No later suffix can improve
                // the bounded, globally sorted evidence after this cutoff.
                if self.evidence.len()==self.cap&&hit>=self.last{break;}
                self.evidence.insert(hit,self.program.word_ids[n.word_start as usize] as u32);
                if self.evidence.len()>self.cap{self.evidence.pop_last();}
                self.last=*self.evidence.last_key_value().expect("inserted hit").0;
                node=n.suffix;
            }
        }
        Ok(())
    }
    pub fn finish(self,source_complete:bool)->Result<Summary,Error>{
        if let Some(e)=self.failed{return Err(e);}
        Ok(Summary{units:self.units,count:self.count,found:self.flags,
            evidence:self.evidence.into_keys().collect(),source_complete})
    }
}

// Versioned, bounded same-process ABI. The caller owns valid pointer regions,
// each scan has one exclusive caller, and free must not race with a call.
// The Rust scan holds an Arc so freeing its immutable program is independent.
// No panic crosses FFI. Caller checks cancellation between bounded feeds.
pub mod abi {
    use super::*;
    use std::{panic::{catch_unwind,AssertUnwindSafe},slice};
    const BAD:i32=-1;const PANIC:i32=-2;const LIMIT:i32=-3;const CANCEL:i32=-4;const OVERFLOW:i32=-5;
    fn code(e:Error)->i32{match e{Error::Invalid=>BAD,Error::Limit=>LIMIT,Error::Cancelled=>CANCEL,Error::Overflow=>OVERFLOW}}
    fn guard(f:impl FnOnce()->Result<(),Error>)->i32{
        match catch_unwind(AssertUnwindSafe(f)){Ok(Ok(()))=>0,Ok(Err(e))=>code(e),Err(_)=>PANIC}
    }
    #[no_mangle] pub extern "C" fn fs_literal_abi_v1()->u32{1}
    #[no_mangle] pub unsafe extern "C" fn fs_literal_compile_v1(
        flat:*const u16,n:usize,ends:*const usize,m:usize,out:*mut *mut Arc<Program>)->i32 {
        if out.is_null(){return BAD;}*out=std::ptr::null_mut();
        if flat.is_null()||ends.is_null()||n==0||n>MAX_PATTERN_UNITS||m==0||m>MAX_WORDS{return BAD;}
        guard(||{
            let flat=slice::from_raw_parts(flat,n);let ends=slice::from_raw_parts(ends,m);
            let mut from=0;let mut words=Vec::with_capacity(m);
            for &end in ends{if end<=from||end>n{return Err(Error::Invalid);}words.push(&flat[from..end]);from=end;}
            if from!=n{return Err(Error::Invalid);}
            *out=Box::into_raw(Box::new(Program::compile(&words)?));Ok(())
        })
    }
    #[no_mangle] pub unsafe extern "C" fn fs_literal_program_free_v1(p:*mut Arc<Program>){
        if !p.is_null(){drop(Box::from_raw(p));}
    }
    #[no_mangle] pub unsafe extern "C" fn fs_literal_scan_new_v1(p:*const Arc<Program>,cap:usize,out:*mut *mut Scan)->i32{
        if out.is_null(){return BAD;}*out=std::ptr::null_mut();if p.is_null(){return BAD;}
        guard(||{*out=Box::into_raw(Box::new((*p).scan(cap)?));Ok(())})
    }
    #[no_mangle] pub unsafe extern "C" fn fs_literal_feed_v1(s:*mut Scan,text:*const u16,n:usize)->i32{
        if s.is_null()||(text.is_null()&&n!=0)||n>MAX_CHUNK{return BAD;}
        let result=guard(||{let text=if n==0{&[]}else{slice::from_raw_parts(text,n)};(*s).push(text,||false)});
        if result==PANIC{(*s).cancel();}
        result
    }
    #[no_mangle] pub unsafe extern "C" fn fs_literal_cancel_v1(s:*mut Scan)->i32{
        if s.is_null(){return BAD;}(*s).cancel();0
    }
    #[repr(C)] pub struct ResultInfo{pub units:u64,pub count:u64,pub written:u64,pub source_complete:u32,pub reserved:u32}
    // Finish consumes the scan only on success. On invalid output/cancel the
    // caller still owns it and must free. No partial output on failure.
    #[no_mangle] pub unsafe extern "C" fn fs_literal_finish_v1(
        s:*mut Scan,complete:u32,hits:*mut Hit,cap:usize,flags:*mut u8,m:usize,info:*mut ResultInfo)->i32{
        if s.is_null()||flags.is_null()||info.is_null()||complete>1||(cap!=0&&hits.is_null()){return BAD;}
        let scan=&mut *s;
        if let Some(e)=scan.failed{return code(e);}
        if m!=scan.flags.len()||cap<scan.evidence.len()||cap>MAX_EVIDENCE{return BAD;}
        let result=guard(||{
            for (i,hit) in scan.evidence.keys().enumerate(){hits.add(i).write(*hit);}
            for (i,&flag) in scan.flags.iter().enumerate(){flags.add(i).write(u8::from(flag));}
            info.write(ResultInfo{units:scan.units,count:scan.count,written:scan.evidence.len() as u64,source_complete:complete,reserved:0});
            Ok(())
        });
        if result==0{drop(Box::from_raw(s));}
        result
    }
    #[no_mangle] pub unsafe extern "C" fn fs_literal_scan_free_v1(s:*mut Scan){if !s.is_null(){drop(Box::from_raw(s));}}

    // Extension to v1: report the original literal ID with each retained span.
    // An exact case match has identical UTF-16 units to that literal, allowing
    // the caller to reconstruct evidence without retaining the entire source.
    #[repr(C)] pub struct HitV2{pub offset:u64,pub length:u64,pub word_id:u32,pub reserved:u32}
    #[no_mangle] pub unsafe extern "C" fn fs_literal_finish_with_words_v1(
        s:*mut Scan,complete:u32,hits:*mut HitV2,cap:usize,flags:*mut u8,m:usize,info:*mut ResultInfo)->i32{
        if s.is_null()||flags.is_null()||info.is_null()||complete>1||(cap!=0&&hits.is_null()){return BAD;}
        let scan=&mut *s;
        if let Some(e)=scan.failed{return code(e);}
        if m!=scan.flags.len()||cap<scan.evidence.len()||cap>MAX_EVIDENCE{return BAD;}
        let result=guard(||{
            for (i,(hit,id)) in scan.evidence.iter().enumerate(){hits.add(i).write(HitV2{offset:hit.offset,length:hit.length,word_id:*id,reserved:0});}
            for (i,&flag) in scan.flags.iter().enumerate(){flags.add(i).write(u8::from(flag));}
            info.write(ResultInfo{units:scan.units,count:scan.count,written:scan.evidence.len() as u64,source_complete:complete,reserved:0});
            Ok(())
        });
        if result==0{drop(Box::from_raw(s));}
        result
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::BTreeSet;
    #[test]fn root_filter_preserves_cross_block_and_feed_matches(){
        // A high surrogate can be a first code unit; an unpaired low
        // surrogate is also a legal exact unit in this ABI.
        let words=vec![vec![0xd800,0xdc00,97],vec![0xdc00],vec![97,98,99],
            vec![97,98,99],vec![97]];
        let refs:Vec<_>=words.iter().map(Vec::as_slice).collect();
        let p=Program::compile(&refs).unwrap();
        #[cfg(feature="root-prefilter-experiment")]
        assert!(p.root_filter.is_some());
        let mut text=vec![0x4e00;4160];
        text[1023..1026].copy_from_slice(&[0xd800,0xdc00,97]);
        text[2047..2050].copy_from_slice(&[97,98,99]);
        text[4093..4096].copy_from_slice(&[97,98,99]);
        text[4159]=97;
        for cap in [0,1,1000]{
            for split in [63,64,1023,1024,1025,2048,4096]{
                let mut scan=p.scan(cap).unwrap();
                for chunk in text.chunks(split){scan.push(chunk,||false).unwrap();}
                assert_eq!(scan.finish(true).unwrap(),brute(&words,&text,cap,true));
            }
        }
        let mut scan=p.scan(1).unwrap();
        let mut calls=0;
        let result=scan.push(&vec![0x4e00;4096],||{calls+=1;calls==3});
        assert_eq!(result,Err(Error::Cancelled));
        assert_eq!(scan.finish(true),Err(Error::Cancelled));
        let mut scan=p.scan(1).unwrap();
        scan.push(&vec![0x4e00;2048],||false).unwrap();
        let partial=scan.finish(false).unwrap();
        assert_eq!(partial.units,2048);assert_eq!(partial.count,0);
        assert!(!partial.source_complete);
    }
    #[test]fn packed_transition_retains_maximum_state_and_output_count(){
        for state in [0,1,65535,65536]{
            for hits in [0,1,1023,1024]{
                let cell=transition(state,hits);
                assert_eq!(cell&STATE_MASK,state);
                assert_eq!(cell>>STATE_BITS,hits as u32);
            }
        }
    }
    #[test]fn large_dense_selection_matches_sparse_and_small_stays_plain(){
        let words:Vec<Vec<u16>>=(0..512).map(|i|{
            let mut word=vec![0x4e00+(i/64) as u16,0x4e00+(i%64) as u16];
            word.extend((2..64).map(|j|0x4e00+((j+i)%64) as u16));word
        }).collect();
        let refs:Vec<_>=words.iter().map(Vec::as_slice).collect();
        let dense=Program::compile(&refs).unwrap();
        assert_eq!(dense.dense.as_ref().map(|d|d.packed),Some(cfg!(feature="packed-dense-experiment")));
        let sparse=Program::compile_with_budget(&refs,0).unwrap();
        let small=Program::compile(&[&[97u16,98],&[98]]).unwrap();
        assert!(small.dense.as_ref().is_some_and(|d|!d.packed));
        let mut text:Vec<u16>=(0..32768).map(|i|0x4e00+((i*17+7)%64) as u16).collect();
        for word in words.iter().step_by(8){text.extend(word);}
        for cap in [0,1,1000]{
            let mut a=dense.scan(cap).unwrap();let mut b=sparse.scan(cap).unwrap();
            for chunk in text.chunks(137){a.push(chunk,||false).unwrap();b.push(chunk,||false).unwrap();}
            let a=a.finish(true).unwrap();let b=b.finish(true).unwrap();
            assert_eq!(a,b);assert_eq!(a.count,64);
        }
    }
    fn brute(words:&[Vec<u16>],text:&[u16],cap:usize,complete:bool)->Summary{
        let mut found=vec![false;words.len()];let mut hits=BTreeSet::new();
        for (id,word) in words.iter().enumerate(){
            for (i,window) in text.windows(word.len()).enumerate(){
                if window==word{found[id]=true;hits.insert(Hit{offset:i as u64,length:word.len() as u64});}
            }
        }
        Summary{units:text.len() as u64,count:hits.len() as u64,found,evidence:hits.into_iter().take(cap).collect(),source_complete:complete}
    }
    #[test] fn every_split_unicode_overlap_duplicate_and_caps(){
        let words:Vec<Vec<u16>>=["a","aa","aaa","aa","😀","中文","文"].iter().map(|x|x.encode_utf16().collect()).collect();
        let text:Vec<u16>="aaa😀中文aaaa中文😀".encode_utf16().chain([0xd800,0xdc00]).collect();
        let refs:Vec<_>=words.iter().map(Vec::as_slice).collect();
        for budget in [0,MAX_DENSE_CELLS]{
            let p=Program::compile_with_budget(&refs,budget).unwrap();
            for cap in [0,1,3,100]{
                for split in 0..=text.len(){
                    for complete in [false,true]{
                        let mut s=p.scan(cap).unwrap();s.push(&text[..split],||false).unwrap();
                        s.push(&text[split..],||false).unwrap();
                        assert_eq!(s.finish(complete).unwrap(),brute(&words,&text,cap,complete));
                    }
                }
            }
        }
    }
    #[test] fn suffix_aggregation_randomized_and_saturated(){
        let mut seed=731u32;
        let mut next=||{seed=seed.wrapping_mul(1664525).wrapping_add(1013904223);seed};
        for case in 0..160{
            let mut words:Vec<Vec<u16>>=(1..=16).map(|n|vec![97;n]).collect();
            words.push(vec![97;8]);words.push(vec![0xd800,0xdc00]);
            for _ in 0..20{
                let length=(next()%12+1) as usize;
                words.push((0..length).map(|_|[97,98,99,0xd800,0xdc00][(next()%5) as usize]).collect());
            }
            let mut text=vec![97;64];
            text.extend((0..220).map(|_|[97,98,99,0xd800,0xdc00][(next()%5) as usize]));
            let refs:Vec<_>=words.iter().map(Vec::as_slice).collect();
            for budget in [0,MAX_DENSE_CELLS]{
                let p=Program::compile_with_budget(&refs,budget).unwrap();
                for cap in [0,1,5,31,1000]{
                    let mut scan=p.scan(cap).unwrap();
                    for chunk in text.chunks(case%43+1){scan.push(chunk,||false).unwrap();}
                    // Check IDs as well as counts and spans; duplicate input
                    // words must still use their first ID for each span.
                    for (hit,&id) in &scan.evidence{
                        let slice=&text[hit.offset as usize..(hit.offset+hit.length) as usize];
                        assert_eq!(words.iter().position(|w|w==slice),Some(id as usize));
                    }
                    assert_eq!(scan.finish(true).unwrap(),brute(&words,&text,cap,true));
                }
            }
        }
    }
    #[test] fn compact_sparse_program_preserves_maximum_bounds(){
        let words:Vec<Vec<u16>>=(0..MAX_WORDS).map(|i|vec![0x4e00+i as u16;64]).collect();
        let refs:Vec<_>=words.iter().map(Vec::as_slice).collect();
        let p=Program::compile(&refs).unwrap();
        assert!(p.dense.is_none());
        assert_eq!(p.states.len(),MAX_PATTERN_UNITS+1);
        assert_eq!(p.edges.len(),MAX_PATTERN_UNITS);
        assert_eq!(p.word_ids.len(),MAX_WORDS);
        assert_eq!(p.terminals.len(),MAX_WORDS+1);
        assert_eq!(p.root_dispatch.as_ref().unwrap().len(),65536);
        assert!(std::mem::size_of::<State>()<=32);
        let retained=p.states.len()*std::mem::size_of::<State>()+p.edges.len()*std::mem::size_of::<Edge>()+
            p.word_ids.len()*2+p.terminals.len()*4+p.root_dispatch.as_ref().unwrap().len()*4;
        assert!(retained<3*1024*1024);
        let mut scan=p.scan(1).unwrap();
        scan.push(&words[MAX_WORDS-1],||false).unwrap();
        let result=scan.finish(true).unwrap();
        assert_eq!(result.count,1);assert_eq!(result.found.iter().filter(|&&x|x).count(),1);
        assert!(result.found[MAX_WORDS-1]);assert_eq!(result.evidence,[Hit{offset:0,length:64}]);
    }
    #[test] fn sorted_prefix_compiler_keeps_original_ids_and_full_alphabet(){
        let words:Vec<Vec<u16>>=(0..MAX_WORDS).rev().map(|i|(0..64).map(|j|(i*64+j) as u16).collect()).collect();
        let refs:Vec<_>=words.iter().map(Vec::as_slice).collect();
        let p=Program::compile(&refs).unwrap();
        assert!(p.dense.is_none());
        assert_eq!(p.states.len(),MAX_PATTERN_UNITS+1);
        let mut scan=p.scan(2).unwrap();
        scan.push(&words[0][..63],||false).unwrap();
        scan.push(&words[0][63..],||false).unwrap();
        scan.push(&words[MAX_WORDS-1],||false).unwrap();
        assert_eq!(scan.count,2);assert!(scan.flags[0]&&scan.flags[MAX_WORDS-1]);
        assert_eq!(scan.evidence.values().copied().collect::<Vec<_>>(),vec![0,MAX_WORDS as u32-1]);
        let prefix=vec![97u16;64];
        let duplicates=vec![prefix.as_slice();MAX_WORDS];
        let p=Program::compile(&duplicates).unwrap();
        assert_eq!(p.states.len(),65);
        let mut scan=p.scan(1).unwrap();scan.push(&prefix,||false).unwrap();
        assert_eq!(scan.count,1);assert!(scan.flags.iter().all(|&v|v));
        assert_eq!(scan.evidence.values().copied().collect::<Vec<_>>(),vec![0]);
    }
    #[test] fn cancellation_is_terminal(){
        let p=Program::compile(&[&[97]]).unwrap();let mut s=p.scan(2).unwrap();
        let mut checks=0;s.push(&[97;100],||false).unwrap();
        assert_eq!(s.push(&[97;4096],||{checks+=1;checks>=4}),Err(Error::Cancelled));
        assert_eq!(s.push(&[97],||false),Err(Error::Cancelled));assert_eq!(s.finish(true),Err(Error::Cancelled));
    }
    #[test] fn shared_program_independent_scans(){
        let p=Program::compile(&[&[97,98]]).unwrap();let mut a=p.scan(1).unwrap();let mut b=p.scan(1).unwrap();drop(p);
        a.push(&[97],||false).unwrap();b.push(&[98],||false).unwrap();a.push(&[98],||false).unwrap();
        assert_eq!(a.finish(true).unwrap().count,1);assert_eq!(b.finish(true).unwrap().count,0);
    }
    #[test] fn source_units_and_limits(){
        assert!(Program::compile(&[&[]]).is_err());let p=Program::compile(&[&[97]]).unwrap();
        assert!(p.scan(MAX_EVIDENCE+1).is_err());let mut s=p.scan(0).unwrap();
        assert_eq!(s.push(&vec![97;MAX_CHUNK+1],||false),Err(Error::Limit));
        s.push(&[97,97],||false).unwrap();let r=s.finish(false).unwrap();
        assert_eq!(r.count,2);assert_eq!(r.units,2);assert!(!r.source_complete);assert!(r.evidence.is_empty());
    }
    #[test] fn abi_lifetime_and_rejected_output(){
        unsafe{
            use abi::*;
            let mut p=std::ptr::null_mut();assert_eq!(fs_literal_compile_v1([97u16,98].as_ptr(),2,[2usize].as_ptr(),1,&mut p),0);
            let mut s=std::ptr::null_mut();assert_eq!(fs_literal_scan_new_v1(p,1,&mut s),0);fs_literal_program_free_v1(p);
            assert_eq!(fs_literal_feed_v1(s,[97u16].as_ptr(),1),0);assert_eq!(fs_literal_feed_v1(s,[98u16].as_ptr(),1),0);
            let mut hit=Hit::default();let mut flag=0;let mut info=ResultInfo{units:0,count:0,written:0,source_complete:0,reserved:0};
            assert_ne!(fs_literal_finish_v1(s,1,&mut hit,0,&mut flag,1,&mut info),0);assert_eq!(info.count,0);
            assert_eq!(fs_literal_finish_v1(s,0,&mut hit,1,&mut flag,1,&mut info),0);
            assert_eq!((info.units,info.count,info.written,info.source_complete,flag),(2,1,1,0,1));
            assert_eq!(hit,Hit{offset:0,length:2});
        }
    }
}

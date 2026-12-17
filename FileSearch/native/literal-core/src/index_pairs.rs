//! Experimental index projection: exact Unicode scalar pairs, in first
//! encounter order. Case folding, document ranges, budgets and publication
//! remain in the existing managed analyzer. No source I/O or plaintext
//! snapshots; v2 holds only a bounded per-source set of exact pair keys.
use std::collections::HashSet;
const MAX_BLOCK:usize=8192;
const NONE:u32=u32::MAX;
const MAX_MEMO:usize=65_536;
#[repr(C)]
#[derive(Debug,Clone,Copy,Default,PartialEq,Eq)]
struct Pair{first:u32,second:u32,end:u32}
#[repr(C)]
#[derive(Debug,Clone,Copy,Default,PartialEq,Eq)]
struct Info{written:u32,last:u32}
#[derive(Debug,PartialEq,Eq)]
enum Failure{Invalid,SplitOrMalformed}

struct Memo{ascii:[u64;256],other:HashSet<u64>,limit:usize}
impl Memo{
    fn new(limit:usize)->Self{Self{ascii:[0;256],other:HashSet::new(),limit}}
    fn clear(&mut self){self.ascii.fill(0);self.other.clear();}
    fn record(&mut self,first:u32,second:u32)->bool{
        if first<128&&second<128{
            let key=(first*128+second) as usize;let mask=1u64<<(key%64);
            let slot=&mut self.ascii[key/64];let fresh=*slot&mask==0;*slot|=mask;fresh
        }else{
            let key=((first as u64)<<21)|second as u64;
            // Saturation only reduces the optimization: uncached pairs
            // must still be emitted, never treated as known absent.
            if self.other.len()<self.limit{self.other.insert(key)}else{!self.other.contains(&key)}
        }
    }
}
fn collect(input:&[u16],prior:u32,output:&mut [Pair])->Result<Info,Failure>{
    collect_memo(input,prior,output,&mut Memo::new(MAX_BLOCK))
}
fn collect_memo(input:&[u16],prior:u32,output:&mut [Pair],memo:&mut Memo)->Result<Info,Failure>{
    if input.is_empty()||input.len()>MAX_BLOCK||output.len()<input.len()||
        prior!=NONE&&char::from_u32(prior).is_none(){return Err(Failure::Invalid);}
    let mut previous=prior;let mut i=0;let mut written=0;
    while i<input.len(){
        let unit=input[i];i+=1;
        let scalar=match unit{
            0xd800..=0xdbff=>{
                let low=*input.get(i).ok_or(Failure::SplitOrMalformed)?;
                if !(0xdc00..=0xdfff).contains(&low){return Err(Failure::SplitOrMalformed);}
                i+=1;0x10000+(((unit as u32-0xd800)<<10)|(low as u32-0xdc00))
            }
            0xdc00..=0xdfff=>return Err(Failure::SplitOrMalformed),
            _=>unit as u32,
        };
        if previous!=NONE{
            if memo.record(previous,scalar){
                output[written]=Pair{first:previous,second:scalar,end:i as u32};written+=1;
            }
        }
        previous=scalar;
    }
    Ok(Info{written:written as u32,last:previous})
}

#[no_mangle]
pub extern "C" fn fs_index_pair_abi_v1()->u32{1}

/// 0: complete block, 1: use unchanged managed path for split/malformed
/// input, -1: invalid arguments, -2: native panic. On nonzero return the
/// caller must ignore all output. Buffers must be valid, aligned, non-overlapping,
/// and exclusively borrowed for the duration of the call.
#[no_mangle]
unsafe extern "C" fn fs_index_pair_collect_v1(input:*const u16,len:u32,prior:u32,output:*mut Pair,capacity:u32,info:*mut Info)->i32{
    if len==0||len as usize>MAX_BLOCK||capacity<len||capacity as usize>MAX_BLOCK||
        input.is_null()||output.is_null()||info.is_null()||!input.is_aligned()||!output.is_aligned()||!info.is_aligned(){return -1;}
    match std::panic::catch_unwind(std::panic::AssertUnwindSafe(||{
        let input=unsafe{std::slice::from_raw_parts(input,len as usize)};
        let output=unsafe{std::slice::from_raw_parts_mut(output,capacity as usize)};
        collect(input,prior,output)
    })){
        Ok(Ok(result))=>{unsafe{info.write(result)};0},
        Ok(Err(Failure::SplitOrMalformed))=>1,
        Ok(Err(Failure::Invalid))=>-1,
        Err(_)=>-2,
    }
}

// v1 stays available for previously built managed clients. A v2 context
// is exclusively owned by one source analyzer and released at its end.
#[no_mangle]
pub extern "C" fn fs_index_pair_abi_v2()->u32{2}
#[no_mangle]
unsafe extern "C" fn fs_index_pair_context_new_v2(limit:u32,output:*mut *mut Memo)->i32{
    if output.is_null()||!output.is_aligned()||limit==0||limit as usize>MAX_MEMO{return -1;}
    unsafe{output.write(std::ptr::null_mut())};
    match std::panic::catch_unwind(||Box::new(Memo::new(limit as usize))){
        Ok(memo)=>{unsafe{output.write(Box::into_raw(memo))};0},Err(_)=>-2
    }
}
/// Caller guarantees exclusive ownership of context and nonoverlapping,
/// aligned buffers. A rejected block discards its tentative memo entirely;
/// no previously unprocessed term can be suppressed on a later call.
#[no_mangle]
unsafe extern "C" fn fs_index_pair_collect_v2(context:*mut Memo,input:*const u16,len:u32,prior:u32,output:*mut Pair,capacity:u32,info:*mut Info)->i32{
    if context.is_null()||!context.is_aligned()||len==0||len as usize>MAX_BLOCK||capacity<len||capacity as usize>MAX_BLOCK||
        input.is_null()||output.is_null()||info.is_null()||!input.is_aligned()||!output.is_aligned()||!info.is_aligned(){return -1;}
    let memo=unsafe{&mut *context};
    let result=std::panic::catch_unwind(std::panic::AssertUnwindSafe(||{
        collect_memo(unsafe{std::slice::from_raw_parts(input,len as usize)},prior,
            unsafe{std::slice::from_raw_parts_mut(output,capacity as usize)},memo)
    }));
    match result{
        Ok(Ok(value))=>{unsafe{info.write(value)};0},
        failed=>{
            memo.clear();
            match failed{Ok(Err(Failure::SplitOrMalformed))=>1,Ok(Err(Failure::Invalid))=>-1,Err(_)=>-2,_=>unreachable!()}
        }
    }
}
#[no_mangle]
unsafe extern "C" fn fs_index_pair_context_free_v2(context:*mut Memo){
    if !context.is_null(){drop(unsafe{Box::from_raw(context)});}
}

#[cfg(test)]
mod tests{
    use super::*;
    fn verify(text:&str,prior:u32){
        let units:Vec<u16>=text.encode_utf16().collect();let mut got=vec![Pair::default();units.len()];
        let result=collect(&units,prior,&mut got).unwrap();got.truncate(result.written as usize);
        let mut expected=vec![];let mut seen=HashSet::new();let mut end=0;let mut previous=prior;
        for c in text.chars(){
            end+=c.len_utf16() as u32;let second=c as u32;
            if previous!=NONE&&seen.insert((previous,second)){expected.push(Pair{first:previous,second,end});}
            previous=second;
        }
        assert_eq!(got,expected);assert_eq!(result.last,previous);
    }
    #[test]
    fn exact_first_encounter_and_boundary(){
        for prior in [NONE,0,65,0x1f600,0x10ffff]{
            verify("aAaAa\0\0中文𐐀x𐐨😀😀\u{10ffff}中文",prior);
            let ascii:String=(0..128).map(|n|char::from_u32(n).unwrap()).cycle().take(MAX_BLOCK).collect();
            verify(&ascii,prior);
        }
        let text="A中😀a𐐀\u{301}中A😀";
        for (i,_) in text.char_indices().skip(1){
            verify(&text[..i],NONE);
            verify(&text[i..],text[..i].chars().last().unwrap() as u32);
        }
    }
    #[test]
    fn malformed_split_and_ffi_contract(){
        let mut out=[Pair::default();4];
        for units in [&[0xd800][..],&[65,0xdc00],&[0xd800,65],&[65,0xdbff]]{
            assert_eq!(collect(units,NONE,&mut out),Err(Failure::SplitOrMalformed));
        }
        assert_eq!(collect(&[65],0xd800,&mut out),Err(Failure::Invalid));
        assert_eq!(collect(&[65,66],NONE,&mut out[..1]),Err(Failure::Invalid));
        let mut info=Info{written:999,last:999};
        let units=[65u16,66,65,66];
        unsafe{
            assert_eq!(fs_index_pair_collect_v1(units.as_ptr(),4,NONE,out.as_mut_ptr(),3,&mut info),-1);
            assert_eq!(info.written,999);
            assert_eq!(fs_index_pair_collect_v1(units.as_ptr(),4,NONE,out.as_mut_ptr(),4,&mut info),0);
            assert_eq!(info,Info{written:2,last:66});
        }
    }
    #[test]
    fn deterministic_mixed_corpus_against_reference(){
        let alphabet=['a','A','s','ſ','ı','İ','ß','Σ','ς','σ','\0','中','文','😀','𐐀','𐐨','\u{10ffff}'];
        let mut seed=17u32;
        for size in [1,2,63,64,127,512,2048,4000]{
            let text:String=(0..size).map(|_|{seed=seed.wrapping_mul(1664525).wrapping_add(1013904223);alphabet[(seed as usize)%alphabet.len()]}).collect();
            verify(&text,NONE);verify(&text,0x1f600);
        }
    }
    #[test]
    fn source_memo_first_encounter_saturation_and_reset(){
        let mut memo=Memo::new(2);let mut out=[Pair::default();12];
        let first:Vec<_>="中文中AB".encode_utf16().collect();
        let info=collect_memo(&first,NONE,&mut out,&mut memo).unwrap();
        assert_eq!(info.written,4);assert_eq!(memo.other.len(),2);
        let second:Vec<_>="中文中AB".encode_utf16().collect();
        let info=collect_memo(&second,'B' as u32,&mut out,&mut memo).unwrap();
        // The two cached Unicode pairs and AB are skipped, while the
        // non-cached B中 and 中A are still emitted after saturation.
        assert_eq!(&out[..info.written as usize],&[
            Pair{first:'B' as u32,second:'中' as u32,end:1},
            Pair{first:'中' as u32,second:'A' as u32,end:4}]);
        let mut ctx=std::ptr::null_mut();let mut got=Info::default();
        unsafe{
            assert_eq!(fs_index_pair_context_new_v2(16,&mut ctx),0);
            let split=[65u16,66,0xd800];
            assert_eq!(fs_index_pair_collect_v2(ctx,split.as_ptr(),3,NONE,out.as_mut_ptr(),12,&mut got),1);
            let valid=[65u16,66];
            assert_eq!(fs_index_pair_collect_v2(ctx,valid.as_ptr(),2,NONE,out.as_mut_ptr(),12,&mut got),0);
            assert_eq!(got.written,1);
            assert_eq!(fs_index_pair_collect_v2(ctx,valid.as_ptr(),2,NONE,out.as_mut_ptr(),12,&mut got),0);
            assert_eq!(got.written,0);
            fs_index_pair_context_free_v2(ctx);
        }
    }
}

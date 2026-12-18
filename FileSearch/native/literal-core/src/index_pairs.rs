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

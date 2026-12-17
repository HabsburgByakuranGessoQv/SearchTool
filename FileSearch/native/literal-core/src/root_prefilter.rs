//! A necessary condition only: every nonempty pattern has a first u16.
//! At the automaton root an entire block lacking all such units cannot
//! leave the root or produce any output. Never use this filter off-root.
#[derive(Clone,Copy)]
pub(super) struct RootFilter{units:[u16;3]}
impl RootFilter{
    pub(super) fn new(first:&[u16])->Option<Self>{
        if first.is_empty()||first.len()>3{return None;}
        let mut units=[first[0];3];units[..first.len()].copy_from_slice(first);
        Some(Self{units})
    }
    #[inline]
    pub(super) fn has_candidate(self,block:&[u16])->bool{
        // SSE2 is baseline on the supported Windows x86_64 target.
        // Each load below reads exactly 8 valid UTF-16 code units.
        #[cfg(all(target_arch="x86_64",target_feature="sse2"))]
        {
            use core::arch::x86_64::*;
            let mut groups=block.chunks_exact(8);
            // SAFETY: x86_64 target enables SSE2. Each group contains
            // exactly 16 readable bytes; loadu requires no alignment.
            unsafe{
                let a=_mm_set1_epi16(self.units[0] as i16);
                let b=_mm_set1_epi16(self.units[1] as i16);
                let c=_mm_set1_epi16(self.units[2] as i16);
                for group in &mut groups{
                    let x=_mm_loadu_si128(group.as_ptr().cast());
                    let hit=_mm_or_si128(_mm_or_si128(_mm_cmpeq_epi16(x,a),_mm_cmpeq_epi16(x,b)),_mm_cmpeq_epi16(x,c));
                    if _mm_movemask_epi8(hit)!=0{return true;}
                }
            }
            groups.remainder().iter().any(|u|self.units.contains(u))
        }
        #[cfg(not(all(target_arch="x86_64",target_feature="sse2")))]
        {block.iter().any(|u|self.units.contains(u))}
    }
    // Keep the filter and its extra cancellation/check loop outside the
    // exact scan's instruction path. Stop before the first possible start.
    #[cfg(feature="root-prefilter-experiment")]
    #[inline(never)]
    pub(super) fn skip_prefix(self,input:&[u16],cancelled:&mut impl FnMut()->bool)->Result<usize,super::Error>{
        let mut skipped=0;
        for block in input.chunks(1024){
            if cancelled(){return Err(super::Error::Cancelled);}
            if block.len()<64||self.has_candidate(block){break;}
            skipped+=block.len();
        }
        Ok(skipped)
    }
}

#[cfg(test)]
mod tests{
    use super::*;
    #[test]
    fn every_vector_lane_tail_and_unaligned_start(){
        for first in [&[0u16][..],&[0xd800,0xdc00][..],&[0,0xffff,0x4e00][..]]{
            let f=RootFilter::new(first).unwrap();
            for len in 0..=129{
                for start in 0..8{
                    let mut input=vec![0x25aa;start+len+8];
                    assert!(!f.has_candidate(&input[start..start+len]));
                    for position in 0..len{
                        for &unit in first{
                            input[start+position]=unit;
                            assert!(f.has_candidate(&input[start..start+len]));
                            input[start+position]=0x25aa;
                        }
                    }
                    // A hit immediately outside the slice is not input.
                    input[start+len]=first[0];
                    assert!(!f.has_candidate(&input[start..start+len]));
                }
            }
        }
        assert!(RootFilter::new(&[]).is_none());
        assert!(RootFilter::new(&[1,2,3,4]).is_none());
    }
}

//! Read-only Shell virtual files. Only the descriptor and bounded streams cross COM.
use std::{ffi::c_void, fs::{File, OpenOptions}, io::{Read, Seek, SeekFrom},
    mem::ManuallyDrop, os::windows::fs::OpenOptionsExt, path::Path, sync::{Arc, Mutex}};
use windows::{core::{implement, w, BOOL, HRESULT, Ref, Result}, Win32::{
    Foundation::{GlobalFree, DATA_S_SAMEFORMATETC, DV_E_DVASPECT, DV_E_FORMATETC, DV_E_LINDEX,
        DV_E_TYMED, E_INVALIDARG, E_NOTIMPL, E_OUTOFMEMORY, OLE_E_ADVISENOTSUPPORTED, S_FALSE,
        S_OK, STG_E_ACCESSDENIED, STG_E_INVALIDFUNCTION, STG_E_READFAULT, STG_E_WRITEFAULT},
    Storage::FileSystem::{FILE_FLAG_DELETE_ON_CLOSE, FILE_FLAG_RANDOM_ACCESS},
    System::{Com::*, DataExchange::RegisterClipboardFormatW,
        Memory::{GlobalAlloc, GlobalLock, GlobalUnlock, GMEM_MOVEABLE}},
    UI::Shell::SHCreateStdEnumFmtEtc,
}};

pub(super) fn create_private(path: &Path) -> std::io::Result<File> {
    OpenOptions::new().read(true).write(true).create_new(true).share_mode(0)
        .custom_flags(FILE_FLAG_DELETE_ON_CLOSE.0 | FILE_FLAG_RANDOM_ACCESS.0).open(path)
}

#[derive(Clone, Copy)]
struct Segment { start: u64, len: u64 }

#[implement(IStream)]
struct Stream {
    file: Arc<Mutex<File>>,
    segment: Segment,
    cursor: Mutex<u64>,
}

impl ISequentialStream_Impl for Stream_Impl {
    fn Read(&self, dest: *mut c_void, count: u32, read: *mut u32) -> HRESULT {
        if !read.is_null() { unsafe { read.write(0) }; }
        if count == 0 { return S_OK; }
        if dest.is_null() { return E_INVALIDARG; }
        let Ok(mut pos) = self.cursor.lock() else { return STG_E_READFAULT };
        let requested = self.segment.len.saturating_sub(*pos).min(u64::from(count)) as usize;
        if requested == 0 { return S_FALSE; }
        let Ok(mut file) = self.file.lock() else { return STG_E_READFAULT };
        if file.seek(SeekFrom::Start(self.segment.start + *pos)).is_err() { return STG_E_READFAULT; }
        let mut done = 0;
        let mut buffer = vec![0u8; requested.min(65536)];
        while done < requested {
            let chunk = buffer.len().min(requested - done);
            let Ok(n @ 1..) = file.read(&mut buffer[..chunk]) else { return STG_E_READFAULT };
            // COM supplies a writable region of count bytes, possibly uninitialized.
            unsafe { std::ptr::copy_nonoverlapping(buffer.as_ptr(), dest.cast::<u8>().add(done), n) };
            done += n;
            *pos += n as u64;
            if !read.is_null() { unsafe { read.write(done as u32) }; }
        }
        if done == count as usize { S_OK } else { S_FALSE }
    }

    fn Write(&self, _: *const c_void, _: u32, written: *mut u32) -> HRESULT {
        if !written.is_null() { unsafe { written.write(0) }; }
        STG_E_ACCESSDENIED
    }
}

impl IStream_Impl for Stream_Impl {
    fn Seek(&self, offset: i64, origin: STREAM_SEEK, out: *mut u64) -> Result<()> {
        let mut pos = self.cursor.lock().map_err(|_| STG_E_READFAULT)?;
        let base = match origin.0 {
            0 => 0, 1 => *pos, 2 => self.segment.len, _ => return Err(E_INVALIDARG.into()),
        };
        let next = base.checked_add_signed(offset).filter(|n| *n <= i64::MAX as u64)
            .ok_or(STG_E_INVALIDFUNCTION)?;
        *pos = next;
        if !out.is_null() { unsafe { out.write(next) }; }
        Ok(())
    }

    fn CopyTo(&self, target: Ref<IStream>, count: u64, read: *mut u64, written: *mut u64) -> Result<()> {
        if !read.is_null() { unsafe { read.write(0) }; }
        if !written.is_null() { unsafe { written.write(0) }; }
        let target = target.as_ref().ok_or(E_INVALIDARG)?;
        let mut buffer = vec![0u8; 65536];
        let mut copied = 0;
        while copied < count {
            let request = (count - copied).min(buffer.len() as u64) as u32;
            let mut got = 0;
            self.Read(buffer.as_mut_ptr().cast(), request, &mut got).ok()?;
            if got > 0 {
                // Do not hold either mutex across a foreign COM callback.
                let mut sent = 0;
                let hr = unsafe { target.Write(buffer.as_ptr().cast(), got, Some(&mut sent)) };
                if sent > got { return Err(STG_E_WRITEFAULT.into()); }
                if !read.is_null() { unsafe { read.write(copied + u64::from(got)) }; }
                copied += u64::from(sent);
                if !written.is_null() { unsafe { written.write(copied) }; }
                hr.ok()?;
                if sent != got { return Err(STG_E_WRITEFAULT.into()); }
            }
            if got < request { return Err(windows::core::Error::from_hresult(S_FALSE)); }
        }
        Ok(())
    }

    fn Stat(&self, out: *mut STATSTG, flags: &STATFLAG) -> Result<()> {
        if out.is_null() || !(0..=2).contains(&flags.0) { return Err(E_INVALIDARG.into()); }
        unsafe { out.write(STATSTG { r#type: 2, cbSize: self.segment.len, ..Default::default() }) };
        Ok(())
    }
    fn Clone(&self) -> Result<IStream> {
        let pos = *self.cursor.lock().map_err(|_| STG_E_READFAULT)?;
        Ok(Stream { file: self.file.clone(), segment: self.segment, cursor: Mutex::new(pos) }.into())
    }
    fn SetSize(&self, _: u64) -> Result<()> { Err(STG_E_ACCESSDENIED.into()) }
    fn Commit(&self, _: &STGC) -> Result<()> { Ok(()) }
    fn Revert(&self) -> Result<()> { Err(STG_E_INVALIDFUNCTION.into()) }
    fn LockRegion(&self, _: u64, _: u64, _: &LOCKTYPE) -> Result<()> { Err(STG_E_INVALIDFUNCTION.into()) }
    fn UnlockRegion(&self, _: u64, _: u64, _: u32) -> Result<()> { Err(STG_E_INVALIDFUNCTION.into()) }
}

#[implement(IDataObject)]
struct Data {
    file: Option<Arc<Mutex<File>>>,
    segments: Vec<Segment>,
    globals: Vec<(u16, Vec<u8>)>,
    contents: u16,
}

use windows::{core::Interface, Win32::System::{
    Memory::GlobalSize, Ole::{OleFlushClipboard, OleGetClipboard, OleInitialize, OleSetClipboard, OleUninitialize, ReleaseStgMedium},
}};

// The generated Result<()> binding erases S_FALSE, which means another owner.
#[link(name = "ole32")]
extern "system" {
    fn OleIsCurrentClipboard(data: *mut c_void) -> HRESULT;
}

pub(super) struct Apartment;
impl Apartment {
    pub(super) fn enter() -> Result<Self> { unsafe { OleInitialize(None)? }; Ok(Self) }
}
impl Drop for Apartment {
    fn drop(&mut self) { unsafe { OleUninitialize() }; }
}

struct Expected {
    descriptors: Vec<u8>,
    receipts: Vec<(u64, String)>,
    group: u16,
    contents: u16,
}
struct Owner {
    watch: slint::Timer,
    data: windows::core::ComObject<Data>,
    expected: Arc<Expected>,
    _apartment: Apartment,
}
thread_local! {
    static OWNER: std::cell::RefCell<Option<std::rc::Rc<Owner>>> = const { std::cell::RefCell::new(None) };
}

fn current(data: &IDataObject) -> Result<bool> {
    let hr = unsafe { OleIsCurrentClipboard(data.as_raw()) };
    hr.ok()?;
    Ok(hr == S_OK)
}

fn release_if_replaced(owner: &std::rc::Rc<Owner>) {
    OWNER.with(|slot| {
        let mut slot = slot.borrow_mut();
        if slot.as_ref().is_some_and(|saved| std::rc::Rc::ptr_eq(saved, owner)) { slot.take(); }
    });
}

pub(super) fn ordinary_drag(paths: &[String]) -> super::Result<IDataObject> {
    let source = unsafe { RegisterClipboardFormatW(w!("FileSearch.ResultFiles")) };
    let preferred = unsafe { RegisterClipboardFormatW(w!("Preferred DropEffect")) };
    super::require(source != 0 && preferred != 0, "拖出格式不可用。")?;
    Ok(path_object(paths, source.try_into()?, preferred.try_into()?))
}

fn path_object(paths: &[String], source: u16, preferred: u16) -> IDataObject {
    let marker = "FileSearch".encode_utf16().chain(Some(0)).flat_map(u16::to_le_bytes).collect();
    Data { file: None, segments: Vec::new(), contents: 0, globals: vec![
        (15, super::desktop_shell::file_drop_bytes(paths)),
        (source, marker), (preferred, 1u32.to_le_bytes().to_vec()),
    ] }.into()
}

fn registered_formats() -> super::Result<(u16, u16)> {
    let group = unsafe { RegisterClipboardFormatW(w!("FileGroupDescriptorW")) };
    let contents = unsafe { RegisterClipboardFormatW(w!("FileContents")) };
    super::require(group != 0 && contents != 0, "剪贴板格式不可用。")?;
    Ok((group.try_into()?, contents.try_into()?))
}

pub(super) fn virtual_drag(prepared: super::result_copies::PreparedFiles) -> super::Result<IDataObject> {
    let (group, contents) = registered_formats()?;
    build(prepared.file, prepared.descriptors, group, contents)
}

pub(super) fn publish(prepared: super::result_copies::PreparedFiles) -> super::Result<()> {
    let apartment = Apartment::enter()?;
    let (group, contents) = registered_formats()?;
    let expected = Arc::new(Expected { descriptors: prepared.descriptors, receipts: prepared.receipts, group, contents });
    let data = build_object(prepared.file, expected.descriptors.clone(), group, contents)?;
    let owner = std::rc::Rc::new(Owner { watch: slint::Timer::default(), data, expected, _apartment: apartment });
    unsafe { OleSetClipboard(&owner.data.to_interface::<IDataObject>())?; }
    let weak = std::rc::Rc::downgrade(&owner);
    owner.watch.start(slint::TimerMode::Repeated, std::time::Duration::from_secs(5), move || {
        if let Some(owner) = weak.upgrade() {
            if matches!(current(&owner.data.to_interface::<IDataObject>()), Ok(false)) { release_if_replaced(&owner); }
        }
    });
    drop(OWNER.with(|slot| slot.replace(Some(owner))));
    Ok(())
}

struct Medium(STGMEDIUM);
impl Drop for Medium {
    fn drop(&mut self) { unsafe { ReleaseStgMedium(&mut self.0) }; }
}
impl Medium {
    fn fetch(data: &IDataObject, format: FORMATETC) -> super::Result<Self> {
        super::require(unsafe { data.QueryGetData(&format) } == S_OK, "文件交接格式不可用。")?;
        Ok(Self(unsafe { data.GetData(&format)? }))
    }
    fn global(&self, length: u64, check: impl FnOnce(&[u8]) -> super::Result<()>) -> super::Result<()> {
        super::require(self.0.tymed == TYMED_HGLOBAL.0 as u32, "文件交接介质无效。")?;
        let handle = unsafe { self.0.u.hGlobal };
        let len = usize::try_from(length)?;
        super::require(len <= isize::MAX as usize && unsafe { GlobalSize(handle) } >= len, "文件交接长度不足。")?;
        if len == 0 { return check(&[]); }
        let ptr = unsafe { GlobalLock(handle) };
        super::require(!ptr.is_null(), "文件交接内存不可用。")?;
        let result = check(unsafe { std::slice::from_raw_parts(ptr.cast::<u8>(), len) });
        unsafe { let _ = GlobalUnlock(handle); }
        result
    }
}

fn verify(data: &IDataObject, expected: &Expected) -> super::Result<()> {
    let mismatch = "剪贴板文件与复制记录不一致。";
    Medium::fetch(data, format(expected.group, -1, TYMED_HGLOBAL))?
        .global(expected.descriptors.len() as u64, |bytes| super::require(bytes == expected.descriptors, mismatch))?;
    let mut buffer = vec![0u8; 65536];
    for (index, (length, hash)) in expected.receipts.iter().enumerate() {
        let medium = Medium::fetch(data, format(expected.contents, index as i32,
            TYMED(TYMED_ISTREAM.0 | TYMED_HGLOBAL.0)))?;
        let mut digest = super::package_entry::Digest::new()?;
        if medium.0.tymed == TYMED_HGLOBAL.0 as u32 {
            medium.global(*length, |bytes| {
                for chunk in bytes.chunks(65536) { digest.update(chunk)?; }
                Ok(())
            })?;
        } else {
            super::require(medium.0.tymed == TYMED_ISTREAM.0 as u32, mismatch)?;
            let stream = unsafe { medium.0.u.pstm.as_ref() }.ok_or(mismatch)?;
            let mut stat = STATSTG::default();
            unsafe { stream.Stat(&mut stat, STATFLAG_NONAME)?; stream.Seek(0, STREAM_SEEK_SET, None)?; }
            super::require(stat.cbSize == *length, mismatch)?;
            let mut remaining = *length;
            while remaining > 0 {
                let request = remaining.min(buffer.len() as u64) as u32;
                let mut read = 0;
                unsafe { stream.Read(buffer.as_mut_ptr().cast(), request, Some(&mut read)).ok()?; }
                super::require(read > 0 && read <= request, mismatch)?;
                digest.update(&buffer[..read as usize])?;
                remaining -= u64::from(read);
            }
        }
        super::require(digest.finish()?.eq_ignore_ascii_case(hash), mismatch)?;
    }
    Ok(())
}

const UNKNOWN: &str = "无法确认复制的文件是否仍在剪贴板，请检查后复制其他内容再退出。";
const UNAVAILABLE: &str = "暂时无法确认剪贴板中的文件，请完成粘贴或稍后再退出。";
const STILL_OWNED: &str = "复制的文件暂时无法在退出后保留，请先粘贴，再复制其他内容后退出。";
type ExitResult = std::result::Result<(), &'static str>;

fn handoff(mut owns: impl FnMut() -> Result<bool>, flush: impl FnOnce() -> Result<()>,
    matches: impl FnOnce() -> bool) -> ExitResult {
    if !owns().map_err(|_| UNAVAILABLE)? { return Ok(()); }
    let flushed = flush();
    if owns().map_err(|_| UNAVAILABLE)? { return Err(STILL_OWNED); }
    // Never overwrite a replacement clipboard when the flush result is uncertain.
    if flushed.is_ok() && matches() { Ok(()) } else { Err(UNKNOWN) }
}

// Transfer only our own agile COM implementation, never a foreign interface
// pointer. The UI keeps pumping messages while this STA runs the entire handoff.
fn run_sta(data: windows::core::ComObject<Data>,
    action: impl FnOnce(&IDataObject) -> ExitResult + Send + 'static) -> ExitResult {
    std::thread::Builder::new().name("clipboard-handoff".into()).spawn(move || {
        let _apartment = Apartment::enter().map_err(|_| UNAVAILABLE)?;
        let interface = data.into_interface::<IDataObject>();
        action(&interface)
    }).map_err(|_| UNAVAILABLE)?.join().map_err(|_| UNAVAILABLE)?
}

pub(super) fn preserve(weak: &slint::Weak<super::SearchWindow>) -> super::Result<()> {
    let (send, receive) = std::sync::mpsc::sync_channel(0);
    super::post(weak, move |ui| {
        let Some(owner) = OWNER.with(|slot| slot.borrow().clone()) else {
            let _ = send.send(None);
            return;
        };
        owner.watch.stop();
        super::desktop_shell::show_session_window(&ui, None, true);
        ui.set_status("正在保留复制的文件，请稍候…".into());
        if send.send(Some((owner.data.clone(), owner.expected.clone()))).is_err() {
            owner.watch.restart();
        }
    });
    let Some((data, expected)) = receive.recv_timeout(std::time::Duration::from_secs(30))
        .map_err(|_| UNAVAILABLE)? else { return Ok(()) };
    let original = expected.clone();
    let outcome = run_sta(data, move |interface| handoff(
        || current(interface),
        || unsafe { OleFlushClipboard() },
        || unsafe { OleGetClipboard() }.is_ok_and(|actual| verify(&actual, &expected).is_ok()),
    ));
    super::post(weak, move |_| {
        let owner = OWNER.with(|slot| slot.borrow().clone());
        if let Some(owner) = owner.filter(|o| Arc::ptr_eq(&o.expected, &original)) {
            if outcome.is_ok() { release_if_replaced(&owner); }
            else { owner.watch.restart(); }
        }
    });
    Ok(outcome?)
}

fn build(file: File, descriptors: Vec<u8>, group: u16, contents: u16) -> super::Result<IDataObject> {
    Ok(build_object(file, descriptors, group, contents)?.into_interface())
}

fn build_object(file: File, descriptors: Vec<u8>, group: u16, contents: u16) -> super::Result<windows::core::ComObject<Data>> {
    use super::{require, virtual_files::STRIDE};
    let invalid = "复制文件的长度或索引不一致。";
    let count = u32::from_le_bytes(descriptors.get(..4).ok_or(invalid)?.try_into()?) as usize;
    require((1..=10000).contains(&count) && descriptors.len() == 4 + count * STRIDE, invalid)?;
    let mut segments = Vec::with_capacity(count);
    let mut start = 0u64;
    for d in descriptors[4..].chunks_exact(STRIDE) {
        let high = u32::from_le_bytes(d[64..68].try_into()?);
        let low = u32::from_le_bytes(d[68..72].try_into()?);
        let len = (u64::from(high) << 32) | u64::from(low);
        segments.push(Segment { start, len });
        start = start.checked_add(len).filter(|v| *v <= i64::MAX as u64).ok_or(invalid)?;
    }
    require(start == file.metadata()?.len(), invalid)?;
    Ok(windows::core::ComObject::new(Data { file: Some(Arc::new(Mutex::new(file))), segments, globals: vec![(group, descriptors)], contents }))
}

fn format(id: u16, index: i32, medium: TYMED) -> FORMATETC {
    FORMATETC { cfFormat: id, dwAspect: DVASPECT_CONTENT.0, lindex: index, tymed: medium.0 as u32, ..Default::default() }
}

impl IDataObject_Impl for Data_Impl {
    fn QueryGetData(&self, input: *const FORMATETC) -> HRESULT {
        let Some(f) = (unsafe { input.as_ref() }) else { return E_INVALIDARG };
        if f.dwAspect != DVASPECT_CONTENT.0 { return DV_E_DVASPECT; }
        if !f.ptd.is_null() { return DV_E_FORMATETC; }
        let medium = if self.globals.iter().any(|(id, _)| *id == f.cfFormat) {
            if f.lindex != -1 { return DV_E_LINDEX; }
            TYMED_HGLOBAL
        } else if self.file.is_some() && f.cfFormat == self.contents {
            if f.lindex as usize >= self.segments.len() { return DV_E_LINDEX; }
            TYMED_ISTREAM
        } else { return DV_E_FORMATETC; };
        if f.tymed & medium.0 as u32 == 0 { DV_E_TYMED } else { S_OK }
    }
    fn GetData(&self, input: *const FORMATETC) -> Result<STGMEDIUM> {
        self.QueryGetData(input).ok()?;
        let index = unsafe { (*input).lindex };
        if index == -1 {
            let id = unsafe { (*input).cfFormat };
            let (_, bytes) = self.globals.iter().find(|(key, _)| *key == id).ok_or(DV_E_FORMATETC)?;
            unsafe {
                let memory = GlobalAlloc(GMEM_MOVEABLE, bytes.len())?;
                let ptr = GlobalLock(memory);
                if ptr.is_null() {
                    let _ = GlobalFree(Some(memory));
                    return Err(E_OUTOFMEMORY.into());
                }
                std::ptr::copy_nonoverlapping(bytes.as_ptr(), ptr.cast(), bytes.len());
                let _ = GlobalUnlock(memory);
                Ok(STGMEDIUM { tymed: TYMED_HGLOBAL.0 as u32, u: STGMEDIUM_0 { hGlobal: memory }, ..Default::default() })
            }
        } else {
            let stream = Stream { file: self.file.as_ref().ok_or(DV_E_FORMATETC)?.clone(), segment: self.segments[index as usize], cursor: Mutex::new(0) };
            Ok(STGMEDIUM { tymed: TYMED_ISTREAM.0 as u32,
                u: STGMEDIUM_0 { pstm: ManuallyDrop::new(Some(stream.into())) }, ..Default::default() })
        }
    }
    fn EnumFormatEtc(&self, direction: u32) -> Result<IEnumFORMATETC> {
        if direction != DATADIR_GET.0 as u32 { return Err(E_NOTIMPL.into()); }
        let mut formats = Vec::with_capacity(self.segments.len() + self.globals.len());
        formats.extend(self.globals.iter().map(|(id, _)| format(*id, -1, TYMED_HGLOBAL)));
        formats.extend((0..self.segments.len()).map(|i| format(self.contents, i as i32, TYMED_ISTREAM)));
        unsafe { SHCreateStdEnumFmtEtc(&formats) }
    }
    fn GetCanonicalFormatEtc(&self, input: *const FORMATETC, out: *mut FORMATETC) -> HRESULT {
        if input.is_null() || out.is_null() { return E_INVALIDARG; }
        unsafe { out.write(*input); (*out).ptd = std::ptr::null_mut(); }
        DATA_S_SAMEFORMATETC
    }
    fn GetDataHere(&self, _: *const FORMATETC, _: *mut STGMEDIUM) -> Result<()> { Err(E_NOTIMPL.into()) }
    fn SetData(&self, _: *const FORMATETC, _: *const STGMEDIUM, _: BOOL) -> Result<()> { Err(E_NOTIMPL.into()) }
    fn DAdvise(&self, _: *const FORMATETC, _: u32, _: Ref<IAdviseSink>) -> Result<u32> { Err(OLE_E_ADVISENOTSUPPORTED.into()) }
    fn DUnadvise(&self, _: u32) -> Result<()> { Err(OLE_E_ADVISENOTSUPPORTED.into()) }
    fn EnumDAdvise(&self) -> Result<IEnumSTATDATA> { Err(OLE_E_ADVISENOTSUPPORTED.into()) }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;
    use windows::Win32::{Foundation::HGLOBAL, System::{Com::StructuredStorage::CreateStreamOnHGlobal, Ole::ReleaseStgMedium}};

    fn fixture(bytes: &[u8]) -> (std::path::PathBuf, File) {
        let path = std::env::temp_dir().join(format!("virtual-stream-{}.tmp", crate::new_guid().unwrap()));
        let mut file = create_private(&path).unwrap();
        file.write_all(bytes).unwrap();
        (path, file)
    }

    fn group(lengths: &[u64]) -> Vec<u8> {
        use crate::virtual_files::STRIDE;
        let mut data = vec![0; 4 + lengths.len() * STRIDE];
        data[..4].copy_from_slice(&(lengths.len() as u32).to_le_bytes());
        for (d, n) in data[4..].chunks_exact_mut(STRIDE).zip(lengths) {
            d[64..68].copy_from_slice(&((*n >> 32) as u32).to_le_bytes());
            d[68..72].copy_from_slice(&(*n as u32).to_le_bytes());
        }
        data
    }

    fn stream(data: &IDataObject, index: i32) -> IStream {
        unsafe {
            let mut medium = data.GetData(&format(2, index, TYMED_ISTREAM)).unwrap();
            let stream = medium.u.pstm.as_ref().unwrap().clone();
            ReleaseStgMedium(&mut medium);
            stream
        }
    }

    #[test]
    fn streams_bound_reads_clone_cursors_and_keep_private_file_after_owner_release() {
        let (path, file) = fixture(b"abcXYZ");
        let data = build(file, group(&[3, 0, 3]), 1, 2).unwrap();
        assert!(File::open(&path).is_err());
        let first = stream(&data, 0);
        let empty = stream(&data, 1);
        let last = stream(&data, 2);
        drop(data);
        unsafe {
            let mut buf = [0u8; 6];
            let mut n = 99;
            assert_eq!(empty.Read(buf.as_mut_ptr().cast(), 6, Some(&mut n)), S_FALSE);
            assert_eq!(n, 0);
            first.Seek(1, STREAM_SEEK_SET, None).unwrap();
            let clone = first.Clone().unwrap();
            assert_eq!(first.Read(buf.as_mut_ptr().cast(), 6, Some(&mut n)), S_FALSE);
            assert_eq!((n, &buf[..2]), (2, &b"bc"[..]));
            assert_eq!(last.Read(buf.as_mut_ptr().cast(), 3, Some(&mut n)), S_OK);
            assert_eq!(&buf[..3], b"XYZ");
            assert_eq!(clone.Read(buf.as_mut_ptr().cast(), 1, None), S_OK);
            assert_eq!(buf[0], b'b');
            assert!(clone.Seek(-4, STREAM_SEEK_END, None).is_err());
            clone.Seek(i64::MAX, STREAM_SEEK_SET, None).unwrap();
            assert!(clone.Seek(1, STREAM_SEEK_CUR, None).is_err());
            assert_eq!(clone.Write(buf.as_ptr().cast(), 1, Some(&mut n)), STG_E_ACCESSDENIED);
            assert_eq!(n, 0);
            let mut stat = STATSTG::default();
            last.Stat(&mut stat, STATFLAG_NONAME).unwrap();
            assert_eq!(stat.cbSize, 3);
        }
        drop((first, empty, last));
        assert!(!path.try_exists().unwrap());
    }

    #[test]
    fn formats_and_copy_to_respect_index_medium_and_partial_final_chunk() {
        let bytes = (0..70001).map(|n| (n % 251) as u8).collect::<Vec<_>>();
        let (path, file) = fixture(&bytes);
        let descriptors = group(&[70000, 1]);
        let data = build(file, descriptors.clone(), 1, 2).unwrap();
        unsafe {
            assert_eq!(data.QueryGetData(&format(2, -1, TYMED_ISTREAM)), DV_E_LINDEX);
            assert_eq!(data.QueryGetData(&format(2, 2, TYMED_ISTREAM)), DV_E_LINDEX);
            assert_eq!(data.QueryGetData(&format(1, -1, TYMED_ISTREAM)), DV_E_TYMED);
            let formats = data.EnumFormatEtc(DATADIR_GET.0 as u32).unwrap();
            let mut entries = [FORMATETC::default(); 3];
            let mut fetched = 0;
            assert_eq!(formats.Next(&mut entries, Some(&mut fetched)), S_OK);
            assert_eq!(fetched, 3);
            assert_eq!(entries.map(|x| x.lindex), [-1, 0, 1]);
            let mut medium = data.GetData(&entries[0]).unwrap();
            let handle = medium.u.hGlobal;
            let ptr = GlobalLock(handle);
            assert!(!ptr.is_null());
            assert_eq!(std::slice::from_raw_parts(ptr.cast::<u8>(), descriptors.len()), descriptors);
            let _ = GlobalUnlock(handle);
            ReleaseStgMedium(&mut medium);
            let source = stream(&data, 0);
            let target = CreateStreamOnHGlobal(HGLOBAL::default(), true).unwrap();
            let (mut read, mut written) = (0, 0);
            source.CopyTo(&target, 70001, Some(&mut read), Some(&mut written)).unwrap();
            assert_eq!((read, written), (70000, 70000));
            target.Seek(0, STREAM_SEEK_SET, None).unwrap();
            let mut actual = vec![0u8; 70000];
            assert_eq!(target.Read(actual.as_mut_ptr().cast(), 70000, None), S_OK);
            assert_eq!(actual, bytes[..70000]);
        }
        drop(data);
        assert!(!path.try_exists().unwrap());
    }

    #[test]
    fn ordinary_drag_exposes_unicode_paths_marker_and_preferred_copy_only() {
        let paths = [r"C:\目录\报告.txt".to_owned(), r"D:\📁".to_owned()];
        let object = path_object(&paths, 101, 102);
        let mut bytes = vec![0u8; 20];
        bytes[0] = 20;
        bytes[16] = 1;
        bytes.extend("C:\\目录\\报告.txt\0D:\\📁\0\0".encode_utf16().flat_map(u16::to_le_bytes));
        for (id, expected) in [(15, bytes), (101, "FileSearch\0".encode_utf16().flat_map(u16::to_le_bytes).collect()),
            (102, vec![1,0,0,0])] {
            let data = Medium::fetch(&object, format(id, -1, TYMED_HGLOBAL)).unwrap();
            data.global(expected.len() as u64, |actual| { assert_eq!(actual, expected); Ok(()) }).unwrap();
        }
        assert_eq!(unsafe { object.QueryGetData(&format(15, 0, TYMED_HGLOBAL)) }, DV_E_LINDEX);
        assert_eq!(unsafe { object.QueryGetData(&format(15, -1, TYMED_ISTREAM)) }, DV_E_TYMED);
    }

    #[test]
    fn handoff_does_not_touch_replacements_or_claim_uncertain_flushes() {
        let unexpected = || -> Result<()> { panic!("must not flush") };
        let unread = || -> bool { panic!("must not read back") };
        assert_eq!(handoff(|| Ok(false), unexpected, unread), Ok(()));
        assert_eq!(handoff(|| Err(E_INVALIDARG.into()), unexpected, unread), Err(UNAVAILABLE));
        assert_eq!(handoff(|| Ok(true), || Ok(()), unread), Err(STILL_OWNED));
        assert_eq!(handoff(|| Ok(true), || Err(E_INVALIDARG.into()), unread), Err(STILL_OWNED));
        let ownership = || {
            let mut states = [true, false].into_iter();
            move || Ok(states.next().unwrap())
        };
        assert_eq!(handoff(ownership(), || Err(E_INVALIDARG.into()), unread), Err(UNKNOWN));
        assert_eq!(handoff(ownership(), || Ok(()), || false), Err(UNKNOWN));
        assert_eq!(handoff(ownership(), || Ok(()), || true), Ok(()));
        let mut check = [Ok(true), Err(E_INVALIDARG.into())].into_iter();
        assert_eq!(handoff(|| check.next().unwrap(), || Ok(()), unread), Err(UNAVAILABLE));
    }

    #[test]
    fn handoff_sta_preserves_identity_and_supports_retry_without_the_real_clipboard() {
        let _apartment = Apartment::enter().unwrap();
        let owner_thread = std::thread::current().id();
        let (path, file) = fixture(b"abc");
        let data = build_object(file, group(&[3]), 1, 2).unwrap();
        let identity = data.to_interface::<IDataObject>().as_raw() as usize;
        assert_eq!(run_sta(data.clone(), |_| Err(STILL_OWNED)), Err(STILL_OWNED));
        let expected = Expected { descriptors: group(&[3]), group: 1, contents: 2,
            receipts: vec![(3, crate::package_entry::sha256(b"abc".as_slice(), 3).unwrap())] };
        run_sta(data.clone(), move |interface| {
            assert_ne!(std::thread::current().id(), owner_thread);
            assert_eq!(interface.as_raw() as usize, identity);
            let mut kind = APTTYPE::default();
            let mut qualifier = APTTYPEQUALIFIER::default();
            unsafe { CoGetApartmentType(&mut kind, &mut qualifier).unwrap(); }
            assert_eq!(kind, APTTYPE_STA);
            let mut states = [true, false].into_iter();
            handoff(|| Ok(states.next().unwrap()), || Ok(()), || verify(interface, &expected).is_ok())
        }).unwrap();
        drop(data);
        assert!(!path.try_exists().unwrap());
    }

    #[test]
    fn handoff_checks_each_file_digest_length_order_and_descriptors() {
        let (path, file) = fixture(b"abcXYZ");
        let data = build(file, group(&[3, 0, 3]), 1, 2).unwrap();
        let mut expected = Expected { descriptors: group(&[3, 0, 3]), group: 1, contents: 2,
            receipts: [b"abc".as_slice(), b"", b"XYZ"].into_iter()
                .map(|bytes| (bytes.len() as u64, crate::package_entry::sha256(bytes, bytes.len() as u64).unwrap())).collect() };
        verify(&data, &expected).unwrap();
        expected.receipts.swap(0, 2);
        assert!(verify(&data, &expected).is_err());
        expected.receipts.swap(0, 2);
        expected.receipts[1].0 = 1;
        assert!(verify(&data, &expected).is_err());
        expected.receipts[1].0 = 0;
        expected.descriptors[80] ^= 1;
        assert!(verify(&data, &expected).is_err());
        drop(data);
        assert!(!path.try_exists().unwrap());
    }

    #[test]
    fn malformed_sizes_and_truncated_transfers_do_not_retain_files() {
        for lengths in [vec![], vec![2], vec![4], vec![i64::MAX as u64, 1]] {
            let (path, file) = fixture(b"abc");
            assert!(build(file, group(&lengths), 1, 2).is_err());
            assert!(!path.try_exists().unwrap());
        }
    }
}

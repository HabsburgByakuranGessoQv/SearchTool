use super::{count, field, preview_basis::is_hash, require, Result};
use base64::{engine::general_purpose::STANDARD, Engine};
use serde_json::{json, Value};
use slint::{Rgba8Pixel, SharedPixelBuffer};
use std::{io::Cursor, path::Path};

const INVALID: &str = "页面位置无法确认，请重新读取。";
const MAX_PNG: usize = 524_288;
const MAX_PAGE: u32 = 1_000_000;

#[derive(Clone, Copy, PartialEq, Eq, serde::Serialize)]
pub(super) enum Kind { Image = 1, Pdf = 2, Tiff = 3 }

impl Kind {
    pub fn from_name(name: &str) -> Option<Self> {
        let ext = Path::new(name).extension()?.to_str()?.to_ascii_lowercase();
        match ext.as_str() {
            "png" | "jpg" | "jpeg" | "bmp" | "gif" => Some(Self::Image),
            "pdf" => Some(Self::Pdf),
            "tif" | "tiff" => Some(Self::Tiff),
            _ => None,
        }
    }
}

pub(super) enum Reply {
    Page { page: i32, total: i32, image: SharedPixelBuffer<Rgba8Pixel>, note: String },
    Unavailable(String),
    Changed,
}

#[derive(Clone, PartialEq, Eq, serde::Serialize)]
pub(super) struct Session {
    kind: Kind,
    confirmed: Option<(String, String, u32)>,
    current_source: bool,
}

impl Session {
    pub fn new(kind: Kind) -> Self { Self { kind, confirmed: None, current_source: false } }

    pub fn kind(&self) -> Kind {self.kind}

    pub fn permits_restore(&self, source_changed:bool)->bool {
        !source_changed || self.current_source
    }

    pub fn can_resume(&self, kind: Kind, page: i32) -> bool {
        self.kind == kind && self.can_detach() && page > 0 &&
            self.confirmed.as_ref().is_some_and(|(_, _, count)| page as u32 <= *count)
    }

    pub fn same_source(&self, other: &Self) -> bool {
        self.kind == other.kind && self.current_source == other.current_source &&
            self.confirmed.as_ref().zip(other.confirmed.as_ref()).is_some_and(|((hash, reader, count), (h, r, n))|
                hash.eq_ignore_ascii_case(h) && reader == r && count == n)
    }

    pub fn can_detach(&self) -> bool {
        let expected = match self.kind {
            Kind::Image => "visual:imageio-v1",
            Kind::Pdf => "visual:pdfbox-3.0.8-v1",
            Kind::Tiff => "visual:tiff-imageio-v1",
        };
        self.confirmed.as_ref().is_some_and(|(_, provider, _)| provider == expected)
    }

    pub fn read(&mut self, job: &str, item: &str, sequence: u64, page: i32,
        read: impl FnOnce(Value) -> Result<Value>) -> Result<Reply> {
        let page = u32::try_from(page)?;
        require((1..=MAX_PAGE).contains(&page) && sequence > 0 &&
            self.confirmed.as_ref().is_none_or(|(_, _, total)| page <= *total), INVALID)?;
        let mut payload = json!({"jobId":job,"itemId":item,"sequence":sequence,"page":page,"currentSource":self.current_source});
        if let Some((hash, provider, _)) = &self.confirmed {
            payload["expectedSourceHash"] = json!(hash);
            payload["expectedProvider"] = json!(provider);
        }
        let reply = read(payload)?;
        if reply["sourceChanged"] == true {
            self.confirmed = None;
            self.current_source = true;
            return Ok(Reply::Changed);
        }
        require(reply["sourceChanged"] == false && count(&reply, "page")? == u64::from(page), INVALID)?;
        let encoded = field(&reply, "png")?;
        let note = reply["reason"].as_str().filter(|reason| !reason.is_empty());
        if encoded.is_empty() {
            return Ok(Reply::Unavailable(note.unwrap_or("暂时无法显示，请重新读取。").into()));
        }
        let total = u32::try_from(count(&reply, "pageCount")?)?;
        let hash = field(&reply, "sourceHash")?;
        let provider = field(&reply, "provider")?;
        require((page..=MAX_PAGE).contains(&total) && (!matches!(self.kind, Kind::Image) || total == 1) &&
            is_hash(hash) && !provider.trim().is_empty() && provider.len() <= 128, INVALID)?;
        if let Some((prior, reader, count)) = &self.confirmed {
            if !hash.eq_ignore_ascii_case(prior) || provider != reader {
                self.confirmed = None;
                self.current_source = true;
                return Ok(Reply::Changed);
            }
            require(*count == total, "页面数量已变化，请重新读取。")?;
        }
        require(encoded.len() <= MAX_PNG.div_ceil(3) * 4, "页面图片无法确认，请重新读取。")?;
        let png = STANDARD.decode(encoded)?;
        let image = decode(&png, u32::try_from(count(&reply, "width")?)?, u32::try_from(count(&reply, "height")?)?)?;
        self.confirmed = Some((hash.into(), provider.into(), total));
        Ok(Reply::Page { page: page as i32, total: total as i32, image, note: note.unwrap_or("").into() })
    }
}

fn decode(bytes: &[u8], width: u32, height: u32) -> Result<SharedPixelBuffer<Rgba8Pixel>> {
    require((33..=MAX_PNG).contains(&bytes.len()) &&
        bytes[..16] == *b"\x89PNG\r\n\x1a\n\x00\x00\x00\x0dIHDR", "页面图片无法确认，请重新读取。")?;
    let declared_width = u32::from_be_bytes(bytes[16..20].try_into()?);
    let declared_height = u32::from_be_bytes(bytes[20..24].try_into()?);
    require((1..=1200).contains(&width) && (1..=1200).contains(&height) && width * height <= 1_000_000 &&
        (declared_width, declared_height) == (width, height), "页面图片尺寸无法确认，请重新读取。")?;
    let mut decoder = png::Decoder::new(Cursor::new(bytes));
    decoder.set_transformations(png::Transformations::ALPHA | png::Transformations::STRIP_16);
    let mut reader = decoder.read_info()?;
    let mut output = SharedPixelBuffer::<Rgba8Pixel>::new(width, height);
    match reader.output_color_type() {
        (png::ColorType::Rgba, png::BitDepth::Eight) => {
            let frame = reader.next_frame(output.make_mut_bytes())?;
            require((frame.width, frame.height) == (width, height), "页面图片尺寸不一致，请重新读取。")?;
        }
        (png::ColorType::GrayscaleAlpha, png::BitDepth::Eight) => {
            let mut pixels = vec![0; (width * height * 2) as usize];
            let frame = reader.next_frame(&mut pixels)?;
            require((frame.width, frame.height) == (width, height), "页面图片尺寸不一致，请重新读取。")?;
            for (rgba, gray) in output.make_mut_bytes().chunks_exact_mut(4).zip(pixels.chunks_exact(2)) {
                rgba.copy_from_slice(&[gray[0], gray[0], gray[0], gray[1]]);
            }
        }
        _ => return Err("页面图片颜色格式无法确认，请重新读取。".into()),
    }
    Ok(output)
}

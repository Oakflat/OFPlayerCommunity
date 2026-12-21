use crate::app_paths;
use music_scraper::{Attribution, ImageFormat, ScraperHttp, ScraperImage, MAX_IMAGE_BYTES};
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::{Cursor, Read, Write},
    path::{Path, PathBuf},
};

pub(super) async fn download(
    http: &ScraperHttp,
    source: Attribution,
    url: &str,
) -> Result<Option<ScraperImage>, String> {
    if url.trim().is_empty() {
        return Ok(None);
    }
    let image = http.image(source.provider, url).await?;
    validate_image(image).map(Some)
}

pub(super) fn read_local_image(path: &Path) -> Result<ScraperImage, String> {
    if !path.is_absolute() || !fs::metadata(path).is_ok_and(|file| file.is_file()) {
        return Err("Local artist artwork must be an absolute regular file".into());
    }
    let file = fs::File::open(path).map_err(|_| "Could not open local artist artwork")?;
    if !file
        .metadata()
        .map_err(|_| "Could not inspect local artist artwork")?
        .is_file()
    {
        return Err("Local artist artwork must be a regular file".into());
    }
    let mut bytes = Vec::new();
    file.take((MAX_IMAGE_BYTES + 1) as u64)
        .read_to_end(&mut bytes)
        .map_err(|_| "Could not read local artist artwork")?;
    let format = ImageFormat::detect(&bytes).ok_or("Unsupported artwork image format")?;
    validate_image(ScraperImage { bytes, format })
}

pub(super) fn validate_image(image: ScraperImage) -> Result<ScraperImage, String> {
    if image.bytes.len() > MAX_IMAGE_BYTES {
        return Err("Artwork exceeds the size limit".into());
    }
    let format = match image.format {
        ImageFormat::Jpeg => image::ImageFormat::Jpeg,
        ImageFormat::Png => image::ImageFormat::Png,
        ImageFormat::WebP => image::ImageFormat::WebP,
    };
    let mut reader = image::ImageReader::with_format(Cursor::new(&image.bytes), format);
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(8192);
    limits.max_image_height = Some(8192);
    limits.max_alloc = Some(128 * 1024 * 1024);
    reader.limits(limits);
    reader
        .decode()
        .map_err(|_| "Invalid or oversized artwork image")?;
    Ok(image)
}

pub(super) fn cache_artwork(image: ScraperImage) -> Result<String, String> {
    let directory = app_paths::data_dir()?.join("scraper-artwork");
    cache_artwork_in(&directory, &image).map(|path| path.to_string_lossy().into_owned())
}

pub(super) fn cache_artwork_in(directory: &Path, image: &ScraperImage) -> Result<PathBuf, String> {
    let path = directory.join(format!(
        "{:x}.{}",
        Sha256::digest(&image.bytes),
        image.format.extension()
    ));
    if path.is_file() {
        return Ok(path);
    }
    fs::create_dir_all(directory).map_err(|_| "Could not create scraper artwork directory")?;
    let mut temp =
        tempfile::NamedTempFile::new_in(directory).map_err(|_| "Could not stage artwork")?;
    temp.write_all(&image.bytes)
        .and_then(|_| temp.as_file().sync_all())
        .map_err(|_| "Could not write artwork")?;
    match temp.persist_noclobber(&path) {
        Ok(_) => Ok(path),
        Err(error) if error.error.kind() == std::io::ErrorKind::AlreadyExists && path.is_file() => {
            Ok(path)
        }
        Err(_) => Err("Could not publish cached artwork".into()),
    }
}

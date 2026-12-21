use serde::{Deserialize, Serialize};

#[derive(Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AlbumYearSummary {
    pub(crate) schema_version: u32,
    pub(crate) library_id: String,
    pub(crate) catalog_revision: String,
    pub(crate) groups: Vec<AlbumYearGroup>,
    pub(crate) year_facets: Vec<AlbumYearFacet>,
    pub(crate) unknown_album_count: usize,
}

#[derive(Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AlbumYearGroup {
    pub(crate) key: String,
    pub(crate) label: String,
    pub(crate) track_count: usize,
    pub(crate) duration_seconds: f64,
    pub(crate) sample_track_id: String,
    pub(crate) years: Vec<u16>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) sample_artwork: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub(crate) artists_text: Option<String>,
}

#[derive(Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AlbumYearFacet {
    pub(crate) year: u16,
    pub(crate) count: usize,
}

#[cfg(test)]
pub(crate) fn summary(
    db: &rusqlite::Connection,
    library: &str,
) -> Result<AlbumYearSummary, String> {
    let value = crate::browse_cache::get(
        db,
        library,
        crate::browse_cache::YEARS,
        &mut Default::default(),
    )?;
    serde::Deserialize::deserialize(&*value).map_err(|error| error.to_string())
}

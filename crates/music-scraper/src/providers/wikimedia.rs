use super::*;
use crate::{scoring::similarity, ArtistCandidate, ArtistQuery, Attribution};

const ID: ProviderId = ProviderId::Wikimedia;
const WIKIDATA: &str = "https://www.wikidata.org";
const COMMONS: &str = "https://commons.wikimedia.org";

pub(crate) fn is_qid(id: &str) -> bool {
    id.strip_prefix('Q').is_some_and(|digits| {
        !digits.is_empty() && digits.bytes().all(|byte| byte.is_ascii_digit())
    })
}

pub(crate) async fn artist(
    http: &ScraperHttp,
    query: &ArtistQuery,
    reference: Option<&ArtistCandidate>,
    locale: &str,
) -> Result<Vec<ArtistCandidate>> {
    let lang = language(locale);
    let qid = match reference
        .map(|item| item.wikidata_id.as_str())
        .filter(|id| is_qid(id))
    {
        Some(id) => id.to_owned(),
        None => {
            let mut matched = None;
            for lang in [lang, "en"]
                .into_iter()
                .take(if lang == "en" { 1 } else { 2 })
            {
                let response = get(
                    http,
                    ID,
                    &format!("{WIKIDATA}/w/api.php"),
                    &[
                        ("action", "wbsearchentities"),
                        ("format", "json"),
                        ("language", lang),
                        ("search", &query.name),
                        ("limit", "8"),
                    ],
                )
                .await?;
                let mut candidates = rows(&response["search"]).filter(|item| {
                    let description = text(&item["description"]).to_lowercase();
                    similarity(item["label"].as_str().unwrap_or_default(), &query.name) == 100
                        && [
                            "music",
                            "singer",
                            "band",
                            "rapper",
                            "composer",
                            "歌手",
                            "音楽",
                            "樂團",
                            "音乐",
                            "chanteur",
                            "chanteuse",
                            "musicien",
                            "groupe",
                            "sänger",
                            "komponist",
                        ]
                        .iter()
                        .any(|word| description.contains(word))
                });
                if let Some(item) = candidates.next().filter(|_| candidates.next().is_none()) {
                    matched = item["id"]
                        .as_str()
                        .filter(|id| is_qid(id))
                        .map(str::to_owned);
                    if matched.is_some() {
                        break;
                    }
                }
            }
            let Some(id) = matched else {
                return Ok(Vec::new());
            };
            id
        }
    };
    let response = get(
        http,
        ID,
        &format!("{WIKIDATA}/wiki/Special:EntityData/{qid}.json"),
        &[],
    )
    .await?;
    let entity = &response["entities"][&qid];
    if !entity.is_object() {
        return Err(HttpError::invalid());
    }
    let mut result = parse_entity(entity, &qid, &query.name);
    if let Some(filename) = portrait(entity) {
        if let Ok(value) = get(
            http,
            ID,
            &format!("{COMMONS}/w/api.php"),
            &[
                ("action", "query"),
                ("format", "json"),
                ("formatversion", "2"),
                ("prop", "imageinfo"),
                ("titles", &format!("File:{filename}")),
                ("iiprop", "url|extmetadata"),
            ],
        )
        .await
        {
            if let Some(credit) = portrait_credit(&value, filename) {
                result
                    .source
                    .field_sources
                    .insert("avatarUrl".into(), credit);
            } else {
                result.avatar_url.clear();
            }
        } else {
            result.avatar_url.clear();
        }
    }
    for lang in [lang, "en"]
        .into_iter()
        .take(if lang == "en" { 1 } else { 2 })
    {
        let Some(title) = entity["sitelinks"][format!("{lang}wiki")]["title"].as_str() else {
            continue;
        };
        let mut endpoint = url(
            &format!("https://{lang}.wikipedia.org/api/rest_v1/page/summary/"),
            &[],
        );
        endpoint
            .path_segments_mut()
            .expect("Wikipedia URL")
            .pop_if_empty()
            .push(&title.replace(' ', "_"));
        if let Ok(summary) = http.json(ID, http.get(endpoint)).await {
            if let Some((bio, credit)) = parse_summary(&summary, lang, title) {
                result.bio = bio;
                result.source.field_sources.insert("bio".into(), credit);
                break;
            }
        }
    }
    Ok(vec![result])
}

fn portrait(value: &Value) -> Option<&str> {
    rows(&value["claims"]["P18"])
        .filter(|record| record["rank"] != "deprecated")
        .filter_map(|record| record["mainsnak"]["datavalue"]["value"].as_str())
        .find(|name| !name.is_empty())
}

fn commons_file(filename: &str) -> Url {
    let mut endpoint = url(&format!("{COMMONS}/wiki/"), &[]);
    endpoint
        .path_segments_mut()
        .expect("Commons URL")
        .pop_if_empty()
        .push(&format!("File:{}", filename.replace(' ', "_")));
    endpoint
}

fn parse_entity(value: &Value, qid: &str, name: &str) -> ArtistCandidate {
    let avatar_url = portrait(value)
        .map(|filename| {
            let mut endpoint = url(
                &format!("{COMMONS}/wiki/Special:FilePath/"),
                &[("width", "600")],
            );
            endpoint
                .path_segments_mut()
                .expect("Commons URL")
                .pop_if_empty()
                .push(&filename.replace(' ', "_"));
            endpoint.to_string()
        })
        .unwrap_or_default();
    ArtistCandidate {
        source: CandidateSource {
            provider: ID,
            source_url: format!("{WIKIDATA}/wiki/{qid}"),
            ..Default::default()
        },
        name: name.into(),
        wikidata_id: qid.into(),
        avatar_url,
        ..Default::default()
    }
}

fn portrait_credit(value: &Value, filename: &str) -> Option<Attribution> {
    let metadata = &value["query"]["pages"][0]["imageinfo"][0]["extmetadata"];
    let author = plain(&metadata["Artist"]["value"]);
    let license = text(&metadata["LicenseShortName"]["value"]);
    let license_url = https(&metadata["LicenseUrl"]["value"]);
    if license.is_empty()
        || (!license.starts_with("Public domain") && (license_url.is_empty() || author.is_empty()))
    {
        return None;
    }
    Some(Attribution {
        provider: ID,
        url: commons_file(filename).into(),
        credit: [author, license]
            .into_iter()
            .filter(|s| !s.is_empty())
            .collect::<Vec<_>>()
            .join(" · "),
        license_url,
    })
}

fn parse_summary(value: &Value, lang: &str, title: &str) -> Option<(String, Attribution)> {
    let extract = text(&value["extract"]);
    if value["type"] == "disambiguation" || extract.is_empty() {
        return None;
    }
    let mut endpoint = url(&format!("https://{lang}.wikipedia.org/wiki/"), &[]);
    endpoint
        .path_segments_mut()
        .expect("Wikipedia URL")
        .pop_if_empty()
        .push(&title.replace(' ', "_"));
    Some((
        extract,
        Attribution {
            provider: ID,
            url: endpoint.into(),
            credit: "Wikipedia contributors · CC BY-SA".into(),
            license_url: "https://creativecommons.org/licenses/by-sa/4.0/".into(),
        },
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn p18_thumbnail_and_localized_summary_have_attribution() {
        let entity =
            json!({"claims":{"P18":[{"mainsnak":{"datavalue":{"value":"Björk 2017.jpg"}}}]}});
        let result = parse_entity(&entity, "Q42455", "Björk");
        assert_eq!(
            result.avatar_url,
            "https://commons.wikimedia.org/wiki/Special:FilePath/Bj%C3%B6rk_2017.jpg?width=600"
        );
        let (text, credit) = parse_summary(
            &json!({"type":"standard","extract":"アイスランドの歌手。"}),
            "ja",
            "ビョーク",
        )
        .unwrap();
        assert_eq!(text, "アイスランドの歌手。");
        assert!(credit.url.starts_with("https://ja.wikipedia.org/"));
        let data = json!({"query":{"pages":[{"imageinfo":[{"extmetadata":{"Artist":{"value":"<b>Photographer</b>"},
            "LicenseShortName":{"value":"CC BY 4.0"},"LicenseUrl":{"value":"https://creativecommons.org/licenses/by/4.0/"}}}]}]}});
        assert_eq!(
            portrait_credit(&data, "Björk 2017.jpg").unwrap().credit,
            "Photographer · CC BY 4.0"
        );
    }
}

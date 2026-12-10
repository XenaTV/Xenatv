use serde::{Deserialize, Serialize};

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub enum TipoConteudo {
    Canal,
    Filme,
    Episodio,
    MidiaNaoClassificada,
}

impl Default for TipoConteudo {
    fn default() -> Self {
        Self::Canal
    }
}

impl TipoConteudo {
    pub fn e_midia(self) -> bool {
        self != Self::Canal
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Canal {
    pub nome: String,
    pub grupo: String,
    pub logo: Option<String>,
    pub url: String,
    #[serde(default)]
    pub tvg_id: Option<String>,
    pub texto_busca: String,
    #[serde(default)]
    pub tipo: TipoConteudo,
}

#[derive(Clone, Debug, Default)]
pub struct Catalogo {
    pub canais: std::sync::Arc<Vec<Canal>>,
}

const PASTAS_PADRAO: [&str; 12] = [
    "TV Aberta", "Filmes e Séries", "Filmes", "Séries", "Esportes", "Notícias",
    "Infantil", "Documentários", "Pluto TV", "24 Horas", "Variedades", "Adulto",
];

impl Catalogo {
    /// Recria um catálogo a partir de canais já carregados do cache persistente.
    /// O índice de pesquisa é sempre recalculado para acompanhar a normalização atual.
    pub fn from_canais(mut canais: Vec<Canal>) -> Self {
        for canal in &mut canais {
            canal.texto_busca = normalizar_busca(&format!("{} {}", canal.nome, canal.grupo));
        }
        Self { canais: std::sync::Arc::new(canais) }
    }

    /// Importa M3U/M3U8 sem limitar a quantidade de entradas.
    /// Mantém entradas duplicadas e o grupo de origem exatamente como veio.
    pub fn from_m3u(texto: &str) -> Self {
        let mut canais = Vec::new();
        let mut info_pendente: Option<String> = None;
        let mut grupo_extgrp: Option<String> = None;

        for raw in texto.lines() {
            let line = raw.trim().trim_start_matches('\u{feff}').trim();
            if line.is_empty() {
                continue;
            }

            if line.starts_with_tag("#EXTINF") {
                info_pendente = Some(line.to_string());
                continue;
            }

            if let Some(valor) = valor_tag(line, "#EXTGRP") {
                let valor = valor.trim();
                if !valor.is_empty() {
                    grupo_extgrp = Some(valor.to_string());
                }
                continue;
            }

            if line.starts_with('#') {
                continue;
            }

            if let Some(info) = info_pendente.take() {
                let atributos = atributos_extinf(&info);
                let nome_exibicao = nome_extinf(&info);
                let nome = if !nome_exibicao.is_empty() {
                    nome_exibicao
                } else {
                    atributos.get("tvg-name").cloned().filter(|s| !s.is_empty())
                        .unwrap_or_else(|| nome_de_url(line).unwrap_or_else(|| "Canal sem nome".into()))
                };

                let grupo_ext = grupo_extgrp.take();
                let grupo = atributos.get("group-title")
                    .filter(|s| !s.trim().is_empty())
                    .cloned()
                    .or(grupo_ext)
                    .unwrap_or_else(|| "Outros".into());

                let logo = atributos.get("tvg-logo")
                    .filter(|s| !s.trim().is_empty())
                    .cloned();
                let tvg_id = atributos.get("tvg-id")
                    .filter(|s| !s.trim().is_empty())
                    .cloned();

                let texto_busca = format!("{} {}", normalizar_busca(&nome), normalizar_busca(&grupo));
                let tipo = classificar_conteudo(&nome, &grupo, line, &atributos);
                canais.push(Canal {
                    nome,
                    grupo,
                    logo,
                    url: line.to_string(),
                    tvg_id,
                    texto_busca,
                    tipo,
                });
            } else if parece_url_de_stream(line) {
                // Algumas listas entregam URLs sem EXTINF. Preservamos esses itens
                // em vez de descartá-los silenciosamente.
                let nome = nome_de_url(line).unwrap_or_else(|| format!("Canal sem nome {}", canais.len() + 1));
                let grupo = grupo_extgrp.take().unwrap_or_else(|| "Outros".into());
                let texto_busca = format!("{} {}", normalizar_busca(&nome), normalizar_busca(&grupo));
                let tipo = classificar_conteudo(&nome, &grupo, line, &std::collections::HashMap::new());
                canais.push(Canal {
                    nome,
                    grupo,
                    logo: None,
                    url: line.to_string(),
                    tvg_id: None,
                    texto_busca,
                    tipo,
                });
            } else {
                grupo_extgrp = None;
            }
        }

        Self { canais: std::sync::Arc::new(canais) }
    }

    /// Cria um novo catálogo combinado sem alterar o catálogo de origem.
    /// A clonagem integral do vetor deve ocorrer em uma thread de trabalho.
    pub fn combinado_com(&self, novos: &Self) -> Self {
        let mut canais = self.canais.as_ref().clone();
        canais.extend(novos.canais.iter().cloned());
        Self { canais: std::sync::Arc::new(canais) }
    }

    /// Pastas padrão do produto mais todas as categorias originais encontradas.
    /// Os grupos de origem nunca são descartados nem renomeados.
    pub fn pastas(&self) -> Vec<(String, usize)> {
        let mut contagens = std::collections::HashMap::<String, usize>::new();
        for canal in self.canais.iter() {
            let grupo = if canal.grupo.trim().is_empty() { "Outros" } else { &canal.grupo };
            // Registra sempre a pasta original, mesmo quando coincide com
            // uma categoria padrão. A categoria agregada abaixo evita duplicação.
            *contagens.entry(grupo.into()).or_default() += 1;

            let mut categorias = std::collections::HashSet::<&str>::new();
            match canal.tipo {
                TipoConteudo::Filme => {
                    categorias.insert("Filmes");
                    categorias.insert("Filmes e Séries");
                }
                TipoConteudo::Episodio => {
                    categorias.insert("Séries");
                    categorias.insert("Filmes e Séries");
                }
                TipoConteudo::MidiaNaoClassificada => {
                    // VOD sem metadado suficiente continua visível nas duas
                    // coleções individuais e também na coleção combinada.
                    categorias.insert("Filmes");
                    categorias.insert("Séries");
                    categorias.insert("Filmes e Séries");
                }
                TipoConteudo::Canal => {
                    if let Some(padrao) = categoria_padrao(grupo) {
                        if !matches!(padrao, "Filmes" | "Séries" | "Filmes e Séries") {
                            categorias.insert(padrao);
                        }
                    }
                }
            }
            for categoria in categorias {
                // Se a pasta original já tiver o mesmo nome da categoria padrão,
                // conte o item uma única vez, sem perder a pasta de origem.
                if categoria != grupo {
                    *contagens.entry(categoria.into()).or_default() += 1;
                }
            }
        }

        // Mantém a ordem editorial das pastas padrão; grupos de provedores vêm depois.
        let mut resultado = Vec::new();
        for nome in PASTAS_PADRAO {
            resultado.push((nome.to_string(), contagens.remove(nome).unwrap_or(0)));
        }
        let mut adicionais: Vec<_> = contagens.into_iter().collect();
        adicionais.sort_by(|a, b| a.0.to_lowercase().cmp(&b.0.to_lowercase()));
        resultado.extend(adicionais);
        resultado
    }

    /// Retorna os grupos originais do provedor que pertencem à coleção de mídia selecionada.
    /// Os nomes padrão não são repetidos como subpastas; a origem permanece no catálogo.
    pub fn pastas_de_midia(&self, categoria: &str) -> Vec<(String, usize)> {
        let mut contagens = std::collections::HashMap::<String, usize>::new();
        for indice in self.filtrar(categoria, "") {
            if let Some(canal) = self.canais.get(indice) {
                let grupo = if canal.grupo.trim().is_empty() { "Outros" } else { canal.grupo.as_str() };
                // Todo group-title original permanece visível na coleção,
                // inclusive quando seu nome coincide com uma pasta padrão.
                *contagens.entry(grupo.to_string()).or_default() += 1;
            }
        }
        let mut pastas: Vec<_> = contagens.into_iter().collect();
        pastas.sort_by(|a, b| a.0.to_lowercase().cmp(&b.0.to_lowercase()));
        pastas
    }

    pub fn filtrar(&self, pasta: &str, busca: &str) -> Vec<usize> {
        let termo = normalizar_busca(busca.trim());
        self.canais.iter().enumerate().filter_map(|(i, c)| {
            let grupo = if c.grupo.trim().is_empty() { "Outros" } else { &c.grupo };
            let categoria = categoria_padrao(grupo);
            let pertence_a_filmes = c.tipo == TipoConteudo::Filme;
            let pertence_a_series = c.tipo == TipoConteudo::Episodio;
            let midia_sem_classificacao = c.tipo == TipoConteudo::MidiaNaoClassificada;
            let e_midia = c.tipo.e_midia();
            let pasta_ok = match pasta {
                "Todos os canais" => c.tipo == TipoConteudo::Canal,
                "Filmes" => pertence_a_filmes || midia_sem_classificacao,
                "Séries" => pertence_a_series || midia_sem_classificacao,
                "Filmes e Séries" => e_midia,
                _ => grupo == pasta || (
                    c.tipo == TipoConteudo::Canal
                        && categoria == Some(pasta)
                        && !matches!(pasta, "Filmes" | "Séries" | "Filmes e Séries")
                ),
            };
            let busca_ok = termo.is_empty() || c.texto_busca.contains(&termo);
            (pasta_ok && busca_ok).then_some(i)
        }).collect()
    }
}

fn classificar_conteudo(
    nome: &str,
    grupo: &str,
    url: &str,
    atributos: &std::collections::HashMap<String, String>,
) -> TipoConteudo {
    // Metadados declarados pelo provedor têm precedência sobre heurísticas.
    for chave in ["tvg-type", "type", "content-type"] {
        if let Some(valor) = atributos.get(chave) {
            let valor = normalizar_busca(valor);
            if ["live", "channel", "tv", "live_tv"].contains(&valor.as_str()) {
                return TipoConteudo::Canal;
            }
            if ["movie", "film", "vod_movie"].contains(&valor.as_str()) {
                return TipoConteudo::Filme;
            }
            if ["series", "serie", "episode", "tv_show", "show"].contains(&valor.as_str()) {
                return TipoConteudo::Episodio;
            }
            if ["vod", "video_on_demand", "on_demand"].contains(&valor.as_str()) {
                return TipoConteudo::MidiaNaoClassificada;
            }
        }
    }

    let caminho = url.split(|ch| ch == '?' || ch == '#').next().unwrap_or(url).to_lowercase();
    let segmentos: Vec<&str> = caminho.split('/').collect();
    if segmentos.iter().any(|p| *p == "live" || *p == "channel" || *p == "channels" || *p == "tv") {
        return TipoConteudo::Canal;
    }
    if segmentos.iter().any(|p| *p == "movie" || *p == "movies" || *p == "film" || *p == "films") {
        return TipoConteudo::Filme;
    }
    if segmentos.iter().any(|p| *p == "series" || *p == "serie" || *p == "episodes" || *p == "episode") {
        return TipoConteudo::Episodio;
    }

    if titulo_indica_episodio(nome) {
        return TipoConteudo::Episodio;
    }

    let grupo_normalizado = normalizar_busca(grupo);
    let grupo_filmes = grupo_normalizado.contains("filme") || grupo_normalizado.contains("film")
        || grupo_normalizado.contains("cinema") || grupo_normalizado.contains("movie");
    let grupo_series = grupo_normalizado.contains("serie") || grupo_normalizado.contains("tv show")
        || grupo_normalizado.contains("episode") || grupo_normalizado.contains("season");
    if grupo_filmes && !grupo_series { return TipoConteudo::Filme; }
    if grupo_series && !grupo_filmes { return TipoConteudo::Episodio; }
    if grupo_filmes && grupo_series { return TipoConteudo::MidiaNaoClassificada; }

    if grupo_normalizado == "vod" || grupo_normalizado.contains("vod ")
        || grupo_normalizado.contains("video on demand") || grupo_normalizado.contains("on demand")
        || grupo_normalizado == "acervo"
    {
        return TipoConteudo::MidiaNaoClassificada;
    }

    TipoConteudo::Canal
}

/// Reconhece padrões comuns como S01E02, S1E2, 1x02 e Temporada 1 Episódio 2.
fn titulo_indica_episodio(titulo: &str) -> bool {
    let texto = normalizar_busca(titulo);
    if (texto.contains("temporada") || texto.contains("season"))
        && (texto.contains("episodio") || texto.contains("episode") || texto.contains(" ep"))
    {
        return true;
    }

    let bytes = texto.as_bytes();
    for inicio in 0..bytes.len() {
        if bytes[inicio] == b's' {
            let Some(fim_temporada) = ler_digitos(bytes, inicio + 1, 1, 3) else { continue; };
            if bytes.get(fim_temporada) != Some(&b'e') { continue; }
            if ler_digitos(bytes, fim_temporada + 1, 1, 3).is_some() { return true; }
        }
        if bytes[inicio].is_ascii_digit() {
            let Some(fim_temporada) = ler_digitos(bytes, inicio, 1, 3) else { continue; };
            if bytes.get(fim_temporada) == Some(&b'x')
                && ler_digitos(bytes, fim_temporada + 1, 1, 3).is_some()
            {
                return true;
            }
        }
    }
    false
}

fn ler_digitos(bytes: &[u8], inicio: usize, minimo: usize, maximo: usize) -> Option<usize> {
    let mut fim = inicio;
    while fim < bytes.len() && fim - inicio < maximo && bytes[fim].is_ascii_digit() {
        fim += 1;
    }
    (fim - inicio >= minimo).then_some(fim)
}

/// Normaliza acentos comuns do português e caixa para tornar a busca tolerante.
pub fn normalizar_busca(texto: &str) -> String {
    texto.to_lowercase().chars().map(|caractere| match caractere {
        'á' | 'à' | 'â' | 'ã' | 'ä' | 'å' => 'a',
        'ç' => 'c',
        'é' | 'è' | 'ê' | 'ë' => 'e',
        'í' | 'ì' | 'î' | 'ï' => 'i',
        'ñ' => 'n',
        'ó' | 'ò' | 'ô' | 'õ' | 'ö' => 'o',
        'ú' | 'ù' | 'û' | 'ü' => 'u',
        'ý' | 'ÿ' => 'y',
        _ => caractere,
    }).collect()
}

/// Confere a tag inicial sem diferenciar maiúsculas/minúsculas.
trait StartsWithTag {
    fn starts_with_tag(&self, tag: &str) -> bool;
}

impl StartsWithTag for str {
    fn starts_with_tag(&self, tag: &str) -> bool {
        valor_tag(self, tag).is_some()
    }
}

fn valor_tag<'a>(line: &'a str, tag: &str) -> Option<&'a str> {
    let (prefixo, valor) = line.split_once(':')?;
    prefixo.eq_ignore_ascii_case(tag).then_some(valor)
}

fn parece_url_de_stream(line: &str) -> bool {
    let Some((esquema, destino)) = line.split_once("://") else { return false; };
    !esquema.is_empty() && !destino.trim().is_empty()
}

fn nome_de_url(url: &str) -> Option<String> {
    let sem_query = url.split(|c| c == '?' || c == '#').next().unwrap_or(url);
    let ultimo = sem_query.trim_end_matches('/').rsplit('/').next()?.trim();
    if ultimo.is_empty() { return None; }
    let nome = ultimo.rsplit_once('.').map(|(base, _)| base).unwrap_or(ultimo);
    (!nome.is_empty()).then(|| nome.replace('_', " ").replace('-', " "))
}

/// Divide a linha EXTINF na primeira vírgula que esteja fora de aspas.
fn nome_extinf(info: &str) -> String {
    let mut em_aspas = false;
    for (indice, caractere) in info.char_indices() {
        if caractere == '"' {
            em_aspas = !em_aspas;
        } else if caractere == ',' && !em_aspas {
            return info[indice + caractere.len_utf8()..].trim().to_string();
        }
    }
    String::new()
}

/// Lê atributos key=value com valores entre aspas ou sem aspas.
fn atributos_extinf(info: &str) -> std::collections::HashMap<String, String> {
    let mut resultado = std::collections::HashMap::new();
    let bytes = info.as_bytes();
    let mut i = 0;

    while i < bytes.len() {
        while i < bytes.len() && (bytes[i].is_ascii_whitespace() || bytes[i] == b'#' || bytes[i] == b':') {
            i += 1;
        }

        let inicio_chave = i;
        while i < bytes.len() && (bytes[i].is_ascii_alphanumeric() || bytes[i] == b'-' || bytes[i] == b'_') {
            i += 1;
        }
        if inicio_chave == i {
            i += 1;
            continue;
        }
        let chave = String::from_utf8_lossy(&bytes[inicio_chave..i]).to_ascii_lowercase();

        while i < bytes.len() && bytes[i].is_ascii_whitespace() {
            i += 1;
        }
        if i >= bytes.len() || bytes[i] != b'=' {
            continue;
        }
        i += 1;
        while i < bytes.len() && bytes[i].is_ascii_whitespace() {
            i += 1;
        }

        let valor = if i < bytes.len() && bytes[i] == b'"' {
            i += 1;
            let inicio_valor = i;
            while i < bytes.len() && bytes[i] != b'"' {
                i += 1;
            }
            let valor = String::from_utf8_lossy(&bytes[inicio_valor..i]).to_string();
            if i < bytes.len() {
                i += 1;
            }
            valor
        } else {
            let inicio_valor = i;
            while i < bytes.len() && !bytes[i].is_ascii_whitespace() && bytes[i] != b',' {
                i += 1;
            }
            String::from_utf8_lossy(&bytes[inicio_valor..i]).to_string()
        };

        if !valor.is_empty() {
            resultado.insert(chave, valor);
        }
    }

    resultado
}

/// Classificação auxiliar para as pastas principais. O grupo original continua
/// disponível como pasta independente, então nenhum agrupamento apaga a origem.
fn categoria_padrao(grupo: &str) -> Option<&'static str> {
    let g = grupo.to_lowercase();
    let tem_filmes = g.contains("filme") || g.contains("film") || g.contains("cinema") || g.contains("movie");
    let tem_series = g.contains("série") || g.contains("serie") || g.contains("series")
        || g.contains("tv show") || g.contains("episode") || g.contains("season");

    if g.contains("tv aberta") || g.contains("abertos") || g.contains("aberta") { Some("TV Aberta") }
    else if tem_filmes && tem_series { Some("Filmes e Séries") }
    else if tem_series { Some("Séries") }
    else if tem_filmes { Some("Filmes") }
    else if g.contains("esporte") || g.contains("sport") || g.contains("futebol") { Some("Esportes") }
    else if g.contains("notícia") || g.contains("noticia") || g.contains("news") { Some("Notícias") }
    else if g.contains("infantil") || g.contains("kids") || g.contains("criança") { Some("Infantil") }
    else if g.contains("document") { Some("Documentários") }
    else if g.contains("pluto") { Some("Pluto TV") }
    else if g.contains("24 horas") || g.contains("24h") { Some("24 Horas") }
    else if g.contains("variedade") || g.contains("variety") { Some("Variedades") }
    else if g.contains("adult") { Some("Adulto") }
    else { None }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normaliza_busca_sem_diferenciar_acentos_ou_caixa() {
        assert_eq!(normalizar_busca("SÃO LUÍS"), "sao luis");
        assert_eq!(normalizar_busca("ação e séries"), "acao e series");
        assert_eq!(normalizar_busca("Coração"), "coracao");
    }

    #[test]
    fn prepara_indice_de_busca_sem_alterar_nome_e_grupo_exibidos() {
        let catalogo = Catalogo::from_m3u(
            "#EXTM3U\n#EXTINF:-1 group-title=\"Notícias\",TV São Luís\nhttps://a.invalid/tv\n"
        );
        assert_eq!(catalogo.canais[0].nome, "TV São Luís");
        assert_eq!(catalogo.canais[0].grupo, "Notícias");
        assert!(catalogo.canais[0].texto_busca.contains("sao luis"));
        assert_eq!(catalogo.filtrar("Todos os canais", "SÃO LUÍS").len(), 1);
        assert_eq!(catalogo.filtrar("Todos os canais", "sao luis").len(), 1);
    }

    #[test]
    fn classifica_vod_xtream_pelo_caminho_mesmo_com_grupo_generico() {
        let m3u = "#EXTM3U\n#EXTINF:-1 group-title=\"VOD\",Film Example\nhttps://iptv.invalid/movie/user/pass/123.mp4\n#EXTINF:-1 group-title=\"VOD\",Show Example S01E02\nhttps://iptv.invalid/series/user/pass/456.mkv\n#EXTINF:-1 group-title=\"Esportes\",Canal ao vivo\nhttps://iptv.invalid/live/user/pass/789.ts\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.canais[0].tipo, TipoConteudo::Filme);
        assert_eq!(catalogo.canais[1].tipo, TipoConteudo::Episodio);
        assert_eq!(catalogo.canais[2].tipo, TipoConteudo::Canal);
        assert_eq!(catalogo.filtrar("Filmes", "").len(), 1);
        assert_eq!(catalogo.filtrar("Séries", "").len(), 1);
        assert_eq!(catalogo.filtrar("Filmes e Séries", "").len(), 2);
        assert_eq!(catalogo.filtrar("Todos os canais", "").len(), 1);
        assert_eq!(catalogo.filtrar("VOD", "").len(), 2);
        let pastas = catalogo.pastas();
        assert_eq!(pastas.iter().find(|(nome, _)| nome == "Filmes").unwrap().1, 1);
        assert_eq!(pastas.iter().find(|(nome, _)| nome == "Séries").unwrap().1, 1);
        assert_eq!(pastas.iter().find(|(nome, _)| nome == "Filmes e Séries").unwrap().1, 2);
    }

    #[test]
    fn caminho_live_tem_precedencia_sobre_nome_de_grupo_de_filmes() {
        let m3u = "#EXTM3U\n#EXTINF:-1 group-title=\"Movies\",Canal de cinema ao vivo\nhttps://iptv.invalid/live/user/pass/789.ts\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.canais[0].tipo, TipoConteudo::Canal);
        assert_eq!(catalogo.filtrar("Todos os canais", "").len(), 1);
        assert_eq!(catalogo.filtrar("Filmes", "").len(), 0);
    }

    #[test]
    fn classifica_midias_por_metadado_e_padrao_de_episodio() {
        let m3u = "#EXTM3U\n#EXTINF:-1 tvg-type=\"movie\" group-title=\"Outros\",Movie by metadata\nhttps://iptv.invalid/stream/1\n#EXTINF:-1 group-title=\"Acervo\",Minha Série Temporada 2 Episódio 3\nhttps://iptv.invalid/stream/2\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.canais[0].tipo, TipoConteudo::Filme);
        assert_eq!(catalogo.canais[1].tipo, TipoConteudo::Episodio);
        assert_eq!(catalogo.filtrar("Filmes", "").len(), 1);
        assert_eq!(catalogo.filtrar("Séries", "").len(), 1);
        assert_eq!(catalogo.filtrar("Filmes e Séries", "").len(), 2);
    }

    #[test]
    fn cache_antigo_sem_tipo_e_lido_como_canal_ao_vivo() {
        let antigo = r#"{
            "nome":"Canal legado",
            "grupo":"TV Aberta",
            "logo":null,
            "url":"https://tv.invalid/live",
            "texto_busca":"canal legado tv aberta"
        }"#;
        let canal: Canal = serde_json::from_str(antigo).expect("cache legado deve ser compatível");
        assert_eq!(canal.tipo, TipoConteudo::Canal);
    }

    #[test]
    fn importa_todos_os_canais_sem_limite_e_preserva_grupos() {
        let mut m3u = String::from("#EXTM3U\n");
        for i in 0..350 {
            m3u.push_str(&format!("#EXTINF:-1 group-title=\"Pasta {}\",Canal {}\nhttps://exemplo.invalid/{i}.m3u8\n", i % 7, i));
        }
        let catalogo = Catalogo::from_m3u(&m3u);
        assert_eq!(catalogo.canais.len(), 350);
        assert_eq!(catalogo.pastas().iter().filter(|(n, _)| n.starts_with("Pasta ")).count(), 7);
        assert_eq!(catalogo.filtrar("Todos os canais", "").len(), 350);
    }

    #[test]
    fn grupos_originais_e_pastas_padrao_coexistem() {
        let m3u = "#EXTM3U\n#EXTINF:-1 group-title=\"BR | TV ABERTA\",Band\nhttps://a.invalid/band\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.filtrar("TV Aberta", "").len(), 1);
        assert_eq!(catalogo.filtrar("BR | TV ABERTA", "").len(), 1);
        assert_eq!(catalogo.canais[0].grupo, "BR | TV ABERTA");
    }

    #[test]
    fn canais_sem_grupo_e_duplicados_sao_preservados() {
        let m3u = "#EXTM3U\n#EXTINF:-1,Canal X\nhttps://a.invalid/x\n#EXTINF:-1,Canal X\nhttps://b.invalid/x\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.canais.len(), 2);
        assert_eq!(catalogo.canais[0].grupo, "Outros");
        assert_eq!(catalogo.canais[1].grupo, "Outros");
    }

    #[test]
    fn respeita_virgulas_no_nome_e_atributos_com_espacos() {
        let m3u = "#EXTM3U\n#EXTINF:-1 tvg-name=\"Nome alternativo\" tvg-logo=\"https://img.invalid/a b.png\" group-title=\"Filmes, Brasil\",Canal, edição especial\nhttps://video.invalid/a.m3u8\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.canais[0].nome, "Canal, edição especial");
        assert_eq!(catalogo.canais[0].grupo, "Filmes, Brasil");
        assert_eq!(catalogo.canais[0].logo.as_deref(), Some("https://img.invalid/a b.png"));
    }

    #[test]
    fn mantem_ordem_das_pastas_padrao_e_contagem_agregada() {
        let m3u = "#EXTM3U\n#EXTINF:-1 group-title=\"Filmes\",Filme A\nhttps://a.invalid/filme\n#EXTINF:-1 group-title=\"Séries\",Série B\nhttps://a.invalid/serie\n";
        let catalogo = Catalogo::from_m3u(m3u);
        let pastas = catalogo.pastas();
        let nomes: Vec<_> = pastas.iter().map(|(nome, _)| nome.as_str()).collect();
        assert_eq!(nomes[0], "TV Aberta");
        assert_eq!(nomes[1], "Filmes e Séries");
        assert_eq!(nomes[2], "Filmes");
        assert_eq!(nomes[3], "Séries");
        assert_eq!(pastas[1].1, 2);
        assert_eq!(pastas[2].1, 1);
        assert_eq!(pastas[3].1, 1);
    }

    #[test]
    fn separa_filmes_e_series_sem_perder_a_pasta_conjunta() {
        let m3u = "#EXTM3U\n#EXTINF:-1 group-title=\"Filmes | Ação\",Filme A\nhttps://a.invalid/filme\n#EXTINF:-1 group-title=\"Séries | Drama\",Série B\nhttps://a.invalid/serie\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.filtrar("Filmes", "").len(), 1);
        assert_eq!(catalogo.filtrar("Séries", "").len(), 1);
        assert_eq!(catalogo.filtrar("Filmes e Séries", "").len(), 2);
    }

    #[test]
    fn aceita_tags_sem_diferenciar_maiusculas_e_minusculas() {
        let m3u = "#extm3u\n#extinf:-1 tvg-name=\"Canal de teste\"\n#extgrp:Notícias locais\nhttps://video.invalid/teste\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.canais.len(), 1);
        assert_eq!(catalogo.canais[0].nome, "Canal de teste");
        assert_eq!(catalogo.canais[0].grupo, "Notícias locais");
    }

    #[test]
    fn nao_descarta_url_de_stream_sem_extinf() {
        let m3u = "#EXTM3U\nhttps://cdn.invalid/meu_canal.m3u8?token=abc\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.canais.len(), 1);
        assert_eq!(catalogo.canais[0].nome, "meu canal");
        assert_eq!(catalogo.canais[0].grupo, "Outros");
    }

    #[test]
    fn extgrp_antes_de_extinf_tambem_e_preservado() {
        let m3u = "#EXTM3U\n#EXTGRP:Notícias locais\n#EXTINF:-1 tvg-name=\"Canal de teste\"\nhttps://video.invalid/teste\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.canais.len(), 1);
        assert_eq!(catalogo.canais[0].grupo, "Notícias locais");
    }
    #[test]
    fn reconhece_variantes_de_filmes_e_series_em_ingles() {
        let m3u = "#EXTM3U\n\
#EXTINF:-1 group-title=\"Films | Action\",Film One\n\
https://a.invalid/film\n\
#EXTINF:-1 group-title=\"TV Shows | Drama\",Show One\n\
https://a.invalid/show\n\
#EXTINF:-1 group-title=\"Movies and TV Shows\",Mixed One\n\
https://a.invalid/mixed\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.filtrar("Filmes", "").len(), 2);
        assert_eq!(catalogo.filtrar("Séries", "").len(), 2);
        assert_eq!(catalogo.filtrar("Filmes e Séries", "").len(), 3);
    }

    #[test]
    fn grupo_com_filmes_e_series_entra_nas_duas_pastas() {
        let m3u = "#EXTM3U\n#EXTINF:-1 group-title=\"Filmes e Séries\",Coleção\nhttps://video.invalid/colecao\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.filtrar("Filmes", "").len(), 1);
        assert_eq!(catalogo.filtrar("Séries", "").len(), 1);
        assert_eq!(catalogo.filtrar("Filmes e Séries", "").len(), 1);
        let pastas = catalogo.pastas();
        assert_eq!(pastas.iter().find(|(nome, _)| nome == "Filmes").unwrap().1, 1);
        assert_eq!(pastas.iter().find(|(nome, _)| nome == "Séries").unwrap().1, 1);
        assert_eq!(pastas.iter().find(|(nome, _)| nome == "Filmes e Séries").unwrap().1, 1);
        assert_eq!(catalogo.pastas_de_midia("Filmes").iter().map(|(_, n)| n).sum::<usize>(), 1);
        assert_eq!(catalogo.pastas_de_midia("Séries").iter().map(|(_, n)| n).sum::<usize>(), 1);
    }
    #[test]
    fn disponibiliza_pastas_originais_dentro_de_filmes_e_series() {
        let m3u = concat!(
            "#EXTM3U\n",
            "#EXTINF:-1 group-title=\"Filmes | Ação\",Filme A\n",
            "https://a.invalid/filme\n",
            "#EXTINF:-1 group-title=\"Séries | Drama\",Série B\n",
            "https://a.invalid/serie\n",
            "#EXTINF:-1 group-title=\"Filmes e Séries | Coleção\",Misto\n",
            "https://a.invalid/misto\n",
        );
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.canais.iter().map(|canal| canal.tipo).collect::<Vec<_>>(), vec![
            TipoConteudo::Filme,
            TipoConteudo::Episodio,
            TipoConteudo::MidiaNaoClassificada,
        ]);
        let filmes = catalogo.pastas_de_midia("Filmes");
        let series = catalogo.pastas_de_midia("Séries");
        let combinado = catalogo.pastas_de_midia("Filmes e Séries");
        assert_eq!(filmes.iter().map(|(_, n)| n).sum::<usize>(), 2);
        assert_eq!(series.iter().map(|(_, n)| n).sum::<usize>(), 2);
        assert_eq!(combinado.iter().map(|(_, n)| n).sum::<usize>(), 3);
        assert!(filmes.iter().any(|(nome, _)| nome == "Filmes | Ação"));
        assert!(series.iter().any(|(nome, _)| nome == "Séries | Drama"));
    }

    #[test]
    fn reconstrui_indice_de_busca_ao_carregar_canais_persistidos() {
        let original = Catalogo::from_m3u("#EXTM3U\n#EXTINF:-1 group-title=\"Filmes\",Coração\nhttps://a.invalid/coracao\n");
        let mut canais = original.canais.as_ref().clone();
        canais[0].texto_busca = "texto antigo".into();
        let restaurado = Catalogo::from_canais(canais);
        assert_eq!(restaurado.filtrar("Filmes", "coracao").len(), 1);
    }

    #[test]
    fn combina_catalogos_sem_alterar_origem_ou_descartar_duplicados() {
        let origem = Catalogo::from_m3u(
            "#EXTM3U\n#EXTINF:-1 group-title=\"Origem\",Canal\nhttps://a.invalid/1\n"
        );
        let novos = Catalogo::from_m3u(
            "#EXTM3U\n#EXTINF:-1 group-title=\"Origem\",Canal\nhttps://a.invalid/2\n"
        );

        let combinado = origem.combinado_com(&novos);
        assert_eq!(origem.canais.len(), 1);
        assert_eq!(novos.canais.len(), 1);
        assert_eq!(combinado.canais.len(), 2);
        assert_ne!(combinado.canais[0].url, combinado.canais[1].url);
        assert_eq!(combinado.filtrar("Origem", "").len(), 2);
    }

    #[test]
    fn aceita_extgrp_e_tvg_name_quando_nome_de_exibicao_falta() {
        let m3u = "#EXTM3U\n#EXTINF:-1 tvg-name=\"Canal de teste\"\n#EXTGRP:Notícias locais\nhttps://video.invalid/teste\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.canais[0].nome, "Canal de teste");
        assert_eq!(catalogo.canais[0].grupo, "Notícias locais");
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Canal {
    pub nome: String,
    pub grupo: String,
    pub logo: Option<String>,
    pub url: String,
    pub texto_busca: String,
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

                let texto_busca = format!("{} {}", normalizar_busca(&nome), normalizar_busca(&grupo));
                canais.push(Canal {
                    nome,
                    grupo,
                    logo,
                    url: line.to_string(),
                    texto_busca,
                });
            } else if parece_url_de_stream(line) {
                // Algumas listas entregam URLs sem EXTINF. Preservamos esses itens
                // em vez de descartá-los silenciosamente.
                let nome = nome_de_url(line).unwrap_or_else(|| format!("Canal sem nome {}", canais.len() + 1));
                let grupo = grupo_extgrp.take().unwrap_or_else(|| "Outros".into());
                let texto_busca = format!("{} {}", normalizar_busca(&nome), normalizar_busca(&grupo));
                canais.push(Canal {
                    nome,
                    grupo,
                    logo: None,
                    url: line.to_string(),
                    texto_busca,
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
            *contagens.entry(grupo.into()).or_default() += 1;

            if let Some(padrao) = categoria_padrao(grupo) {
                if padrao != grupo {
                    *contagens.entry(padrao.into()).or_default() += 1;
                }
                if padrao == "Filmes" || padrao == "Séries" {
                    *contagens.entry("Filmes e Séries".into()).or_default() += 1;
                } else if padrao == "Filmes e Séries" {
                    *contagens.entry("Filmes".into()).or_default() += 1;
                    *contagens.entry("Séries".into()).or_default() += 1;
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
                if !PASTAS_PADRAO.contains(&grupo) {
                    *contagens.entry(grupo.to_string()).or_default() += 1;
                }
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
            let texto_grupo = grupo.to_lowercase();
            let pertence_a_filmes = texto_grupo.contains("filme") || texto_grupo.contains("film")
                || texto_grupo.contains("cinema") || texto_grupo.contains("movie");
            let pertence_a_series = texto_grupo.contains("série") || texto_grupo.contains("serie")
                || texto_grupo.contains("tv show") || texto_grupo.contains("episode") || texto_grupo.contains("season");
            let pasta_ok = pasta == "Todos os canais"
                || grupo == pasta
                || categoria == Some(pasta)
                || (pasta == "Filmes" && pertence_a_filmes)
                || (pasta == "Séries" && pertence_a_series)
                || (pasta == "Filmes e Séries" && (pertence_a_filmes || pertence_a_series));
            let busca_ok = termo.is_empty() || c.texto_busca.contains(&termo);
            (pasta_ok && busca_ok).then_some(i)
        }).collect()
    }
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
    }
    #[test]
    fn disponibiliza_pastas_originais_dentro_de_filmes_e_series() {
        let m3u = "#EXTM3U\n\\
#EXTINF:-1 group-title=\"Filmes | Ação\",Filme A\n\\
https://a.invalid/filme\n\\
#EXTINF:-1 group-title=\"Séries | Drama\",Série B\n\\
https://a.invalid/serie\n\\
#EXTINF:-1 group-title=\"Filmes e Séries | Coleção\",Misto\n\\
https://a.invalid/misto\n";
        let catalogo = Catalogo::from_m3u(m3u);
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

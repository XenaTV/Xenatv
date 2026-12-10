#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Canal {
    pub nome: String,
    pub grupo: String,
    pub logo: Option<String>,
    pub url: String,
}

#[derive(Clone, Debug, Default)]
pub struct Catalogo {
    pub canais: Vec<Canal>,
}

const PASTAS_PADRAO: [&str; 10] = [
    "TV Aberta", "Filmes e Séries", "Esportes", "Notícias", "Infantil",
    "Documentários", "Pluto TV", "24 Horas", "Variedades", "Adulto",
];

impl Catalogo {
    pub fn from_m3u(texto: &str) -> Self {
        let mut canais = Vec::new();
        let mut meta: Option<String> = None;
        for raw in texto.lines() {
            let line = raw.trim();
            if line.is_empty() { continue; }
            if line.starts_with("#EXTINF:") {
                meta = Some(line.to_string());
                continue;
            }
            if line.starts_with('#') { continue; }
            if let Some(info) = meta.take() {
                let nome = info.rsplit_once(',').map(|(_, n)| n.trim()).filter(|n| !n.is_empty()).unwrap_or("Canal sem nome");
                let grupo = atributo(&info, "group-title").unwrap_or_else(|| "Outros".into());
                let logo = atributo(&info, "tvg-logo");
                canais.push(Canal { nome: nome.into(), grupo, logo, url: line.into() });
            }
        }
        Self { canais }
    }

    /// Pastas padrão do produto mais todas as categorias originais encontradas.
    /// Os grupos de origem nunca são descartados nem renomeados.
    pub fn pastas(&self) -> Vec<(String, usize)> {
        let mut grupos = std::collections::BTreeMap::<String, usize>::new();
        for nome in PASTAS_PADRAO { grupos.insert(nome.into(), 0); }
        for canal in &self.canais {
            let grupo = if canal.grupo.trim().is_empty() { "Outros" } else { &canal.grupo };
            *grupos.entry(grupo.into()).or_default() += 1;
            if let Some(padrao) = categoria_padrao(grupo) {
                if padrao != grupo {
                    *grupos.entry(padrao.into()).or_default() += 1;
                }
            }
        }
        grupos.into_iter().collect()
    }

    pub fn filtrar(&self, pasta: &str, busca: &str) -> Vec<usize> {
        let termo = busca.trim().to_lowercase();
        self.canais.iter().enumerate().filter_map(|(i, c)| {
            let grupo = if c.grupo.trim().is_empty() { "Outros" } else { &c.grupo };
            let pasta_ok = pasta == "Todos os canais"
                || grupo == pasta
                || categoria_padrao(grupo) == Some(pasta);
            let busca_ok = termo.is_empty()
                || c.nome.to_lowercase().contains(&termo)
                || c.grupo.to_lowercase().contains(&termo);
            (pasta_ok && busca_ok).then_some(i)
        }).collect()
    }
}

/// Classificação auxiliar para as pastas principais. O grupo original continua
/// disponível como pasta independente, então nenhum agrupamento apaga a origem.
fn categoria_padrao(grupo: &str) -> Option<&'static str> {
    let g = grupo.to_lowercase();
    if g.contains("tv aberta") || g.contains("abertos") || g.contains("aberta") { Some("TV Aberta") }
    else if g.contains("filme") || g.contains("série") || g.contains("serie") || g.contains("cinema") { Some("Filmes e Séries") }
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

fn atributo(texto: &str, chave: &str) -> Option<String> {
    let marcador = format!("{chave}=\"");
    let inicio = texto.find(&marcador)? + marcador.len();
    let resto = &texto[inicio..];
    let fim = resto.find('"')?;
    let valor = resto[..fim].trim();
    (!valor.is_empty()).then(|| valor.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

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
}

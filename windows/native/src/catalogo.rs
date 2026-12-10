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

    pub fn pastas(&self) -> Vec<(String, usize)> {
        let mut grupos = std::collections::BTreeMap::<String, usize>::new();
        for canal in &self.canais {
            *grupos.entry(if canal.grupo.trim().is_empty() { "Outros".into() } else { canal.grupo.clone() }).or_default() += 1;
        }
        grupos.into_iter().collect()
    }

    pub fn filtrar(&self, pasta: &str, busca: &str) -> Vec<usize> {
        let termo = busca.trim().to_lowercase();
        self.canais.iter().enumerate().filter_map(|(i, c)| {
            let pasta_ok = pasta == "Todos os canais" || c.grupo == pasta || (pasta == "Outros" && c.grupo.trim().is_empty());
            let busca_ok = termo.is_empty() || c.nome.to_lowercase().contains(&termo) || c.grupo.to_lowercase().contains(&termo);
            (pasta_ok && busca_ok).then_some(i)
        }).collect()
    }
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
        assert_eq!(catalogo.pastas().len(), 7);
        assert_eq!(catalogo.filtrar("Todos os canais", "").len(), 350);
    }

    #[test]
    fn canais_sem_grupo_vai_para_outros_e_duplicados_sao_preservados() {
        let m3u = "#EXTM3U\n#EXTINF:-1,Canal X\nhttps://a.invalid/x\n#EXTINF:-1,Canal X\nhttps://b.invalid/x\n";
        let catalogo = Catalogo::from_m3u(m3u);
        assert_eq!(catalogo.canais.len(), 2);
        assert_eq!(catalogo.canais[0].grupo, "Outros");
        assert_eq!(catalogo.canais[1].grupo, "Outros");
    }
}

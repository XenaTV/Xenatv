use chrono::{DateTime, NaiveDateTime};
use flate2::read::MultiGzDecoder;
use crate::logos::ip_publico;
use quick_xml::{
    events::{BytesStart, Event},
    reader::Reader,
    XmlVersion,
};
use serde::{Deserialize, Serialize};
use std::{
    collections::HashMap,
    io::Read,
    net::ToSocketAddrs,
    time::Duration,
};

const MAX_XMLTV_BYTES: u64 = 128 * 1024 * 1024;
const MAX_CHANNELS: usize = 50_000;
const MAX_PROGRAMMES: usize = 300_000;
const MAX_TEXT_CHARS: usize = 8_000;

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
pub struct CanalGuia {
    pub id: String,
    pub nome: String,
    pub logo: Option<String>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct Programa {
    pub canal_id: String,
    pub titulo: String,
    pub descricao: Option<String>,
    pub categoria: Option<String>,
    pub inicio: i64,
    pub fim: i64,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
pub struct Guia {
    pub canais: HashMap<String, CanalGuia>,
    pub programas: HashMap<String, Vec<Programa>>,
    #[serde(default)]
    nomes_normalizados: HashMap<String, String>,
}

impl Guia {
    pub fn reconstruir_indices(&mut self) {
        self.nomes_normalizados.clear();
        for (id, canal) in &self.canais {
            let nome = normalizar_nome(&canal.nome);
            if !nome.is_empty() {
                self.nomes_normalizados.entry(nome).or_insert_with(|| id.clone());
            }
        }
        for lista in self.programas.values_mut() {
            lista.sort_by_key(|programa| programa.inicio);
        }
    }

    pub fn quantidade_programas(&self) -> usize {
        self.programas.values().map(Vec::len).sum()
    }

    pub fn atual_e_proximo<'a>(
        &'a self,
        tvg_id: Option<&str>,
        nome_canal: &str,
        agora: i64,
    ) -> Option<(&'a Programa, Option<&'a Programa>)> {
        let nome_normalizado = normalizar_nome(nome_canal);
        let id = tvg_id
            .filter(|id| self.programas.contains_key(*id))
            .or_else(|| self.nomes_normalizados.get(&nome_normalizado).map(String::as_str))?;
        let lista = self.programas.get(id)?;
        let indice = lista.partition_point(|programa| programa.inicio <= agora);
        let atual = indice.checked_sub(1).and_then(|i| lista.get(i))
            .filter(|programa| programa.inicio <= agora && programa.fim > agora)?;
        let proximo = lista.iter().skip(indice).find(|programa| programa.inicio >= atual.fim);
        Some((atual, proximo))
    }
}

fn normalizar_nome(nome: &str) -> String {
    nome.trim().to_lowercase()
        .chars()
        .map(|c| match c {
            'á'|'à'|'â'|'ã'|'ä' => 'a',
            'é'|'è'|'ê'|'ë' => 'e',
            'í'|'ì'|'î'|'ï' => 'i',
            'ó'|'ò'|'ô'|'õ'|'ö' => 'o',
            'ú'|'ù'|'û'|'ü' => 'u',
            'ç' => 'c',
            '&' => 'e',
            other => other,
        })
        .collect()
}

#[derive(Default)]
struct CanalEmLeitura {
    id: String,
    nome: String,
    logo: Option<String>,
}

#[derive(Default)]
struct ProgramaEmLeitura {
    canal_id: String,
    titulo: String,
    descricao: String,
    categoria: String,
    inicio: Option<i64>,
    fim: Option<i64>,
}

#[derive(Clone, Copy)]
enum CampoTexto {
    NomeCanal,
    Titulo,
    Descricao,
    Categoria,
}

fn atributo(elemento: &BytesStart<'_>, chave: &str) -> Option<String> {
    elemento.attributes().filter_map(Result::ok)
        .find(|attr| attr.key.as_ref() == chave)
        .and_then(|attr| attr.normalized_value(XmlVersion::Implicit1_0).ok().map(|valor| valor.into_owned()))
}

fn limitar_texto(valor: &mut String, novo: &str) {
    let restante = MAX_TEXT_CHARS.saturating_sub(valor.chars().count());
    if restante > 0 {
        valor.extend(novo.chars().take(restante));
    }
}

pub fn interpretar_timestamp_xmltv(valor: &str) -> Option<i64> {
    let valor = valor.trim();
    for formato in ["%Y%m%d%H%M%S %z", "%Y%m%d%H%M%S%z"] {
        if let Ok(data) = DateTime::parse_from_str(valor, formato) {
            return Some(data.timestamp());
        }
    }
    // Sem offset explícito, XMLTV é interpretado como UTC para não depender
    // silenciosamente do fuso configurado no computador.
    if valor.len() == 14 {
        return NaiveDateTime::parse_from_str(valor, "%Y%m%d%H%M%S")
            .ok().map(|data| data.and_utc().timestamp());
    }
    None
}

/// Analisa XMLTV sem executar DTD ou entidades externas. Limita arquivo,
/// campos, canais e programas para manter o consumo de memória previsível.
/// Aceita XMLTV UTF-8 normal ou gzip. O limite é aplicado ao conteúdo
/// comprimido e ao descomprimido para reduzir risco de gzip bomb.
pub fn parsear_xmltv_bytes(bytes: &[u8]) -> Result<Guia, String> {
    if bytes.len() as u64 > MAX_XMLTV_BYTES {
        return Err("O arquivo XMLTV comprimido ultrapassa o limite de 128 MB.".into());
    }

    let xml = if bytes.starts_with(&[0x1f, 0x8b]) {
        let mut decoder = MultiGzDecoder::new(bytes);
        let mut descomprimido = Vec::new();
        decoder.take(MAX_XMLTV_BYTES + 1)
            .read_to_end(&mut descomprimido)
            .map_err(|_| "Não foi possível descomprimir o XMLTV gzip.".to_string())?;
        if descomprimido.len() as u64 > MAX_XMLTV_BYTES {
            return Err("O XMLTV descomprimido ultrapassa o limite de 128 MB.".into());
        }
        descomprimido
    } else {
        bytes.to_vec()
    };

    let xml = String::from_utf8(xml)
        .map_err(|_| "O XMLTV recebido não está codificado em UTF-8.".to_string())?;
    parsear_xmltv(&xml)
}

pub fn parsear_xmltv(xml: &str) -> Result<Guia, String> {
    if xml.len() as u64 > MAX_XMLTV_BYTES {
        return Err("O arquivo XMLTV ultrapassa o limite de 128 MB.".into());
    }

    let mut leitor = Reader::from_str(xml);
    // Preserva espaços nas bordas de fragmentos separados por entidades/CDATA.
    leitor.config_mut().trim_text(false);

    let mut guia = Guia::default();
    let mut canal_atual: Option<CanalEmLeitura> = None;
    let mut programa_atual: Option<ProgramaEmLeitura> = None;
    let mut campo_atual: Option<CampoTexto> = None;
    let mut total_programas = 0usize;

    loop {
        match leitor.read_event() {
            Ok(Event::Start(elemento)) => match elemento.name().as_ref() {
                "channel" => {
                    if let Some(id) = atributo(&elemento, "id") {
                        canal_atual = Some(CanalEmLeitura { id, ..Default::default() });
                    }
                }
                "programme" => {
                    let canal_id = atributo(&elemento, "channel").unwrap_or_default();
                    let inicio = atributo(&elemento, "start").and_then(|valor| interpretar_timestamp_xmltv(&valor));
                    let fim = atributo(&elemento, "stop").and_then(|valor| interpretar_timestamp_xmltv(&valor));
                    programa_atual = Some(ProgramaEmLeitura {
                        canal_id, inicio, fim, ..Default::default()
                    });
                }
                "display-name" if canal_atual.is_some() => campo_atual = Some(CampoTexto::NomeCanal),
                "title" if programa_atual.is_some() => campo_atual = Some(CampoTexto::Titulo),
                "desc" if programa_atual.is_some() => campo_atual = Some(CampoTexto::Descricao),
                "category" if programa_atual.is_some() => campo_atual = Some(CampoTexto::Categoria),
                _ => {}
            },
            Ok(Event::Empty(elemento)) => {
                if elemento.name().as_ref() == "icon" {
                    if let Some(canal) = canal_atual.as_mut() {
                        canal.logo = atributo(&elemento, "src");
                    }
                }
            }
            Ok(Event::Text(texto)) => {
                if let Some(campo) = campo_atual {
                    let valor = texto.xml_content(XmlVersion::Implicit1_0).into_owned();
                    match campo {
                        CampoTexto::NomeCanal => if let Some(canal) = canal_atual.as_mut() { limitar_texto(&mut canal.nome, &valor); },
                        CampoTexto::Titulo => if let Some(programa) = programa_atual.as_mut() { limitar_texto(&mut programa.titulo, &valor); },
                        CampoTexto::Descricao => if let Some(programa) = programa_atual.as_mut() { limitar_texto(&mut programa.descricao, &valor); },
                        CampoTexto::Categoria => if let Some(programa) = programa_atual.as_mut() { limitar_texto(&mut programa.categoria, &valor); },
                    }
                }
            }
            Ok(Event::CData(texto)) => {
                if let Some(campo) = campo_atual {
                    let valor = texto.xml_content(XmlVersion::Implicit1_0).into_owned();
                    match campo {
                        CampoTexto::NomeCanal => if let Some(canal) = canal_atual.as_mut() { limitar_texto(&mut canal.nome, &valor); },
                        CampoTexto::Titulo => if let Some(programa) = programa_atual.as_mut() { limitar_texto(&mut programa.titulo, &valor); },
                        CampoTexto::Descricao => if let Some(programa) = programa_atual.as_mut() { limitar_texto(&mut programa.descricao, &valor); },
                        CampoTexto::Categoria => if let Some(programa) = programa_atual.as_mut() { limitar_texto(&mut programa.categoria, &valor); },
                    }
                }
            }
            Ok(Event::GeneralRef(referencia)) => {
                if let Some(campo) = campo_atual {
                    let valor = if let Some(caractere) = referencia.resolve_char_ref()
                        .map_err(|_| "O XMLTV contém uma referência numérica inválida.".to_string())?
                    {
                        caractere.to_string()
                    } else {
                        quick_xml::escape::resolve_xml_entity(referencia.as_ref())
                            .map(str::to_string)
                            .unwrap_or_else(|| format!("&{};", referencia.as_ref()))
                    };
                    match campo {
                        CampoTexto::NomeCanal => if let Some(canal) = canal_atual.as_mut() { limitar_texto(&mut canal.nome, &valor); },
                        CampoTexto::Titulo => if let Some(programa) = programa_atual.as_mut() { limitar_texto(&mut programa.titulo, &valor); },
                        CampoTexto::Descricao => if let Some(programa) = programa_atual.as_mut() { limitar_texto(&mut programa.descricao, &valor); },
                        CampoTexto::Categoria => if let Some(programa) = programa_atual.as_mut() { limitar_texto(&mut programa.categoria, &valor); },
                    }
                }
            }
            Ok(Event::End(elemento)) => match elemento.name().as_ref() {
                "display-name" | "title" | "desc" | "category" => campo_atual = None,
                "channel" => {
                    if let Some(mut canal) = canal_atual.take() {
                        if !canal.id.is_empty() {
                            if canal.nome.trim().is_empty() { canal.nome = canal.id.clone(); }
                            if guia.canais.len() < MAX_CHANNELS {
                                guia.canais.insert(canal.id.clone(), CanalGuia {
                                    id: canal.id, nome: canal.nome.trim().to_string(), logo: canal.logo,
                                });
                            }
                        }
                    }
                }
                "programme" => {
                    if let Some(programa) = programa_atual.take() {
                        if total_programas < MAX_PROGRAMMES
                            && !programa.canal_id.is_empty()
                            && !programa.titulo.trim().is_empty()
                            && programa.inicio.is_some()
                            && programa.fim.is_some()
                            && programa.inicio < programa.fim
                        {
                            let inicio = programa.inicio.unwrap();
                            let fim = programa.fim.unwrap();
                            guia.programas.entry(programa.canal_id.clone()).or_default().push(Programa {
                                canal_id: programa.canal_id,
                                titulo: programa.titulo.trim().to_string(),
                                descricao: (!programa.descricao.trim().is_empty()).then(|| programa.descricao.trim().to_string()),
                                categoria: (!programa.categoria.trim().is_empty()).then(|| programa.categoria.trim().to_string()),
                                inicio, fim,
                            });
                            total_programas += 1;
                        }
                    }
                }
                _ => {}
            },
            Ok(Event::Eof) => break,
            Ok(_) => {}
            Err(_) => return Err("O arquivo XMLTV está malformado ou usa uma entidade não permitida.".into()),
        }
    }

    if guia.canais.is_empty() && guia.programas.is_empty() {
        return Err("O XML foi lido, mas não contém canais nem programas XMLTV válidos.".into());
    }
    guia.reconstruir_indices();
    Ok(guia)
}


/// Baixa XMLTV de host público apenas, sem redirects/proxy e com limite de bytes.
pub fn baixar_xmltv(endereco: &str) -> Result<Guia, String> {
    let url = reqwest::Url::parse(endereco.trim())
        .map_err(|_| "O endereço XMLTV informado não é uma URL válida.".to_string())?;
    if !matches!(url.scheme(), "http" | "https")
        || url.host_str().is_none()
        || !url.username().is_empty()
        || url.password().is_some()
    {
        return Err("A fonte XMLTV precisa ser um endereço HTTP/HTTPS público, sem usuário ou senha embutidos.".into());
    }

    let host = url.host_str().unwrap_or_default();
    let porta = url.port_or_known_default().ok_or_else(|| "A fonte XMLTV não tem porta válida.".to_string())?;
    let enderecos: Vec<_> = (host, porta).to_socket_addrs()
        .map_err(|_| "Não foi possível resolver o servidor XMLTV.".to_string())?
        .collect();
    if enderecos.is_empty() || enderecos.iter().any(|endereco| !ip_publico(endereco.ip())) {
        return Err("A fonte XMLTV resolveu para uma rede privada ou endereço não permitido.".into());
    }

    let cliente = reqwest::blocking::Client::builder()
        .timeout(Duration::from_secs(45))
        .connect_timeout(Duration::from_secs(12))
        .no_proxy()
        .redirect(reqwest::redirect::Policy::none())
        .resolve_to_addrs(host, &enderecos)
        .user_agent("XenaTV-Windows-Native/0.1")
        .build()
        .map_err(|_| "Não foi possível preparar a conexão XMLTV.".to_string())?;

    let resposta = cliente.get(url).send()
        .map_err(|_| "Falha de rede ao baixar o XMLTV.".to_string())?;
    if !resposta.status().is_success() {
        return Err(format!("O servidor XMLTV respondeu com HTTP {}.", resposta.status().as_u16()));
    }
    if resposta.content_length().is_some_and(|tamanho| tamanho > MAX_XMLTV_BYTES) {
        return Err("O XMLTV ultrapassa o limite de 128 MB.".into());
    }
    let mut bytes = Vec::new();
    resposta.take(MAX_XMLTV_BYTES + 1).read_to_end(&mut bytes)
        .map_err(|_| "A transferência XMLTV foi interrompida.".to_string())?;
    if bytes.len() as u64 > MAX_XMLTV_BYTES {
        return Err("O XMLTV ultrapassa o limite de 128 MB.".into());
    }
    parsear_xmltv_bytes(&bytes)
}

#[cfg(test)]
mod tests {
    use std::net::IpAddr;
    use super::*;

    const XML: &str = r#"<?xml version="1.0" encoding="UTF-8"?>
<tv>
  <channel id="globo.br">
    <display-name>Globo &amp; Mirante</display-name>
    <icon src="https://images.example/logo.png"/>
  </channel>
  <programme start="20261210100000 -0300" stop="20261210110000 -0300" channel="globo.br">
    <title>Bom Dia &amp; Companhia</title>
    <desc>Notícias, clima &amp; esporte</desc>
    <category>News</category>
  </programme>
  <programme start="20261210110000 -0300" stop="20261210120000 -0300" channel="globo.br">
    <title>Jornal Local</title>
  </programme>
</tv>"#;

    #[test]
    fn parseia_canais_programas_e_entidades_xml() {
        let guia = parsear_xmltv(XML).unwrap();
        assert_eq!(guia.canais["globo.br"].nome, "Globo & Mirante");
        assert_eq!(guia.canais["globo.br"].logo.as_deref(), Some("https://images.example/logo.png"));
        assert_eq!(guia.programas["globo.br"].len(), 2);
        assert_eq!(guia.programas["globo.br"][0].titulo, "Bom Dia & Companhia");
        assert_eq!(guia.programas["globo.br"][0].descricao.as_deref(), Some("Notícias, clima & esporte"));
    }

    #[test]
    fn preserva_espacos_entidades_numericas_e_cdata_no_texto_xmltv() {
        let xml = r#"<tv>
<channel id="teste"><display-name>Canal &#38; <![CDATA[Mirante]]></display-name></channel>
<programme start="20261210100000 -0300" stop="20261210110000 -0300" channel="teste">
<title>Filme &#x2014; <![CDATA[Especial]]></title>
</programme>
</tv>"#;
        let guia = parsear_xmltv(xml).unwrap();
        assert_eq!(guia.canais["teste"].nome, "Canal & Mirante");
        assert_eq!(guia.programas["teste"][0].titulo, "Filme — Especial");
    }

    #[test]
    fn encontra_programa_atual_e_proximo_por_tvg_id_ou_nome() {
        let guia = parsear_xmltv(XML).unwrap();
        let agora = interpretar_timestamp_xmltv("20261210103000 -0300").unwrap();
        let (atual, proximo) = guia.atual_e_proximo(Some("globo.br"), "Outro nome", agora).unwrap();
        assert_eq!(atual.titulo, "Bom Dia & Companhia");
        assert_eq!(proximo.unwrap().titulo, "Jornal Local");

        let (atual, _) = guia.atual_e_proximo(None, "Globo e Mirante", agora).unwrap();
        assert_eq!(atual.titulo, "Bom Dia & Companhia");
    }

    #[test]
    fn interpreta_fusos_e_timestamp_sem_fuso_como_utc() {
        let com_fuso = interpretar_timestamp_xmltv("20261210100000 -0300").unwrap();
        let utc = interpretar_timestamp_xmltv("20261210130000 +0000").unwrap();
        assert_eq!(com_fuso, utc);
        assert_eq!(interpretar_timestamp_xmltv("20261210130000").unwrap(), utc);
        assert!(interpretar_timestamp_xmltv("data invalida").is_none());
    }

    #[test]
    fn rejeita_programas_sem_intervalo_valido_ou_titulo() {
        let xml = r#"<tv><programme start="20261210110000" stop="20261210100000" channel="x"><title>Inválido</title></programme></tv>"#;
        assert!(parsear_xmltv(xml).is_err());
    }

    #[test]
    fn le_xmltv_em_gzip_com_limite_de_descompressao() {
        use flate2::{write::GzEncoder, Compression};
        use std::io::Write;

        let mut encoder = GzEncoder::new(Vec::new(), Compression::default());
        encoder.write_all(XML.as_bytes()).unwrap();
        let comprimido = encoder.finish().unwrap();

        let guia = parsear_xmltv_bytes(&comprimido).unwrap();
        assert_eq!(guia.canais["globo.br"].nome, "Globo & Mirante");
        assert!(parsear_xmltv_bytes(b"gzip invalido").is_err());
    }

    #[test]
    fn rejeita_hosts_privados_no_download() {
        for ip in ["127.0.0.1", "10.0.0.2", "192.168.1.8", "::1", "fc00::1", "fe80::1"] {
            let ip: IpAddr = ip.parse().unwrap();
            assert!(!ip_publico(ip));
        }
    }
}

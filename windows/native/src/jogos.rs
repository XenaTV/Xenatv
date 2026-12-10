use chrono::{Duration as ChronoDuration, Local};
use reqwest::blocking::Client;
use serde::Deserialize;
use std::{io::Read, time::Duration};

const API_URL: &str = "https://api.football-data.org/v4/matches";
const LIMITE_RESPOSTA: u64 = 4 * 1024 * 1024;

#[derive(Clone, Debug, Deserialize)]
pub struct Partida {
    pub id: u64,
    #[serde(rename = "utcDate", default)]
    utc_date: String,
    #[serde(default)]
    status: String,
    #[serde(default)]
    minute: Option<u32>,
    #[serde(default)]
    matchday: Option<u32>,
    #[serde(default)]
    competition: Option<Competicao>,
    #[serde(rename = "homeTeam", default)]
    home_team: Equipe,
    #[serde(rename = "awayTeam", default)]
    away_team: Equipe,
    #[serde(default)]
    score: Option<Placar>,
}

#[derive(Clone, Debug, Default, Deserialize)]
struct Competicao {
    #[serde(default)]
    name: String,
    #[serde(default)]
    code: String,
}

#[derive(Clone, Debug, Default, Deserialize)]
struct Equipe {
    #[serde(default)]
    name: String,
    #[serde(rename = "shortName", default)]
    short_name: String,
}

#[derive(Clone, Debug, Default, Deserialize)]
struct Placar {
    #[serde(rename = "fullTime", default)]
    tempo_integral: Option<Gols>,
    #[serde(rename = "regularTime", default)]
    tempo_regulamentar: Option<Gols>,
}

#[derive(Clone, Debug, Default, Deserialize)]
struct Gols {
    home: Option<u32>,
    away: Option<u32>,
}

#[derive(Deserialize)]
struct RespostaApi {
    #[serde(default)]
    matches: Vec<Partida>,
}

impl Partida {
    pub fn horario_local(&self) -> String {
        chrono::DateTime::parse_from_rfc3339(&self.utc_date)
            .map(|data| data.with_timezone(&Local).format("%d/%m · %H:%M").to_string())
            .unwrap_or_else(|_| "Horário a confirmar".into())
    }

    pub fn status_resumido(&self) -> String {
        match self.status.as_str() {
            "SCHEDULED" | "TIMED" => "AGENDADO".into(),
            "LIVE" | "IN_PLAY" => self.minute.map(|minuto| format!("AO VIVO · {minuto}’")).unwrap_or_else(|| "AO VIVO".into()),
            "PAUSED" => "INTERVALO".into(),
            "FINISHED" => "ENCERRADO".into(),
            "POSTPONED" => "ADIADO".into(),
            "CANCELLED" => "CANCELADO".into(),
            "SUSPENDED" => "SUSPENSO".into(),
            "AWARDED" => "RESULTADO ATRIBUÍDO".into(),
            _ => self.status.to_uppercase(),
        }
    }

    pub fn competicao_nome(&self) -> String {
        self.competition.as_ref()
            .map(|competicao| {
                if competicao.name.is_empty() { competicao.code.clone() } else { competicao.name.clone() }
            })
            .filter(|nome| !nome.is_empty())
            .unwrap_or_else(|| "Competição".into())
    }

    pub fn mandante_nome(&self) -> String {
        if self.home_team.short_name.is_empty() { self.home_team.name.clone() }
        else { self.home_team.short_name.clone() }
    }

    pub fn visitante_nome(&self) -> String {
        if self.away_team.short_name.is_empty() { self.away_team.name.clone() }
        else { self.away_team.short_name.clone() }
    }

    pub fn placar_ou_vs(&self) -> String {
        let gols = self.score.as_ref()
            .and_then(|placar| placar.tempo_integral.as_ref().or(placar.tempo_regulamentar.as_ref()));
        match gols {
            Some(gols) => match (gols.home, gols.away) {
                (Some(mandante), Some(visitante)) => format!("{mandante} × {visitante}"),
                _ => "VS".into(),
            },
            None => "VS".into(),
        }
    }
}

pub fn validar_token(token: &str) -> Result<(), String> {
    let token = token.trim();
    if token.is_empty() {
        return Err("Informe uma chave pessoal da football-data.org.".into());
    }
    if token.len() > 512 || token.chars().any(char::is_whitespace) {
        return Err("A chave informada não parece válida; verifique o texto copiado.".into());
    }
    Ok(())
}

/// Consulta a agenda de hoje e dos próximos seis dias na zona local.
/// dateTo é exclusivo conforme a documentação da API.
pub fn buscar_proximas_partidas(token: &str) -> Result<Vec<Partida>, String> {
    validar_token(token)?;
    let hoje = Local::now().date_naive();
    let de = hoje.format("%Y-%m-%d").to_string();
    let ate = (hoje + ChronoDuration::days(7)).format("%Y-%m-%d").to_string();

    let cliente = Client::builder()
        .timeout(Duration::from_secs(18))
        .connect_timeout(Duration::from_secs(8))
        .redirect(reqwest::redirect::Policy::none())
        .no_proxy()
        .user_agent(concat!(env!("CARGO_PKG_NAME"), "/", env!("CARGO_PKG_VERSION")))
        .build()
        .map_err(|_| "Não foi possível preparar a conexão com football-data.org.".to_string())?;

    let resposta = cliente.get(API_URL)
        .header("X-Auth-Token", token.trim())
        .query(&[("dateFrom", de.as_str()), ("dateTo", ate.as_str()), ("limit", "100")])
        .send()
        .map_err(|_| "Falha de rede ao consultar football-data.org. Verifique a conexão e tente novamente.".to_string())?;

    let codigo = resposta.status().as_u16();
    if !resposta.status().is_success() {
        return Err(match codigo {
            401 => "football-data.org recusou a chave. Confira se ela está correta.".into(),
            403 => "A chave foi reconhecida, mas seu plano não tem acesso a uma ou mais competições solicitadas.".into(),
            429 => "Limite de consultas da API atingido. Aguarde antes de atualizar novamente.".into(),
            _ => format!("football-data.org respondeu com HTTP {codigo}."),
        });
    }

    if resposta.content_length().is_some_and(|tamanho| tamanho > LIMITE_RESPOSTA) {
        return Err("A resposta da agenda esportiva excedeu 4 MB.".into());
    }

    let mut bytes = Vec::new();
    resposta.take(LIMITE_RESPOSTA + 1)
        .read_to_end(&mut bytes)
        .map_err(|_| "A conexão foi interrompida durante a leitura da agenda.".to_string())?;
    if bytes.len() as u64 > LIMITE_RESPOSTA {
        return Err("A resposta da agenda esportiva excedeu 4 MB.".into());
    }

    let resposta: RespostaApi = serde_json::from_slice(&bytes)
        .map_err(|_| "A resposta de football-data.org não contém JSON válido de partidas.".to_string())?;
    let mut partidas = resposta.matches;
    partidas.sort_by_key(|partida| {
        chrono::DateTime::parse_from_rfc3339(&partida.utc_date)
            .map(|data| data.timestamp())
            .unwrap_or(i64::MAX)
    });
    Ok(partidas)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn valida_chaves_sem_expor_o_valor() {
        assert!(validar_token("abc123xyz").is_ok());
        assert!(validar_token("   ").is_err());
        assert!(validar_token("chave com espaço").is_err());
        assert!(validar_token(&"x".repeat(513)).is_err());
    }

    #[test]
    fn interpreta_partida_agendada_e_placar_final() {
        let json = r#"{
            "matches": [
                {
                    "id": 1,
                    "utcDate": "2026-12-10T20:00:00Z",
                    "status": "FINISHED",
                    "competition": {"name": "Brasileirão", "code": "BSA"},
                    "homeTeam": {"name": "Time da Casa", "shortName": "Casa"},
                    "awayTeam": {"name": "Time Visitante", "shortName": "Visitante"},
                    "score": {"fullTime": {"home": 2, "away": 1}}
                },
                {
                    "id": 2,
                    "utcDate": "2026-12-11T20:00:00Z",
                    "status": "SCHEDULED",
                    "homeTeam": {"name": "Mandante"},
                    "awayTeam": {"name": "Visitante"}
                }
            ]
        }"#;
        let resposta: RespostaApi = serde_json::from_str(json).unwrap();
        assert_eq!(resposta.matches.len(), 2);
        assert_eq!(resposta.matches[0].placar_ou_vs(), "2 × 1");
        assert_eq!(resposta.matches[0].status_resumido(), "ENCERRADO");
        assert_eq!(resposta.matches[0].competicao_nome(), "Brasileirão");
        assert_eq!(resposta.matches[1].placar_ou_vs(), "VS");
    }

    #[test]
    fn lida_com_status_ao_vivo_e_intervalo() {
        let mut partida: Partida = serde_json::from_str(r#"{
            "id": 3,
            "utcDate": "2026-12-10T20:00:00Z",
            "status": "IN_PLAY",
            "minute": 63,
            "homeTeam": {"name": "Casa"},
            "awayTeam": {"name": "Fora"}
        }"#).unwrap();
        assert_eq!(partida.status_resumido(), "AO VIVO · 63’");
        partida.status = "PAUSED".into();
        assert_eq!(partida.status_resumido(), "INTERVALO");
    }
}

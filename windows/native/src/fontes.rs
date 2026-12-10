use std::io::Read;
use std::time::Duration;

const TAMANHO_MAXIMO_LISTA: u64 = 128 * 1024 * 1024;

/// Baixa uma lista M3U/M3U8 pela rede sem bloquear a thread da interface.
/// O chamador deve executar esta função em uma thread de trabalho.
pub fn baixar_lista_m3u(endereco: &str) -> Result<String, String> {
    let url = reqwest::Url::parse(endereco.trim())
        .map_err(|_| "O endereço informado não é uma URL válida.".to_string())?;

    if !matches!(url.scheme(), "http" | "https") {
        return Err("A fonte precisa usar HTTP ou HTTPS.".into());
    }

    let cliente = reqwest::blocking::Client::builder()
        .timeout(Duration::from_secs(35))
        .connect_timeout(Duration::from_secs(12))
        .user_agent(concat!(env!("CARGO_PKG_NAME"), "/", env!("CARGO_PKG_VERSION")))
        .redirect(reqwest::redirect::Policy::limited(5))
        .build()
        .map_err(|_| "Não foi possível preparar a conexão segura.".to_string())?;

    let resposta = cliente.get(url).send()
        .map_err(|_| "Falha de rede ao acessar a fonte. Verifique a conexão e tente novamente.".to_string())?;
    if !resposta.status().is_success() {
        return Err(format!("O servidor respondeu com HTTP {}.", resposta.status().as_u16()));
    }

    if resposta.content_length().is_some_and(|tamanho| tamanho > TAMANHO_MAXIMO_LISTA) {
        return Err("A lista ultrapassa o limite de segurança de 128 MB.".into());
    }

    let mut bytes = Vec::new();
    resposta.take(TAMANHO_MAXIMO_LISTA + 1)
        .read_to_end(&mut bytes)
        .map_err(|_| "A conexão foi interrompida durante a leitura da lista.".to_string())?;

    if bytes.len() as u64 > TAMANHO_MAXIMO_LISTA {
        return Err("A lista ultrapassa o limite de segurança de 128 MB.".into());
    }

    let texto = String::from_utf8_lossy(&bytes).into_owned();
    let inicio = texto.trim_start_matches('\u{feff}').trim_start();
    let parece_m3u = inicio.starts_with("#EXTM3U")
        || texto.lines().any(|linha| linha.trim().starts_with("#EXTINF:") || linha.trim().starts_with("#extinf:"));

    if !parece_m3u {
        return Err("O conteúdo recebido não parece ser uma lista M3U/M3U8 válida.".into());
    }

    Ok(texto)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn aceita_somente_esquemas_http_e_https() {
        for (endereco, esperado) in [
            ("http://example.com/list.m3u", true),
            ("https://example.com/list.m3u", true),
            ("ftp://example.com/list.m3u", false),
            ("file:///tmp/list.m3u", false),
        ] {
            let url = reqwest::Url::parse(endereco).unwrap();
            assert_eq!(matches!(url.scheme(), "http" | "https"), esperado);
        }
    }
}

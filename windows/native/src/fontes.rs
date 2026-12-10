use std::io::Read;
use std::time::Duration;

const TAMANHO_MAXIMO_LISTA: u64 = 128 * 1024 * 1024;

/// Baixa uma lista M3U/M3U8 pela rede sem bloquear a thread da interface.
/// O chamador deve executar esta função em uma thread de trabalho.
fn validar_url_http(mut url: reqwest::Url) -> Result<reqwest::Url, String> {
    if !matches!(url.scheme(), "http" | "https") || url.host_str().is_none() {
        return Err("A fonte precisa usar um endereço HTTP ou HTTPS válido.".into());
    }
    if !url.username().is_empty() || url.password().is_some() {
        return Err("Informe o servidor sem credenciais embutidas no endereço.".into());
    }
    url.set_fragment(None);
    Ok(url)
}

fn criar_cliente(permitir_redirecionamento: bool) -> Result<reqwest::blocking::Client, String> {
    let redirecionamento = if permitir_redirecionamento {
        reqwest::redirect::Policy::limited(5)
    } else {
        reqwest::redirect::Policy::none()
    };
    reqwest::blocking::Client::builder()
        .timeout(Duration::from_secs(35))
        .connect_timeout(Duration::from_secs(12))
        .user_agent(concat!(env!("CARGO_PKG_NAME"), "/", env!("CARGO_PKG_VERSION")))
        .redirect(redirecionamento)
        .build()
        .map_err(|_| "Não foi possível preparar a conexão segura.".to_string())
}

fn ler_lista_da_url(
    cliente: &reqwest::blocking::Client,
    url: reqwest::Url,
) -> Result<String, String> {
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

    if !parece_m3u(&texto) {
        return Err("O conteúdo recebido não parece ser uma lista M3U/M3U8 válida.".into());
    }

    Ok(texto)
}

fn parece_m3u(texto: &str) -> bool {
    let sem_bom = texto.trim_start_matches('\u{feff}').trim_start();
    let cabecalho_valido = sem_bom.lines().next()
        .map(|linha| linha.trim().eq_ignore_ascii_case("#EXTM3U"))
        .unwrap_or(false);
    cabecalho_valido || sem_bom.lines().any(|linha| {
        linha.trim().split_once(':')
            .map(|(tag, _)| tag.eq_ignore_ascii_case("#EXTINF"))
            .unwrap_or(false)
    })
}

/// Baixa uma lista M3U/M3U8 pela rede. Execute em uma thread de trabalho.
pub fn baixar_lista_m3u(endereco: &str) -> Result<String, String> {
    let url = reqwest::Url::parse(endereco.trim())
        .map_err(|_| "O endereço informado não é uma URL válida.".to_string())?;
    let url = validar_url_http(url)?;
    let cliente = criar_cliente(true)?;
    ler_lista_da_url(&cliente, url)
}

/// Monta endpoint Xtream Codes API sem concatenar manualmente credenciais.
pub fn montar_url_xtream(
    servidor: &str,
    usuario: &str,
    senha: &str,
) -> Result<reqwest::Url, String> {
    if usuario.trim().is_empty() || senha.is_empty() {
        return Err("Preencha usuário e senha da fonte Xtream.".into());
    }
    let mut url = reqwest::Url::parse(servidor.trim())
        .map_err(|_| "Informe o endereço base do servidor Xtream.".to_string())?;
    url = validar_url_http(url)?;
    url.set_path("/get.php");
    url.set_query(None);
    url.query_pairs_mut()
        .append_pair("username", usuario.trim())
        .append_pair("password", senha)
        .append_pair("type", "m3u_plus")
        .append_pair("output", "ts");
    Ok(url)
}

/// Autentica na fonte Xtream e baixa M3U. Credenciais ficam apenas em memória
/// durante a requisição e não são incluídas em erros ou persistidas em disco.
pub fn baixar_lista_xtream(
    servidor: &str,
    usuario: &str,
    senha: &str,
) -> Result<String, String> {
    let url = montar_url_xtream(servidor, usuario, senha)?;
    // Não seguir redirects com query contendo usuário/senha.
    let cliente = criar_cliente(false)?;
    ler_lista_da_url(&cliente, url)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cria_endpoint_xtream_com_parametros_codificados() {
        let url = montar_url_xtream(
            "https://iptv.example:8443/",
            "usuario teste",
            "segredo&com=sinais",
        ).unwrap();
        assert_eq!(url.path(), "/get.php");
        let pares: std::collections::HashMap<_, _> = url.query_pairs().into_owned().collect();
        assert_eq!(pares.get("username").map(String::as_str), Some("usuario teste"));
        assert_eq!(pares.get("password").map(String::as_str), Some("segredo&com=sinais"));
        assert_eq!(pares.get("type").map(String::as_str), Some("m3u_plus"));
        assert_eq!(pares.get("output").map(String::as_str), Some("ts"));
    }

    #[test]
    fn rejeita_servidor_xtream_com_esquema_nao_http_ou_credenciais_embutidas() {
        assert!(montar_url_xtream("ftp://iptv.example", "u", "p").is_err());
        assert!(montar_url_xtream("https://usuario:senha@iptv.example", "u", "p").is_err());
        assert!(montar_url_xtream("https://iptv.example", "", "p").is_err());
    }

    #[test]
    fn remove_caminho_e_query_do_servidor_antes_de_montar_endpoint_xtream() {
        let url = montar_url_xtream("https://iptv.example/painel?old=value", " usuario ", " senha ").unwrap();
        assert_eq!(url.path(), "/get.php");
        let pares: std::collections::HashMap<_, _> = url.query_pairs().into_owned().collect();
        assert_eq!(pares.get("username").map(String::as_str), Some("usuario"));
        assert_eq!(pares.get("password").map(String::as_str), Some(" senha "));
        assert_eq!(pares.get("old"), None);
    }

    #[test]
    fn valida_tags_m3u_sem_diferenciar_maiusculas_e_minusculas() {
        assert!(parece_m3u("#extm3u\n#extinf:-1,Canal\nhttps://exemplo.invalid/canal"));
        assert!(parece_m3u("#ExtInf:-1,Canal\nhttps://exemplo.invalid/canal"));
        assert!(!parece_m3u("<html>não é uma lista</html>"));
    }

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

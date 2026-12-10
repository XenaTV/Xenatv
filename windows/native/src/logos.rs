use eframe::egui::{self, ColorImage, TextureHandle, TextureOptions};
use reqwest::blocking::Client;
use std::{
    collections::{HashMap, HashSet, VecDeque},
    io::Read,
    net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr, ToSocketAddrs},
    sync::mpsc::{self, Receiver, TryRecvError},
    time::{Duration, Instant},
};

const MAX_BYTES: u64 = 3 * 1024 * 1024;
const MAX_TEXTURA: usize = 256;
const MAX_PEDENTES: usize = 96;
const MAX_FALHAS_MEMORIZADAS: usize = 512;

type Resultado = (String, Result<ColorImage, ()>);

/// Busca logos somente quando uma linha virtualizada está visível. A rede e a
/// decodificação acontecem em workers; a criação das texturas fica na thread UI.
pub struct LogoCache {
    pedidos: crossbeam_channel::Sender<String>,
    resultados: Receiver<Resultado>,
    pendentes: HashSet<String>,
    falhas: HashMap<String, Instant>,
    texturas: HashMap<String, TextureHandle>,
    ordem: VecDeque<String>,
}

impl Default for LogoCache {
    fn default() -> Self {
        let (tx_pedidos, rx_pedidos) = crossbeam_channel::unbounded::<String>();
        let (tx_resultados, rx_resultados) = mpsc::channel::<Resultado>();

        for indice in 0..3 {
            let rx = rx_pedidos.clone();
            let tx = tx_resultados.clone();
            let _ = std::thread::Builder::new()
                .name(format!("xenatv-logo-{indice}"))
                .spawn(move || loop {
                    let url = match rx.recv() {
                        Ok(url) => url,
                        Err(_) => return,
                    };

                    let resultado = baixar_logo(&url);
                    if tx.send((url, resultado)).is_err() {
                        return;
                    }
                });
        }

        Self {
            pedidos: tx_pedidos,
            resultados: rx_resultados,
            pendentes: HashSet::new(),
            falhas: HashMap::new(),
            texturas: HashMap::new(),
            ordem: VecDeque::new(),
        }
    }
}

impl LogoCache {
    pub fn solicitar(&mut self, endereco: &str) {
        let endereco = endereco.trim();
        let Ok(url) = reqwest::Url::parse(endereco) else { return; };
        if endereco.len() > 2048
            || !matches!(url.scheme(), "https" | "http")
            || url.host_str().is_none()
            || !url.username().is_empty()
            || url.password().is_some()
            || self.texturas.contains_key(endereco)
            || self.pendentes.contains(endereco)
            || self.pendentes.len() >= MAX_PEDENTES
        {
            return;
        }

        if let Some(falha) = self.falhas.get(endereco) {
            if falha.elapsed() < Duration::from_secs(60) {
                return;
            }
        }
        self.falhas.remove(endereco);

        if self.pedidos.send(endereco.to_string()).is_ok() {
            self.pendentes.insert(endereco.to_string());
        } else {
            self.memorizar_falha(endereco.to_string());
        }
    }

    fn memorizar_falha(&mut self, endereco: String) {
        if self.falhas.len() >= MAX_FALHAS_MEMORIZADAS {
            if let Some(mais_antiga) = self.falhas.iter()
                .min_by_key(|(_, instante)| **instante)
                .map(|(url, _)| url.clone())
            {
                self.falhas.remove(&mais_antiga);
            }
        }
        self.falhas.insert(endereco, Instant::now());
    }

    /// Devolve uma referência contada à textura e atualiza sua posição FIFO.
    pub fn textura(&mut self, endereco: &str) -> Option<TextureHandle> {
        let textura = self.texturas.get(endereco)?.clone();
        self.ordem.retain(|item| item != endereco);
        self.ordem.push_back(endereco.to_string());
        Some(textura)
    }

    /// Consome respostas dos workers e cria texturas somente no thread gráfico.
    pub fn coletar(&mut self, contexto: &egui::Context) {
        loop {
            match self.resultados.try_recv() {
                Ok((endereco, Ok(imagem))) => {
                    self.pendentes.remove(&endereco);
                    self.falhas.remove(&endereco);
                    let textura = contexto.load_texture(
                        format!("xenatv-logo-{endereco}"),
                        imagem,
                        TextureOptions::LINEAR,
                    );
                    self.texturas.insert(endereco.clone(), textura);
                    self.ordem.retain(|item| item != &endereco);
                    self.ordem.push_back(endereco);

                    while self.texturas.len() > MAX_TEXTURA {
                        let Some(mais_antiga) = self.ordem.pop_front() else { break; };
                        self.texturas.remove(&mais_antiga);
                    }
                }
                Ok((endereco, Err(()))) => {
                    self.pendentes.remove(&endereco);
                    self.memorizar_falha(endereco);
                }
                Err(TryRecvError::Empty | TryRecvError::Disconnected) => break,
            }
        }

        if !self.pendentes.is_empty() {
            contexto.request_repaint_after(Duration::from_millis(160));
        }
    }
}

fn baixar_logo(endereco: &str) -> Result<ColorImage, ()> {
    let url = reqwest::Url::parse(endereco).map_err(|_| ())?;
    let host = url.host_str().ok_or(())?;
    if !matches!(url.scheme(), "http" | "https")
        || !url.username().is_empty()
        || url.password().is_some()
    {
        return Err(());
    }

    // Resolve uma única vez, rejeita endereços privados e fixa as respostas DNS
    // aprovadas no cliente. Redirecionamentos e proxies são desativados para
    // impedir que uma logo maliciosa acesse a rede interna.
    let porta = url.port_or_known_default().ok_or(())?;
    let host_resolver = host.trim_start_matches('[').trim_end_matches(']');
    let enderecos: Vec<SocketAddr> = (host_resolver, porta)
        .to_socket_addrs().map_err(|_| ())?.collect();

    if enderecos.is_empty() || enderecos.iter().any(|endereco| !ip_publico(endereco.ip())) {
        return Err(());
    }

    let cliente = Client::builder()
        .connect_timeout(Duration::from_secs(4))
        .timeout(Duration::from_secs(6))
        .user_agent("XenaTV-Windows/0.1")
        .no_proxy()
        .redirect(reqwest::redirect::Policy::none())
        .resolve_to_addrs(host, &enderecos)
        .build()
        .map_err(|_| ())?;

    let resposta = cliente.get(url).send().map_err(|_| ())?.error_for_status().map_err(|_| ())?;
    if let Some(tamanho) = resposta.content_length() {
        if tamanho > MAX_BYTES {
            return Err(());
        }
    }

    let mut bytes = Vec::new();
    resposta.take(MAX_BYTES + 1).read_to_end(&mut bytes).map_err(|_| ())?;
    if bytes.is_empty() || bytes.len() as u64 > MAX_BYTES {
        return Err(());
    }

    decodificar_logo(&bytes)
}

/// Aceita apenas IPs globalmente roteáveis para requisições de imagens.
pub(crate) fn ip_publico(ip: IpAddr) -> bool {
    match ip {
        IpAddr::V4(ip) => {
            let o = ip.octets();
            !(ip.is_private()
                || ip.is_loopback()
                || ip.is_link_local()
                || ip.is_broadcast()
                || ip.is_unspecified()
                || ip.is_multicast()
                || o[0] == 0
                || (o[0] == 100 && (64..=127).contains(&o[1]))
                || (o[0] == 192 && o[1] == 0 && o[2] == 0)
                || (o[0] == 192 && o[1] == 0 && o[2] == 2)
                || (o[0] == 198 && (o[1] == 18 || o[1] == 19))
                || (o[0] == 198 && o[1] == 51 && o[2] == 100)
                || (o[0] == 203 && o[1] == 0 && o[2] == 113)
                || o[0] >= 224)
        }
        IpAddr::V6(ip) => {
            let s = ip.segments();
            let ipv4_mapeado = s[..5].iter().all(|parte| *parte == 0) && s[5] == 0xffff;
            !(ip.is_loopback()
                || ip.is_unspecified()
                || ip.is_unique_local()
                || ip.is_unicast_link_local()
                || ip.is_multicast()
                || ipv4_mapeado
                || (s[0] == 0x2001 && s[1] == 0x0db8)
                || (s[0] == 0x0064 && s[1] == 0xff9b))
        }
    }
}

fn decodificar_logo(bytes: &[u8]) -> Result<ColorImage, ()> {
    let dimensoes = image::ImageReader::new(std::io::Cursor::new(bytes))
        .with_guessed_format()
        .map_err(|_| ())?
        .into_dimensions()
        .map_err(|_| ())?;
    if dimensoes.0 == 0 || dimensoes.1 == 0
        || dimensoes.0 > 2048 || dimensoes.1 > 2048
        || (dimensoes.0 as u64 * dimensoes.1 as u64) > 4_194_304
    {
        return Err(());
    }

    // A dimensão foi validada antes da alocação completa. Reduz logos grandes
    // para uma miniatura uniforme, evitando texturas de tamanho desnecessário.
    let imagem = image::load_from_memory(bytes).map_err(|_| ())?;
    let miniatura = imagem.thumbnail(128, 128).to_rgba8();
    let tamanho = [miniatura.width() as usize, miniatura.height() as usize];
    Ok(ColorImage::from_rgba_unmultiplied(tamanho, miniatura.as_raw()))
}

#[cfg(test)]
mod tests {
    use super::*;
    use image::{DynamicImage, ImageFormat, Rgba, RgbaImage};

    #[test]
    fn bloqueia_enderecos_ipv4_privados_e_especiais() {
        for ip in [
            IpAddr::V4(Ipv4Addr::new(127, 0, 0, 1)),
            IpAddr::V4(Ipv4Addr::new(10, 0, 0, 1)),
            IpAddr::V4(Ipv4Addr::new(172, 16, 0, 1)),
            IpAddr::V4(Ipv4Addr::new(192, 168, 1, 1)),
            IpAddr::V4(Ipv4Addr::new(169, 254, 169, 254)),
            IpAddr::V4(Ipv4Addr::new(100, 64, 0, 1)),
            IpAddr::V4(Ipv4Addr::new(192, 0, 2, 1)),
        ] {
            assert!(!ip_publico(ip), "{ip} precisa ser bloqueado");
        }
    }

    #[test]
    fn bloqueia_enderecos_ipv6_nao_publicos() {
        for texto in ["::1", "fc00::1", "fe80::1", "ff02::1", "2001:db8::1", "::ffff:127.0.0.1"] {
            let ip: Ipv6Addr = texto.parse().expect("endereço IPv6 válido");
            assert!(!ip_publico(IpAddr::V6(ip)), "{ip} precisa ser bloqueado");
        }
    }

    #[test]
    fn aceita_enderecos_publicos() {
        assert!(ip_publico(IpAddr::V4(Ipv4Addr::new(8, 8, 8, 8))));
        assert!(ip_publico(IpAddr::V6("2606:4700:4700::1111".parse().unwrap())));
    }

    #[test]
    fn decodifica_logo_png_e_reduz_para_miniatura() {
        let imagem = RgbaImage::from_pixel(300, 180, Rgba([120, 80, 220, 255]));
        let mut bytes = std::io::Cursor::new(Vec::new());
        DynamicImage::ImageRgba8(imagem)
            .write_to(&mut bytes, ImageFormat::Png)
            .expect("png deve ser codificado");

        let resultado = decodificar_logo(bytes.get_ref()).expect("png deve ser decodificado");
        assert_eq!(resultado.size, [128, 77]);
    }

    #[test]
    fn rejeita_html_e_dados_que_nao_sao_imagem() {
        assert!(decodificar_logo(b"<html>not an image</html>").is_err());
    }
}

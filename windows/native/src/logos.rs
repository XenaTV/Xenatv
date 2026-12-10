use eframe::egui::{self, ColorImage, TextureHandle, TextureOptions};
use reqwest::blocking::Client;
use std::{
    collections::{HashMap, HashSet, VecDeque},
    io::Read,
    sync::{mpsc::{self, Receiver, Sender, TryRecvError}, Arc, Mutex},
    time::Duration,
};

const MAX_BYTES: u64 = 3 * 1024 * 1024;
const MAX_TEXTURA: usize = 384;

type Resultado = (String, Result<ColorImage, ()>);

/// Busca logos somente quando uma linha virtualizada está visível. A rede e a
/// decodificação acontecem em workers; a criação das texturas fica na thread UI.
pub struct LogoCache {
    pedidos: Sender<String>,
    resultados: Receiver<Resultado>,
    pendentes: HashSet<String>,
    falhas: HashSet<String>,
    texturas: HashMap<String, TextureHandle>,
    ordem: VecDeque<String>,
}

impl Default for LogoCache {
    fn default() -> Self {
        let (tx_pedidos, rx_pedidos) = mpsc::channel::<String>();
        let rx_pedidos = Arc::new(Mutex::new(rx_pedidos));
        let (tx_resultados, rx_resultados) = mpsc::channel::<Resultado>();

        let cliente = Client::builder()
            .connect_timeout(Duration::from_secs(4))
            .timeout(Duration::from_secs(8))
            .redirect(reqwest::redirect::Policy::limited(2))
            .build()
            .ok();

        if let Some(cliente) = cliente {
            for indice in 0..3 {
                let rx = Arc::clone(&rx_pedidos);
                let tx = tx_resultados.clone();
                let http = cliente.clone();
                let _ = std::thread::Builder::new()
                    .name(format!("xenatv-logo-{indice}"))
                    .spawn(move || loop {
                        let url = {
                            let bloqueio = match rx.lock() {
                                Ok(bloqueio) => bloqueio,
                                Err(_) => return,
                            };
                            match bloqueio.recv() {
                                Ok(url) => url,
                                Err(_) => return,
                            }
                        };

                        let resultado = baixar_logo(&http, &url);
                        if tx.send((url, resultado)).is_err() {
                            return;
                        }
                    });
            }
        }

        Self {
            pedidos: tx_pedidos,
            resultados: rx_resultados,
            pendentes: HashSet::new(),
            falhas: HashSet::new(),
            texturas: HashMap::new(),
            ordem: VecDeque::new(),
        }
    }
}

impl LogoCache {
    pub fn solicitar(&mut self, endereco: &str) {
        let endereco = endereco.trim();
        if endereco.len() > 2048
            || !(endereco.starts_with("https://") || endereco.starts_with("http://"))
            || self.texturas.contains_key(endereco)
            || self.pendentes.contains(endereco)
            || self.falhas.contains(endereco)
        {
            return;
        }

        if self.pedidos.send(endereco.to_string()).is_ok() {
            self.pendentes.insert(endereco.to_string());
        } else {
            self.falhas.insert(endereco.to_string());
        }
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
                    self.falhas.insert(endereco);
                }
                Err(TryRecvError::Empty | TryRecvError::Disconnected) => break,
            }
        }
    }
}

fn baixar_logo(cliente: &Client, endereco: &str) -> Result<ColorImage, ()> {
    let url = reqwest::Url::parse(endereco).map_err(|_| ())?;
    if !matches!(url.scheme(), "http" | "https") || url.host_str().is_none() {
        return Err(());
    }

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

    let dimensoes = image::ImageReader::new(std::io::Cursor::new(bytes.as_slice()))
        .with_guessed_format()
        .map_err(|_| ())?
        .into_dimensions()
        .map_err(|_| ())?;
    if dimensoes.0 == 0 || dimensoes.1 == 0
        || dimensoes.0 > 4096 || dimensoes.1 > 4096
        || (dimensoes.0 as u64 * dimensoes.1 as u64) > 16_000_000
    {
        return Err(());
    }

    // A dimensão foi validada antes da alocação completa. Reduz logos grandes
    // para uma miniatura uniforme, evitando texturas de tamanho desnecessário.
    let imagem = image::load_from_memory(&bytes).map_err(|_| ())?;
    let miniatura = imagem.thumbnail(128, 128).to_rgba8();
    let tamanho = [miniatura.width() as usize, miniatura.height() as usize];
    Ok(ColorImage::from_rgba_unmultiplied(tamanho, miniatura.as_raw()))
}

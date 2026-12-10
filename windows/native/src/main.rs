#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod catalogo;
mod fontes;
mod mpv;
mod logos;
mod epg;
mod jogos;

use eframe::egui::{self, Align, Color32, FontId, Layout, RichText, Stroke, Vec2};
use serde::{Deserialize, Serialize};
#[cfg(windows)]
use aes_gcm::{aead::{Aead, KeyInit}, Aes256Gcm, Nonce};
#[cfg(windows)]
use rand::{rngs::OsRng, RngCore};
use zeroize::Zeroizing;

use std::{
    collections::HashSet,
    path::PathBuf,
    sync::{mpsc::{self, Receiver, TryRecvError}, Arc},
    thread,
    time::{Duration, SystemTime, UNIX_EPOCH},
};

const VERSAO_CACHE_CATALOGO: u8 = 1;
const LIMITE_CACHE_CATALOGO_BYTES: usize = 128 * 1024 * 1024;
const LIMITE_IMPORTACAO_LISTAS_BYTES: u64 = 128 * 1024 * 1024;
const VERSAO_CACHE_GUIA: u8 = 1;
const LIMITE_CACHE_GUIA_BYTES: u64 = 128 * 1024 * 1024;
const ALTURA_LINHA_CANAL: f32 = 78.0;

#[derive(Serialize, Deserialize)]
struct CacheCatalogo {
    versao: u8,
    canais: Vec<catalogo::Canal>,
}

struct ResultadoImportacao {
    catalogo: catalogo::Catalogo,
    pastas: Vec<(String, usize)>,
    quantidade_nova: usize,
    nome: String,
    aviso_persistencia: Option<String>,
}

struct ResultadoRestauracao {
    catalogo: catalogo::Catalogo,
    pastas: Vec<(String, usize)>,
}

#[derive(Serialize, Deserialize)]
struct CacheGuia {
    versao: u8,
    guia: epg::Guia,
}

struct ResultadoGuiaImportacao {
    guia: epg::Guia,
    aviso_persistencia: Option<String>,
}

fn serializar_cache_catalogo(catalogo: &catalogo::Catalogo) -> Result<String, String> {
    let cache = CacheCatalogo {
        versao: VERSAO_CACHE_CATALOGO,
        canais: catalogo.canais.as_ref().clone(),
    };
    serde_json::to_string(&cache)
        .map_err(|_| "Não foi possível preparar o catálogo para o cache protegido.".into())
}

fn desserializar_cache_catalogo(texto: &str) -> Result<catalogo::Catalogo, String> {
    let cache: CacheCatalogo = serde_json::from_str(texto)
        .map_err(|_| "O cache protegido do catálogo está inválido.".to_string())?;
    if cache.versao != VERSAO_CACHE_CATALOGO {
        return Err("O cache do catálogo pertence a uma versão incompatível.".into());
    }
    Ok(catalogo::Catalogo::from_canais(cache.canais))
}

const ESTADO_MAGIC: &[u8] = b"XENATV-AESGCM-DPAPI-1\0";
const LIMITE_ESTADO_PROTEGIDO_BYTES: u64 = 130 * 1024 * 1024;
const ESTADO_MAGIC_LEGADO: &[u8] = b"XENATV-DPAPI-1\0";
const TAMANHO_CHAVE_AES: usize = 32;
const TAMANHO_NONCE_AES: usize = 12;
const TAMANHO_MAXIMO_CHAVE_PROTEGIDA: usize = 4096;
const LIMITE_LEGADO_DPAPI: usize = 1024 * 1024;

fn ler_arquivo_estado(path: &std::path::Path) -> Result<String, String> {
    let tamanho = std::fs::metadata(path)
        .map_err(|_| "Não foi possível verificar o arquivo de estado protegido.".to_string())?
        .len();
    if tamanho > LIMITE_ESTADO_PROTEGIDO_BYTES {
        return Err("O arquivo de estado protegido ultrapassa o limite de segurança.".into());
    }
    let bytes = std::fs::read(path)
        .map_err(|_| "Não foi possível ler o arquivo de estado protegido.".to_string())?;

    // Compatibilidade/migração dos arquivos DPAPI antigos, que continham apenas textos pequenos.
    if bytes.starts_with(ESTADO_MAGIC_LEGADO) {
        if bytes.len().saturating_sub(ESTADO_MAGIC_LEGADO.len()) > LIMITE_LEGADO_DPAPI {
            return Err("O arquivo protegido usa o formato antigo e excede o limite seguro de migração.".into());
        }
        #[cfg(windows)]
        {
            let plano = windows_dpapi::decrypt_data(
                &bytes[ESTADO_MAGIC_LEGADO.len()..],
                windows_dpapi::Scope::User,
                None,
            ).map_err(|_| "O Windows não conseguiu abrir o estado legado deste usuário.".to_string())?;
            return String::from_utf8(plano)
                .map_err(|_| "O estado legado contém dados inválidos.".to_string());
        }
        #[cfg(not(windows))]
        {
            return Err("A leitura de estado DPAPI está disponível somente no Windows.".into());
        }
    }

    if !bytes.starts_with(ESTADO_MAGIC) {
        return Err("O arquivo de estado protegido tem um formato desconhecido.".into());
    }

    #[cfg(windows)]
    {
        let inicio_nonce = ESTADO_MAGIC.len();
        let fim_nonce = inicio_nonce + TAMANHO_NONCE_AES;
        let fim_tamanho = fim_nonce + 4;
        let nonce = bytes.get(inicio_nonce..fim_nonce)
            .ok_or_else(|| "O arquivo protegido está incompleto (nonce).".to_string())?;
        let tamanho_bytes: [u8; 4] = bytes.get(fim_nonce..fim_tamanho)
            .ok_or_else(|| "O arquivo protegido está incompleto (chave).".to_string())?
            .try_into()
            .map_err(|_| "O tamanho da chave protegida é inválido.".to_string())?;
        let tamanho_chave = u32::from_be_bytes(tamanho_bytes) as usize;
        if tamanho_chave == 0 || tamanho_chave > TAMANHO_MAXIMO_CHAVE_PROTEGIDA {
            return Err("O tamanho da chave DPAPI protegida está fora do limite.".into());
        }

        let inicio_chave = fim_tamanho;
        let fim_chave = inicio_chave.checked_add(tamanho_chave)
            .ok_or_else(|| "O tamanho do arquivo protegido é inválido.".to_string())?;
        let chave_protegida = bytes.get(inicio_chave..fim_chave)
            .ok_or_else(|| "A chave DPAPI protegida está incompleta.".to_string())?;
        let texto_cifrado = bytes.get(fim_chave..)
            .ok_or_else(|| "O conteúdo criptografado está ausente.".to_string())?;

        let chave = windows_dpapi::decrypt_data(
            chave_protegida,
            windows_dpapi::Scope::User,
            None,
        ).map_err(|_| "O Windows não conseguiu abrir a chave protegida deste usuário.".to_string())?;
        if chave.len() != TAMANHO_CHAVE_AES {
            return Err("A chave AES protegida tem tamanho inválido.".into());
        }
        let chave = Zeroizing::new(chave);
        let cifra = Aes256Gcm::new_from_slice(&chave[..])
            .map_err(|_| "Não foi possível inicializar a proteção AES.".to_string())?;
        let plano = Zeroizing::new(
            cifra.decrypt(Nonce::from_slice(nonce), texto_cifrado)
                .map_err(|_| "O conteúdo protegido falhou na verificação de integridade.".to_string())?
        );
        let texto = std::str::from_utf8(&plano)
            .map_err(|_| "O conteúdo protegido não está em UTF-8 válido.".to_string())?
            .to_string();
        Ok(texto)
    }
    #[cfg(not(windows))]
    {
        let _ = bytes;
        Err("A leitura de estado protegido está disponível somente no Windows.".into())
    }
}

fn ler_estado_protegido(path: &std::path::Path) -> (Option<String>, bool) {
    let backup = path.with_extension("bak");
    let candidatos = [path.to_path_buf(), backup];
    let mut encontrou_arquivo = false;

    for candidato in candidatos {
        if !candidato.exists() {
            continue;
        }
        encontrou_arquivo = true;
        let formato_legado = std::fs::read(&candidato)
            .map(|bytes| bytes.starts_with(ESTADO_MAGIC_LEGADO))
            .unwrap_or(false);

        if let Ok(texto) = ler_arquivo_estado(&candidato) {
            if formato_legado {
                // Atualiza arquivos pequenos do formato antigo para AES-GCM + chave DPAPI.
                let _ = gravar_estado_protegido(path, &texto);
            }
            return (Some(texto), false);
        }
    }

    (None, encontrou_arquivo)
}

fn gravar_estado_protegido(path: &std::path::Path, texto: &str) -> Result<(), String> {
    #[cfg(windows)]
    {
        if let Some(pasta) = path.parent() {
            std::fs::create_dir_all(pasta)
                .map_err(|_| "Não foi possível criar a pasta do estado protegido.".to_string())?;
        }

        // DPAPI protege somente a chave AES pequena; o catálogo é cifrado em bloco com AES-256-GCM.
        let mut rng = OsRng;
        let mut chave = Zeroizing::new([0u8; TAMANHO_CHAVE_AES]);
        let mut nonce = [0u8; TAMANHO_NONCE_AES];
        rng.try_fill_bytes(&mut chave[..])
            .map_err(|_| "Não foi possível obter uma chave aleatória segura.".to_string())?;
        rng.try_fill_bytes(&mut nonce)
            .map_err(|_| "Não foi possível obter um nonce aleatório seguro.".to_string())?;

        let cifra = Aes256Gcm::new_from_slice(&chave[..])
            .map_err(|_| "Não foi possível inicializar a proteção AES.".to_string())?;
        let texto_cifrado = cifra.encrypt(Nonce::from_slice(&nonce), texto.as_bytes())
            .map_err(|_| "Não foi possível criptografar o estado local.".to_string())?;

        let chave_protegida = windows_dpapi::encrypt_data(
            &chave[..],
            windows_dpapi::Scope::User,
            None,
        ).map_err(|_| "O Windows não conseguiu proteger a chave de criptografia.".to_string())?;
        let tamanho_chave = u32::try_from(chave_protegida.len())
            .map_err(|_| "A chave DPAPI protegida excedeu o limite de tamanho.".to_string())?;

        let mut bytes = ESTADO_MAGIC.to_vec();
        bytes.extend_from_slice(&nonce);
        bytes.extend_from_slice(&tamanho_chave.to_be_bytes());
        bytes.extend_from_slice(&chave_protegida);
        bytes.extend_from_slice(&texto_cifrado);

        let temporario = path.with_extension("tmp");
        let backup = path.with_extension("bak");
        std::fs::write(&temporario, bytes)
            .map_err(|_| "Falha ao gravar o novo estado protegido.".to_string())?;

        if path.exists() {
            if backup.exists() {
                std::fs::remove_file(&backup)
                    .map_err(|_| "Falha ao preparar a cópia de segurança do estado.".to_string())?;
            }
            if let Err(erro) = std::fs::rename(path, &backup) {
                let _ = std::fs::remove_file(&temporario);
                return Err(format!("Falha ao preservar o estado anterior: {erro}"));
            }
        }

        if let Err(erro) = std::fs::rename(&temporario, path) {
            if backup.exists() {
                let _ = std::fs::rename(&backup, path);
            }
            let _ = std::fs::remove_file(&temporario);
            return Err(format!("Falha ao finalizar o novo estado protegido: {erro}"));
        }

        if backup.exists() {
            let _ = std::fs::remove_file(&backup);
        }
        Ok(())
    }
    #[cfg(not(windows))]
    {
        let _ = (path, texto);
        Err("A proteção de estado está disponível somente no Windows.".into())
    }
}

fn acumular_tamanho_importacao(atual: u64, novo: u64) -> Option<u64> {
    let total = atual.checked_add(novo)?;
    (total <= LIMITE_IMPORTACAO_LISTAS_BYTES).then_some(total)
}

fn interpretar_volume_configurado(texto: &str) -> Option<u8> {
    let valor = texto.trim().parse::<u8>().ok()?;
    (valor <= 100).then_some(valor)
}

fn interpretar_modo_video_configurado(texto: &str) -> Option<&'static str> {
    match texto.trim() {
        "Ajustar" => Some("Ajustar"),
        "Preencher" => Some("Preencher"),
        "Original" => Some("Original"),
        _ => None,
    }
}

struct XenaTv {
    catalogo: catalogo::Catalogo,
    pastas_cache: Arc<Vec<(String, usize)>>,
    indices_cache: Arc<Vec<usize>>,
    chave_indices_cache: String,
    versao_catalogo: u64,
    versao_favoritos: u64,
    versao_recentes: u64,
    pasta: String,
    categoria_midia: String,
    busca: String,
    aba: String,
    tela_cheia: bool,
    lista_visivel: bool,
    favoritos: HashSet<String>,
    recentes: Vec<String>,
    selecionado: Option<usize>,
    status: String,
    arquivo_lista: Option<String>,
    url_fonte: String,
    xtream_servidor: String,
    xtream_usuario: String,
    xtream_senha: String,
    url_epg: String,
    jogos_token: Zeroizing<String>,
    jogos_lista: Vec<jogos::Partida>,
    jogos_status: String,
    buscar_jogos_em_andamento: Option<Receiver<Result<Vec<jogos::Partida>, String>>>,
    guia: epg::Guia,
    importacao_epg_em_andamento: Option<Receiver<Result<ResultadoGuiaImportacao, String>>>,
    restauracao_epg_em_andamento: Option<Receiver<Result<epg::Guia, String>>>,
    importacao_em_andamento: Option<Receiver<Result<ResultadoImportacao, String>>>,
    restauracao_catalogo_em_andamento: Option<Receiver<Result<ResultadoRestauracao, String>>>,
    player: mpv::MpvPlayer,
    logo_cache: logos::LogoCache,
    volume: f32,
    modo_video: String,
    pausado: bool,
    mutado: bool,
    rolagem_pendente: bool,
}

impl Default for XenaTv {
    fn default() -> Self {
        let mut app = Self {
            catalogo: catalogo::Catalogo::default(),
            pastas_cache: Arc::new(Vec::new()),
            indices_cache: Arc::new(Vec::new()),
            chave_indices_cache: String::new(),
            versao_catalogo: 0,
            versao_favoritos: 0,
            versao_recentes: 0,
            pasta: "Todos os canais".into(),
            categoria_midia: "Filmes e Séries".into(),
            busca: String::new(),
            aba: "Início".into(),
            tela_cheia: true,
            lista_visivel: true,
            favoritos: HashSet::new(),
            recentes: Vec::new(),
            selecionado: None,
            status: "Importe uma lista M3U/M3U8 para começar.".into(),
            arquivo_lista: None,
            url_fonte: String::new(),
            xtream_servidor: String::new(),
            xtream_usuario: String::new(),
            xtream_senha: String::new(),
            url_epg: String::new(),
            jogos_token: Zeroizing::new(String::new()),
            jogos_lista: Vec::new(),
            jogos_status: "Conecte uma chave football-data.org para carregar partidas reais.".into(),
            buscar_jogos_em_andamento: None,
            guia: epg::Guia::default(),
            importacao_epg_em_andamento: None,
            restauracao_epg_em_andamento: None,
            importacao_em_andamento: None,
            restauracao_catalogo_em_andamento: None,
            player: mpv::MpvPlayer::default(),
            logo_cache: logos::LogoCache::default(),
            volume: 85.0,
            modo_video: "Ajustar".into(),
            pausado: false,
            mutado: false,
            rolagem_pendente: false,
        };
        app.carregar_estado();
        app.carregar_config_mpv();
        app.carregar_config_volume();
        app.carregar_config_modo_video();
        app.carregar_token_jogos();
        app.iniciar_restauracao_guia();
        app
    }
}

impl XenaTv {
    fn pasta_dados() -> PathBuf {
        let base = std::env::var_os("LOCALAPPDATA")
            .map(PathBuf::from)
            .or_else(|| std::env::var_os("APPDATA").map(PathBuf::from))
            .unwrap_or_else(|| std::env::current_dir().unwrap_or_else(|_| PathBuf::from(".")));
        base.join("XenaTV").join("WindowsNative")
    }

    fn caminho_config_mpv() -> PathBuf {
        Self::pasta_dados().join("mpv-path.txt")
    }

    fn caminho_config_volume() -> PathBuf {
        Self::pasta_dados().join("volume.txt")
    }

    fn caminho_config_modo_video() -> PathBuf {
        Self::pasta_dados().join("video-fit.txt")
    }

    fn caminho_token_jogos() -> PathBuf {
        Self::pasta_dados().join("football-data-token.dat")
    }

    fn caminho_catalogo_cache() -> PathBuf {
        Self::pasta_dados().join("catalogo.dat")
    }

    fn salvar_catalogo_cache(catalogo: &catalogo::Catalogo) -> Option<String> {
        let texto = match serializar_cache_catalogo(catalogo) {
            Ok(texto) => texto,
            Err(erro) => return Some(erro),
        };
        if texto.len() > LIMITE_CACHE_CATALOGO_BYTES {
            return Some("Catálogo carregado, mas não salvo: o cache ultrapassou 128 MB.".into());
        }
        gravar_estado_protegido(&Self::caminho_catalogo_cache(), &texto).err()
    }

    fn montar_resultado_importacao(
        catalogo_base: &catalogo::Catalogo,
        texto: &str,
        nome: String,
    ) -> Result<ResultadoImportacao, String> {
        let nova = catalogo::Catalogo::from_m3u(texto);
        let quantidade_nova = nova.canais.len();
        let combinado = catalogo_base.combinado_com(&nova);
        let pastas = combinado.pastas();
        let aviso_persistencia = Self::salvar_catalogo_cache(&combinado);
        Ok(ResultadoImportacao {
            catalogo: combinado,
            pastas,
            quantidade_nova,
            nome,
            aviso_persistencia,
        })
    }

    fn iniciar_restauracao_catalogo(&mut self) {
        let caminho = Self::caminho_catalogo_cache();
        let backup = caminho.with_extension("bak");
        if !caminho.exists() && !backup.exists() {
            return;
        }

        let (enviar, receber) = mpsc::channel();
        thread::spawn(move || {
            let (texto, falha) = ler_estado_protegido(&caminho);
            let resultado = match texto {
                Some(texto) => desserializar_cache_catalogo(&texto).map(|catalogo| {
                    let pastas = catalogo.pastas();
                    ResultadoRestauracao { catalogo, pastas }
                }),
                None if falha => Err("Não foi possível restaurar o catálogo protegido; os dados anteriores foram preservados.".into()),
                None => Err("O cache local do catálogo não está disponível.".into()),
            };
            let _ = enviar.send(resultado);
        });
        self.restauracao_catalogo_em_andamento = Some(receber);
        self.status = "Restaurando catálogo salvo e protegido…".into();
    }

    fn carregar_config_volume(&mut self) {
        if let Ok(texto) = std::fs::read_to_string(Self::caminho_config_volume()) {
            match interpretar_volume_configurado(&texto) {
                Some(valor) => self.volume = valor as f32,
                None => self.status = "O volume salvo era inválido; usando o padrão de 85%.".into(),
            }
        }
    }

    fn carregar_config_modo_video(&mut self) {
        if let Ok(texto) = std::fs::read_to_string(Self::caminho_config_modo_video()) {
            match interpretar_modo_video_configurado(&texto) {
                Some(valor) => self.modo_video = valor.into(),
                None => self.status = "O enquadramento salvo era inválido; usando Ajustar.".into(),
            }
        }
    }

    fn salvar_config_modo_video(&self) -> Result<(), String> {
        std::fs::create_dir_all(Self::pasta_dados())
            .map_err(|erro| format!("Não foi possível criar a pasta de configurações: {erro}"))?;
        std::fs::write(Self::caminho_config_modo_video(), &self.modo_video)
            .map_err(|erro| format!("Não foi possível salvar o enquadramento: {erro}"))
    }

    fn salvar_config_volume(&self) -> Result<(), String> {
        std::fs::create_dir_all(Self::pasta_dados())
            .map_err(|erro| format!("Não foi possível criar a pasta de configurações: {erro}"))?;
        let valor = self.volume.round().clamp(0.0, 100.0) as u8;
        std::fs::write(Self::caminho_config_volume(), valor.to_string())
            .map_err(|erro| format!("Não foi possível salvar o volume: {erro}"))
    }

    fn carregar_token_jogos(&mut self) {
        let (token, falha) = ler_estado_protegido(&Self::caminho_token_jogos());
        match token {
            Some(token) => {
                self.jogos_token = Zeroizing::new(token);
                self.jogos_status = "Chave football-data.org restaurada com proteção local.".into();
            }
            None if falha => {
                self.jogos_status = "Não foi possível abrir a chave esportiva protegida deste usuário.".into();
            }
            None => {}
        }
    }

    fn salvar_token_jogos(&mut self) {
        let token = self.jogos_token.trim();
        if token.is_empty() {
            self.jogos_status = "Informe sua chave football-data.org antes de salvar.".into();
            return;
        }
        if let Err(erro) = jogos::validar_token(token) {
            self.jogos_status = erro;
            return;
        }
        self.jogos_status = match gravar_estado_protegido(&Self::caminho_token_jogos(), token) {
            Ok(()) => "Chave salva com criptografia AES-256-GCM e proteção DPAPI do Windows.".into(),
            Err(erro) => format!("A chave está disponível nesta sessão, mas não foi salva: {erro}"),
        };
    }

    fn remover_token_jogos(&mut self) {
        if self.buscar_jogos_em_andamento.is_some() {
            self.jogos_status = "Aguarde a consulta terminar antes de remover a chave.".into();
            return;
        }
        self.jogos_token.clear();
        self.jogos_lista.clear();
        let caminho = Self::caminho_token_jogos();
        let mut falha = None;
        for arquivo in [caminho.clone(), caminho.with_extension("bak"), caminho.with_extension("tmp")] {
            if arquivo.exists() {
                if let Err(erro) = std::fs::remove_file(&arquivo) {
                    falha = Some(erro.to_string());
                }
            }
        }
        self.jogos_status = match falha {
            Some(erro) => format!("A chave foi limpa da sessão, mas não foi possível remover todos os arquivos protegidos: {erro}"),
            None => "Chave removida da sessão e do armazenamento local.".into(),
        };
    }

    fn buscar_jogos(&mut self) {
        if self.buscar_jogos_em_andamento.is_some() {
            self.jogos_status = "Já existe uma consulta de jogos em andamento.".into();
            return;
        }
        let token = Zeroizing::new(self.jogos_token.trim().to_string());
        if let Err(erro) = jogos::validar_token(&token) {
            self.jogos_status = erro;
            return;
        }
        let (enviar, receber) = mpsc::channel();
        let iniciado = thread::Builder::new()
            .name("xenatv-football-data".into())
            .spawn(move || {
                let resultado = jogos::buscar_proximas_partidas(&token);
                let _ = enviar.send(resultado);
            });
        match iniciado {
            Ok(_) => {
                self.buscar_jogos_em_andamento = Some(receber);
                self.jogos_status = "Consultando agenda e resultados disponíveis…".into();
            }
            Err(erro) => self.jogos_status = format!("Não foi possível iniciar a consulta esportiva: {erro}"),
        }
    }

    fn verificar_jogos(&mut self, ctx: &egui::Context) {
        let resultado = match self.buscar_jogos_em_andamento.as_ref() {
            Some(rx) => match rx.try_recv() {
                Ok(resultado) => Some(resultado),
                Err(TryRecvError::Empty) => None,
                Err(TryRecvError::Disconnected) => Some(Err("A consulta de jogos foi interrompida.".into())),
            },
            None => None,
        };
        if let Some(resultado) = resultado {
            self.buscar_jogos_em_andamento = None;
            match resultado {
                Ok(partidas) => {
                    let total = partidas.len();
                    self.jogos_lista = partidas;
                    self.jogos_status = if total == 0 {
                        "A fonte não retornou partidas para este período nas competições disponíveis na sua assinatura.".into()
                    } else {
                        format!("{total} partidas carregadas da football-data.org.")
                    };
                }
                Err(erro) => self.jogos_status = erro,
            }
        }
        if self.buscar_jogos_em_andamento.is_some() {
            ctx.request_repaint_after(Duration::from_millis(140));
        }
    }

    fn carregar_config_mpv(&mut self) {
        if let Ok(texto) = std::fs::read_to_string(Self::caminho_config_mpv()) {
            let caminho = PathBuf::from(texto.trim());
            if !texto.trim().is_empty() {
                if let Err(erro) = self.player.configurar_executavel(caminho) {
                    self.status = format!("Caminho salvo do mpv não está disponível: {erro}");
                }
            }
        }
    }

    fn escolher_mpv(&mut self) {
        if let Some(caminho) = rfd::FileDialog::new()
            .add_filter("Executável mpv", &["exe"])
            .pick_file()
        {
            match self.player.configurar_executavel(caminho.clone()) {
                Ok(()) => {
                    let destino = Self::caminho_config_mpv();
                    let salvo = std::fs::create_dir_all(Self::pasta_dados())
                        .and_then(|_| std::fs::write(&destino, caminho.to_string_lossy().as_bytes()));
                    self.status = match salvo {
                        Ok(()) => format!("mpv configurado: {}", caminho.display()),
                        Err(erro) => format!("mpv configurado nesta sessão, mas não foi possível salvar o caminho: {erro}"),
                    };
                }
                Err(erro) => self.status = erro,
            }
        }
    }

    fn carregar_estado(&mut self) {
        let pasta = Self::pasta_dados();
        let fav_dat = pasta.join("favorites.dat");
        let recent_dat = pasta.join("recent.dat");
        let fav_legacy = pasta.join("favorites.txt");
        let recent_legacy = pasta.join("recent.txt");

        let (favoritos, erro_fav) = ler_estado_protegido(&fav_dat);
        let (recentes, erro_recent) = ler_estado_protegido(&recent_dat);

        if let Some(texto) = favoritos {
            self.favoritos = texto.lines().filter(|s| !s.trim().is_empty()).map(str::to_string).collect();
        } else if !fav_dat.exists() {
            if let Ok(texto) = std::fs::read_to_string(&fav_legacy) {
                self.favoritos = texto.lines().filter(|s| !s.trim().is_empty()).map(str::to_string).collect();
            }
        }

        if let Some(texto) = recentes {
            self.recentes = texto.lines().filter(|s| !s.trim().is_empty()).map(str::to_string).take(40).collect();
        } else if !recent_dat.exists() {
            if let Ok(texto) = std::fs::read_to_string(&recent_legacy) {
                self.recentes = texto.lines().filter(|s| !s.trim().is_empty()).map(str::to_string).take(40).collect();
            }
        }

        if ((!fav_dat.exists() && fav_legacy.exists()) || (!recent_dat.exists() && recent_legacy.exists()))
            && !erro_fav && !erro_recent
        {
            match self.salvar_estado() {
                Ok(()) => {
                    if fav_dat.exists() && recent_dat.exists() {
                        let _ = std::fs::remove_file(fav_legacy);
                        let _ = std::fs::remove_file(recent_legacy);
                    }
                }
                Err(erro) => self.status = format!("Não foi possível proteger os dados antigos: {erro}"),
            }
        }
    }

    fn salvar_estado(&self) -> Result<(), String> {
        let pasta = Self::pasta_dados();
        std::fs::create_dir_all(&pasta)
            .map_err(|erro| format!("Não foi possível criar a pasta de dados: {erro}"))?;

        let mut favoritos: Vec<_> = self.favoritos.iter().cloned().collect();
        favoritos.sort();
        gravar_estado_protegido(&pasta.join("favorites.dat"), &favoritos.join("\n"))?;
        gravar_estado_protegido(&pasta.join("recent.dat"), &self.recentes.join("\n"))?;
        Ok(())
    }

    fn abrir_lista_de_teste_local(&mut self) {
        if let Some(path) = std::env::args().nth(1).map(PathBuf::from) {
            self.importar_arquivo(path);
        }
    }

    fn aplicar_lista(&mut self, resultado: ResultadoImportacao) {
        self.catalogo = resultado.catalogo;
        self.pastas_cache = Arc::new(resultado.pastas);
        self.versao_catalogo = self.versao_catalogo.wrapping_add(1);
        self.arquivo_lista = Some(resultado.nome);
        self.aba = "Ao Vivo".into();
        self.pasta = "Todos os canais".into();
        self.selecionado = None;
        let mensagem = if resultado.quantidade_nova == 0 {
            "A lista foi lida, mas não contém canais válidos.".to_string()
        } else {
            format!(
                "Lista adicionada: {} itens novos · {} no catálogo · {} pastas.",
                resultado.quantidade_nova,
                self.catalogo.canais.len(),
                self.pastas_cache.len()
            )
        };
        self.status = match resultado.aviso_persistencia {
            Some(aviso) => format!("{mensagem} · Cache não salvo: {aviso}"),
            None if resultado.quantidade_nova > 0 => format!("{mensagem} · Cache local protegido atualizado."),
            None => mensagem,
        };
    }

    fn caminho_cache_guia() -> PathBuf {
        Self::pasta_dados().join("guide.dat")
    }

    fn preparar_resultado_guia(mut guia: epg::Guia) -> Result<ResultadoGuiaImportacao, String> {
        guia.reconstruir_indices();
        let cache = CacheGuia {
            versao: VERSAO_CACHE_GUIA,
            guia: guia.clone(),
        };
        let aviso_persistencia = match serde_json::to_string(&cache) {
            Ok(texto) if texto.len() as u64 <= LIMITE_CACHE_GUIA_BYTES => {
                gravar_estado_protegido(&Self::caminho_cache_guia(), &texto).err()
            }
            Ok(_) => Some("a grade excede o limite de 128 MB para cache local".into()),
            Err(_) => Some("não foi possível serializar a grade XMLTV".into()),
        };
        Ok(ResultadoGuiaImportacao { guia, aviso_persistencia })
    }

    fn iniciar_restauracao_guia(&mut self) {
        let caminho = Self::caminho_cache_guia();
        let backup = caminho.with_extension("bak");
        if !caminho.exists() && !backup.exists() {
            return;
        }

        let (enviar, receber) = mpsc::channel();
        let iniciado = thread::Builder::new()
            .name("xenatv-epg-cache".into())
            .spawn(move || {
                let resultado = (|| {
                    let (texto, arquivo_encontrado) = ler_estado_protegido(&caminho);
                    let texto = texto.ok_or_else(|| {
                        if arquivo_encontrado {
                            "Não foi possível restaurar o cache XMLTV protegido nem sua cópia de segurança.".to_string()
                        } else {
                            "O cache XMLTV protegido não foi encontrado.".to_string()
                        }
                    })?;
                    let cache: CacheGuia = serde_json::from_str(&texto)
                        .map_err(|_| "O cache XMLTV protegido está inválido.".to_string())?;
                    if cache.versao != VERSAO_CACHE_GUIA {
                        return Err("O cache XMLTV pertence a uma versão incompatível.".into());
                    }
                    let mut guia = cache.guia;
                    guia.reconstruir_indices();
                    Ok(guia)
                })();
                let _ = enviar.send(resultado);
            });

        match iniciado {
            Ok(_) => self.restauracao_epg_em_andamento = Some(receber),
            Err(erro) => self.status = format!("Não foi possível iniciar a restauração XMLTV: {erro}"),
        }
    }

    fn iniciar_importacao_epg(
        &mut self,
        trabalho: impl FnOnce() -> Result<ResultadoGuiaImportacao, String> + Send + 'static,
    ) {
        if self.importacao_epg_em_andamento.is_some() || self.restauracao_epg_em_andamento.is_some() {
            self.status = "Aguarde a operação atual do guia XMLTV terminar.".into();
            return;
        }

        let (enviar, receber) = mpsc::channel();
        let iniciado = thread::Builder::new()
            .name("xenatv-epg-import".into())
            .spawn(move || {
                let _ = enviar.send(trabalho());
            });

        match iniciado {
            Ok(_) => {
                self.importacao_epg_em_andamento = Some(receber);
                self.status = "Importando e analisando a grade XMLTV em segundo plano…".into();
            }
            Err(erro) => self.status = format!("Não foi possível iniciar a importação XMLTV: {erro}"),
        }
    }

    fn importar_epg_url(&mut self) {
        let endereco = self.url_epg.trim().to_string();
        if endereco.is_empty() {
            self.status = "Informe o endereço HTTP/HTTPS do XMLTV.".into();
            return;
        }
        if self.importacao_epg_em_andamento.is_some() || self.restauracao_epg_em_andamento.is_some() {
            self.status = "Já existe uma operação XMLTV em andamento.".into();
            return;
        }

        self.url_epg.clear();
        self.iniciar_importacao_epg(move || {
            let guia = epg::baixar_xmltv(&endereco)?;
            Self::preparar_resultado_guia(guia)
        });
    }

    fn escolher_epg_local(&mut self) {
        if self.importacao_epg_em_andamento.is_some() || self.restauracao_epg_em_andamento.is_some() {
            self.status = "Já existe uma operação XMLTV em andamento.".into();
            return;
        }
        if let Some(caminho) = rfd::FileDialog::new()
            .add_filter("Guia XMLTV", &["xml", "xmltv", "gz"])
            .pick_file()
        {
            self.iniciar_importacao_epg(move || {
                let tamanho = std::fs::metadata(&caminho)
                    .map_err(|erro| format!("Não foi possível verificar o arquivo XMLTV: {erro}"))?
                    .len();
                if tamanho > LIMITE_CACHE_GUIA_BYTES {
                    return Err("O arquivo XMLTV ultrapassa o limite de 128 MB.".into());
                }
                let bytes = std::fs::read(&caminho)
                    .map_err(|erro| format!("Não foi possível ler o arquivo XMLTV: {erro}"))?;
                let guia = epg::parsear_xmltv_bytes(&bytes)?;
                Self::preparar_resultado_guia(guia)
            });
        }
    }

    fn verificar_importacao_epg(&mut self, ctx: &egui::Context) {
        let restauracao = match self.restauracao_epg_em_andamento.as_ref() {
            Some(rx) => match rx.try_recv() {
                Ok(resultado) => Some(resultado),
                Err(TryRecvError::Empty) => None,
                Err(TryRecvError::Disconnected) => Some(Err("A restauração XMLTV foi interrompida.".into())),
            },
            None => None,
        };
        if let Some(resultado) = restauracao {
            self.restauracao_epg_em_andamento = None;
            match resultado {
                Ok(guia) => {
                    let canais = guia.canais.len();
                    let programas = guia.quantidade_programas();
                    self.guia = guia;
                    if self.catalogo.canais.is_empty() {
                        self.status = format!("Guia XMLTV restaurado: {canais} canais · {programas} programas.");
                    }
                }
                Err(erro) => self.status = erro,
            }
        }

        let importacao = match self.importacao_epg_em_andamento.as_ref() {
            Some(rx) => match rx.try_recv() {
                Ok(resultado) => Some(resultado),
                Err(TryRecvError::Empty) => None,
                Err(TryRecvError::Disconnected) => Some(Err("A tarefa de importação XMLTV foi interrompida.".into())),
            },
            None => None,
        };
        if let Some(resultado) = importacao {
            self.importacao_epg_em_andamento = None;
            match resultado {
                Ok(resultado) => {
                    let canais = resultado.guia.canais.len();
                    let programas = resultado.guia.quantidade_programas();
                    self.guia = resultado.guia;
                    self.status = match resultado.aviso_persistencia {
                        Some(aviso) => format!("Guia XMLTV carregado: {canais} canais · {programas} programas. Cache não salvo: {aviso}."),
                        None => format!("Guia XMLTV carregado e salvo com proteção local: {canais} canais · {programas} programas."),
                    };
                }
                Err(erro) => self.status = erro,
            }
        }
        if self.importacao_epg_em_andamento.is_some() || self.restauracao_epg_em_andamento.is_some() {
            ctx.request_repaint_after(Duration::from_millis(120));
        }
    }

    fn iniciar_importacao(&mut self, trabalho: impl FnOnce() -> Result<ResultadoImportacao, String> + Send + 'static) {
        if self.restauracao_catalogo_em_andamento.is_some() {
            self.status = "Aguarde a restauração do catálogo salvo antes de importar outra lista.".into();
            return;
        }
        if self.importacao_em_andamento.is_some() {
            self.status = "Já existe uma importação em andamento.".into();
            return;
        }
        let (enviar, receber) = mpsc::channel();
        thread::spawn(move || {
            let _ = enviar.send(trabalho());
        });
        self.importacao_em_andamento = Some(receber);
        self.status = "Importação em andamento em segundo plano…".into();
    }

    fn importar_arquivo(&mut self, path: PathBuf) {
        self.importar_arquivos(vec![path]);
    }

    fn importar_arquivos(&mut self, paths: Vec<PathBuf>) {
        let catalogo_base = self.catalogo.clone();
        self.iniciar_importacao(move || {
            let quantidade = paths.len();
            let mut tamanho_total = 0u64;
            let mut conteudos = Vec::with_capacity(quantidade);
            for path in paths {
                let tamanho = std::fs::metadata(&path)
                    .map_err(|erro| format!("Não foi possível verificar uma das listas: {erro}"))?
                    .len();
                tamanho_total = acumular_tamanho_importacao(tamanho_total, tamanho)
                    .ok_or_else(|| "O conjunto de listas selecionado ultrapassa o limite de segurança de 128 MB. Importe em lotes menores.".to_string())?;

                let conteudo = std::fs::read_to_string(&path)
                    .map_err(|erro| format!("Não foi possível abrir uma das listas: {erro}"))?;
                // Confere novamente o tamanho efetivamente lido para tratar alterações concorrentes do arquivo.
                let tamanho_lido = conteudo.len() as u64;
                if tamanho_lido > tamanho {
                    tamanho_total = tamanho_total.saturating_sub(tamanho);
                    tamanho_total = acumular_tamanho_importacao(tamanho_total, tamanho_lido)
                        .ok_or_else(|| "O conjunto de listas mudou durante a leitura e ultrapassou 128 MB.".to_string())?;
                }
                conteudos.push(conteudo);
            }

            // Leitura, parsing, contagem e cache protegido acontecem fora da thread da UI.
            let texto = conteudos.join("\n");
            XenaTv::montar_resultado_importacao(
                &catalogo_base,
                &texto,
                format!("{quantidade} lista(s) local(is)"),
            )
        });
    }

    fn importar_url(&mut self) {
        let endereco = self.url_fonte.trim().to_string();
        if self.restauracao_catalogo_em_andamento.is_some() {
            self.status = "Aguarde a restauração do catálogo salvo antes de importar outra lista.".into();
            return;
        }
        if self.importacao_em_andamento.is_some() {
            self.status = "Já existe uma importação em andamento.".into();
            return;
        }
        if endereco.is_empty() {
            self.status = "Informe o endereço HTTP/HTTPS da sua lista.".into();
            return;
        }
        self.url_fonte.clear();
        let catalogo_base = self.catalogo.clone();
        self.iniciar_importacao(move || {
            let texto = fontes::baixar_lista_m3u(&endereco)?;
            XenaTv::montar_resultado_importacao(&catalogo_base, &texto, "Lista remota".into())
        });
    }

    fn importar_xtream(&mut self) {
        let servidor = self.xtream_servidor.trim().to_string();
        let usuario = self.xtream_usuario.trim().to_string();
        // Transfere a senha para um buffer que é zerado ao final da tarefa.
        let senha = Zeroizing::new(std::mem::take(&mut self.xtream_senha));

        if self.restauracao_catalogo_em_andamento.is_some() {
            self.status = "Aguarde a restauração do catálogo salvo antes de importar outra lista.".into();
            return;
        }
        if self.importacao_em_andamento.is_some() {
            self.status = "Já existe uma importação em andamento.".into();
            return;
        }
        if servidor.is_empty() || usuario.is_empty() || senha.is_empty() {
            self.status = "Preencha servidor, usuário e senha Xtream.".into();
            return;
        }

        let catalogo_base = self.catalogo.clone();
        self.iniciar_importacao(move || {
            let texto = fontes::baixar_lista_xtream(&servidor, &usuario, &senha)?;
            XenaTv::montar_resultado_importacao(&catalogo_base, &texto, "Fonte Xtream".into())
        });
    }

    fn verificar_importacao(&mut self, ctx: &egui::Context) {
        self.verificar_importacao_epg(ctx);

        let resultado = match self.importacao_em_andamento.as_ref() {
            Some(recebedor) => match recebedor.try_recv() {
                Ok(resultado) => Some(resultado),
                Err(TryRecvError::Empty) => None,
                Err(TryRecvError::Disconnected) => Some(Err("A tarefa de importação foi encerrada inesperadamente.".into())),
            },
            None => None,
        };
        if let Some(resultado) = resultado {
            self.importacao_em_andamento = None;
            match resultado {
                Ok(resultado) => self.aplicar_lista(resultado),
                Err(erro) => self.status = erro,
            }
        }

        let restauracao = match self.restauracao_catalogo_em_andamento.as_ref() {
            Some(recebedor) => match recebedor.try_recv() {
                Ok(resultado) => Some(resultado),
                Err(TryRecvError::Empty) => None,
                Err(TryRecvError::Disconnected) => Some(Err("A restauração do catálogo foi interrompida.".into())),
            },
            None => None,
        };
        if let Some(restauracao) = restauracao {
            self.restauracao_catalogo_em_andamento = None;
            match restauracao {
                Ok(resultado) => {
                    self.catalogo = resultado.catalogo;
                    self.pastas_cache = Arc::new(resultado.pastas);
                    self.versao_catalogo = self.versao_catalogo.wrapping_add(1);
                    self.arquivo_lista = Some("Catálogo salvo".into());
                    self.status = format!(
                        "Catálogo restaurado: {} itens · {} pastas.",
                        self.catalogo.canais.len(),
                        self.pastas_cache.len()
                    );
                }
                Err(erro) => self.status = erro,
            }
        }

        if self.importacao_em_andamento.is_some() || self.restauracao_catalogo_em_andamento.is_some()
            || self.importacao_epg_em_andamento.is_some() || self.restauracao_epg_em_andamento.is_some()
        {
            ctx.request_repaint_after(Duration::from_millis(120));
        }
    }

    fn escolher_lista(&mut self) {
        if self.restauracao_catalogo_em_andamento.is_some() {
            self.status = "Aguarde a restauração do catálogo salvo antes de importar outra lista.".into();
            return;
        }
        if self.importacao_em_andamento.is_some() {
            self.status = "Aguarde a importação atual terminar antes de adicionar outras listas.".into();
            return;
        }
        if let Some(arquivos) = rfd::FileDialog::new()
            .add_filter("Listas M3U", &["m3u", "m3u8"])
            .pick_files()
        {
            if !arquivos.is_empty() {
                self.importar_arquivos(arquivos);
            }
        }
    }

    fn registrar_recente(&mut self, indice: usize) {
        if let Some(canal) = self.catalogo.canais.get(indice) {
            let url = canal.url.clone();
            let nome = canal.nome.clone();
            self.recentes.retain(|item| item != &url);
            self.recentes.insert(0, url.clone());
            self.recentes.truncate(40);
            self.versao_recentes = self.versao_recentes.wrapping_add(1);
            self.selecionado = Some(indice);
            let modo_video = self.modo_video.clone();
            let status_player = match self.player.play(
                &url,
                self.volume.round().clamp(0.0, 100.0) as u8,
                &modo_video,
            ) {
                Ok(()) => format!("Solicitação enviada ao mpv: {nome}"),
                Err(erro) => format!("Canal selecionado: {nome} · {erro}"),
            };
            self.pausado = false;
            self.status = match self.salvar_estado() {
                Ok(()) => status_player,
                Err(erro) => format!("{status_player} · Histórico não salvo: {erro}"),
            };
        }
    }

    fn alternar_favorito(&mut self, url: &str) {
        let mensagem = if self.favoritos.remove(url) {
            "Favorito removido."
        } else {
            self.favoritos.insert(url.to_string());
            "Favorito adicionado."
        };
        self.versao_favoritos = self.versao_favoritos.wrapping_add(1);
        self.status = match self.salvar_estado() {
            Ok(()) => mensagem.into(),
            Err(erro) => format!("{mensagem} Não foi possível salvar no disco: {erro}"),
        };
    }

    fn indices_visiveis(&mut self) -> Vec<usize> {
        let busca = catalogo::normalizar_busca(self.busca.trim());
        let chave = format!(
            "{}|{}|{}|{}|{}|{}",
            self.aba,
            self.pasta,
            busca,
            self.versao_catalogo,
            self.versao_favoritos,
            self.versao_recentes
        );
        if self.chave_indices_cache == chave {
            return self.indices_cache.as_ref().clone();
        }

        let base: Vec<usize> = match self.aba.as_str() {
            "Favoritos" => self.catalogo.canais.iter().enumerate()
                .filter_map(|(i, c)| self.favoritos.contains(&c.url).then_some(i)).collect(),
            "Recentes" => self.recentes.iter().filter_map(|url|
                self.catalogo.canais.iter().position(|c| &c.url == url)).collect(),
            "Filmes e Séries" => self.catalogo.filtrar(&self.pasta, ""),
            "Ao Vivo" => self.catalogo.filtrar(&self.pasta, ""),
            _ if !busca.is_empty() => (0..self.catalogo.canais.len()).collect(),
            _ => self.catalogo.filtrar(&self.pasta, ""),
        };

        let resultado: Vec<usize> = base.into_iter().filter(|&i| {
            let canal = &self.catalogo.canais[i];
            if self.aba == "Ao Vivo" && canal.tipo != catalogo::TipoConteudo::Canal {
                return false;
            }
            busca.is_empty() || canal.texto_busca.contains(&busca)
        }).collect();

        self.chave_indices_cache = chave;
        self.indices_cache = Arc::new(resultado.clone());
        resultado
    }
    fn selecionar_posicao_visivel(&mut self, posicao: usize) {
        let itens = self.indices_visiveis();
        if let Some(&indice) = itens.get(posicao) {
            if self.selecionado != Some(indice) {
                self.selecionado = Some(indice);
                self.rolagem_pendente = true;
            }
        }
    }

    fn mover_selecao(&mut self, deslocamento: isize) {
        let itens = self.indices_visiveis();
        if itens.is_empty() {
            return;
        }

        let atual = self.selecionado.and_then(|selecionado|
            itens.iter().position(|&indice| indice == selecionado)
        );

        let destino = match atual {
            Some(posicao) => (posicao as isize + deslocamento)
                .clamp(0, itens.len().saturating_sub(1) as isize) as usize,
            None if deslocamento < 0 => itens.len() - 1,
            None => 0,
        };
        self.selecionar_posicao_visivel(destino);
    }

    fn cor_vidro() -> Color32 { Color32::from_rgba_unmultiplied(11, 12, 24, 218) }
    fn acento() -> Color32 { Color32::from_rgb(166, 113, 255) }

    fn selecionar_aba(&mut self, item: &str) {
        self.aba = item.to_string();
        match item {
            "Ao Vivo" => self.pasta = "Todos os canais".into(),
            "Filmes e Séries" => {
                self.categoria_midia = "Filmes e Séries".into();
                self.pasta = "Filmes e Séries".into();
            },
            "Buscar" => self.lista_visivel = true,
            _ => {}
        }
    }

    fn topo(&mut self, ui: &mut egui::Ui) {
        egui::Frame::new()
            .fill(Color32::from_rgba_unmultiplied(12, 13, 25, 205))
            .stroke(Stroke::new(1.0, Color32::from_rgba_unmultiplied(166,113,255,65)))
            .corner_radius(18)
            .inner_margin(egui::Margin::symmetric(18, 10))
            .show(ui, |ui| {
                ui.horizontal_centered(|ui| {
                    ui.label(RichText::new("✦ XenaTV").font(FontId::proportional(22.0)).strong().color(Self::acento()));
                    ui.add_space(16.0);
                    for item in ["Buscar", "Início", "Ao Vivo", "Eventos", "Filmes e Séries", "Favoritos", "Jogos"] {
                        let selected = self.aba == item;
                        let response = ui.selectable_label(selected, RichText::new(item).size(14.0).color(if selected { Color32::WHITE } else { Color32::from_rgb(210,207,225) }));
                        if response.clicked() { self.selecionar_aba(item); }
                    }
                    ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                        if ui.button("⚙ Configurações").clicked() { self.selecionar_aba("Configurações"); }
                    });
                });
            });
    }

    fn painel_canais(&mut self, ui: &mut egui::Ui) {
        egui::Frame::new()
            .fill(Self::cor_vidro())
            .stroke(Stroke::new(1.0, Color32::from_rgba_unmultiplied(166,113,255,95)))
            .corner_radius(22)
            .inner_margin(14)
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    let titulo = match self.aba.as_str() {
                        "Favoritos" => "Seus favoritos",
                        "Recentes" => "Assistidos recentemente",
                        "Filmes e Séries" => "Filmes e Séries",
                        _ => "Canais ao vivo",
                    };
                    ui.heading(RichText::new(titulo).color(Color32::WHITE));
                    ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                        let ocupado = self.importacao_em_andamento.is_some();
                        if ui.add_enabled(!ocupado, egui::Button::new("＋ Importar lista")).clicked() { self.escolher_lista(); }
                        ui.label(RichText::new(format!("{} canais", self.catalogo.canais.len())).color(Color32::from_rgb(190,177,220)));
                    });
                });
                ui.add_space(6.0);
                ui.add(egui::TextEdit::singleline(&mut self.busca).hint_text("⌕ Buscar canal em todas as pastas").desired_width(f32::INFINITY));
                ui.collapsing("＋ Adicionar lista pela internet (M3U/M3U8)", |ui| {
                    ui.add(egui::TextEdit::singleline(&mut self.url_fonte)
                        .hint_text("https://servidor.exemplo/lista.m3u")
                        .desired_width(f32::INFINITY));
                    ui.horizontal(|ui| {
                        let ocupado = self.importacao_em_andamento.is_some();
                        if ui.add_enabled(!ocupado && !self.url_fonte.trim().is_empty(), egui::Button::new("⇩ Carregar lista")).clicked() {
                            self.importar_url();
                        }
                        if ocupado {
                            ui.spinner();
                            ui.label("Baixando e processando…");
                        } else {
                            ui.label("O endereço não será salvo em disco.");
                        }
                    });
                });
                ui.collapsing("▤ Guia de programação XMLTV (EPG)", |ui| {
                    ui.add(egui::TextEdit::singleline(&mut self.url_epg)
                        .hint_text("https://servidor.exemplo/guia.xml")
                        .desired_width(f32::INFINITY));
                    ui.horizontal(|ui| {
                        let ocupado = self.importacao_epg_em_andamento.is_some() || self.restauracao_epg_em_andamento.is_some();
                        if ui.add_enabled(!ocupado && !self.url_epg.trim().is_empty(), egui::Button::new("⇩ Baixar XMLTV")).clicked() {
                            self.importar_epg_url();
                        }
                        if ui.add_enabled(!ocupado, egui::Button::new("Abrir XML local")).clicked() {
                            self.escolher_epg_local();
                        }
                        if ocupado {
                            ui.spinner();
                        }
                    });
                    if !self.guia.programas.is_empty() {
                        ui.label(RichText::new(format!(
                            "Grade carregada: {} canais · {} programas.",
                            self.guia.canais.len(),
                            self.guia.quantidade_programas()
                        )).size(11.0).color(Color32::from_rgb(174,169,190)));
                    } else {
                        ui.label(RichText::new("Importe um XMLTV para exibir o programa atual e o próximo.").size(11.0).color(Color32::from_rgb(174,169,190)));
                    }
                    ui.label(RichText::new("A grade é processada em segundo plano e armazenada localmente com proteção do Windows.").size(10.0).color(Color32::from_rgb(150,145,170)));
                });
                ui.collapsing("✦ Conectar fonte Xtream Codes", |ui| {
                    ui.add(egui::TextEdit::singleline(&mut self.xtream_servidor)
                        .hint_text("https://servidor:porta")
                        .desired_width(f32::INFINITY));
                    ui.add(egui::TextEdit::singleline(&mut self.xtream_usuario)
                        .hint_text("Usuário")
                        .desired_width(f32::INFINITY));
                    ui.add(egui::TextEdit::singleline(&mut self.xtream_senha)
                        .password(true)
                        .hint_text("Senha")
                        .desired_width(f32::INFINITY));
                    ui.horizontal(|ui| {
                        let ocupado = self.importacao_em_andamento.is_some();
                        let preenchido = !self.xtream_servidor.trim().is_empty()
                            && !self.xtream_usuario.trim().is_empty()
                            && !self.xtream_senha.is_empty();
                        if ui.add_enabled(!ocupado && preenchido, egui::Button::new("Conectar Xtream")).clicked() {
                            self.importar_xtream();
                        }
                        ui.label("Credenciais não são salvas. Prefira HTTPS para proteger o acesso.");
                    });
                });
                ui.add_space(8.0);

                if self.aba == "Ao Vivo" || self.aba == "Buscar" {
                    ui.horizontal_wrapped(|ui| {
                        for nome in ["Todos os canais", "Recentes", "Favoritos"] {
                            if ui.selectable_label(self.pasta == nome, nome).clicked() {
                                if nome == "Recentes" { self.selecionar_aba("Recentes"); }
                                else if nome == "Favoritos" { self.selecionar_aba("Favoritos"); }
                                else { self.pasta = nome.into(); }
                            }
                        }
                    });
                    ui.separator();
                    ui.label(RichText::new("PASTAS ORIGINAIS E CATEGORIAS").strong().color(Self::acento()));
                    let pastas = Arc::clone(&self.pastas_cache);
                    let total_selecionado = pastas.iter()
                        .find(|(nome, _)| nome == &self.pasta)
                        .map(|(_, total)| *total)
                        .unwrap_or(0);
                    egui::ComboBox::from_id_salt("xenatv_folder_selector")
                        .selected_text(format!("▰ {} ({})", self.pasta, total_selecionado))
                        .width(ui.available_width())
                        .show_ui(ui, |ui| {
                            for (nome, total) in pastas.iter() {
                                ui.selectable_value(
                                    &mut self.pasta,
                                    nome.clone(),
                                    format!("{} ({})", nome, total),
                                );
                            }
                        });
                    ui.separator();
                } else if self.aba == "Filmes e Séries" {
                    ui.horizontal_wrapped(|ui| {
                        for nome in ["Filmes e Séries", "Filmes", "Séries"] {
                            if ui.selectable_label(self.categoria_midia == nome, nome).clicked() {
                                self.categoria_midia = nome.into();
                                self.pasta = nome.into();
                            }
                        }
                    });
                    let grupos_midia = self.catalogo.pastas_de_midia(&self.categoria_midia);
                    if !grupos_midia.is_empty() {
                        let grupo_selecionado = grupos_midia.iter().any(|(nome, _)| nome == &self.pasta);
                        egui::ComboBox::from_id_salt("xenatv_media_folder_selector")
                            .selected_text(if grupo_selecionado { self.pasta.clone() } else { "Todas as coleções".into() })
                            .width(ui.available_width())
                            .show_ui(ui, |ui| {
                                ui.selectable_value(
                                    &mut self.pasta,
                                    self.categoria_midia.clone(),
                                    "Todas as coleções",
                                );
                                for (nome, total) in &grupos_midia {
                                    ui.selectable_value(
                                        &mut self.pasta,
                                        nome.clone(),
                                        format!("{nome} ({total})"),
                                    );
                                }
                            });
                    }
                    ui.separator();
                }

                let encontrados = self.indices_visiveis();
                if encontrados.is_empty() {
                    ui.add_space(24.0);
                    ui.vertical_centered(|ui| {
                        let mensagem = if self.catalogo.canais.is_empty() {
                            "Importe uma lista M3U/M3U8 para carregar seus canais."
                        } else if self.aba == "Favoritos" {
                            "Você ainda não marcou canais como favoritos."
                        } else if self.aba == "Recentes" {
                            "Os canais selecionados aparecerão aqui."
                        } else {
                            "Nenhum item nesta pasta ou pesquisa."
                        };
                        ui.label(RichText::new(mensagem).color(Color32::from_rgb(185,181,202)));
                        if ui.button("Importar lista M3U").clicked() { self.escolher_lista(); }
                    });
                } else {
                    let altura_livre = ui.available_height();
                    let rolar_para_selecao = if self.rolagem_pendente {
                        self.rolagem_pendente = false;
                        self.selecionado.and_then(|selecionado|
                            encontrados.iter().position(|&indice| indice == selecionado)
                        ).map(|posicao| (posicao as f32 * ALTURA_LINHA_CANAL - altura_livre * 0.5).max(0.0))
                    } else {
                        None
                    };
                    let mut lista = egui::ScrollArea::vertical().auto_shrink([false,false]);
                    if let Some(offset) = rolar_para_selecao {
                        lista = lista.vertical_scroll_offset(offset);
                    }
                    lista.show_rows(ui, ALTURA_LINHA_CANAL, encontrados.len(), |ui, range| {
                        for pos in range {
                            let indice = encontrados[pos];
                            let canal = &self.catalogo.canais[indice];
                            let nome = canal.nome.clone();
                            let grupo = canal.grupo.clone();
                            let url = canal.url.clone();
                            let logo = canal.logo.clone();
                            let tvg_id = canal.tvg_id.clone();
                            let tipo = canal.tipo;
                            let programa = if tipo == catalogo::TipoConteudo::Canal && !self.guia.programas.is_empty() {
                                let agora = SystemTime::now().duration_since(UNIX_EPOCH)
                                    .unwrap_or_default().as_secs() as i64;
                                self.guia.atual_e_proximo(tvg_id.as_deref(), &nome, agora)
                                    .map(|(atual, proximo)| match proximo {
                                        Some(proximo) => format!("AGORA: {}  ·  A SEGUIR: {}", atual.titulo, proximo.titulo),
                                        None => format!("AGORA: {}", atual.titulo),
                                    })
                            } else {
                                None
                            };
                            let favorito = self.favoritos.contains(&url);
                            let selecionado = self.selecionado == Some(indice);

                            egui::Frame::new()
                                .fill(if selecionado { Color32::from_rgba_unmultiplied(130,85,220,48) } else { Color32::from_rgba_unmultiplied(255,255,255,8) })
                                .stroke(Stroke::new(if selecionado { 1.0 } else { 0.0 }, Self::acento()))
                                .corner_radius(10)
                                .inner_margin(8)
                                .show(ui, |ui| {
                                    ui.horizontal(|ui| {
                                        ui.label(RichText::new(format!("{:>3}", indice+1)).color(Self::acento()).monospace());
                                        if let Some(endereco_logo) = logo.as_deref() {
                                            if let Some(textura) = self.logo_cache.textura(endereco_logo) {
                                                ui.add(egui::Image::new((textura.id(), Vec2::new(42.0, 42.0))).fit_to_exact_size(Vec2::new(42.0, 42.0)));
                                            } else {
                                                self.logo_cache.solicitar(endereco_logo);
                                                ui.allocate_ui(Vec2::new(42.0, 42.0), |ui| {
                                                    ui.centered_and_justified(|ui| {
                                                        ui.label(RichText::new("✦").color(Self::acento()).size(18.0));
                                                    });
                                                });
                                            }
                                        } else {
                                            ui.allocate_ui(Vec2::new(42.0, 42.0), |ui| {
                                                ui.centered_and_justified(|ui| {
                                                    ui.label(RichText::new("✦").color(Self::acento()).size(18.0));
                                                });
                                            });
                                        }
                                        let clicou = ui.vertical(|ui| {
                                            let resposta = ui.selectable_label(selecionado, RichText::new(&nome).strong().color(Color32::WHITE));
                                            if let Some(programa) = programa.as_deref() {
                                                ui.label(RichText::new(programa).size(10.0).color(Color32::from_rgb(174,169,190)));
                                            }
                                            resposta.clicked()
                                        }).inner;
                                        if clicou {
                                            self.registrar_recente(indice);
                                        }
                                        ui.label(RichText::new(grupo).size(11.0).color(Color32::from_rgb(174,169,190)));
                                        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                                            if ui.button(if favorito { "★" } else { "☆" }).clicked() {
                                                self.alternar_favorito(&url);
                                            }
                                        });
                                    });
                                });
                        }
                    });
                }
                ui.add_space(4.0);
                ui.horizontal(|ui| {
                    if ui.button(if self.pausado { "▶ Retomar" } else { "Ⅱ Pausar" }).clicked() {
                        match self.player.alternar_pause() {
                            Ok(()) => {
                                self.pausado = !self.pausado;
                                self.status = if self.pausado { "Pausa solicitada ao mpv.".into() } else { "Retomada solicitada ao mpv.".into() };
                            }
                            Err(erro) => self.status = erro,
                        }
                    }
                    if ui.button("■ Parar").clicked() {
                        match self.player.parar() {
                            Ok(()) => self.status = "Parada solicitada ao mpv.".into(),
                            Err(erro) => self.status = erro,
                        }
                        self.pausado = false;
                    }
                    if ui.button("↶ 10s").clicked() {
                        self.status = match self.player.buscar_relativo(-10) {
                            Ok(()) => "Recuo solicitado: 10 segundos.".into(),
                            Err(erro) => erro,
                        };
                    }
                    if ui.button("10s ↷").clicked() {
                        self.status = match self.player.buscar_relativo(10) {
                            Ok(()) => "Avanço solicitado: 10 segundos.".into(),
                            Err(erro) => erro,
                        };
                    }
                    if ui.button(if self.mutado { "🔇 Ativar som" } else { "🔊 Silenciar" }).clicked() {
                        let novo_estado = !self.mutado;
                        match self.player.definir_mudo(novo_estado) {
                            Ok(()) => {
                                self.mutado = novo_estado;
                                self.status = if self.mutado { "Áudio silenciado.".into() } else { "Áudio ativado.".into() };
                            }
                            Err(erro) => self.status = erro,
                        }
                    }
                    let volume_alterado = ui.add(
                        egui::Slider::new(&mut self.volume, 0.0..=100.0).text("Volume")
                    ).changed();
                    if volume_alterado {
                        if self.player.esta_ativo() {
                            if let Err(erro) = self.player.volume(self.volume.round().clamp(0.0, 100.0) as u8) {
                                self.status = format!("Volume salvo para a próxima reprodução: {erro}");
                            }
                        }
                        if let Err(erro) = self.salvar_config_volume() {
                            self.status = format!("Volume atualizado, mas não foi possível salvá-lo: {erro}");
                        }
                    }
                });
                ui.collapsing("Áudio, legendas e imagem", |ui| {
                    let player_ativo = self.player.esta_ativo();
                    ui.horizontal_wrapped(|ui| {
                        if ui.add_enabled(player_ativo, egui::Button::new("♪ Próxima faixa de áudio")).clicked() {
                            self.status = match self.player.proxima_faixa_audio() {
                                Ok(()) => "Troca de faixa de áudio solicitada.".into(),
                                Err(erro) => erro,
                            };
                        }
                        if ui.add_enabled(player_ativo, egui::Button::new("CC Próxima legenda")).clicked() {
                            self.status = match self.player.proxima_faixa_legenda() {
                                Ok(()) => "Troca de faixa de legenda solicitada.".into(),
                                Err(erro) => erro,
                            };
                        }
                        if ui.add_enabled(player_ativo, egui::Button::new("Mostrar/ocultar legendas")).clicked() {
                            self.status = match self.player.alternar_legendas() {
                                Ok(()) => "Visibilidade das legendas alterada.".into(),
                                Err(erro) => erro,
                            };
                        }
                    });
                    ui.horizontal(|ui| {
                        ui.label("Enquadramento");
                        let mut novo_modo = self.modo_video.clone();
                        egui::ComboBox::from_id_salt("xenatv_video_fit_mode")
                            .selected_text(&self.modo_video)
                            .show_ui(ui, |ui| {
                                for nome in ["Ajustar", "Preencher", "Original"] {
                                    ui.selectable_value(&mut novo_modo, nome.to_string(), nome);
                                }
                            });
                        if novo_modo != self.modo_video {
                            self.modo_video = novo_modo;
                            let feedback = if player_ativo {
                                match self.player.definir_modo_video(&self.modo_video) {
                                    Ok(()) => format!("Enquadramento alterado: {}.", self.modo_video),
                                    Err(erro) => erro,
                                }
                            } else {
                                format!("Enquadramento {} será aplicado na próxima reprodução.", self.modo_video)
                            };
                            self.status = match self.salvar_config_modo_video() {
                                Ok(()) => feedback,
                                Err(erro) => format!("{feedback} A preferência não foi salva: {erro}"),
                            };
                        }
                    });
                });
                ui.label(RichText::new(&self.status).size(11.0).color(Color32::from_rgb(174,169,190)));
            });
    }

    fn tela_inicio(&mut self, ui: &mut egui::Ui) {
        let pastas_ativas = self.pastas_cache.iter().filter(|(_, total)| *total > 0).count();

        // A Home usa somente itens que existem de fato no histórico e nos favoritos.
        let recentes_home: Vec<(usize, String, String, Option<String>)> = self.recentes.iter()
            .take(8)
            .filter_map(|url| {
                self.catalogo.canais.iter().position(|canal| &canal.url == url)
                    .map(|indice| {
                        let canal = &self.catalogo.canais[indice];
                        (indice, canal.nome.clone(), canal.grupo.clone(), canal.logo.clone())
                    })
            })
            .collect();

        let favoritos_home: Vec<(usize, String, String, Option<String>)> = self.catalogo.canais.iter()
            .enumerate()
            .filter(|(_, canal)| self.favoritos.contains(&canal.url))
            .take(8)
            .map(|(indice, canal)| {
                (indice, canal.nome.clone(), canal.grupo.clone(), canal.logo.clone())
            })
            .collect();

        let filmes_home: Vec<(usize, String, String, Option<String>)> = self.catalogo.canais.iter()
            .enumerate()
            .filter(|(_, canal)| canal.tipo == catalogo::TipoConteudo::Filme)
            .take(8)
            .map(|(indice, canal)| {
                (indice, canal.nome.clone(), canal.grupo.clone(), canal.logo.clone())
            })
            .collect();

        let episodios_home: Vec<(usize, String, String, Option<String>)> = self.catalogo.canais.iter()
            .enumerate()
            .filter(|(_, canal)| canal.tipo == catalogo::TipoConteudo::Episodio)
            .take(8)
            .map(|(indice, canal)| {
                (indice, canal.nome.clone(), canal.grupo.clone(), canal.logo.clone())
            })
            .collect();

        egui::Frame::new()
            .fill(Color32::from_rgba_unmultiplied(16, 17, 35, 238))
            .stroke(Stroke::new(1.0, Color32::from_rgba_unmultiplied(166, 113, 255, 110)))
            .corner_radius(26)
            .inner_margin(28)
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    ui.label(RichText::new("✦ XenaTV").size(18.0).strong().color(Self::acento()));
                    ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                        ui.label(RichText::new("WINDOWS · EXPERIMENTAL").size(10.0).color(Color32::from_rgb(175, 164, 205)));
                    });
                });
                ui.add_space(18.0);
                ui.label(RichText::new("Sua televisão.").size(36.0).strong().color(Color32::WHITE));
                ui.label(RichText::new("Do seu jeito.").size(36.0).strong().color(Self::acento()));
                ui.add_space(8.0);
                ui.label(RichText::new("Acesse seus canais, filmes e séries em uma experiência de tela cheia.").size(14.0).color(Color32::from_rgb(195, 190, 214)));
                ui.add_space(22.0);

                ui.horizontal_wrapped(|ui| {
                    for (rotulo, valor) in [
                        ("CANAIS", self.catalogo.canais.len()),
                        ("PASTAS ATIVAS", pastas_ativas),
                        ("FAVORITOS", self.favoritos.len()),
                        ("RECENTES", self.recentes.len()),
                    ] {
                        egui::Frame::new()
                            .fill(Color32::from_rgba_unmultiplied(255, 255, 255, 9))
                            .corner_radius(12)
                            .inner_margin(12)
                            .show(ui, |ui| {
                                ui.label(RichText::new(rotulo).size(9.0).strong().color(Color32::from_rgb(170, 163, 194)));
                                ui.label(RichText::new(valor.to_string()).size(24.0).strong().color(Color32::WHITE));
                            });
                    }
                });

                ui.add_space(24.0);
                ui.horizontal_wrapped(|ui| {
                    if ui.button(RichText::new("▶  Assistir Ao Vivo").strong()).clicked() {
                        self.selecionar_aba("Ao Vivo");
                    }
                    if ui.button(RichText::new("▣  Filmes e Séries").strong()).clicked() {
                        self.selecionar_aba("Filmes e Séries");
                    }
                    if ui.button("＋ Importar listas").clicked() {
                        self.escolher_lista();
                    }
                });

                ui.add_space(20.0);
                ui.separator();
                ui.horizontal(|ui| {
                    ui.heading(RichText::new("Continuar assistindo").color(Color32::WHITE));
                    ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                        if ui.small_button("Ver todos").clicked() {
                            self.selecionar_aba("Recentes");
                        }
                    });
                });

                if recentes_home.is_empty() {
                    ui.label(RichText::new("Os canais que você reproduzir aparecerão aqui.").size(12.0).color(Color32::from_rgb(174, 169, 190)));
                } else {
                    egui::ScrollArea::horizontal().auto_shrink([false, true]).show(ui, |ui| {
                        ui.horizontal(|ui| {
                            for (indice, nome, grupo, logo) in recentes_home {
                                let textura = logo.as_deref().and_then(|url| self.logo_cache.textura(url));
                                if textura.is_none() {
                                    if let Some(url) = logo.as_deref() {
                                        self.logo_cache.solicitar(url);
                                    }
                                }
                                let clicou = egui::Frame::new()
                                    .fill(Color32::from_rgba_unmultiplied(255, 255, 255, 10))
                                    .stroke(Stroke::new(1.0, Color32::from_rgba_unmultiplied(166, 113, 255, 50)))
                                    .corner_radius(14)
                                    .inner_margin(10)
                                    .show(ui, |ui| {
                                        ui.set_min_width(190.0);
                                        ui.horizontal(|ui| {
                                            if let Some(textura) = textura {
                                                ui.add(egui::Image::new((textura.id(), Vec2::new(48.0, 48.0))).fit_to_exact_size(Vec2::new(48.0, 48.0)));
                                            } else {
                                                ui.allocate_ui(Vec2::new(48.0, 48.0), |ui| {
                                                    ui.centered_and_justified(|ui| {
                                                        ui.label(RichText::new("✦").size(20.0).color(Self::acento()));
                                                    });
                                                });
                                            }
                                            ui.vertical(|ui| {
                                                let resposta = ui.add_sized(
                                                    [125.0, 38.0],
                                                    egui::Button::new(RichText::new(&nome).strong().color(Color32::WHITE)),
                                                );
                                                ui.label(RichText::new(&grupo).size(10.0).color(Color32::from_rgb(174, 169, 190)));
                                                resposta.clicked()
                                            }).inner
                                        }).inner
                                    }).inner;
                                if clicou {
                                    self.registrar_recente(indice);
                                }
                            }
                        });
                    });
                }

                if !filmes_home.is_empty() {
                    ui.add_space(16.0);
                    ui.separator();
                    ui.horizontal(|ui| {
                        ui.heading(RichText::new("Filmes disponíveis").color(Color32::WHITE));
                        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                            if ui.small_button("Ver filmes").clicked() {
                                self.selecionar_aba("Filmes e Séries");
                                self.categoria_midia = "Filmes".into();
                                self.pasta = "Filmes".into();
                            }
                        });
                    });
                    egui::ScrollArea::horizontal().auto_shrink([false, true]).show(ui, |ui| {
                        ui.horizontal(|ui| {
                            for (indice, nome, grupo, logo) in filmes_home {
                                let textura = logo.as_deref().and_then(|url| self.logo_cache.textura(url));
                                if textura.is_none() {
                                    if let Some(url) = logo.as_deref() {
                                        self.logo_cache.solicitar(url);
                                    }
                                }
                                let clicou = egui::Frame::new()
                                    .fill(Color32::from_rgba_unmultiplied(255, 255, 255, 10))
                                    .stroke(Stroke::new(1.0, Color32::from_rgba_unmultiplied(166, 113, 255, 50)))
                                    .corner_radius(14)
                                    .inner_margin(10)
                                    .show(ui, |ui| {
                                        ui.set_min_width(190.0);
                                        ui.horizontal(|ui| {
                                            if let Some(textura) = textura {
                                                ui.add(egui::Image::new((textura.id(), Vec2::new(48.0, 48.0))).fit_to_exact_size(Vec2::new(48.0, 48.0)));
                                            } else {
                                                ui.allocate_ui(Vec2::new(48.0, 48.0), |ui| {
                                                    ui.centered_and_justified(|ui| {
                                                        ui.label(RichText::new("▣").size(18.0).color(Self::acento()));
                                                    });
                                                });
                                            }
                                            ui.vertical(|ui| {
                                                let resposta = ui.add_sized(
                                                    [125.0, 38.0],
                                                    egui::Button::new(RichText::new(&nome).strong().color(Color32::WHITE)),
                                                );
                                                ui.label(RichText::new(&grupo).size(10.0).color(Color32::from_rgb(174, 169, 190)));
                                                resposta.clicked()
                                            }).inner
                                        }).inner
                                    }).inner;
                                if clicou {
                                    self.registrar_recente(indice);
                                }
                            }
                        });
                    });
                }

                if !episodios_home.is_empty() {
                    ui.add_space(16.0);
                    ui.separator();
                    ui.horizontal(|ui| {
                        ui.vertical(|ui| {
                            ui.heading(RichText::new("Episódios identificados").color(Color32::WHITE));
                            ui.label(RichText::new("Detectados pelos dados da lista importada").size(10.0).color(Color32::from_rgb(174, 169, 190)));
                        });
                        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                            if ui.small_button("Ver séries").clicked() {
                                self.selecionar_aba("Filmes e Séries");
                                self.categoria_midia = "Séries".into();
                                self.pasta = "Séries".into();
                            }
                        });
                    });
                    egui::ScrollArea::horizontal().auto_shrink([false, true]).show(ui, |ui| {
                        ui.horizontal(|ui| {
                            for (indice, nome, grupo, logo) in episodios_home {
                                let textura = logo.as_deref().and_then(|url| self.logo_cache.textura(url));
                                if textura.is_none() {
                                    if let Some(url) = logo.as_deref() {
                                        self.logo_cache.solicitar(url);
                                    }
                                }
                                let clicou = egui::Frame::new()
                                    .fill(Color32::from_rgba_unmultiplied(255, 255, 255, 10))
                                    .stroke(Stroke::new(1.0, Color32::from_rgba_unmultiplied(166, 113, 255, 50)))
                                    .corner_radius(14)
                                    .inner_margin(10)
                                    .show(ui, |ui| {
                                        ui.set_min_width(190.0);
                                        ui.horizontal(|ui| {
                                            if let Some(textura) = textura {
                                                ui.add(egui::Image::new((textura.id(), Vec2::new(48.0, 48.0))).fit_to_exact_size(Vec2::new(48.0, 48.0)));
                                            } else {
                                                ui.allocate_ui(Vec2::new(48.0, 48.0), |ui| {
                                                    ui.centered_and_justified(|ui| {
                                                        ui.label(RichText::new("▶").size(18.0).color(Self::acento()));
                                                    });
                                                });
                                            }
                                            ui.vertical(|ui| {
                                                let resposta = ui.add_sized(
                                                    [125.0, 38.0],
                                                    egui::Button::new(RichText::new(&nome).strong().color(Color32::WHITE)),
                                                );
                                                ui.label(RichText::new(&grupo).size(10.0).color(Color32::from_rgb(174, 169, 190)));
                                                resposta.clicked()
                                            }).inner
                                        }).inner
                                    }).inner;
                                if clicou {
                                    self.registrar_recente(indice);
                                }
                            }
                        });
                    });
                }

                if !favoritos_home.is_empty() {
                    ui.add_space(16.0);
                    ui.separator();
                    ui.horizontal(|ui| {
                        ui.heading(RichText::new("Seus favoritos").color(Color32::WHITE));
                        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                            if ui.small_button("Ver todos").clicked() {
                                self.selecionar_aba("Favoritos");
                            }
                        });
                    });
                    egui::ScrollArea::horizontal().auto_shrink([false, true]).show(ui, |ui| {
                        ui.horizontal(|ui| {
                            for (indice, nome, grupo, logo) in favoritos_home {
                                let textura = logo.as_deref().and_then(|url| self.logo_cache.textura(url));
                                if textura.is_none() {
                                    if let Some(url) = logo.as_deref() {
                                        self.logo_cache.solicitar(url);
                                    }
                                }
                                let clicou = egui::Frame::new()
                                    .fill(Color32::from_rgba_unmultiplied(255, 255, 255, 10))
                                    .corner_radius(14)
                                    .inner_margin(10)
                                    .show(ui, |ui| {
                                        ui.set_min_width(190.0);
                                        ui.horizontal(|ui| {
                                            if let Some(textura) = textura {
                                                ui.add(egui::Image::new((textura.id(), Vec2::new(48.0, 48.0))).fit_to_exact_size(Vec2::new(48.0, 48.0)));
                                            } else {
                                                ui.allocate_ui(Vec2::new(48.0, 48.0), |ui| {
                                                    ui.centered_and_justified(|ui| {
                                                        ui.label(RichText::new("★").size(20.0).color(Self::acento()));
                                                    });
                                                });
                                            }
                                            ui.vertical(|ui| {
                                                let resposta = ui.add_sized(
                                                    [125.0, 38.0],
                                                    egui::Button::new(RichText::new(&nome).strong().color(Color32::WHITE)),
                                                );
                                                ui.label(RichText::new(&grupo).size(10.0).color(Color32::from_rgb(174, 169, 190)));
                                                resposta.clicked()
                                            }).inner
                                        }).inner
                                    }).inner;
                                if clicou {
                                    self.registrar_recente(indice);
                                }
                            }
                        });
                    });
                }

                ui.add_space(18.0);
                if self.catalogo.canais.is_empty() {
                    ui.label(RichText::new("Comece importando uma lista M3U/M3U8 local ou conectando uma fonte remota/Xtream na área Ao Vivo.").color(Color32::from_rgb(190, 184, 210)));
                } else if let Some(nome) = &self.arquivo_lista {
                    ui.label(RichText::new(format!("Última fonte adicionada: {nome}")).size(11.0).color(Color32::from_rgb(170, 164, 190)));
                }
                ui.label(RichText::new(&self.status).size(11.0).color(Color32::from_rgb(170, 164, 190)));
            });
    }

    fn tela_informativa(&mut self, ui: &mut egui::Ui) {
        egui::Frame::new()
            .fill(Self::cor_vidro())
            .stroke(Stroke::new(1.0, Color32::from_rgba_unmultiplied(166, 113, 255, 70)))
            .corner_radius(22)
            .inner_margin(26)
            .show(ui, |ui| {
                match self.aba.as_str() {
                    "Eventos" => {
                        ui.heading(RichText::new("Eventos").size(30.0).color(Color32::WHITE));
                        ui.add_space(8.0);
                        ui.label(RichText::new("Esta área será preenchida quando houver uma fonte real de eventos ligada à programação. Nenhum evento fictício será exibido.").color(Color32::from_rgb(190,184,210)));
                    }
                    "Jogos" => {
                        ui.heading(RichText::new("Jogos").size(30.0).color(Color32::WHITE));
                        ui.label(RichText::new("Agenda e resultados reais · próximos 7 dias").size(12.0).color(Color32::from_rgb(174,169,190)));
                        ui.add_space(12.0);
                        ui.label(RichText::new("CHAVE DA API").strong().color(Self::acento()));
                        ui.add(egui::TextEdit::singleline(&mut self.jogos_token)
                            .password(true)
                            .hint_text("Cole sua chave pessoal football-data.org")
                            .desired_width(f32::INFINITY));
                        ui.horizontal_wrapped(|ui| {
                            if ui.button("Salvar chave protegida").clicked() {
                                self.salvar_token_jogos();
                            }
                            if ui.add_enabled(!self.jogos_token.trim().is_empty() && self.buscar_jogos_em_andamento.is_none(), egui::Button::new("↻ Atualizar jogos")).clicked() {
                                self.buscar_jogos();
                            }
                            if ui.add_enabled(!self.jogos_token.is_empty() && self.buscar_jogos_em_andamento.is_none(), egui::Button::new("Remover chave")).clicked() {
                                self.remover_token_jogos();
                            }
                            if self.buscar_jogos_em_andamento.is_some() {
                                ui.spinner();
                            }
                        });
                        ui.label(RichText::new(&self.jogos_status).size(11.0).color(Color32::from_rgb(174,169,190)));
                        ui.add_space(12.0);
                        if self.jogos_lista.is_empty() {
                            ui.label(RichText::new("Depois de conectar sua chave e atualizar, as partidas cobertas pelo seu plano aparecerão aqui.").color(Color32::from_rgb(190,184,210)));
                        } else {
                            egui::ScrollArea::vertical().max_height(420.0).show(ui, |ui| {
                                for partida in &self.jogos_lista {
                                    egui::Frame::new()
                                        .fill(Color32::from_rgba_unmultiplied(255,255,255,9))
                                        .stroke(Stroke::new(1.0, Color32::from_rgba_unmultiplied(166,113,255,45)))
                                        .corner_radius(12)
                                        .inner_margin(12)
                                        .show(ui, |ui| {
                                            ui.horizontal(|ui| {
                                                ui.label(RichText::new(partida.horario_local()).strong().color(Self::acento()));
                                                ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                                                    ui.label(RichText::new(partida.status_resumido()).size(10.0).color(Color32::from_rgb(174,169,190)));
                                                });
                                            });
                                            ui.label(RichText::new(partida.competicao_nome()).size(10.0).color(Color32::from_rgb(174,169,190)));
                                            let largura_mandante = (ui.available_width() * 0.40).max(100.0);
                                            ui.horizontal(|ui| {
                                                ui.add_sized([largura_mandante, 28.0], egui::Label::new(RichText::new(partida.mandante_nome()).strong().color(Color32::WHITE)));
                                                ui.label(RichText::new(partida.placar_ou_vs()).size(17.0).strong().color(Color32::WHITE));
                                                ui.label(RichText::new(partida.visitante_nome()).strong().color(Color32::WHITE));
                                            });
                                        });
                                    ui.add_space(6.0);
                                }
                            });
                        }
                        ui.add_space(8.0);
                        ui.label(RichText::new("Dados fornecidos por football-data.org. A cobertura de competições depende do plano associado à sua chave; a API aplica limites de requisição.").size(10.0).color(Color32::from_rgb(150,145,170)));
                        ui.hyperlink_to("Criar/gerenciar chave pessoal", "https://www.football-data.org/client/register");
                    }
                    "Configurações" => {
                        ui.heading(RichText::new("Configurações").size(30.0).color(Color32::WHITE));
                        ui.add_space(14.0);
                        ui.label(RichText::new("PLAYER DE VÍDEO").strong().color(Self::acento()));
                        match self.player.caminho_executavel_detectado() {
                            Some(caminho) => {
                                ui.label(RichText::new("mpv encontrado").strong().color(Color32::from_rgb(130, 220, 160)));
                                ui.label(caminho.display().to_string());
                            }
                            None => {
                                ui.label(RichText::new("mpv.exe não encontrado").strong().color(Color32::from_rgb(245, 180, 115)));
                                ui.label("Instale uma compilação do mpv para Windows ou configure XENATV_MPV_PATH.");
                            }
                        }
                        ui.horizontal(|ui| {
                            if ui.button("Localizar mpv.exe").clicked() {
                                self.escolher_mpv();
                            }
                            ui.label("O caminho selecionado fica salvo neste computador.");
                        });
                        ui.add_space(12.0);
                        let volume_alterado = ui.add(
                            egui::Slider::new(&mut self.volume, 0.0..=100.0).text("Volume padrão")
                        ).changed();
                        if volume_alterado {
                            if self.player.esta_ativo() {
                                if let Err(erro) = self.player.volume(self.volume.round().clamp(0.0, 100.0) as u8) {
                                    self.status = format!("Volume ajustado para a próxima reprodução: {erro}");
                                }
                            } else {
                                self.status = "Volume padrão atualizado; será aplicado na próxima reprodução.".into();
                            }
                            if let Err(erro) = self.salvar_config_volume() {
                                self.status = format!("Volume atualizado, mas não foi possível salvá-lo: {erro}");
                            }
                        }
                        ui.label(format!("Itens no catálogo: {}", self.catalogo.canais.len()));
                        ui.label("Favoritos e histórico são protegidos com DPAPI do Windows.");
                        ui.add_space(14.0);
                        if ui.button("＋ Importar lista M3U/M3U8").clicked() {
                            self.escolher_lista();
                        }
                    }
                    _ => {
                        ui.heading(RichText::new("XenaTV").size(30.0).color(Color32::WHITE));
                        ui.label("Sua televisão, do seu jeito.");
                    }
                }
            });
    }
}

impl eframe::App for XenaTv {
    fn clear_color(&self, _visuals: &egui::Visuals) -> [f32; 4] {
        [0.0, 0.0, 0.0, 0.0]
    }

    fn ui(&mut self, ui: &mut egui::Ui, _frame: &mut eframe::Frame) {
        let ctx = ui.ctx().clone();
        ctx.set_visuals(egui::Visuals::dark());
        self.logo_cache.coletar(&ctx);

        let (f11, tecla_lista, tecla_favorito, tecla_guia, enter,
            cima, baixo, pagina_cima, pagina_baixo, inicio_lista, fim_lista,
            esquerda, direita, espaco, tecla_mudo) = ctx.input(|i| (
            i.key_pressed(egui::Key::F11),
            i.key_pressed(egui::Key::L),
            i.key_pressed(egui::Key::S),
            i.key_pressed(egui::Key::G),
            i.key_pressed(egui::Key::Enter),
            i.key_pressed(egui::Key::ArrowUp),
            i.key_pressed(egui::Key::ArrowDown),
            i.key_pressed(egui::Key::PageUp),
            i.key_pressed(egui::Key::PageDown),
            i.key_pressed(egui::Key::Home),
            i.key_pressed(egui::Key::End),
            i.key_pressed(egui::Key::ArrowLeft),
            i.key_pressed(egui::Key::ArrowRight),
            i.key_pressed(egui::Key::Space),
            i.key_pressed(egui::Key::M),
        ));
        if f11 {
            self.tela_cheia = !self.tela_cheia;
            ctx.send_viewport_cmd(egui::ViewportCommand::Fullscreen(self.tela_cheia));
        }

        // Os atalhos globais não interferem na digitação em campos de texto.
        if !ctx.egui_wants_keyboard_input() {
            if tecla_lista || tecla_guia { self.lista_visivel = !self.lista_visivel; }
            if cima { self.mover_selecao(-1); }
            if baixo { self.mover_selecao(1); }
            if pagina_cima { self.mover_selecao(-10); }
            if pagina_baixo { self.mover_selecao(10); }
            if inicio_lista { self.selecionar_posicao_visivel(0); }
            if fim_lista {
                let total = self.indices_visiveis().len();
                if total > 0 { self.selecionar_posicao_visivel(total - 1); }
            }
            if esquerda {
                self.status = match self.player.buscar_relativo(-10) {
                    Ok(()) => "Recuo solicitado: 10 segundos.".into(),
                    Err(erro) => erro,
                };
            }
            if direita {
                self.status = match self.player.buscar_relativo(10) {
                    Ok(()) => "Avanço solicitado: 10 segundos.".into(),
                    Err(erro) => erro,
                };
            }
            if espaco {
                match self.player.alternar_pause() {
                    Ok(()) => {
                        self.pausado = !self.pausado;
                        self.status = if self.pausado { "Pausa solicitada ao mpv.".into() } else { "Retomada solicitada ao mpv.".into() };
                    }
                    Err(erro) => self.status = erro,
                }
            }
            if tecla_mudo {
                let novo_estado = !self.mutado;
                match self.player.definir_mudo(novo_estado) {
                    Ok(()) => {
                        self.mutado = novo_estado;
                        self.status = if self.mutado { "Áudio silenciado.".into() } else { "Áudio ativado.".into() };
                    }
                    Err(erro) => self.status = erro,
                }
            }
            if enter {
                if let Some(indice) = self.selecionado { self.registrar_recente(indice); }
            }
            if tecla_favorito {
                if let Some(indice) = self.selecionado {
                    if let Some(url) = self.catalogo.canais.get(indice).map(|c| c.url.clone()) {
                        self.alternar_favorito(&url);
                    }
                }
            }
        }

        if let Some(erro) = self.player.take_error() {
            self.status = format!("Falha na comunicação com o mpv: {erro}");
        }

        self.verificar_importacao(&ctx);
        self.verificar_importacao_epg(&ctx);
        self.verificar_jogos(&ctx);

        let video_ativo = self.player.esta_ativo();
        egui::CentralPanel::default()
            .frame(egui::Frame::new().fill(Color32::TRANSPARENT))
            .show(ui, |ui| {
                let area = ui.max_rect();
                if !video_ativo {
                    ui.painter().rect_filled(area, 0.0, Color32::from_rgb(4, 5, 10));
                }

                let topo_rect = egui::Rect::from_min_size(
                    area.min + Vec2::new(18.0, 14.0),
                    Vec2::new((area.width() - 36.0).max(100.0), 56.0),
                );
                ui.scope_builder(
                    egui::UiBuilder::new().id_salt("xenatv_top_navigation").max_rect(topo_rect)
                        .layout(Layout::top_down(Align::Min)),
                    |ui| self.topo(ui),
                );

                if self.lista_visivel && ["Ao Vivo", "Buscar", "Favoritos", "Recentes", "Filmes e Séries"].contains(&self.aba.as_str()) {
                    let painel_rect = egui::Rect::from_min_size(
                        area.min + Vec2::new(18.0, 82.0),
                        Vec2::new(460.0, (area.height() - 100.0).max(220.0)),
                    );
                    ui.scope_builder(
                        egui::UiBuilder::new().id_salt("xenatv_channel_overlay").max_rect(painel_rect)
                            .layout(Layout::top_down(Align::Min)),
                        |ui| self.painel_canais(ui),
                    );
                } else if self.aba == "Início" {
                    let largura_home = (area.width() - 56.0).min(1180.0).max(320.0);
                    let altura_home = (area.height() - 102.0).max(300.0);
                    let deslocamento_x = ((area.width() - largura_home) * 0.5).max(0.0);
                    let painel_rect = egui::Rect::from_min_size(
                        area.min + Vec2::new(deslocamento_x, 82.0),
                        Vec2::new(largura_home, altura_home),
                    );
                    ui.scope_builder(
                        egui::UiBuilder::new().id_salt("xenatv_home_panel").max_rect(painel_rect)
                            .layout(Layout::top_down(Align::Min)),
                        |ui| {
                            egui::ScrollArea::vertical()
                                .auto_shrink([false, false])
                                .show(ui, |ui| self.tela_inicio(ui));
                        },
                    );
                } else if !["Ao Vivo", "Buscar", "Favoritos", "Recentes", "Filmes e Séries"].contains(&self.aba.as_str()) {
                    let painel_rect = egui::Rect::from_min_size(
                        area.min + Vec2::new(28.0, 100.0),
                        Vec2::new(560.0, 360.0),
                    );
                    ui.scope_builder(
                        egui::UiBuilder::new().id_salt("xenatv_info_panel").max_rect(painel_rect)
                            .layout(Layout::top_down(Align::Min)),
                        |ui| self.tela_informativa(ui),
                    );
                }
            });
    }
}

fn main() -> eframe::Result<()> {
    let mut app = XenaTv::default();
    app.abrir_lista_de_teste_local();
    if app.importacao_em_andamento.is_none() {
        app.iniciar_restauracao_catalogo();
    }
    let options = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default()
            .with_title("XenaTV")
            .with_inner_size([1440.0, 900.0])
            .with_min_inner_size([1024.0, 650.0])
            .with_fullscreen(true)
            .with_transparent(true)
            .with_always_on_top(),
        ..Default::default()
    };
    eframe::run_native("XenaTV", options, Box::new(|_cc| Ok(Box::new(app))))
}

#[cfg(all(test, windows))]
mod dpapi_tests {
    use super::*;

    #[test]
    fn dados_locais_sao_protegidos_e_recuperados_pelo_usuario_atual() {
        let caminho = std::env::temp_dir().join(format!(
            "xenatv-dpapi-test-{}.dat",
            std::process::id()
        ));
        let _ = std::fs::remove_file(&caminho);
        let conteudo = "https://servidor.invalid/live/usuario/senha/stream";

        gravar_estado_protegido(&caminho, conteudo).expect("DPAPI deve proteger o estado");
        let bytes = std::fs::read(&caminho).expect("arquivo protegido deve existir");
        assert!(bytes.starts_with(ESTADO_MAGIC));
        assert!(
            !bytes.windows(conteudo.len()).any(|janela| janela == conteudo.as_bytes()),
            "o conteúdo/URL não pode aparecer em texto puro no arquivo"
        );

        let adulterado = std::env::temp_dir().join(format!(
            "xenatv-dpapi-tampered-{}.dat",
            std::process::id()
        ));
        let mut bytes_adulterados = bytes.clone();
        let ultimo = bytes_adulterados.last_mut().expect("arquivo cifrado não pode estar vazio");
        *ultimo ^= 0x01;
        std::fs::write(&adulterado, bytes_adulterados).expect("arquivo adulterado deve ser criado");
        assert!(ler_arquivo_estado(&adulterado).is_err(), "AES-GCM deve detectar adulteração");
        let _ = std::fs::remove_file(&adulterado);

        let (restaurado, erro) = ler_estado_protegido(&caminho);
        assert!(!erro);
        assert_eq!(restaurado.as_deref(), Some(conteudo));

        let backup = caminho.with_extension("bak");
        std::fs::rename(&caminho, &backup).expect("backup recuperável deve ser criado");
        let (recuperado, erro_backup) = ler_estado_protegido(&caminho);
        assert!(!erro_backup);
        assert_eq!(recuperado.as_deref(), Some(conteudo));

        let _ = std::fs::remove_file(caminho);
        let _ = std::fs::remove_file(backup);
    }

    #[test]
    fn estado_legado_dpapi_e_migrado_para_aes_gcm_com_chave_dpapi() {
        let caminho = std::env::temp_dir().join(format!(
            "xenatv-dpapi-legacy-{}.dat",
            std::process::id()
        ));
        let _ = std::fs::remove_file(&caminho);
        let conteudo = "https://legacy.invalid/live/user/password/stream";
        let protegido = windows_dpapi::encrypt_data(
            conteudo.as_bytes(),
            windows_dpapi::Scope::User,
            None,
        ).expect("DPAPI legado deve proteger o texto pequeno");
        let mut bytes = ESTADO_MAGIC_LEGADO.to_vec();
        bytes.extend_from_slice(&protegido);
        std::fs::write(&caminho, bytes).expect("estado legado deve ser escrito");

        let (restaurado, erro) = ler_estado_protegido(&caminho);
        assert!(!erro);
        assert_eq!(restaurado.as_deref(), Some(conteudo));

        let bytes_novos = std::fs::read(&caminho).expect("arquivo migrado deve existir");
        assert!(bytes_novos.starts_with(ESTADO_MAGIC));
        assert!(
            !bytes_novos.windows(conteudo.len()).any(|janela| janela == conteudo.as_bytes()),
            "o arquivo migrado não pode conter o texto original"
        );

        let _ = std::fs::remove_file(&caminho);
        let _ = std::fs::remove_file(caminho.with_extension("bak"));
        let _ = std::fs::remove_file(caminho.with_extension("tmp"));
    }
}

#[cfg(test)]
mod catalog_cache_tests {
    use super::*;

    #[test]
    fn cache_serializa_e_restaura_catalogo_completo_e_indice_de_busca() {
        let origem = catalogo::Catalogo::from_m3u(
            "#EXTM3U\n#EXTINF:-1 group-title=\"Filmes | Drama\",Coração de Aço\nhttps://stream.invalid/u/s/token\n#EXTINF:-1 group-title=\"Filmes | Drama\",Coração de Aço\nhttps://stream.invalid/duplicate\n"
        );
        let serializado = serializar_cache_catalogo(&origem).expect("cache deve serializar");
        let restaurado = desserializar_cache_catalogo(&serializado).expect("cache deve restaurar");

        assert_eq!(restaurado.canais.len(), 2);
        assert_eq!(restaurado.canais[0].url, "https://stream.invalid/u/s/token");
        assert_eq!(restaurado.canais[1].nome, "Coração de Aço");
        assert_eq!(restaurado.filtrar("Filmes", "coracao").len(), 2);
        assert_eq!(restaurado.filtrar("Filmes | Drama", "CORACAO").len(), 2);
    }

    #[test]
    fn cache_rejeita_versao_incompativel() {
        let json = r#"{"versao":99,"canais":[]}"#;
        assert!(desserializar_cache_catalogo(json).is_err());
    }

    #[test]
    fn cache_rejeita_conteudo_corrompido() {
        assert!(desserializar_cache_catalogo("isto não é json").is_err());
    }
}

#[cfg(test)]
mod import_size_tests {
    use super::{acumular_tamanho_importacao, LIMITE_IMPORTACAO_LISTAS_BYTES};

    #[test]
    fn aceita_lotes_ate_o_limite_e_rejeita_excesso_ou_overflow() {
        assert_eq!(acumular_tamanho_importacao(40, 60), Some(100));
        assert_eq!(acumular_tamanho_importacao(LIMITE_IMPORTACAO_LISTAS_BYTES - 1, 1), Some(LIMITE_IMPORTACAO_LISTAS_BYTES));
        assert_eq!(acumular_tamanho_importacao(LIMITE_IMPORTACAO_LISTAS_BYTES, 1), None);
        assert_eq!(acumular_tamanho_importacao(u64::MAX, 1), None);
    }
}

#[cfg(test)]
mod volume_config_tests {
    use super::{interpretar_modo_video_configurado, interpretar_volume_configurado};

    #[test]
    fn aceita_volume_valido_e_rejeita_valores_invalidos() {
        assert_eq!(interpretar_volume_configurado("0"), Some(0));
        assert_eq!(interpretar_volume_configurado("85\n"), Some(85));
        assert_eq!(interpretar_volume_configurado("100"), Some(100));
        assert_eq!(interpretar_volume_configurado("101"), None);
        assert_eq!(interpretar_volume_configurado("-1"), None);
        assert_eq!(interpretar_volume_configurado("alto"), None);
    }

    #[test]
    fn aceita_apenas_modos_de_video_conhecidos() {
        assert_eq!(interpretar_modo_video_configurado("Ajustar"), Some("Ajustar"));
        assert_eq!(interpretar_modo_video_configurado("Preencher\n"), Some("Preencher"));
        assert_eq!(interpretar_modo_video_configurado("Original"), Some("Original"));
        assert_eq!(interpretar_modo_video_configurado("esticar"), None);
    }
}

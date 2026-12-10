use std::{
    path::PathBuf,
    process::{Child, Command, Stdio},
    sync::{mpsc::{self, Sender}, Arc, Mutex},
    thread,
    time::{SystemTime, UNIX_EPOCH},
};

pub struct MpvPlayer {
    child: Option<Child>,
    comandos: Option<Sender<serde_json::Value>>,
    ultimo_erro: Arc<Mutex<Option<String>>>,
    executavel_manual: Option<PathBuf>,
}

impl Default for MpvPlayer {
    fn default() -> Self {
        Self {
            child: None,
            comandos: None,
            ultimo_erro: Arc::new(Mutex::new(None)),
            executavel_manual: None,
        }
    }
}

fn configuracao_modo_video(modo: &str) -> (f64, &'static str) {
    match modo {
        "Preencher" => (1.0, "no"),
        "Original" => (0.0, "downscale-big"),
        _ => (0.0, "no"),
    }
}

fn montar_pasta_watch_later(base: &std::path::Path) -> PathBuf {
    base.join("XenaTV").join("WindowsNative").join("WatchLater")
}

fn pasta_watch_later() -> PathBuf {
    let base = std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .or_else(|| std::env::var_os("APPDATA").map(PathBuf::from))
        .unwrap_or_else(|| std::env::current_dir().unwrap_or_else(|_| PathBuf::from(".")));
    montar_pasta_watch_later(&base)
}

impl MpvPlayer {
    pub fn caminho_executavel_detectado(&self) -> Option<PathBuf> {
        self.executavel_manual.clone().or_else(Self::localizar_executavel)
    }

    /// Permite selecionar um mpv.exe explícito. O caminho fica válido nesta sessão.
    pub fn configurar_executavel(&mut self, caminho: PathBuf) -> Result<(), String> {
        let extensao_exe = caminho.extension()
            .and_then(|extensao| extensao.to_str())
            .is_some_and(|extensao| extensao.eq_ignore_ascii_case("exe"));
        if !caminho.is_file() || !extensao_exe {
            return Err("Selecione um arquivo .exe existente para o mpv.".into());
        }
        self.executavel_manual = Some(caminho);
        Ok(())
    }

    fn localizar_executavel() -> Option<PathBuf> {
        if let Some(configurado) = std::env::var_os("XENATV_MPV_PATH").map(PathBuf::from) {
            if configurado.is_file() { return Some(configurado); }
        }

        let mut candidatos = Vec::new();
        if let Ok(exe) = std::env::current_exe() {
            if let Some(dir) = exe.parent() {
                candidatos.push(dir.join("mpv.exe"));
                candidatos.push(dir.join("mpv").join("mpv.exe"));
            }
        }
        if let Some(local) = std::env::var_os("LOCALAPPDATA").map(PathBuf::from) {
            candidatos.push(local.join("Programs").join("mpv").join("mpv.exe"));
        }
        if let Some(program_files) = std::env::var_os("ProgramFiles").map(PathBuf::from) {
            candidatos.push(program_files.join("mpv").join("mpv.exe"));
        }
        if let Some(path) = std::env::var_os("PATH") {
            candidatos.extend(std::env::split_paths(&path).map(|p| p.join("mpv.exe")));
        }
        candidatos.into_iter().find(|p| p.is_file())
    }

    fn garantir_iniciado(&mut self) -> Result<(), String> {
        if let Some(child) = self.child.as_mut() {
            match child.try_wait() {
                Ok(None) => return Ok(()),
                Ok(Some(_)) => { self.child = None; self.comandos = None; }
                Err(erro) => return Err(format!("Não foi possível consultar o mpv: {erro}")),
            }
        }

        let executavel = self.caminho_executavel_detectado().ok_or_else(|| {
            "mpv.exe não encontrado. Instale o mpv ou defina XENATV_MPV_PATH com o caminho do executável.".to_string()
        })?;
        let nonce = SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default().as_nanos();
        let pipe = format!(r"\\.\pipe\xenatv-mpv-{}-{nonce}", std::process::id());
        let watch_later = pasta_watch_later();
        std::fs::create_dir_all(&watch_later)
            .map_err(|erro| format!("Não foi possível preparar a pasta de retomada: {erro}"))?;

        let child = Command::new(executavel)
            .arg("--no-terminal")
            .arg("--idle=yes")
            .arg("--force-window=yes")
            .arg("--fs=yes")
            .arg("--no-border")
            .arg("--ontop=no")
            .arg("--osc=no")
            .arg("--osd-level=0")
            .arg("--keep-open=yes")
            .arg("--save-position-on-quit=yes")
            .arg("--resume-playback=yes")
            .arg(format!("--watch-later-dir={}", watch_later.display()))
            .arg("--hwdec=auto-safe")
            .arg("--video-sync=display-resample")
            .arg(format!("--input-ipc-server={pipe}"))
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .spawn()
            .map_err(|erro| format!("Não foi possível iniciar o mpv: {erro}"))?;

        self.child = Some(child);

        // Uma única fila serializa IPC e mantém pausa/volume fora da thread da UI.
        let (enviar, receber) = mpsc::channel::<serde_json::Value>();
        let ultimo_erro = Arc::clone(&self.ultimo_erro);
        thread::spawn(move || {
            while let Ok(comando) = receber.recv() {
                if let Err(mensagem) = enviar_comando(&pipe, comando) {
                    if let Ok(mut erro) = ultimo_erro.lock() {
                        *erro = Some(mensagem);
                    }
                }
            }
        });
        self.comandos = Some(enviar);
        Ok(())
    }

    pub fn esta_ativo(&mut self) -> bool {
        let encerrado = self.child.as_mut()
            .and_then(|child| child.try_wait().ok())
            .flatten()
            .is_some();
        if encerrado {
            self.child = None;
            self.comandos = None;
        }
        self.child.is_some()
    }

    pub fn play(&mut self, url: &str, volume: u8, modo_video: &str) -> Result<(), String> {
        self.garantir_iniciado()?;
        if let Ok(mut erro) = self.ultimo_erro.lock() { *erro = None; }
        self.enviar(serde_json::json!({"command": ["set_property", "volume", volume]}))?;
        self.enviar(serde_json::json!({"command": ["set_property", "pause", false]}))?;
        self.definir_modo_video(modo_video)?;
        self.enviar(serde_json::json!({"command": ["loadfile", url, "replace"]}))?;
        Ok(())
    }

    /// Ajusta o enquadramento sem deformar a proporção do conteúdo.
    pub fn definir_modo_video(&self, modo: &str) -> Result<(), String> {
        let (panscan, video_unscaled) = configuracao_modo_video(modo);
        self.enviar(serde_json::json!({"command": ["set_property", "video-unscaled", video_unscaled]}))?;
        self.enviar(serde_json::json!({"command": ["set_property", "panscan", panscan]}))
    }

    pub fn proxima_faixa_audio(&self) -> Result<(), String> {
        self.enviar(serde_json::json!({"command": ["cycle", "audio"]}))
    }

    pub fn proxima_faixa_legenda(&self) -> Result<(), String> {
        self.enviar(serde_json::json!({"command": ["cycle", "sub"]}))
    }

    pub fn alternar_legendas(&self) -> Result<(), String> {
        self.enviar(serde_json::json!({"command": ["cycle", "sub-visibility"]}))
    }

    pub fn take_error(&self) -> Option<String> {
        self.ultimo_erro.lock().ok().and_then(|mut erro| erro.take())
    }

    pub fn alternar_pause(&self) -> Result<(), String> {
        self.enviar(serde_json::json!({"command": ["cycle", "pause"]}))
    }

    pub fn parar(&self) -> Result<(), String> {
        self.enviar(serde_json::json!({"command": ["stop"]}))
    }

    pub fn volume(&self, valor: u8) -> Result<(), String> {
        self.enviar(serde_json::json!({"command": ["set_property", "volume", valor]}))
    }

    pub fn buscar_relativo(&self, segundos: i32) -> Result<(), String> {
        self.enviar(serde_json::json!({"command": ["seek", segundos, "relative"]}))
    }

    pub fn definir_mudo(&self, mutado: bool) -> Result<(), String> {
        self.enviar(serde_json::json!({"command": ["set_property", "mute", mutado]}))
    }

    fn enviar(&self, comando: serde_json::Value) -> Result<(), String> {
        let fila = self.comandos.as_ref().ok_or_else(|| "O player ainda não foi iniciado.".to_string())?;
        fila.send(comando).map_err(|_| "A fila de comandos do mpv foi encerrada.".to_string())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn watch_later_usa_pasta_propria_do_xenatv() {
        let base = PathBuf::from(r"C:\Users\Teste\AppData\Local");
        assert_eq!(
            montar_pasta_watch_later(&base),
            base.join("XenaTV").join("WindowsNative").join("WatchLater")
        );
    }

    #[test]
    fn mapeia_modos_de_enquadramento_sem_distorcer_proporcao() {
        assert_eq!(configuracao_modo_video("Ajustar"), (0.0, "no"));
        assert_eq!(configuracao_modo_video("Preencher"), (1.0, "no"));
        assert_eq!(configuracao_modo_video("Original"), (0.0, "downscale-big"));
        assert_eq!(configuracao_modo_video("modo desconhecido"), (0.0, "no"));
    }

    #[test]
    fn aceita_executavel_explicito_e_rejeita_arquivo_que_nao_e_exe() {
        let raiz = std::env::temp_dir();
        let exe = raiz.join(format!("xenatv-mpv-test-{}.EXE", std::process::id()));
        let texto = raiz.join(format!("xenatv-mpv-test-{}.txt", std::process::id()));
        let _ = std::fs::remove_file(&exe);
        let _ = std::fs::remove_file(&texto);
        std::fs::write(&exe, b"test executable placeholder").unwrap();
        std::fs::write(&texto, b"not an executable").unwrap();

        let mut player = MpvPlayer::default();
        assert!(player.configurar_executavel(exe.clone()).is_ok());
        assert_eq!(player.caminho_executavel_detectado(), Some(exe.clone()));
        assert!(player.configurar_executavel(texto.clone()).is_err());

        let _ = std::fs::remove_file(exe);
        let _ = std::fs::remove_file(texto);
    }
}

impl Drop for MpvPlayer {
    fn drop(&mut self) {
        // Solicita encerramento normal para que o mpv salve a posição atual
        // antes de fechar. Só força o término se o processo não responder.
        if let Some(fila) = self.comandos.as_ref() {
            let _ = fila.send(serde_json::json!({"command": ["quit"]}));
        }

        if let Some(child) = self.child.as_mut() {
            let mut encerrou = false;
            for _ in 0..60 {
                match child.try_wait() {
                    Ok(Some(_)) => {
                        encerrou = true;
                        break;
                    }
                    Ok(None) => thread::sleep(std::time::Duration::from_millis(50)),
                    Err(_) => break,
                }
            }
            if !encerrou {
                let _ = child.kill();
            }
            let _ = child.wait();
        }
    }
}

#[cfg(windows)]
fn enviar_comando(pipe: &str, comando: serde_json::Value) -> Result<(), String> {
    use std::io::Write;
    let mut linha = serde_json::to_vec(&comando).map_err(|erro| erro.to_string())?;
    linha.push(b'\n');
    let mut ultimo_erro = None;

    for _ in 0..40 {
        match std::fs::OpenOptions::new().write(true).open(pipe) {
            Ok(mut conexao) => {
                conexao.write_all(&linha).map_err(|erro| format!("Falha ao enviar comando ao mpv: {erro}"))?;
                conexao.flush().map_err(|erro| format!("Falha ao concluir comando ao mpv: {erro}"))?;
                return Ok(());
            }
            Err(erro) => {
                ultimo_erro = Some(erro);
                thread::sleep(std::time::Duration::from_millis(50));
            }
        }
    }
    Err(format!("Não foi possível conectar ao mpv: {}", ultimo_erro.map(|e| e.to_string()).unwrap_or_else(|| "tempo esgotado".into())))
}

#[cfg(not(windows))]
fn enviar_comando(_pipe: &str, _comando: serde_json::Value) -> Result<(), String> {
    Err("O canal IPC desta integração está preparado para Windows.".into())
}

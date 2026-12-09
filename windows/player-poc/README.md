# XenaTV Windows — Player PoC isolada

Prova local, sem dependências adicionadas, sem contas reais e sem acesso a fontes IPTV. Os endpoints protegidos usam apenas `fixture-only` / `not-a-secret`. Não integra nem modifica Android ou Web. O protótipo compara somente partes do caminho de reprodução; não é um player de produto.

## Requisitos observados

- Node.js 24 disponível no ambiente usado para preparar a PoC.
- VLC/LibVLC 3.0.24 já instalado em `C:\Program Files\VideoLAN\VLC` para o teste nativo opcional.
- WebView2 Runtime detectado no Windows, mas não incorporado nem validado por esta PoC.
- Sem `mpv`, .NET SDK, Rust/Cargo ou compiladores encontrados no PATH durante o inventário.
- Não requer npm, NuGet, pacote Python ou dependência externa.

## Abrir no Windows 11

1. Abra o PowerShell nesta pasta `work\player-poc`.
2. Se `fixtures\xenatv-poc.wav`, `.srt` e `.vtt` ainda não existirem, gere as amostras com `node .\generate-fixtures.mjs`. Elas já foram geradas no workspace atual; pule esta etapa nele.
3. Em um PowerShell separado, inicie o servidor: `node .\server.mjs`.
4. Abra manualmente `http://127.0.0.1:4178/` no navegador que deseja observar.
5. Carregue a playlist local de teste ou escolha o arquivo WAV/legenda VTT gerados.
6. Para encerrar o servidor, pressione `Ctrl+C` no terminal em que ele está rodando.

O servidor escuta apenas em `127.0.0.1`. Os endpoints `/probe/headers` e `/probe/media` exigem `User-Agent: XenaTV-PoC-LibVLC/1.0`, `Referer: http://127.0.0.1:4178/local-player-test` e query fictícia `username=fixture-only&password=not-a-secret`. O endpoint de observação mantém no máximo 100 requisições em memória, remove query strings dos logs e não persiste requisições. Use somente as amostras sintéticas desta pasta.

## Smoke test nativo LibVLC

Para reproduzir o WAV local sem rede, execute:

```powershell
.\run-libvlc-probe.ps1
```

O script invoca a API C do LibVLC instalado por P/Invoke em memória, usa saída dummy e reproduz apenas o WAV local. O resultado registra o estado `Playing` e o tempo até esse estado; é um smoke test pontual, não benchmark. Ele não usa LibVLCSharp: o binding .NET e SDK necessário não estão presentes e não serão instalados nesta fase.

O modo HTTP com headers sintéticos está preparado, mas não foi executado aqui porque o sandbox bloqueou a conexão local loopback. Com acesso loopback liberado pelo ambiente, inicie o servidor e rode `.\run-libvlc-probe.ps1 -UseHttp`; esse modo só contata `127.0.0.1`.

## HLS sintético local

O VLC 3.0.24 instalado inclui os módulos `livehttp`, transcode e MPEG-TS. Para gerar três segmentos HLS a partir do WAV sintético em uma pasta nova e isolada:

```powershell
pwsh -NoProfile -File .\generate-hls-fixture.ps1
```

O script recusa uma pasta de saída que já exista, usa saída dummy e grava playlist, segmentos e logs sob `fixtures\hls-player-test`. Para reproduzir até o fim e gravar log LibVLC:

```powershell
pwsh -NoProfile -File .\run-libvlc-probe.ps1 `
  -MediaPath .\fixtures\hls-player-test\fixture.m3u8 `
  -LogPath .\fixtures\hls-player-test\libvlc-hls-playback.log `
  -WaitForEnd -TimeoutSeconds 15
```

Há também `fixtures\hls-player-test\invalid-missing-segment.m3u8`, uma fixture deliberadamente defeituosa para observar o erro no log. Ela não simula reconexão de rede.

## HTTP loopback no Windows fora do sandbox

O probe de rede feito nesta sessão iniciou o servidor, mas o sandbox bloqueou o `connect()` a `127.0.0.1` com `EACCES`. Evidência: `http-loopback-evidence.txt`. Não eleve privilégios nem mude Firewall/sandbox para repetir.

Se quiser repetir em sessão Windows padrão **fora do sandbox do Codex**, sem executar como Administrador e sem mudar políticas:

1. Terminal A, nesta pasta: `node .\server.mjs`.
2. Terminal B, nesta pasta: `pwsh -NoProfile -File .\run-libvlc-probe.ps1 -UseHttp`.
3. O servidor escuta somente em `127.0.0.1`; pare com `Ctrl+C` no Terminal A.

Se a sessão Windows normal também negar loopback, encerre o teste e mantenha-o pendente; não altere regras de rede. O relatório registra que o probe de headers por LibVLC não passou pela conexão HTTP neste ambiente.

## O que demonstra

- Arquivo WAV PCM sintético local; playlist M3U local de um item.
- Playlist HLS sintética com três segmentos MPEG-TS de áudio MPEG, gerada pelo VLC 3.0.24 e reproduzida até EOF pelo LibVLC local.
- Servidor HTTP de loopback com `Range` parcial, observação redigida de headers e health check.
- Endpoints Xtream simulados para auth-shape, categorias, live, VOD, séries/episódios e `get.php`; a fixture **não autentica** e não representa contrato completo de provedor.
- Interface HTML local para seleção de mídia e anexo de legenda WebVTT no caminho HTMLMediaElement.
- API C nativa LibVLC instalada: abertura de WAV local e observação do estado `Playing` (smoke test aprovado nesta máquina).
- `fixtures/catalog-cases.json`: casos sintéticos de classificação e identidade para discussão dos conectores.

## Limitações

- O elemento HTMLMediaElement não oferece injeção geral de headers por requisição; `User-Agent` e `Referer` também seguem restrições/políticas do Chromium. Isso não prova compatibilidade ampla com codecs, áudio/legendas, DRM ou reconexão.
- A PoC HTML não inclui hls.js e não foi validada com HLS no navegador. O HLS exercitado é somente áudio sintético em MPEG-TS; não cobre HLS de vídeo, live HTTP, reconexão nem variantes.
- Nenhuma fonte M3U/Xtream real, endpoint Saïmo, autenticação de provedor ou fonte privada é consultada.
- A lista M3U e as respostas Xtream demonstram formas de payload sintéticas, não validam conectores nem classificação de IPTV real.
- LibVLCSharp ainda não foi avaliado em binding .NET; o smoke test C API não equivale a teste da integração LibVLCSharp no app Windows.
- libmpv não pode ser executado neste ambiente por não estar instalado.
- Não compara Tauri/Electron, não mede RAM/CPU/GPU sob carga e não é aplicativo instalável.
- O script de geração recusa sobrescrever qualquer fixture existente (`wx`). Se executar novamente e o arquivo já existir, ele para sem substituir; preserve e inspecione os arquivos.

## Verificações automatizadas disponíveis

```powershell
node --check .\server.mjs
node --check .\generate-fixtures.mjs
node .\generate-fixtures.mjs
node .\server.mjs --self-test
```

O auto-teste verifica as rotas e regras do handler em memória: health, M3U sintética, resposta Range, headers sintéticos e ausência da query-sentinela no log. Ele não abre uma conexão HTTP nem testa o socket do servidor. Para resultados efetivos desta execução, consulte `..\..\outputs\relatorio-xenatv-windows-poc.md`.

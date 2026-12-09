# XenaTV Windows 0.1

Primeira versão funcional isolada: importação M3U (arquivo/endereço), importação Xtream, classificação separada, pesquisa local e reprodução pelo LibVLC nativo instalado no Windows.

## Abrir

No pacote pronto, dê dois cliques em Start-XenaTV.cmd ou XenaTV.Windows.exe. O aplicativo roda como o usuário atual, sem elevação.

Para compilar neste ambiente, abra PowerShell nesta pasta e execute:

    pwsh -NoProfile -File .\build.ps1

O comando usa somente o compilador C# do .NET Framework presente no Windows. Não baixa nem instala pacotes.

## Requisitos

- Windows 11 x64 com .NET Framework 4.8 ou posterior.
- VLC 64-bit instalado em C:\Program Files\VideoLAN\VLC para ativar reprodução.
- O aplicativo é um pacote portátil local, não um instalador MSI.
- A PoC não inclui nem redistribui as DLLs/plugins do VLC; o runtime precisa existir no equipamento.

## Funcionalidades implementadas

- Importa playlist M3U de arquivo ou endereço HTTP/HTTPS.
- Formulário Xtream Codes consulta player_api.php e importa categorias, canais, VOD e catálogo de séries.
- Carrega episódios sob demanda ao abrir uma série Xtream.
- Áreas separadas de TV ao vivo, Filmes, Séries e Todos os itens.
- Busca com debounce executada em background e filtro por categoria.
- Duplo clique ou Enter reproduz item selecionável no player LibVLC integrado.
- User-Agent e Referer opcionais para fonte M3U; opções EXT-XVLCOPT conhecidas são aplicadas por mídia.
- Importação é preparada em memória e só substitui os itens daquela fonte depois de receber e persistir o catálogo completo. Falha conserva o catálogo anterior.
- Fontes, endereços, credenciais e URLs de streams são salvos em um arquivo DPAPI protegido para a conta atual do Windows em %LOCALAPPDATA%\XenaTV\Windows\state.dpapi.
- Itens M3U cuja classe não puder ser inferida vão para Todos como “Revisar tipo”; a regra heurística não presume que qualquer link seja filme ou canal.

## Fixture de teste

Importe fixtures\synthetic-library.m3u para verificar a leitura local. Ela aponta para fixtures\xenatv-poc.wav e possui um canal, um filme e um episódio sintéticos. O catálogo não aparece automaticamente quando o aplicativo abre; nenhum conteúdo de demonstração é misturado às fontes do usuário.

Para executar os testes sem abrir janela:

    .\XenaTV.Windows.exe --self-test

O teste cobre parsing de M3U, fixtures JSON Xtream, identidade básica e round-trip DPAPI usando apenas valores fictícios. Ele não acessa uma fonte ou servidor.

## Limitações desta versão

- A classificação M3U é heurística baseada em grupo, título e extensão; itens ambíguos permanecem como “Revisar tipo”.
- A rede local do sandbox negou connect() com EACCES. As rotas/headers da PoC anterior passaram testes em memória, mas M3U remoto e Xtream não tiveram uma chamada HTTP efetiva nesta sessão.
- O motor e os controles nativos foram compilados, mas playback visual integrado ainda precisa de validação na janela do aplicativo. O smoke HLS anterior foi por arquivo local e saída dummy, não valida esta integração.
- Variantes M3U avançadas, faixas de áudio, legendas, reconexão, DRM, favoritos, histórico e exportação ainda não estão implementados.
- Credenciais aparecem apenas no formulário de entrada e na memória durante uso; o armazenamento local é criptografado com DPAPI CurrentUser. Não há sincronização ou recuperação da credencial em outra conta Windows.
- Não existe instalador MSI; esta entrega é uma pasta portátil que depende do VLC 64-bit instalado.
## Validação executada nesta entrega

- Compilação x64 concluída com o compilador C# do .NET Framework existente; não houve instalação de SDK ou pacote.
- Interface WinForms aberta como janela Windows. A captura desta execução mostra a janela real do XenaTV.
- Importação pela interface da fixture M3U local concluída. As áreas TV, Filmes e Séries exibiram separadamente um item cada.
- Duplo clique no episódio WAV sintético chamou o LibVLC integrado; a UI registrou Reprodução concluída.
- Teste automatizado: 12 verificações passaram, incluindo parsing Xtream/episódios e round-trip DPAPI com senha fictícia. Evidência stdout: outputs\xenatv-selftest.stdout.log; exit code 0.
- M3U remoto e chamada real Xtream não testados nesta sessão porque a tentativa de TCP loopback recebeu EACCES antes do HTTP. Não foram usadas fontes privadas.

O teste visual importou a fixture sintética para o armazenamento DPAPI deste usuário; por isso, nesta conta de Windows, o app abre com esses três itens de teste. Eles vieram de uma playlist M3U real de fixture e não são cards embutidos no catálogo.


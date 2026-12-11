# XenaTV Windows 0.1

Primeira versão funcional isolada: importação M3U (arquivo/endereço), importação Xtream, classificação separada, pesquisa local e reprodução pelo LibVLC nativo instalado no Windows.

## Abrir

Depois de compilar com `build.ps1`, extraia o ZIP local e dê dois cliques em Start-XenaTV.cmd ou XenaTV.Windows.exe. O aplicativo roda como o usuário atual, sem elevação. Como o repositório é público, os pacotes executáveis recém-gerados ficam no checkout local e não são enviados à branch.

O instalador `windows/releases/XenaTV-Windows-0.1-Setup.exe` instala em `%LOCALAPPDATA%\Programs\XenaTV`, sem solicitar privilégios de administrador, cria um atalho no Menu Iniciar e abre o aplicativo. Ele não remove arquivos de uma instalação anterior nem altera os dados de catálogo em `%LOCALAPPDATA%\XenaTV\Windows`. Para desinstalar esta versão inicial, feche o aplicativo, apague a pasta do programa e remova o atalho; os dados DPAPI ficam preservados.

Para compilar neste ambiente, abra PowerShell nesta pasta e execute:

    pwsh -NoProfile -File .\build.ps1

O comando usa somente o compilador C# do .NET Framework presente no Windows. Antes de gerar ZIP e instalador, executa automaticamente `--self-test`; se a compilação ou os testes falharem, a geração dos pacotes é interrompida. Não baixa nem instala pacotes. As saídas são locais e estão no `.gitignore`, para impedir que executáveis antigos sejam confundidos com uma compilação atual.

## Requisitos

- Windows 11 x64 com .NET Framework 4.8 ou posterior.
- VLC 64-bit instalado no Windows para ativar reprodução. O aplicativo procura o VLC na pasta padrão, em instalações registradas no Windows, na pasta `VLC` ao lado do executável, ou no diretório indicado por `VLC_HOME`/`XENATV_VLC_DIR`.
- O aplicativo é um pacote portátil local, não um instalador MSI.
- A PoC não inclui nem redistribui as DLLs/plugins do VLC; o runtime precisa existir no equipamento.

## Funcionalidades implementadas

- Importa playlist M3U de arquivo ou endereço HTTP/HTTPS em fluxo, com limite de 512 MB e limite de 1 MiB por linha para conter arquivos malformados sem carregar a playlist inteira na memória.
- Restaura o catálogo local depois que a janela aparece, em segundo plano; se a leitura falhar, bloqueia gravações para preservar o armazenamento existente.
- Formulário Xtream Codes consulta player_api.php e importa categorias, canais, VOD e catálogo de séries.
- Carrega episódios sob demanda ao abrir uma série Xtream.
- Agrupa episódios M3U com padrão de temporada/episódio em pastas de série; ao abrir uma pasta M3U, mostra apenas seus episódios locais, sem fazer chamada Xtream.
- Áreas separadas de TV ao vivo, Filmes, Séries e Todos os itens; a área Séries prioriza pastas e mantém episódios sem agrupamento visíveis para não ocultar conteúdo.
- Busca com debounce em background; filtros obsoletos do catálogo e do Guia Inteligente são cancelados para evitar trabalho desnecessário. Categorias são recalculadas apenas quando a seção ou a fonte muda.
- Importação M3U/Xtream em segundo plano com contagem de itens processados e botão Cancelar; requisições HTTP são abortadas quando possível. Cancelamento e falhas antes da gravação preservam o catálogo anterior.
- Clique com o botão direito em um cartão para reclassificar manualmente como TV ao vivo, filme ou episódio/série; a classificação é persistida sem alterar URL, fonte ou cabeçalhos.
- Duplo clique ou Enter reproduz item selecionável no player LibVLC integrado.
- Player com barra de posição, tempo decorrido/total, busca por arraste, avanço/retrocesso de 10 segundos com as setas quando o foco não está em um campo de texto, e controle de volume nativo do LibVLC.
- Seleção das faixas de áudio e legendas expostas pela mídia, tanto no player integrado quanto na tela cheia; permite desativar legendas e mantém a escolha limitada às faixas realmente anunciadas pelo LibVLC.
- A tela cheia mantém a mesma superfície de vídeo e oferece uma barra sobreposta com pausa/retomada, −10 s, +10 s, busca temporal, tempo e volume.
- A retomada de filmes e episódios preserva o ponto salvo enquanto o LibVLC ainda não confirma que a busca temporal foi aplicada; se uma fonte não aceitar seek, o checkpoint anterior não é imediatamente sobrescrito.
- A Home destaca primeiro o título em reprodução, depois o filme/episódio assistido mais recentemente; a lista de novos episódios prioriza temporada e episódio mais recentes. A troca do destaque tem uma transição breve.
- Navegação entre seções e cartões de catálogo usam transições suaves; capas têm cache limitado e falhas de imagem entram em intervalo de espera antes de nova tentativa.
- Guia Inteligente de TV ao vivo em modo imersivo de tela cheia: o vídeo ocupa a tela inteira e o navegador de grupos/canais fica em um painel lateral flutuante com aparência de vidro escuro translúcido. O cabeçalho e a navegação principal ficam ocultos durante o modo TV. Use “Voltar” ou Esc para retornar à Home; F11 ou duplo clique no vídeo mostra/oculta o painel lateral.
- O painel de TV mantém categorias, favoritos e recentes persistidos, pesquisa, carregamento incremental de canais e logos em segundo plano.
- EPG XMLTV opcional: informe a URL XMLTV nos formulários M3U por endereço ou Xtream, ou deixe que o aplicativo detecte `url-tvg`, `x-tvg-url`, `tvg-url` ou `epg-url` no cabeçalho M3U. O Guia mostra programa atual e próximo quando o identificador do canal corresponde ao atributo `channel` do XMLTV: `tvg-id` para M3U e `epg_channel_id` para Xtream.
- Cache de logos do Guia Inteligente limitado a 256 capas; cartões sem logo compartilham placeholders por inicial.
- User-Agent e Referer opcionais para fonte M3U; opções EXT-XVLCOPT conhecidas são aplicadas por mídia.
- Requisições HTTPS habilitam TLS 1.2 no .NET Framework, preservando os protocolos já permitidos pelo sistema.
- A navegação do Windows usa o ícone oficial XenaTV, símbolos por seção e etiquetas visuais para plataformas reconhecidas no nome/categoria do item.
- Importação é preparada em memória e só substitui os itens daquela fonte depois de receber e persistir o catálogo completo. Falha conserva o catálogo anterior.
- Fontes, endereços, credenciais e URLs de streams são salvos com DPAPI para a conta atual do Windows em %LOCALAPPDATA%\XenaTV\Windows\state.dpapi. O formato atual grava itens em blocos criptografados de 5.000 registros para reduzir picos de memória; arquivos DPAPI do formato anterior continuam sendo lidos.
- Itens M3U cuja classe não puder ser inferida vão para Todos como “Revisar tipo”; a regra heurística não presume que qualquer link seja filme ou canal. Use o menu do botão direito para corrigir a classificação manualmente.

## Fixture de teste

Importe fixtures\synthetic-library.m3u para verificar a leitura local. Ela aponta para fixtures\xenatv-poc.wav e possui um canal, um filme e um episódio sintéticos. O catálogo não aparece automaticamente quando o aplicativo abre; nenhum conteúdo de demonstração é misturado às fontes do usuário.

Para executar os testes sem abrir janela:

    .\XenaTV.Windows.exe --self-test

O teste cobre parsing e agrupamento M3U (incluindo múltiplos episódios e títulos), fixtures JSON Xtream, parsing XMLTV sintético, rejeição de entidades externas, identidade básica e round-trip DPAPI usando apenas valores fictícios. Ele não acessa uma fonte ou servidor.

## Limitações desta versão

- A classificação M3U é heurística baseada em grupo, título e extensão; itens ambíguos permanecem como “Revisar tipo”.
- O teste do proprietário encontrou falha ao abrir categorias/diretórios e falha de reprodução de canais e filmes. A causa desses casos ainda não foi reproduzida porque não há uma fonte autorizada nem o mesmo ambiente de reprodução disponível nesta sessão. Falhas de filtro, importação, episódios e estado de erro do LibVLC agora geram diagnóstico local sanitizado em `%LOCALAPPDATA%\XenaTV\Windows\logs`.
- O estado `Error` do LibVLC é detectado e registrado, mas a API integrada nesta versão não fornece um diagnóstico específico que diferencie autenticação HTTP, formato, codec e rede.
- Não há benchmark de memória/latência com catálogo real de 1.000.000 de itens. O limite de importação é 1.000.000, mas aceitação de um catálogo desse porte ainda precisa ser medida no Windows do proprietário.
- M3U remoto, Xtream e feeds XMLTV reais ainda precisam ser validados com uma fonte autorizada. Os testes sintéticos confirmam parsing, cabeçalhos e lógica local, não a resposta de um servidor de IPTV.
- O EPG depende de um endereço XMLTV acessível e de correspondência entre o `tvg-id` do canal e o atributo `channel` dos programas. A leitura limita o documento, ignora DTDs e não resolve entidades externas; não há programação inventada quando o feed não contém dados compatíveis.
- O smoke test local do LibVLC chegou ao estado `Playing` com WAV sintético silencioso. Reprodução real de vídeo IPTV, canais e renderização visível do vídeo na janela continuam pendentes.
- Reconexão automática, DRM, exportação de favoritos/histórico e listas de acompanhamento de filmes/séries ainda não estão implementados. A troca de áudio/legendas depende das faixas que o próprio stream disponibiliza ao LibVLC.
- Credenciais aparecem apenas no formulário de entrada e na memória durante uso; o armazenamento local é criptografado com DPAPI CurrentUser. Não há sincronização ou recuperação da credencial em outra conta Windows.
- O instalador é um executável simples por usuário, sem assinatura digital ou entrada em “Aplicativos instalados”; o Windows pode exibir um aviso SmartScreen. Ele usa o mesmo requisito de .NET Framework 4.8 e VLC 64-bit do pacote portátil.

## Validação executada nesta entrega

- Compilação x64 concluída com o compilador C# do .NET Framework existente; não houve instalação de SDK ou pacote.
- O conjunto de verificações sintéticas cobre parsing e agrupamento M3U/Xtream/XMLTV, validação de URLs, identidade de fontes, redação de credenciais, cabeçalhos, categorias/filtros, cancelamento, isolamento de episódios, DPAPI em blocos (incluindo fronteira de 5.000 itens e compatibilidade legada), reclassificação e conversão/retomada do progresso.
- A compilação, o conjunto `--self-test` e o smoke test do instalador são executados no Windows por GitHub Actions a cada atualização desta branch. Essas verificações não substituem o teste manual de reprodução visual com a lista e o equipamento do proprietário.
- O smoke test do instalador executou sem interface, extraiu o pacote em pasta temporária e confirmou executável e atalho do Menu Iniciar. O instalador também concluiu o teste `--self-test-install` com código 0.
- A comparação da configuração de cabeçalhos verificou User-Agent e Referer nos objetos de requisição; não foi feita requisição de rede.
- O smoke test do executável abre a janela principal em um perfil temporário isolado. Não foram validadas interações por clique nem playback visual nesta etapa. Não foram usadas fontes privadas nem credenciais reais.
- O teste de mídia chamou `LibVlcPlayer.Play` do aplicativo com WAV sintético silencioso em perfil temporário isolado; os estados observados foram `Opening`, `Opening`, `Playing`. Isso comprova início de reprodução local pelo wrapper nativo, não vídeo, áudio audível ou stream IPTV.

Os testes usam somente fixtures locais e valores fictícios. Eles não comprovam funcionamento com servidor IPTV real.


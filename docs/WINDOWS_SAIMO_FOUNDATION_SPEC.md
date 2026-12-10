- O catálogo persistido usa AES-256-GCM para o conteúdo e Windows DPAPI (escopo de usuário) apenas para proteger a chave de dados. O cache é um snapshot criptografado; perfis/credenciais de conta de provedores não são persistidos.
- Logos devem ser carregados apenas para linhas visíveis, com workers limitados, limite de bytes e pixels, miniaturas, cache de texturas limitado e repaint após a conclusão dos downloads.

# XenaTV Windows — experiência Ao Vivo baseada no SaimoTV

## Objetivo visual

A tela Ao Vivo deve ser uma experiência de televisão em tela cheia. O vídeo ocupa todo o fundo; a navegação e o catálogo aparecem em camadas sobre o vídeo, com transparência escura e acabamento próprio do XenaTV (roxo, verde, constelações e identidade XenaTV). Não deve parecer uma página comum com um player encaixado.

## Estrutura da tela

- Barra superior horizontal flutuante, semitransparente, com marca XenaTV e esta navegação, nesta ordem: Buscar, Início, Ao Vivo, Eventos, Filmes e Séries, Favoritos, Jogos e Configurações. Não exibir Rádios, Apoie nem relógio.
- Painel lateral de pastas/grupos à esquerda.
- Painel de canais da pasta selecionada, com numeração, logo, nome, favorito e programa atual quando houver EPG.
- Vídeo permanece visível nas áreas livres; controles aparecem por cima e podem ser ocultados.
- Cabeçalho mostra canal selecionado e contador real (posição / total da lista filtrada).

## Navegação e pastas

As coleções inteligentes ficam no início da navegação:
1. Todos os canais
2. Recentes
3. Favoritos

As pastas de categoria padrão seguem a ordem de catálogo do SaimoWin:
1. TV Aberta
2. Filmes e Séries (coleção conjunta)
3. Filmes
4. Séries
5. Esportes
6. Notícias
7. Infantil
8. Documentários
9. Pluto TV
10. 24 Horas
11. Variedades
12. Adulto

Essas categorias são atalhos/pastas padrão; além delas, toda categoria/grupo original encontrado nas listas deve existir como pasta própria, sem perder o nome original.

Essas pastas padrão devem continuar visíveis, inclusive com contador zero quando a lista atual não tiver canais naquela categoria. Depois delas, criar automaticamente pastas para todos os grupos adicionais encontrados nas fontes do usuário, preservando os nomes dos provedores e ordenando-os de forma consistente. Entradas sem grupo/categoria vão para **Outros**.

As categorias padrão não são um filtro que exclui grupos desconhecidos: toda categoria adicional encontrada deve ser mantida como pasta própria. A pesquisa deve localizar canais em todas as pastas, não somente na pasta aberta.

- A navegação por teclado/controle remoto inclui setas, Page Up/Down, Home/End e Enter; os atalhos globais não podem interferir na digitação.
- Configurações deve permitir escolher mpv.exe, persistir o caminho local e ajustar o volume padrão; o volume muda no player ativo ou é aplicado na próxima reprodução, e a preferência deve ser restaurada ao abrir o app.

## Completude do catálogo

- Todos os canais válidos importados das fontes ativas devem ficar acessíveis; não usar um teto visual arbitrário de 160 itens nem exigir um botão "carregar mais" para alcançar o restante.
- Usar rolagem virtualizada: manter o catálogo completo no modelo de dados, mas criar/desenhar somente as linhas visíveis e uma pequena margem de pré-carregamento.
- A contagem da pasta e o total geral devem vir dos dados reais, nunca de números de demonstração.
- Não descartar canais apenas porque compartilham o mesmo nome. Preservar entradas de fontes diferentes quando representam opções/fontes distintas; remover somente duplicatas comprovadas pela identidade da mesma origem/entrada.
- Uma pasta Todos deve permitir localizar qualquer canal importado. Categorias e pesquisa são filtros de visualização, não exclusões do catálogo.
- Logos e metadados devem carregar em segundo plano, com concorrência limitada, cache e limites de tamanho.
- Importação local e por URL HTTP/HTTPS deve acontecer fora da thread da interface, com timeout, limite de tamanho e mensagens de erro que não exponham credenciais presentes na URL.
- A pesquisa deve atravessar todas as pastas quando houver um termo digitado; os índices filtrados e as contagens das pastas devem ser armazenados em cache e invalidados apenas quando os dados ou filtros mudarem.
- EPG/programa atual só aparece quando houver dados válidos associados; não inventar programação nem status de disponibilidade.
- Erros, canais sem EPG e canais sem logo não podem fazer a entrada desaparecer.

- Importação local e por URL HTTP/HTTPS, assim como fontes Xtream, deve ser feita fora da thread da interface, com timeout, limite de tamanho e cuidado para não expor credenciais.
- Credenciais Xtream não devem ser persistidas em texto puro; até existir um gestor explícito de fontes protegidas por DPAPI, são utilizadas apenas durante a conexão da sessão e o campo de senha é limpo ao iniciar a requisição.

## Controles

Atalhos pretendidos:
- Enter: assistir ao canal focado.
- S: adicionar/remover dos Favoritos.
- G: abrir/fechar o guia de programação.
- L: ocultar/mostrar o painel lateral de canais.
- Esc: fechar sobreposições e retornar de forma previsível à navegação anterior.

A barra superior, as pastas e os canais também devem funcionar por mouse e teclado/controle remoto, com foco visível.

## Desempenho e arquitetura

A referência técnica é o SaimoWin: desenho GPU/egui, lista virtualizada e tarefas de rede/imagem/EPG fora da thread de interface. A integração deve ser adaptada ao XenaTV e preservará seus recursos próprios, identidade visual e dados. Não fazer uma cópia cega de dependências ou recursos de terceiros.

Antes de trocar definitivamente o player/arquitetura:
- auditar a dependência externa de torrent referenciada pelo Cargo do SaimoWin;
- verificar as licenças das dependências distribuídas;
- definir como favoritos, histórico, progresso, fontes e configurações atuais serão migrados;
- confirmar que a reprodução funciona com as fontes e autenticações suportadas pelo XenaTV;
- compilar e validar em Windows x64, incluindo listas grandes e navegação por teclado.

## Limites desta especificação

Os nomes e a ordem das dez pastas padrão vêm do código público do SaimoWin. Os grupos adicionais e suas contagens vêm das listas reais configuradas pelo usuário. A interface não deve mostrar canais fictícios para preencher pastas vazias.

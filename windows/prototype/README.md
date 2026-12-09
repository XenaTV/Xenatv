# XenaTV Windows — prévia visual

Prévia local e isolada do conceito desktop XenaTV. Ela abre em um navegador, mas ainda não é um aplicativo Windows instalável. Não se conecta a catálogos, fontes, contas, player ou armazenamento real.

## Abrir no Windows 11

1. No Explorador de Arquivos, abra a pasta `work\windows-prototype` deste workspace.
2. Dê dois cliques em `index.html`. Se necessário, escolha Microsoft Edge, Brave ou Chrome.
3. Use `F11` para visualizar em tela cheia.

Não há dependências, instalação, servidor local ou acesso à rede. O banner e a marca são os arquivos locais em `assets`.

## Interações demonstrativas previstas

- A navegação lateral e a navegação inferior levam às fileiras de conteúdo. Minha lista, TV ao vivo e Minhas fontes mostram uma mensagem de demonstração; não há dados persistidos.
- A busca filtra títulos de demonstração e ignora diferenças entre letras acentuadas e sem acento. Ela deve continuar combinada com o gênero selecionado.
- Os filtros alteram a fileira de filmes e exibem estado vazio quando não há correspondências.
- Os botões laterais e a rolagem horizontal movem os carrosséis. As fileiras podem receber foco e rolar com as setas do teclado.
- Os cartões e o botão “Mais informações” abrem uma ficha demonstrativa. `Enter` ou `Espaço` deve abrir a ficha do cartão focado; `Esc` deve fechá-la e devolver o foco ao acionador.
- “Assistir prévia” apenas informa que o player não está conectado.

Todos os títulos e estados são fictícios. Nenhuma funcionalidade real de favoritos, histórico ou reprodução está implementada.

## Validação registrada — 2026-12-09

| Verificação | Resultado | Evidência / limite |
| --- | --- | --- |
| Sintaxe do JavaScript inline | **Aprovado** | `node.exe --check` retornou código 0. O arquivo temporário de verificação foi removido. |
| Ativos locais | **Aprovado** | `assets/xenatv-cosmic-banner.webp` (38.088 bytes) e `assets/xenatv-mark.png` (31.384 bytes) existem. |
| Referências HTTP externas no HTML | **Aprovado** | Nenhum literal `http://` ou `https://` encontrado na página. |
| Aparência do banner ajustado | **Inspecionado visualmente** | Captura local do Brave exibida no chat após o ajuste; a arte aparece à direita do texto. A captura não foi salva como PNG. |
| Busca, filtros, estados vazios, cartões, carrosséis e diálogo | **Não executado** | A sessão gráfica do Brave foi interrompida com `Esc`; o navegador integrado bloqueou o protocolo `file://`. Playwright não está disponível e a tentativa headless não abriu a página. |
| Tab, Enter, setas e Esc | **Não executado** | Exige interação real com a página em um navegador, ainda não validada. |
| Viewports 1280×720, 1366×768, 1920×1080 e janela estreita | **Não executado** | Os breakpoints existem no CSS, mas não foram medidos/renderizados nessas dimensões nesta validação. |
| Erros de JavaScript no navegador | **Não verificado** | A análise de sintaxe passou; não foi possível consultar o console/runtime do navegador. |
| RAM, CPU, GPU, latência de interação ou inicialização | **Não medido** | Não há benchmark nesta prévia. A sintaxe válida e os ativos pequenos não comprovam desempenho em execução. |

## Desempenho e limitações

A página usa CSS e JavaScript embutidos, duas imagens locais pequenas, cards ilustrados com CSS e sem fontes, APIs ou bibliotecas externas. Os efeitos de blur maiores foram removidos. Isso reduz dependências e tráfego, mas não substitui medições de memória, CPU, GPU, resposta a cliques ou desempenho com catálogos grandes.

O teste visual feito até agora é uma captura de navegador, não uma validação completa. Para concluir a fase, é necessário abrir `index.html` em Edge/Brave/Chrome e exercitar as interações e viewports descritos acima. A prévia continua sem dados reais, persistência, player ou pacote instalável.

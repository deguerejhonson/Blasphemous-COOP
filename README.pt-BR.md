# Blasphemous Co-op

[English](README.md) · [Compilação](BUILD.md) · [Créditos](CREDITOS.txt) · [Licença MIT original](LICENSE.md)

**Beta pública 2.8.52 · Blasphemous 1 · Windows / Steam · Protocolo 12**

Explore Cvstodia com até três amigos. Enquanto um jogador procura uma passagem secreta, outro pode abrir um atalho ou avançar uma missão de história. Na entrada de uma arena, o grupo se reúne para enfrentar o chefe. Cada Penitente leva seu próprio equipamento e escolhe como evoluir.

Blasphemous Co-op é uma continuação independente de [Blasphemous Multiplayer](https://github.com/BrandenEK/Blasphemous.Multiplayer), mantida por **degvere**. O limite da sala Steam é de quatro pessoas, incluindo o anfitrião. O funcionamento com a sala cheia ainda precisa ser validado em partida.

## Como a campanha funciona

- **Exploração livre.** Os jogadores podem ocupar salas diferentes. O mapa da equipe compartilha células exploradas e segredos revelados durante a sessão. Marcadores ajudam a encontrar os aliados.
- **História compartilhada.** Quem atende ao requisito de uma missão de história pode prosseguir. O avanço é compartilhado com a equipe sem exigir que todos cheguem juntos.
- **Progressão pessoal.** Inventário, coletas, melhorias de atributos e habilidades da espada são individuais nas sessões Steam. Cada jogador faz suas visitas aos altares da Mea Culpa e à Dama das Seis Dores.
- **Combate em grupo.** Nas arenas com suporte, a apresentação aguarda a equipe. O mod sincroniza inimigos, alvos, ataques e mudanças de fase. A cobertura varia conforme a luta.
- **Espectador.** Depois de morrer, acompanhe os aliados vivos e use **Tab** para alternar a câmera.

## O que foi adicionado ao projeto original

- Menu cooperativo com convites pela lista de amigos da Steam e servidor integrado ao jogo do anfitrião.
- Sincronização de inimigos e chefes, com tratamento específico para apresentações, diálogos de arena e transições.
- Impactos da Mea Culpa com faíscas, sangue e áudio gerados pelas rotinas do jogo no ponto de contato.
- Áudio por distância para inimigos e mecanismos. A posição do som acompanha a fonte na sala.
- Reprodução de projéteis inimigos com atualizações de visual e colisão nos ataques compatíveis.
- Sincronização de mecanismos, passagens e objetos quebráveis, com recuperação de progresso para quem entra depois.

## Novidades da 2.8.52

O elevador dos Telhados é o primeiro mecanismo do **UniversalWorldSync**. As duas salas compartilham uma cabine lógica. O servidor reserva a viagem antes da partida e respeita os andares liberados pelas máscaras. Se quem iniciou o movimento sair e a sessão continuar aberta, o servidor conclui o trajeto no destino reservado e libera a próxima chamada. O sistema se limita ao elevador e preserva as rotinas dos NPCs.

A versão pública vem sem DebugTools e sem IDs Steam de teste predefinidos. O protocolo mudou de 11 para 12. **Todos precisam atualizar juntos.**

## Requisitos e instalação

Cada participante precisa do **primeiro Blasphemous para Windows**, da Steam em execução e da mesma versão do mod. Adicione os participantes à sua lista de amigos e habilite a sobreposição da Steam para usar a janela de convites.

1. Feche o jogo. Faça uma cópia dos saves e de qualquer instalação de mods que queira preservar.
2. Baixe `Blasphemous-Coop-2.8.52-completa.zip`. No GitHub, escolha o pacote da versão em Releases. Os arquivos automáticos de código-fonte servem para desenvolvimento.
3. Extraia o conteúdo na pasta que contém `Blasphemous.exe`. As pastas `BepInEx` e `Modding` devem ficar ao lado do executável.
4. Abra o jogo pela Steam, carregue um save e aguarde até poder controlar o Penitente.

O pacote inclui BepInEx 5.4.23.4, UnityDoorstop 4.4.1, MultiFolderLoader 2.0.0, Blasphemous Modding API 3.0.1, Cheat Console 1.1.0 e as bibliotecas auxiliares. A Cheat Console é uma dependência do mod e permanece na edição sem DebugTools. A sessão Steam usa o servidor integrado. O pacote de servidor separado é opcional e requer o runtime .NET 8.

## Como jogar

1. **Anfitrião** — pressione **F6**, escolha um nome, defina uma senha opcional e clique em **Host**. Com a sessão aberta, clique em **Invite** e selecione os amigos.
2. **Convidado** — com o save carregado, abra **F6**, informe seu nome e a mesma senha, se houver. Clique em **Join** e aceite o convite pela Steam.
3. **Durante a partida** — **F6** abre ou fecha o menu. **F10** aceita um convite pendente. **F11** desconecta. O atalho **F9** só funciona depois de configurar um amigo localmente.

O mundo da sessão é o do anfitrião. Ao desconectar, o fluxo previsto para o convidado é voltar ao menu inicial e escolher o próprio save. Guarde uma cópia de segurança enquanto a versão estiver em beta.

## Estado dos testes e relatos de problemas

Em partidas anteriores, jogadores confirmaram os impactos da Mea Culpa, inclusive em vidro, o som das asas por proximidade e as lutas contra Expósito e Nossa Senhora da Face Chamuscada nos cenários relatados.

**A 2.8.52 ainda aguarda validação em partida.** Os testes de rede do elevador cobriram chamadas simultâneas, entrada durante a viagem e saída do piloto. Ainda precisamos conferir câmera, colisão, controles e animações dentro do jogo. Também estão em teste as transições de Crisanta e Escribar, alguns ataques de chefes, projéteis durante a esquiva, sons de repouso e escadas acionadas por alavancas.

Para relatar uma falha, informe a versão, a sala ou chefe, o número de jogadores, quem executou a ação e o que cada lado viu. Se possível, anexe os arquivos `BepInEx/LogOutput.log` do anfitrião e do convidado, removendo dados pessoais antes de publicar. Uma captura ou vídeo curto ajuda a comparar efeitos.

## Créditos

- **degvere** — desenvolvimento e manutenção desta continuação cooperativa.
- **BrandenEK e EltonZhang777** — programação e design do [Blasphemous Multiplayer original](https://github.com/BrandenEK/Blasphemous.Multiplayer).
- **ConanCimmerio, EltonZhang777 e RocherBrockas** — traduções do projeto original.
- **BrandenEK / Damocles** — [Modding API](https://github.com/BrandenEK/Blasphemous.ModdingAPI), [Cheat Console](https://github.com/BrandenEK/Blasphemous.CheatConsole) e Basalt.CommandParser.
- **Equipe [BepInEx](https://github.com/BepInEx/BepInEx)** e autores das bibliotecas incluídas — infraestrutura de mods.
- **The Game Kitchen** — criação de Blasphemous. **Team17** — publicação do jogo.
- Obrigado a quem testou as partidas e enviou vídeos, logs e relatos.

Projeto independente da comunidade, sem afiliação oficial com The Game Kitchen ou Team17. O projeto original usa a licença MIT, com copyright de Branden Wood (2023). O aviso original acompanha a distribuição em `LICENSE.md`. Os componentes de terceiros mantêm suas respectivas licenças.

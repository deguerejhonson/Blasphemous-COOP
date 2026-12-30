# Plano do mod coop

## Objetivo

Evoluir a base pública `Blasphemous.Multiplayer` para um coop de até quatro jogadores, com itens coletados individualmente, inimigos e chefes sincronizados, dificuldade que aumenta com o grupo e instalação simples no Windows.

## Ambiente alvo

- Blasphemous para Steam no Windows.
- Build público informado: `20206233`.
- Jogo Unity; base do mod em C# usando a API de modding comunitária.

## O que reaproveitar

- Aparição e movimentação dos outros jogadores.
- Painel atual de conexão, eventos de rede e estado da sala.
- Patches de integração existentes com o jogo.
- Estrutura cliente/servidor/mensagens e os avisos da licença MIT.

## Mudanças centrais

1. **Limite de grupo:** configurar o servidor e a interface para limitar uma sala a quatro jogadores.
2. **Itens individuais:** não compartilhar automaticamente inventário, melhorias e coleta de itens do mundo. Cada pessoa mantém o próprio estado de coleta e salvamento. Progresso de sala, como encontros e portas, deve ser tratado separadamente dos itens pessoais.
3. **Inimigos e chefes:** começar pelos chefes. Designar uma máquina como autoridade da luta e enviar aos demais jogadores atualizações de vida, fase, ataques e derrota. Replicar inimigos comuns depois de validar a abordagem com um chefe.
4. **Dificuldade por grupo:** aplicar multiplicadores configuráveis conforme o número de jogadores presentes na área. Ajustar valores em sessões reais; não fixar números sem testar.
5. **Hospedar/Entrar:** substituir a caixa de IP e a aplicação `BlasServer.exe` por uma sala criada dentro do mod. Um jogador hospeda a sessão; os outros entram por convite Steam. A meta é usar Steam Networking P2P/relay para não exigir IP, VPN ou servidor separado. O anfitrião mantém o jogo aberto apenas enquanto a sessão estiver ativa.
6. **Progresso ao sair:** manter separado o save solo original e o estado compartilhado do anfitrião. A recomendação inicial é levar para o save do convidado apenas o progresso pessoal obtido no coop (itens, atributos e habilidades), mantendo chefes, portas e missões do mundo solo no estado em que estavam antes da sessão. A regra final de transferência precisa ser definida antes de implementar o merge.

## Instalação

Meta de distribuição: um arquivo ZIP com instruções de extração na pasta do jogo, ou uma entrada no Mod Installer da comunidade. O mod depende da API de modding e do Cheat Console. Antes de embutir essas dependências no ZIP, confirmar licenças, compatibilidade de versões e comportamento ao extrair sobre instalações que já tenham a API. Se não for seguro redistribuir ou sobrepor os arquivos, documentar uma instalação inicial da API e manter a instalação do mod em um único arrastar-e-soltar.

## Estado da análise da base

- O servidor atual mantém dados de progresso compartilhados por equipe; isso explica por que itens e estado do mundo são propagados entre membros.
- O cliente envia posições, animações, ataques e eventos de progresso. A base local inclui mensagens experimentais de dano para chefes.
- O servidor agora tem limite padrão de quatro jogadores; o lobby Steam experimental também pede quatro vagas.
- A versão original pede IP e porta e não implementa convites Steam. A base local começou a usar lobby Steam e P2P.
- A versão original usa um servidor TCP separado. A base local iniciou uma ponte P2P para hospedar a lógica TCP dentro do processo do anfitrião, limitada a loopback.
- A instalação alvo já inclui Steamworks.NET em `Assembly-CSharp-firstpass.dll`, com lobby, convite e funções P2P disponíveis. Isso torna um fluxo de sala dentro do mod tecnicamente viável sem depender do AppID de exemplo Spacewar. O wrapper P2P encontrado é da API legada; a implementação precisa validar compatibilidade e considerar a API moderna.
- As APIs presentes na instalação confirmam os callbacks `LobbyCreated_t`, `LobbyEnter_t`, `GameLobbyJoinRequested_t` e `P2PSessionRequest_t`, além de `CreateLobby`, `JoinLobby`, `ActivateGameOverlayInviteDialog`, `SendP2PPacket` e `ReadP2PPacket`. A documentação oficial do Steam confirma que convites geram o callback de entrada no lobby e que a API P2P estabelece conexão com travessia de NAT ou relay: [lobbies](https://partner.steamgames.com/doc/api/ISteamMatchmaking), [P2P](https://partner.steamgames.com/doc/api/ISteamNetworking).
- Arquitetura do protótipo: lobby Steam de amigos com quatro vagas; clientes conectam por P2P confiável ao host; o host mantém a lógica TCP dentro do próprio jogo, preservando regras existentes de equipe, progresso e replicação.
- O progresso recebido é aplicado diretamente no estado do jogo ativo. Os dados persistentes próprios do mod guardam apenas IDs de objetos interagidos por slot e a última configuração de conexão em dados globais; isso não isola o save solo durante uma sessão coop.
- A instalação do usuário agora tem Modding API 3.0.1 e Cheat Console 1.1.0, ambas ativadas. O cliente declara dependência mínima de API 3.0.0 e Cheat Console 1.1.0.
- O jogo instalado usa Unity 2017.4.40. O cliente compila contra `Blasphemous.GameLibs` 4.0.67; ainda falta confirmar o carregamento real dentro do jogo.
- SDK .NET 8.0.428 instalado localmente em `work/dotnet-sdk`. O projeto Common compilou para `net35` e `net8.0`; o cliente compilou para `net35` e o servidor para `net8.0`.
- O build original tentava copiar automaticamente para `C:\Program Files (x86)\Steam\...`. Essa cópia foi condicionada a `DeployToGame=true` para impedir deploy acidental em uma instalação errada.
- O build do cliente terminou sem erros, com avisos preexistentes de documentação XML ausente.
- O log do jogo confirmou o carregamento de BepInEx, Modding API, Cheat Console e Multiplayer 2.2.2; o Multiplayer registrou seus comandos e concluiu a inicialização. A janela de conexão ainda precisa ser conferida dentro de um save carregado.

## Próximas etapas

### Implementado na base local

- O padrão do servidor TCP existente agora aceita quatro jogadores.
- O cliente deixa de aplicar atualizações de inventário recebidas, mesmo que uma configuração antiga ainda tenha a sincronização de itens ligada.
- Objetos classificados como pickups no mapeamento persistente não são enviados nem aplicados como progresso compartilhado. O estado local continua no save de cada jogador.
- Foi adicionada uma mensagem de rede para retransmitir golpes confirmados no chefe ativo da sala. Os outros clientes aplicam o mesmo dano pela rotina normal do jogo, que também atualiza barra de vida e fases. A mensagem é roteada apenas para colegas da mesma equipe e cena, sem gravar estado no servidor.
- A build 2.3.1 acrescenta o início sincronizado da luta e snapshots do anfitrião para posição, rotação, direção e animação do chefe. Isso busca evitar que o convidado lute contra uma cópia em outro lugar; ainda requer validação em jogo e não sincroniza efeitos de ataque ou teleporte entre cenas.
- A build 2.3.2 impede o convidado conectado de executar `StartBossFight` localmente. Ele envia um pedido pela sala; só o anfitrião inicia a luta se encontrar o gerenciador correspondente na mesma cena, e os demais começam ao receber o aviso autoritativo. Pedidos recusados ou sem resposta geram aviso no cliente. A lógica ainda precisa ser testada em jogo, sobretudo em chefes com introduções próprias.
- O painel Multiplayer pode ser aberto/fechado com F6.
- Após o teste 2.3.2, foi identificado que o chefe ainda agia na cópia do convidado enquanto aguardava o anfitrião. A build 2.3.3 suspende o objeto local do chefe nesse intervalo e o reativa quando chega o início autoritativo; a suspensão também é limpa ao sair da cena.
- A build 2.3.9 deixa o objeto do chefe ativo no convidado, ativa um colisor de detecção sem colisão física para o anfitrião durante a luta e retransmite os golpes do chefe ao jogador remoto atingido. O protocolo e o aggro ainda precisam de validação em jogo com dois clientes; as apresentações continuam fora desta alteração.
- A build 2.3.10 torna a cópia do chefe no convidado visual, desativando seus comportamentos locais sem remover o objeto. O anfitrião alterna o alvo do chefe entre jogadores vivos a cada seis segundos. Isso evita a IA local tomar o alvo quando o anfitrião pausa e o deslocamento brusco da cópia ao retomar; ainda precisa ser confirmado em jogo.
- A build 2.3.11 impede que `LogicManager.PauseGame` pause o mundo enquanto a sessão coop está conectada, mantém o jogo ativo ao perder foco e continua enviando snapshots de chefe. A cópia do convidado também desativa o próprio componente `Enemy`, mantendo animação e aplicação de dano remoto, para que nenhuma IA local assuma durante uma pausa real. O mapa de jogadores atualiza sem depender do estado global de pausa.
- A build 2.3.12 suspende o objeto do chefe no convidado até receber o início autoritativo do anfitrião, evitando que a proximidade do convidado inicie uma cópia sem barra de vida. Depois da autorização, desativa toda a lógica local e deixa apenas a réplica visual. Se o convidado acertar o chefe, o anfitrião o mantém como alvo por 18 segundos; a rotação normal de alvos passa a durar 12 segundos.
- O teste 2.3.3 mostrou que a apresentação do chefe ainda acontecia antes do início autoritativo. A build 2.3.4 pausa o relógio local do convidado ao pedir o início e o retoma quando recebe autorização, na troca de cena ou ao desconectar. Isso congela a cena inteira do convidado enquanto ele espera e precisa ser validado em jogo.
- O pacote de teste 2.3.1 inclui a Newtonsoft.Json 11 distribuída com o jogo e as referências dos plugins alinhadas a essa versão, sem as DLLs de .NET Framework do Windows que causaram erro no Mono.
- Cliente e servidor compilaram para os alvos do jogo e do servidor. A sincronização ainda não foi testada com dois jogos executando; os dois clientes e o servidor precisam usar a mesma versão do protocolo.
- Foi iniciado o fluxo Host/Join Steam: lobby de amigos limitado a quatro, aceitação de convites no jogo, conexão P2P confiável e uma instância do servidor TCP antigo dentro do processo do anfitrião. O listener dessa instância aceita apenas loopback; cada convidado recebe uma ponte TCP local separada no host.
- O painel de conexão foi trocado por ações Host, Join by invite e Invite friends. Esse fluxo ainda precisa de teste real no Steam antes de tratar a interface como pronta.

Esta é uma prova de conceito, não uma versão pronta para instalar. Ainda é necessário validar o lobby e o P2P em jogo com outro jogador. O isolamento completo de saves ainda precisa ser implementado antes de jogar uma campanha cooperativa longa.

## Padrão validado para introduções de chefes (2.3.32)

O Guardião do pesar (`BS13`, cena `D17Z01S11`) foi validado em coop na build 2.3.32. O anfitrião inicia a apresentação; a silhueta, animação e áudio são reproduzidos também no convidado. Depois, ambos veem os ataques completos, ambos recebem dano e o aggro funciona. Esta é a referência para estender a sincronização aos demais chefes.

### O que foi necessário

- O gatilho da apresentação é independente da área de percepção e de `BossFightManager.StartBossFight`. Para o Guardião do pesar, o ponto real de entrada é `ElderBrotherIntroDummy.TriggerIntro`; bloquear apenas `BossPlayerAwareness.UpdateArea` ou `StartBossFight` não impedia a apresentação local.
- Quando o anfitrião chama `TriggerIntro`, o mod envia `BossIntroStart` com cena e ID do chefe. O servidor encaminha a mensagem aos colegas da mesma equipe e cena.
- O convidado recebe o sinal e chama o `TriggerIntro` da própria cópia da cena para reproduzir a apresentação no momento do anfitrião. O início autoritativo da luta continua chegando pelo evento de início da luta.
- A lógica de combate da 2.3.28 foi mantida. Em particular, não desativar o objeto do chefe nem suprimir `ElderBrotherBehaviour.IntroJump` no convidado: a tentativa 2.3.31 de bloquear esse salto local coincidiu com ataques incompletos e o convidado sem receber dano; essa supressão foi removida na 2.3.32.
- O dano segue pela retransmissão do anfitrião e pela rotina normal `Penitent.Damage` do convidado. Isso conserva as regras normais de invulnerabilidade e recuperação. As áreas de ataque e os alvos remotos continuam sendo configurados pelo fluxo de aggro já validado.

### Aplicação aos próximos chefes

Para cada chefe, identificar o método/componente real que começa sua introdução; não presumir que todos usam `BossPlayerAwareness` ou `BossFightManager`. Enviar o mesmo tipo de sinal no gatilho do anfitrião e reproduzir o componente de introdução local do convidado, mantendo IA, hitboxes, retransmissão de dano e efeitos no fluxo de combate já funcional. Evitar bloqueios genéricos da IA ou do salto local sem uma validação específica.

Em cada chefe, validar: convidado chega primeiro sem iniciar uma segunda luta; anfitrião inicia e ambos veem a apresentação; barra/fase começam no momento correto; ataques e efeitos aparecem completos; dano respeita invulnerabilidade; aggro considera ambos os jogadores. A 2.3.32 é a referência funcional atual, ainda experimental fora dos chefes já testados.

## Implementação preparada para a 2.3.33 (ainda sem validação em jogo)

- A espera pelo anfitrião passa a usar um texto próprio, sem caixa de fundo, dourado e um pouco maior, centralizado acima do meio da tela. A largura acompanha o Canvas para caber em diferentes resoluções; a mensagem some quando o anfitrião inicia a luta ou quando o tempo de exibição termina.
- A sincronização de introdução passa a interceptar os pontos de entrada conhecidos (`StartIntro`, `StartIntroSequence`, `StartReduxIntroSequence`, `InitIntro`, `LaunchIntro` e `LaunchIntroAction`) nos componentes de chefes. O pacote carrega também o componente/método de origem, e o convidado executa a mesma chamada local após receber o sinal do anfitrião. `BossPlayerAwareness` continua impedindo o convidado de iniciar a luta por conta própria. O combate, a IA e os hitboxes não são suspensos.
- Essa lista abrange os gatilhos identificados para Amanecidas, Bejeweled Saint, Wicker Wurm, Burnt Face, Crisanta, Esdras, Perpetua, High Wills, Isidora, Pontiff Giant, Pontiff Husk, Pontiff Oldman, Snake e Tres Angustias, além do Guardião do pesar. Cada apresentação precisa ser validada separadamente; os locais com ativação por aproximação fora do sistema de chefes ainda precisam ser identificados e adicionados sem bloquear interações comuns.
- O catálogo em `WorldEvent.cs` cobre emboscadas de baús, desafios em ondas, o sino de Jondo e as sete arenas do Confessor. Cenas de melhoria e recompensas pessoais seguem os gatilhos locais. NPCs de história permitem que o primeiro jogador avance e compartilham o estado da missão pelo progresso normal do mundo. `RoomPassageSync.cs` reconstitui a geometria de passagens persistentes, inclusive a parede que o Bell Carrier abre em D03Z01S02.
- Também foi preparado um relay de gatilhos por aproximação para `TimelineLauncherTrigger`, `PontiffHuskiesCombatTrigger`, `GhostTriggerTrap` e `TriggerBasedTrap`: o convidado não executa o evento localmente primeiro, envia o pedido e todos executam a chamada do gatilho retransmitida. Esses pontos precisam ser testados com cutscenes, traps e progressão de quests; não ampliar a lista para receptores de interação até confirmar que não duplica os helpers de progresso existentes.
- O protocolo começa a retransmitir eventos de áudio de um disparo do Penitente. Cada cliente toca o evento original na posição do jogador remoto, nos dois sentidos. Sons contínuos que usam instâncias FMOD — como dash, carregamento e efeitos persistentes — ficam fora desta primeira etapa para evitar eventos presos ou duplicados.
- A versão do código foi elevada para 2.3.33 e a solução compilou em Release. A sincronização de áudio, as apresentações novas e os gatilhos por aproximação continuam sem validação em jogo; distribuir apenas como build de teste até os dois clientes confirmarem esses fluxos.

### Próximas etapas

1. Testar criação/entrada no lobby Steam, convite, fluxo P2P e reconexão com dois clientes.
2. Validar pickups individuais e golpes no chefe na mesma sala, incluindo troca de fase e morte.
3. Ampliar o protocolo para inimigos comuns e lidar com jogadores que entram no meio de um combate.
4. Implementar isolamento/retorno de progresso do save coop conforme a regra escolhida pelo usuário.
5. Ajustar escala de dificuldade e preparar o pacote de instalação final.

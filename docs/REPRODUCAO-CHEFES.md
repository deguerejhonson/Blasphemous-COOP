# Movimento e efeitos por encontro

Fonte posterior à 2.8.58, protocolo 16. Revisão de código e plano de teste. Nenhum resultado desta revisão foi confirmado em partida.

## Como a réplica escolhe o quadro

1. A origem registra o instante de captura. O anfitrião controla a pose principal. Quando ele também executa a sala, os efeitos de sala e a pose compartilham o relógio. A troca de executor invalida os dados de sala anteriores.
2. [BossPlayback](../Blasphemous.Multiplayer.Client/BossSync/BossPlayback.cs) mantém até oito poses por trilha. A margem de apresentação dos chefes varia de 80 a 130 ms. Ela cobre o intervalo nominal de 80 ms do corpo. Partes agrupadas e o feixe da cauda usam intervalos de 50 ms. Um quadro lento não gera uma rajada de reposição.
3. A fase avança entre amostras compatíveis. Em atores com ações nativas, [EnemySpritePlayback](../Blasphemous.Multiplayer.Client/EnemySpritePlayback.cs) usa um objeto isolado e confere o sprite com o clipe local. Transições, camadas múltiplas, vínculos incompatíveis e sprites controlados por script mantêm a execução local. Réplicas com eventos desativados usam a fase do controlador nativo. O rosto de Melquíades preserva o sprite explícito.
4. Efeitos monitorados pelo UniversalProjectileSync mantêm a criação e o encerramento explícitos. As rotas próprias reproduzem as chamadas nativas e conservam o término próprio de cada rotina. A fila visual tem limite de 128 eventos e espera máxima de 180 ms por evento. Comandos de combate, progressão, dano e confirmações de contato não passam por ela.
5. O filtro dispensa correções estáveis por um intervalo curto. A rotação usa quatro inteiros de 16 bits e libera oito bytes para instante e velocidade. As mensagens agrupadas recebem quatro bytes antes da codificação Base64. Eventos específicos usam o sufixo de tempo quando cabe. A taxa efetiva e o ping dependem de teste em rede.

## Reteste por encontro

Em cada linha, comparar as telas ao entrar, mudar de fase, morrer e voltar à arena. Repetir no Boss Rush quando disponível. Verificar também dano único e fim das partículas.

| Encontro | Caminho de reprodução e teste dirigido |
| --- | --- |
| Guardião do Lamento Mudo | Corpo e animação pelo fluxo comum. Durante o salto de BS13 a rotina nativa conserva a trajetória. Verificar pouso e onda de choque. |
| Ten Piedad | Uma interpolação para corpo e fase. Comparar pisão, raízes, barreira e dash. |
| Nossa Senhora da Face Chamuscada | Cabeça, mãos, olhos e comandos de ataque. Verificar reaparição, clarão, ângulo e fim do laser. |
| Três Angústias | Corpo principal mais seis partes agrupadas. Conferir fusão, agulhas, cor do feixe e desaparecimento dos rastros. |
| Expósito | A centopeia usa grupos de até 12 partes. O bebê segue uma pose própria. Conferir orientação, caudas e dois agarrões consecutivos. |
| Perpetva sozinha | Registro como inimigo de encontro. O raio usa o relógio do executor e a chamada nativa sem dano duplicado. |
| Esdras e Perpetva | Trilhas de corpo e parceira. Conferir entrada, lança, clarões e raios. |
| Melquíades | Partes da procissão e efeitos de braço e feixe. Conferir estabilidade do rosto, mãos e golpes. |
| Quirce | Ação nativa e explosões secundárias temporizadas. Conferir distância entre explosões e impacto da espada. |
| Crisanta | Pose, guarda e efeitos. Verificar dash, teleporte e contra-ataque. |
| Crisanta Redux | Identificador separado. Repetir combos na abertura da segunda luta. |
| His Holiness Escribar | Corpo, áreas e explosões. Conferir diálogo, primeira sequência e saída da fase. |
| Last Son of the Miracle | Chefe e espada em trilhas separadas. Comparar espada, plataformas, dano e áreas. |
| Sierpes | Cabeças, língua, cauda e trajetória por disparo. Conferir aviso, feixe, relâmpago, orbes e término. |
| Isidora | Corpo e fogueira com ação nativa. Conferir transição de fase, fogo e desaparecimento dos efeitos. |
| Escribar, Sentinel of the Eternal Procession | Ação nativa e áreas do Pontífice. Conferir explosões durante a movimentação da arena. |
| Amanecida das Lâminas Douradas | Corpo e efeitos de área. Conferir saltos, machados e pilares. |
| Amanecida da Flecha Adornada | Conferir minas, flechas, feixes e retomada após congelar o tempo. |
| Amanecida do Aço Cinzelado | Conferir movimento, golpes e impacto durante a troca de direção. |
| Amanecida do Espinho Fundido | Conferir investidas e posição dos efeitos. |
| Laudes | Verificar efeitos nas trocas de arma e arena. O estado da arena e o dano no escudo seguem a rotina específica. |
| Dois irmãos da Muralha | Dois registros do executor de sala. Conferir salto, área de impacto, morte independente e abertura da passagem. |

Para o diagnóstico, comparar os dois LogOutput.log e o ping nas mesmas condições. Os contadores de [CoopBossTiming] não medem todos os bytes de rede. Os eventos especiais, partes agrupadas e mensagens do UniversalProjectileSync têm formatos próprios.

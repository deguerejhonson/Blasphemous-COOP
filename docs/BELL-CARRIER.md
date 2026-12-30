# BellCarrier e os sensores de despertar

Inspeção do jogo instalado e da fonte posterior à 2.8.58. O comportamento em coop ainda precisa de teste.

No prefab Bell Carrier de resources.assets (objeto 17944), a árvore NodeCanvas (23818) liga GetVisualSensor e GetHearingSensor às variáveis VisualSensor e HearingSensor. O nó 19 usa AnyTrueSuffice. Basta uma das duas condições CheckTrigger2D em TriggerStay reconhecer um objeto com a tag Penitent. Ambas guardam esse objeto na variável Penitent.

| Variável | Objeto local | Forma |
| --- | --- | --- |
| VisualSensor | Vision Area | PolygonCollider2D com isTrigger |
| HearingSensor | Hearing Area | BoxCollider2D com isTrigger |

Na orientação do prefab, a caixa de audição mede aproximadamente 17,017 por 1,929 unidades locais, com deslocamento de (−8,09, −0,111). A escala e a orientação da instância alteram a área no mundo. O teste usa sobreposição física. A condição auditiva não mede o volume do áudio.

O ramo positivo chama BellCarrierBehaviour.Awaken (nó 28). A rotina protege o primeiro despertar com IsAwaken, ativa Rising e dispara AWAKE pelo injetor de animação. O outro ramo chama EnableSensorColliders (nó 34).

## Distinção no cooperativo

[OtherPlayerScript](../Blasphemous.Multiplayer.Client/Players/OtherPlayerScript.cs) atribui a tag Penitent à raiz do aliado remoto, onde fica o BoxCollider2D. Espada e representação visual ficam sem a tag. O colisor só participa após receber posição e forma, com o jogador vivo, o corpo nativo habilitado e a autorização da sala ou da luta. A tag fica estável quando o colisor é desativado, pois CheckTrigger2D a verifica na entrada e na saída. O prefab do BellCarrier já possui Rigidbody2D cinemático. A alteração aproveita os contatos físicos existentes.

[RemotePenitentTag](../Blasphemous.Multiplayer.Client/Players/RemotePenitentTag.cs) preserva as verificações locais em rotinas específicas de interação pessoal, áudio, câmera, plataformas e ataques que presumem a presença do componente Penitent ou Entity. Os sensores de inimigos, a verificação de linha do BellCarrier e os gatilhos compartilhados continuam consultando a tag real. O mecanismo específico de Ten Piedad permanece ativo.

Para validar, manter o executor fora das duas áreas e mover apenas o outro jogador pela visão e pela audição, em testes separados. Inverter o executor e repetir. Conferir também o afastamento de um aliado enquanto o outro continua na área, a morte e o retorno à sala.

A parede de D03Z01S02 tem outro evento. A máquina BellCarrierScript usa TRIGGER ENTER 2D com a Attack Area do BellCarrier para chegar a Destroy Wall. A flag D03Z01S02_BELLCARRIER já é tratada em [RoomPassageSync](../Blasphemous.Multiplayer.Client/RoomPassageSync.cs). A quebra da parede e o despertar são acontecimentos independentes.

# Modo Compra com o jogo rodando

Para controles, comportamento atual e testes em duas instâncias, consulte o [guia de Compra e Construção](LIVE-BUILD-BUY.md). As etapas abaixo registram os experimentos na ordem em que ocorreram.

Investigação estática de 06/12/2026 para o multiplayer do The Sims 3, com referência à instalação Steam 1.67. O caminho mais direto é abrir um painel de compra dentro do modo Vida, consultar o catálogo da EA e executar a colocação como uma operação curta do simulador. A alternativa de manter a interface original inteira exige alterar a transição de estado e revisar o ciclo de edição do lote.

## O que o jogo faz hoje

| Ponto | Evidência no IL extraído |
| --- | --- |
| Ao sair do modo Vida, o jogo oculta sua interface e chama `GameUtils.Pause()`. Esse método encaminha a chamada a `IGameUtils.Pause()`. | `managed-flow-Sims3GameplaySystems-all.il:1480273–1480288` e `managed-flow-extracted-Sims3_SimIFace_GameUtils.il`, método `GameUtils.Pause` |
| O modo Compra carrega `BuyController`. A inicialização do controlador chama `IBuyModel.EnterBuyMode(lotId)`, que passa pelo `LotManager.EnterBuildBuyMode`. Carregar o controlador diretamente também entra nesse caminho. | `managed-flow-Sims3GameplaySystems-all.il:1481353–1481356,1853319–1853340`; `managed-flow-UI-all.il:536705` |
| Na entrada em Compra/Construção, o jogo trava o lote ativo, notifica os objetos, ajusta câmera e pesca e chama `Gameflow.LockGameSpeed(Pause)` quando o relógio ainda está destravado. | `managed-flow-Sims3GameplaySystems-all.il:2171908–2171996` |
| Ao sair da edição, o jogo drena filas da ferramenta, notifica o roteamento, atualiza caches, processa eventos de compra/depreciação e destrava o lote e a velocidade. | `managed-flow-Sims3GameplaySystems-all.il:2172023–2172026,2172115–2172200,2172317–2172318` |

`GameUtils.Pause` e `Gameflow.LockGameSpeed(Pause)` são chamadas distintas. O teste com a interface original teria de isolar cada chamada na transição Vida → Compra. Mesmo com o relógio avançando, a colocação e a remoção podem depender da atualização de rotas feita na saída. O teste deve observar as rotas e interações no lote enquanto o painel permanece aberto.

## O que dá para reaproveitar

- O NRaas StoryProgression, no commit `2f57186714e5d2c5805fd3bd2942083186708594`, consulta `UserToolUtils.GetObjectProductListFiltered` e lê `ProductResourceKey`, `Price` e `ShowInCatalog`. A escolha cria o objeto com `GlobalFunctions.CreateObjectInternal`. `PurchaseObjectScenario` entrega o objeto ao inventário e só então debita os fundos. Esse fluxo demonstra no código como separar catálogo, criação e pagamento da UI de Compra. A colocação livre no chão continua sendo uma hipótese a validar. [Catálogo](https://github.com/Chain-Reaction/NRaas/blob/2f57186714e5d2c5805fd3bd2942083186708594/NRaasStoryProgression/StoryProgressionSpace/Helpers/BuyProductList.cs) · [Compra](https://github.com/Chain-Reaction/NRaas/blob/2f57186714e5d2c5805fd3bd2942083186708594/NRaasStoryProgression/StoryProgressionSpace/Scenarios/Money/PurchaseObjectScenario.cs)
- `probe/DriveAppearance.cs` já consulta presets e miniaturas do `BuildBuyModel`. `probe/Observation.cs:735` tem um caminho experimental que cria um objeto por `ResourceKey` com posição, nível e orientação. Sua captura depende de `sInBuildMode` e seu recebimento depende do lote do Sim selecionado. Serve como referência da criação local, enquanto a compra multiplayer precisa de autorização, validação da colocação e identidade estável.
- `World.TestObjectPlacement` é um candidato concreto para validar a posição exata. O IL em `managed-flow-SimIFace-all.il:82590–82897` mostra variantes que aceitam `ObjectGuid`, posição, orientação e opções. O NRaas Hybrid chama essa API durante a interação de levantar da cama (`HybridSpace/Interactions/WakeUpSimEx.cs:65`). Ainda é preciso verificar a combinação de opções para o móvel, o piso e a ocupação durante a compra.
- `probe/SessionRestrictions.cs:141` força o retorno ao modo Vida durante a sessão. Um painel que permanece em Vida funciona com essa proteção ativa. O teste do modo original precisaria de uma exceção isolada no ambiente de teste.

## Primeiro protótipo e critérios de aprovação

1. Abrir um painel não modal dentro do modo Vida. Começar com um objeto do jogo base, prévia visual sem colisão e rotação de 90°. Ao confirmar, executar a colocação no simulador, validando lote, piso, espaço e saldo contra o estado atual. Se a posição tiver sido ocupada entre a prévia e o clique, rejeitar a compra e manter o saldo. Conferir que um Sim consegue rotear ao redor do novo objeto imediatamente.
2. Na sala multiplayer, usar uma operação explícita do `/2` para autorizar a compra e registrar a criação com uma identidade estável. Usar essa identidade para ligar o objeto aos IDs locais e para que confirmação repetida e reconexão preservem uma única compra. Preço e resultado seguem a autoridade da sessão. As réplicas aplicam o mesmo recurso e transformação, sem cobrar de novo.
3. Em duas instâncias locais com saves descartáveis e o package com os 14 vídeos NoIntroMaxis, medir `SimClock` e observar uma interação longa e um Sim em rota durante abertura, navegação, prévia, confirmação e fechamento. Verificar o saldo, a existência de um único objeto nas duas instâncias, a rejeição de um posicionamento ocupado e a reconexão após confirmar. O teste só passa se o simulador continuar avançando em todas essas etapas.

## Evidência e limites

- REA identificou o `TS3W.exe` x86 instalado com SHA-256 `10b2423e2368e161774462b0ef1960231ad0af298d564a7bb6a6e78c5e880609`. O caminho interno nativo da pausa fica em aberto.
- REA inspecionou as DLLs extraídas. Evidências de membros `UI.dll` `ev_0abf283bbca6ee6ebf9ead3d73fd6b718e05ab146b2cff00a7cd886690973515` e `SimIFace.dll` `ev_519b7f23620c8b52cba4cb496c7ac467a276c372be3cd72d8c55c880aa81273e`. A inspeção de membros de `Sims3GameplaySystems.dll` excedeu a capacidade do REA, então os corpos foram conferidos no IL local já extraído dessa DLL. SHA-256 observado `1e323c53399b18cc1fadb1b4a737534904f5eefd97c4b75cdff31dbfe8bb9ac5`.
- A sessão permaneceu fechada. A investigação não mediu a simulação ao vivo nem alterou o package ou o protocolo.

## Protótipo executável

O package experimental em `artifacts/live-buy/TS3MultiplayerObservation-v35.package` acrescenta **Entrar no Modo Compra** ao menu do próprio Sim dentro de um lote. O menu lista poltronas do catálogo e o preço. A compra tenta colocar o móvel aproximadamente dois metros à frente do Sim. Em caso de falha local, o objeto provisório é descartado e o jogador recebe o motivo.

A ação leva lote, produto, piso, posição e orientação pelo caminho de admissão do multiplayer. O servidor deduz a reserva do lote e mantém a reserva até a drenagem nas duas réplicas. Cada réplica valida sua própria colocação, e o objeto ganha uma identidade lógica para interações subsequentes. O código de ação, a identidade, o preço e os erros são registrados no log do mod.

O protótipo ainda não tem prévia livre, rotação escolhida pelo jogador ou persistência de móveis após reconexão. A reserva ordena compras concorrentes no mesmo lote. A confirmação global quando uma réplica aceita e a outra rejeita ainda precisa de uma etapa de preparação e confirmação nas duas instâncias. O teste de servidor cobre a admissão e as reservas, incluindo comandos repetidos e inválidos. A colocação, o débito e a simulação contínua precisam ser observados em jogo.

## Experimento com o catálogo e a grade nativos

Esta variante chama `GameStates.TransitionToBuyMode(lot, null)`, que abre o controlador de Compra original. A build experimental usa `TS3_LOCAL_NATIVE_BUY_TRIAL=1`. O comando fica disponível no próprio Sim ativo quando ele está dentro de um lote. A interação exige a confirmação dos dois hooks S3MM e a simulação rodando em velocidade normal antes de entrar. Os hooks interceptam `GameUtils.Pause()` e `Gameflow.LockGameSpeed(Pause)` durante a transição para Compra. O log amostra `SimClock.CurrentTicks`, velocidade e pausa com a interface aberta. REA confirmou que `GameUtils.Pause`, `Unpause` e `IsPaused` encaminham a três métodos de `IGameUtils` na DLL local. Evidência `ev_e401256b3281db2f623e2b3e833eb487a2cfb2857d92e5d647af29dc5e41a1c1`.

O código já observa `World.OnObjectPlacedInLot` e lê lote, recurso, posição, piso e orientação. O relay autoritativo bloqueia os frames antigos de edição. O envio das colocações do catálogo nativo por um evento autorizado da sala permanece pendente.

### Teste em duas instâncias locais

Na sala descartável `local_a28d83e011194265927e1db1`, a build enfileirou a própria interação do Sim nas duas instâncias. Cada cliente entrou no modo Compra original e ficou cerca de 28 segundos nesse modo. A primeira instância avançou de 19.639 a 20.425 ticks nas amostras do catálogo, e a segunda de 19.700 a 20.533. As amostras registraram `paused=False` e `speed=Normal`. O log S3MM confirmou os hooks instalados e registrou a supressão de `GameUtils.Pause` na segunda instância. O relógio já estava travado em Normal pela política do multiplayer. A sessão registrou o retorno ao modo Vida nos dois clientes. O teste cobre as chamadas de pausa mapeadas e as amostras de relógio com a interface aberta. Ainda falta validar a colocação de móveis em rede e medir a retomada no caminho de saída com a mesma instrumentação.

## Espelhamento e entrada pelo HUD

O observador agora transmite um registro autenticado por revisão com recurso do objeto, lote, piso, posição, orientação e preset do Create-a-Style. Alterações reenviam o estado completo sob a mesma identidade. Remoções preservam essa identidade como registro de exclusão. O relay mantém o último registro de cada objeto e o oferece na reconexão. Clientes com o package anterior não devem se misturar na mesma sala.

O hook `HudModel.TransitionToBuyMode` liga o botão e o F2 à própria interação do Sim. O overlay entrega o F2 ao jogo e ainda bloqueia F3 e F5. A entrada exige velocidade Normal, lote atual e os hooks instalados. Na sala `local_7d06a8482a8449a9be17093a`, os logs confirmaram compras nos dois sentidos e alterações de posição e orientação do mesmo objeto. Na sala `local_bb48756a90954460b2f707ed`, a segunda instância registrou a criação e depois a remoção da mesma identidade. A captura de exclusão usa o evento de venda, o de destruição e a saída confirmada do objeto do mundo.

Entrar em Compra aplica `Sim.SetOpacity(0.45f, 0.25f)` nas réplicas e adiciona uma trava de interação dirigida. O hook do pie menu retorna uma lista vazia para o Sim em Compra. Ao sair, o cliente libera a sua contagem da trava e anima a opacidade de volta para 1. O servidor bloqueia ações novas de outro jogador que tenham o Sim em Compra entre os participantes.

### Relógio de admissão durante Compra

Os logs da sala `local_bb48756a90954460b2f707ed` registraram `Nap` e `GoHere` recebidos na primeira instância e parados em `rich command awaiting-player-bootstrap`. As consultas ao relógio paravam em Compra por uma condição que aceitava apenas o modo Vida. A referência expirava após 10 segundos. Os ticks locais e o espelhamento de objetos seguiam independentes.

`PollSessionClock` agora aceita o modo Compra aberto pela interação validada. O teste de regressão verifica a renovação da referência e a admissão após a resposta, além da rejeição de uma referência vencida ou de uma entrada em Compra fora do caminho autorizado. O log do jogo distingue `paused`, `speed` e `commandClockReady` para a próxima verificação em duas instâncias.

Na sala `local_adb04b5dd35946568f5bc36b`, a primeira instância entrou em Compra às 10:19:22 e continuou processando comandos da segunda. O `GoHere` concluiu na réplica às 10:19:36, a abertura de uma geladeira foi aplicada e concluída às 10:19:51, e a interação de sentar foi aplicada às 10:20:07. As amostras no catálogo registraram ticks crescentes, velocidade Normal, pausa falsa e referência pronta para comandos. A opacidade de entrada foi registrada nas duas instâncias, e a restauração para 100% também apareceu em ambas às 10:20:45 na saída registrada pela segunda instância.

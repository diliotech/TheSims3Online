# Auditoria ampliada: ObsidianNetwork/Sims3Online

Estudo estático de 30/11/2026 sobre o commit público [`376fae56e9dcc1178d7642b30e901ce0dd584813`](https://github.com/ObsidianNetwork/Sims3Online/tree/376fae56e9dcc1178d7642b30e901ce0dd584813), de 24/11/2026. Complementa a [comparação de arquitetura](SIMS3ONLINE-COMPARISON.md). O checkout foi inventariado integralmente; o comportamento foi investigado por caminhos de execução, contratos, testes e cenários. Não houve instalação, compilação ou execução independente de TS3. Nenhuma conclusão abaixo afirma suporte de gameplay além da evidência citada.

## Cobertura verificável

O repositório tem **1.071 arquivos rastreados**, sendo 1.009 textos, cerca de **282.111 linhas de texto** e 62 binários, total de cerca de 16,6 MB. Principais grupos: `rust/` 217 arquivos, `scripts/` 194, `docs/` 188, `SimsOnlineServerHostMod/` 112, `DedicatedServer/` 95, `scenarios/` 54 entradas (50 JSON), `DedicatedServer.Tests/` 46, `SimLink/` 32, `SimsOnline.Protocol/` 13 e `SimsOnline.Client/` 8. Inventário de arquivo completo não equivale a entender semanticamente cada linha nem testar cada execução.

| Grupo | Caminho inspecionado | Conclusão |
| --- | --- | --- |
| Servidor `.NET` | `Program`, listener, `AuthoritativeSession`, `HeadlessSims3Host`, bridge, broadcaster | O caminho padrão exige um TS3 no servidor. Admissão, execução e conclusão são eventos distintos. |
| Cliente e mod | Captura de clique, envio de intenção, reconstrução no TS3 servidor, diálogo, cancelamento, aplicação | A opção de menu é refeita no jogo servidor; o cliente não envia a instância inteira. |
| Estado e persistência | Snapshot, aliases, descrições, `RequestWorld`, staging, last-good, exportação de lote | Snapshot, save mundial e histórico visual não restauram as mesmas coisas. |
| Apresentação | SACS, rota, slots, objeto, VFX/áudio, veículos e histórico | O stream é seletivo; não serializa toda task, callback ou máquina de animação. |
| Rust e SimLink | Kernel, sidecar, bridge, front door `line-v1` e testes falsos | Experimentos independentes da execução `.NET` principal; não há simulador TS3 sem jogo validado. |
| Testes/CI | Suites `.NET`, Rust, Python, SimLink, cenários e workflows | Os cenários TS3 são locais; a CI pública pula compilação do mod sem DLLs proprietárias. |

Fontes: [layout](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/docs/project/repository-layout.md), [modelo de processos](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/docs/architecture-deep-dive/process-model.md), [modos de execução](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/docs/project/runtime-modes.md), [CI](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/.github/workflows/build-and-test.yml).

## Interação: cada fronteira real

1. O mod do jogador captura tipo de definição, nome/caminho no menu, hit e seleção em `UserIntentCaptured`. O controlador envia `QueueInteraction`. [Formato](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/docs/protocol-reference/replay-presentation.md), [comandos](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/SimsOnline.Protocol/ClientCommand.cs).
2. `AuthoritativeSession` verifica entrada na sessão e claim do ator. Também permite `QueueInteraction` para Sim não reivindicado. A conexão anterior do mesmo `PlayerId` é substituída, mas `JoinSession` aceita ID informado pelo cliente: substituição de conexão não é autenticação. [Sessão](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/DedicatedServer/Authority/AuthoritativeSession.cs#L2094-L2175), [segurança](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/docs/security.md).
3. O mod servidor procura uma opção com mesmo tipo, nome e caminho; se houver só uma do tipo, pode usá-la como fallback. Recria a interação com `CreateInstanceFromParameters` e a entrega à fila do TS3. O teste do menu/fila pode recusar, e uma ação enfileirada ainda pode falhar depois. Algumas recusas geram item cinza no menu do jogador. [Implementação](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/SimsOnlineServerHostMod/ServerHostMain.cs#L2436-L2684).
4. O controlador emite fila, início, conclusão/falha e estado observado. Com `presentation_stream`, o cliente desliga replay legado da interação como gameplay e aplica apresentação selecionada. Diálogo vai ao dono e a resposta volta como `AnswerDialog`. [Eventos](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/SimsOnline.Protocol/ServerEvent.cs), [apresentação](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/docs/protocol-reference/replay-presentation.md).

Nosso [InteractionWireCodec](../probe/InteractionWireCodec.cs) captura parâmetros e estado de fábrica da instância original, valida fingerprint e a recria nas **duas réplicas**. O menu deles serve como referência para **diagnosticar paridade de opções e pré-condições**, mas não substitui nosso payload. Seu [cenário de paridade](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/scenarios/park-menu-parity.json) registra uma opção social exibida no cliente e recusada no host por estado de lua/ocultismo diferente.

## Estado, sincronização e entrada tardia

`SimulationSnapshot` contém tick, mundo, save, velocidade, Sims e objetos. Para Sim: ID, nome, família, posição, interação atual, dono, lote, tamanho da fila, postura e `SimDescriptionId`; para objeto: ID, classe, posição e lote. Motivos, buffs, dinheiro, habilidades, carreira, relacionamentos e animação seguem eventos/caminhos separados. Isso não carrega uma task, callbacks ou todo estado de máquina de animação. [Tipo](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/SimsOnline.Protocol/SimulationSnapshot.cs), [escopo](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/docs/simulation-reference/scope-of-mirrored-state.md).

`MirrorCoordinator` agrupa deltas por registro inteiro e tick recente, preserva ordem de outros eventos, detecta atraso, pede resync e processa `ForceFull`. `AckSnapshot` confirma o tick aplicado. Em nosso `/2`, a ideia aproveitável é confirmar **aplicação** de reparo por campo e revisão em ponto seguro. Isso não substitui `C0` de drenagem nem checkpoint confirmado. [Coordenador](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/SimsOnline.Client/MirrorCoordinator.cs), [sessão](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/DedicatedServer/Authority/AuthoritativeSession.cs#L2427-L2448), [nosso contrato](SYNCHRONIZATION-AND-RECOVERY.md).

`RequestWorld` transmite o save do host em blocos de 256 KiB; o cliente valida nomes/ordem e prepara staging antes de substituir apenas um save marcado pelo projeto. É boa disciplina de arquivo, mas não restaura uma interação em andamento. Nos modos opcionais `SoloNative`/`ProxMirror`, exportação de lote tem claims e versão reconciliada; o merge mínimo validado é posição, enquanto payload profundo segue em quarentena. [Transferência](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/docs/protocol-reference/world-transfer-and-reconcile.md), [sessão](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/DedicatedServer/Authority/AuthoritativeSession.cs#L2285-L2430).

Build/Buy fica fora do contrato genérico. `two-families-buy.json` exercita compra por interação e saldo; não prova edição em Buy Mode ou construção compartilhada. O desenho exige transação, economia e autoridade de editor próprias. No nosso [projeto, Compra/Construção está restrito](SESSION-POLICY.md); habilitação futura exigiria operação atômica de colocar/mover/remover objeto, identidade estável, custo/reembolso, concorrência e persistência. [Cenário](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/scenarios/two-families-buy.json), [decisão](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/docs/design/decision-scope.md).

## Evidência: o que os testes mostram

Os 50 JSON de `scenarios/` incluem **41 com `expect: pass` e 9 com `expect: known-failing`**. `expect` é a expectativa versionada, não o veredito de uma execução atual. `scripts/scenarios.py` calcula o veredito e marca `FIXED?` quando um caso antes falho passa. Os roteiros precisam de TS3/stack local e não entram na suíte offline normal da CI. [README](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/scenarios/README.md), [executor](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/scripts/scenarios.py#L2715-L2725).

| Falha descrita no roteiro | O que ela ensina |
| --- | --- |
| `fridge-snack` | Props de comida divergem mesmo quando interação principal/rota avança: objetos temporários precisam de identidade e ciclo. |
| `late-join-phone`, `late-join-seated` | Histórico visual não equivale a estado ativo. Driver terminado pode ser reexecutado; sentar novamente desloca corpo. |
| `idle-repair-stand-walk` | Mapeamento pode permanecer depois da morte do driver nativo; checar vida, não só presença de ID. |
| `park-menu-parity` | Lua/estado oculto diferente altera opção social antes da execução. |
| `park-walk`, `two-lots-apart`, `two-lots-walk` | `GoToLot` escolhe veículo e cópia visual sofre salto de posição/postura. |
| `three-park-meet` | Valor numérico do relacionamento chega, mas estado de longo prazo difere (Acquaintance no host, Stranger no cliente). |

Essas descrições incluem referências a runs antigos dos autores; não revalidei as falhas no jogo. [Arquivos de cenário](https://github.com/ObsidianNetwork/Sims3Online/tree/376fae56e9dcc1178d7642b30e901ce0dd584813/scenarios), [matriz de lacunas](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/docs/architecture-deep-dive/boundary-coverage-and-mirror-gaps.md).

A CI compila controladores e roda `.NET`, Python, Rust e SimLink. O gate do mod **pula** em checkout público sem as sete DLLs de referência do TS3, e `SimsOnline.sln` não inclui o mod. Um badge verde não prova compilação do mod contra jogo instalado nem gameplay. [Workflow](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/.github/workflows/build-and-test.yml), [solução](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/SimsOnline.sln), [limitações](https://github.com/ObsidianNetwork/Sims3Online/blob/376fae56e9dcc1178d7642b30e901ce0dd584813/docs/project/known-limitations.md).

## Extrações priorizadas para o nosso `/2`

| Ordem | Ideia | Prova específica antes de adotar |
| --- | --- | --- |
| 1 | Diagnosticar o **primeiro ponto de divergência**: intenção, admissão, execução, extração, identidade, aplicação ou apresentação | Correlacionar proposta/commit/C0/C4 com logs das duas instâncias em uma falha real; classificar resultado versus visual. Reusar monitores existentes. |
| 2 | Comparar **opções de menu e pré-condições** em recusa | Registrar opções para mesmo ator/alvo e contexto de relacionamento, lua, buffs e inventário. Confirmar a primeira diferença no jogo. |
| 3 | ACK por campo/revisão para **reparos seguros** | Induzir perda de uma atualização em teste controlado e verificar reaplicação apenas quando Sim/recursos estiverem livres. |
| 4 | Ciclo de objetos transitórios | Para prop/veículo criado após bootstrap, observar criação, alias, dono, destruição e rollback em cenário mínimo. |
| 5 | Cenários com prova em cada etapa | Adaptar geladeira, social, viagem e late join à execução dupla; medir ação, estado nos dois TS3 e persistência após retorno quando cabível. |

Portar Rust, SimLink, save mundial do host ou todo stream SACS não resolve a divergência fundamental entre nossas duas simulações. O achado transferível mais forte é a disciplina de localizar **a primeira transição que difere** e exigir evidência separada de autorização, resultado, apresentação e persistência.

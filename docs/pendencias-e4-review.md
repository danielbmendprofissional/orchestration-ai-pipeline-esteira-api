# Pendências da review da E4 (Orquestração do Fluxo)

Achados das rodadas 8 a 15 do `/code-review` que **não** foram corrigidos antes da MR da E4 (nenhum derruba dado nem publica algo errado; a E4 nasce atrás de `Features:E4`, desligada). Formato em `docs/agents/pendencias.md` do workspace. Origem: workspace#138.

## Antes de ligar `Features:E4` em qualquer ambiente

- [x] **Registrar no contrato de configuração** (`docs/agents/infra-local.md` ou `docs/mudancas-infra.md`, no workspace) as chaves `Orquestracao:ReaproveitarArtefatoNoQa` (padrão `false`, depende do template-ci#2), `Orquestracao:PrazoDaReexecucaoMinutos` (padrão 15) e `Orquestracao:IntervaloDaReconciliacaoSegundos` (padrão 300). A `CLAUDE.md` do repositório exige chave nova no contrato. — feito na X6.
- [x] **template-ci#2:** resolvido de outro jeito em 30/12/2026. O `build-image` não constrói de novo a imagem que já existe para o SHA, então o Reexecutar do `qa` roda o `fluxo` com os scans e usa a mesma imagem. `Orquestracao:ReaproveitarArtefatoNoQa` **fica desligada**: aceitar `promocao` no `qa` pularia os scans de código.
- [x] **Tela da E4c (a propor no mapa):** mostrar Em fila, Superado, Substituir (com motivo), Reexecutar (com "reconstruindo a imagem"), Deploy por Destino e o aviso `flagLigadoNoQaAteOProximoDeploy` (a API já devolve os dados). — entregue (spec 07, tela do fluxo orquestrado) (conferido em 2026-12-26).

## Nits da rodada 8 (spec e código da E4.1–E4.6)

- [x] `ExecutarCancelarPipelineAsync` cancela a pipeline e depois apaga a tag; confirmar se uma tag de Fluxo Superado cuja pipeline já sumiu (404) fica órfã (agora o 404 vira `gitlab.nao-cancelavel` e a tag é apagada: conferir com teste ponta a ponta). — feito na X6, coberto por teste unitário com fakes (a confirmação do 404 num GitLab real segue pendente).
- [x] `PermissoesDoFluxo.PodeReexecutar` (leitura) não aplica a trava de segundo clique (`PrazoDaReexecucaoMinutos`) nem a regra do Projeto da própria Esteira que a rota aplica: a tela pode mostrar o botão ativo e a rota responder 409. Extrair um predicado único usado pela rota e pela leitura. — feito na X6.
- [x] `comentar-atalho` entra na gaveta da Fatia (`AcoesDaFatiaQuery`/`DerivadorDeRevisao`) com `MrIid = 0` e `PodeReexecutar` calculado; filtrar as Ações de Fluxo (`comentar-atalho` e as quatro de Fluxo) da gaveta de review. — feito na X6.
- [x] A auditoria da orquestração usa a categoria `Entrega`; a spec fala em `Orquestracao`. Criar o valor no enum `CategoriaAuditoria` ou ajustar a spec. — resolvido na X6 ajustando a spec da E4: a categoria continua `Entrega`.
- [x] `ProjetoEntity.DaPropriaEsteira` decide pelo nome do repositório (`esteira-api`/`esteira-frontend`); a spec diz `ESTEIRA_FALLBACK=true`. Usar flag persistida no cadastro do Projeto. — resolvido na X6 ajustando a spec da E4: segue pelo nome do repositório; a flag no cadastro não foi criada.
- [x] `AbrirEntregaCommand` chama o GitLab (SHA verde) por Projeto, em série, com a transação já aberta; resolver os SHAs antes da transação (ou em paralelo). — feito na X6.
- [x] `ExecutarCancelarPipelineAsync` do Superado: se o cancelamento falha por erro transitório até esgotar as tentativas, a tag `fluxo/<id>` fica; avaliar apagar a tag de forma independente do cancelamento. — feito na X6.

## Nits das rodadas 13 a 15 (cancelamento de pipeline e Atalho)

- [x] `ConclusaoDaAcaoBot.PedirCancelamentoDaPipelineAsync` engole qualquer `ViolacaoDeUnicidadeException`; só engolir a do índice da chave de idempotência da Ação (conferir o `ConstraintName`). — feito na X6.
- [x] `UnitOfWork.Descartar` solta **toda** `OutboxMessage` pendente do contexto, não só a da Ação dada; passar a mensagem a descartar ou garantir no chamador que não há outra pendente. — feito na X6.
- [x] Quando o erro transitório vence o definitivo no cancelamento das duas pipelines, o definitivo guardado não é logado; fazer `LogWarning` antes de devolver a `Transitoria`. — feito na X6.
- [x] Unificar `gitlab.projeto-nao-encontrado` (adaptador) e `acao-bot.projeto-nao-encontrado` (executor) num código só. — feito na X6.
- [x] Confirmado em 30/12/2026 no gitlab.com: `404 Not found`, tratado como "não cancelável". O corpo do 404 do `POST .../cancel` para pipeline inexistente (hoje: só "Project Not Found" é erro de projeto; qualquer outro 404 é "não cancelável").
- [x] Já coberto por `CancelamentoCorridaX6Tests` (a corrida da chave vira violação de unicidade). Teste de integração com PostgreSQL real do caminho `ConcorrenciaOtimistaException` na corrida da chave do cancelamento, e da corrida do cancelamento com o outbox real do MassTransit.

## Limitações conhecidas (aceitas)

- [ ] Janela residual do Atalho: o Atalho commitando depois da releitura do executor e antes de `CriarPipelinePorTrigger` ainda deixa a pipeline do `qa` sair; ela cai no fail-closed do `esteira-abrir` (`409 pipeline.etapa-pulada`), que não registra Artefato nem Deploy. Cancelamento é melhor esforço.
- [ ] A escolha reaproveitar × reconstruir a imagem fica no `Comentario` da Ação do bot (sem migration); se a tela precisar consultar, criar coluna própria.
- [ ] Reexecutar da `prd` com `reconstruir` por pessoa que seja Publicador **e** Aprovador técnico ao mesmo tempo só tem teste de Aplicação, não HTTP.
- [x] Spec da E4 atualizada no workspace (decisões do grill de 2026-12-02, critérios 23–27) mas **sem commit** no workspace: revisar e comitar à parte. — feito na X6.

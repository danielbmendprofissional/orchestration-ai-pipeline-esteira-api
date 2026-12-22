# Pendências da X2 (painel de indicadores) — API

Nits da review da X2 que ficaram fora da fatia (2026-12-22). Nenhum bloqueia.

- [x] **OpenAPI sem o 400 do painel** (400 declarado na API; falta só regenerar `esteira-api.d.ts` no front, com o build dele): `PainelDeEntregasController` declara só 200 e 401; `aplicacaoId` que não é GUID devolve 400 (binding), como na lista, que declara `[ProducesResponseType<RespostaDeErro>(400)]`. Declarar e regenerar `esteira-api.d.ts` no front (a regeneração hoje quebra o build: ver `esteira-frontend/docs/PENDENCIAS.md`, "Da E1c").
- [x] **Regra "Projeto da própria Esteira" duplicada:** `PainelDeEntregasQuery.AmbientesAsync` repete à mão os nomes `esteira-api`/`esteira-frontend` (`EndsWith`), e `ProjetoEntity.DaPropriaEsteira` é calculada em memória (não traduz para SQL). Expor a regra uma só vez no Domain (constante dos nomes ou expressão estática) e usar nos dois.
- [x] **Custo do `NOT EXISTS` em `DefinicoesDoPainel.Vigentes`:** a subconsulta correlacionada roda na tabela inteira de `DecisaoDoGate` antes do escopo e da janela. `AnaliseRepositorio` já regrava a decisão por Fluxo, Ambiente e Momento, então a regra "última por chave" pode ser redundante: filtrar por escopo e janela antes, ou confirmar o índice único e dispensar a subconsulta.
- [ ] **Cartão "Aguardando você" ignora o filtro de Aplicação:** decisão da spec (critério 11: total da caixa inteira). Se a tela passar a rotular isso, ou o produto preferir filtrar, `MontadorDaCaixa.MontarAsync` já aceita `aplicacaoId`.
- [x] **Decisão `Avisou` fora do gráfico do gate:** o painel só conta `Liberado` e `Bloqueado`. Decisão de produto: contar `Avisou` como liberado ou numa terceira série, e documentar em `DefinicoesDoPainel` e na spec.

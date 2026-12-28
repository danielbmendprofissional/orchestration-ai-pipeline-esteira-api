# Runbook da Esteira API

A Esteira é fail-closed (ADR-0008): fora do ar, nada publica, nem hotfix, e não há bypass para as Aplicações gerenciadas. `esteira-abrir`, `gate` e `resultado` sem `200` reprovam a pipeline.

**Ainda não definido:** as regras de alerta do Prometheus (pedido em `ai-infra#2`), painel próprio no Grafana, limites para considerar algo parado e quem é acionado. Não há, hoje, aviso automático garantido: consulte os endpoints abaixo.

## Health

Os três só respondem às redes de `Seguranca:RedesPermitidas` (padrão: loopback e redes privadas); fora delas é `404`.

| Rota | O que diz | Resposta |
|---|---|---|
| `/health/live` | o processo atende. Não consulta dependência | `200` |
| `/health/ready` | Postgres, Redis, RabbitMQ e Keycloak | `200` ou `503` |
| `/health` | o mesmo conjunto do `ready` (rota anterior, mantida) | `200` ou `503` |

- `ready` e `/health` guardam o resultado por `Seguranca:CacheDoHealthSegundos` (padrão 10): depois de consertar, espere esse tempo.
- A resposta traz só o estado geral, sem dizer qual dependência falhou. Para saber qual, olhe o log (Loki, projeto `esteira`).
- Uso esperado nos probes: `live` no liveness e `ready` no readiness. Os manifests ficam no repositório de deploy; **confira o que está configurado lá**. O exemplo do `template-ci` usa `/health` nos dois, o que reinicia o pod por queda de dependência.
- A API **espera o RabbitMQ para terminar de subir**: sem ele, um pod novo não abre a porta, e nem o `live` responde. Não é travamento do processo.
- **Atenção ao readiness:** com ele em `ready`, qualquer dependência fora tira todos os pods do Service e a API inteira fica inacessível, inclusive o gate das pipelines. Os efeitos por dependência da tabela adiante valem só enquanto o pod continua recebendo tráfego.

## Métricas (`/metrics`)

Mesma restrição de rede. A coleta roda a cada `Observabilidade:IntervaloDaColetaSegundos` (padrão 30). Todos os pods leem o mesmo banco e publicam o mesmo número: agregue com `max`, não com soma (a exceção é o contador de falhas, que é de cada pod).

| Métrica | O que diz |
|---|---|
| `esteira_acoes_bot_pendentes` | Ações do bot `pedida` ou `executando` |
| `esteira_acao_bot_pendente_mais_antiga_segundos` | idade, desde o pedido, da mais antiga delas (0 sem pendência) |
| `esteira_outbox_pendente` | mensagens ainda no outbox |
| `esteira_outbox_mais_antiga_segundos` | idade da mais antiga (0 sem pendência) |
| `esteira_coleta_falhas_total` | coletas que falharam neste pod |

Quando a coleta falha, o log tem um `Warning` e as quatro medidas **ficam com o último valor lido**: com o contador subindo, não confie nelas. Antes da primeira coleta que dá certo elas não aparecem.

O Prometheus só lê a API se o projeto tiver o campo `metrics` em `ai-infra/configs/infra/projects.json` (`docs/agents/observabilidade-backup.md`).

## API fora do ar

1. Nada publica enquanto durar. Avise quem tem Entrega em andamento; não existe caminho alternativo para as Aplicações gerenciadas.
2. `/health/live` não responde: veja o pod (reiniciando, sem subir) e o log da partida. Causas conhecidas de não subir: chave de configuração obrigatória ausente (o erro diz qual), CIDR inválido em `Seguranca:RedesPermitidas` e RabbitMQ fora.
3. `live` responde e `ready` não: é dependência; veja a seção seguinte.
4. Se começou depois de uma publicação da própria Esteira, volte a versão revertendo o commit no repositório de deploy (o Argo aplica). Migration não volta: o banco é só para frente.
5. Depois que voltar, rode de novo as pipelines que ficaram vermelhas e confira as Ações do bot pendentes ou falhadas.

## Dependência caída

Postgres, Redis, RabbitMQ e Keycloak são a infra compartilhada do `ai-infra`: o conserto é lá, não neste repositório. Contrato das chaves em `docs/agents/infra-local.md`.

| Fora | Efeito | Depois que voltar |
|---|---|---|
| Postgres | nada é lido nem gravado, inclusive o gate das pipelines; a coleta de métricas falha | veja mensagens na fila `_error` (abaixo) |
| Redis | não há sessão: ninguém entra nem usa a tela | quem perdeu a sessão entra de novo |
| RabbitMQ | a decisão é gravada, mas a mensagem fica no outbox e o bot não age; pod novo não sobe | o outbox entrega sozinho; confira `esteira_outbox_pendente` caindo |
| Keycloak | login e renovação de sessão falham | nada a fazer |

## Ação do bot parada

Sinal: `esteira_acao_bot_pendente_mais_antiga_segundos` crescendo. A tela da Fatia e a do Fluxo mostram qual é e o erro.

1. **Espera normal:** a Ação do front fica `pedida` até a da API ser confirmada; o `abrir-review` fica `executando` até a pipeline do preview terminar (consulta a cada `Review:IntervaloConsultaSegundos`, padrão 60; prazo `Review:PrazoMinutos`, padrão 30). `liberar`, `aplicar-flags` e `reverter` também ficam `executando` até a pipeline terminar, e concluem pelo webhook do GitLab ou, sem ele, pela conferência que roda na mesma volta: ela lê no GitLab (só leitura, token do bot) as pipelines pendentes das Etapas, dessas Ações e do rótulo. Se a Ação seguir parada, procure no log `não lida` (token, permissão ou GitLab fora) ou `não aplicada`. Se a pipeline que o bot disparou falha ou é cancelada antes de chamar o `esteira-abrir` (runner, rede, variável faltando), a mesma conferência leva a Etapa a `falhou` e o **Reexecutar** aparece. O status por Destino (Deploy) vem do webhook da pipeline filha; sem ele, o sucesso da mãe conclui todos os Destinos e a falha só conclui quando há um único Destino. Com o HML desligado no cadastro do Projeto, aprovar o QA marca o HML como `pulada` e a produção fica esperando o Publicador (as notas da entrega, geradas ao iniciar o HML, não existem nesse caso).
2. **GitLab instável:** o bot tenta `Bot:TentativasMaximas` vezes (padrão 3) e grava `falhou` com `gitlab.indisponivel`. Uma Ação `falhou` deixa de contar como pendente; depois de resolver a causa, reexecute pela tela quando houver o botão (review da Fatia, Etapa, rollback e liberação; `rotular`, `comentar-atalho` e `cancelar-pipeline` podem não ter).
3. **Outbox parado:** se o outbox também cresce, a mensagem nem saiu; veja a seção seguinte.
4. **Outro erro no consumo** (por exemplo, o banco caiu no meio): o MassTransit manda a mensagem para a fila de erro `acao-bot-pedida-<ambiente>_error` (`<ambiente>` é `RabbitMQ:Ambiente`; sem ele, `prd` em produção e `hml` fora dela), e a Ação segue pendente. Resolvida a causa, mova a mensagem de volta para `acao-bot-pedida-<ambiente>` pela administração do RabbitMQ. O executor é idempotente: não repete a escrita que o GitLab já mostra.
5. Não altere o estado da Ação direto no banco.

## Outbox parado

Sinal: `esteira_outbox_mais_antiga_segundos` crescendo.

1. Confira `/health/ready` e o RabbitMQ (serviço, vhost e credencial do projeto).
2. Confira no log erros de entrega do MassTransit (por exemplo, `ProcessMessageBatch faulted`), que também aparecem com o Postgres instável.
3. Com as dependências no ar e a idade ainda subindo, reinicie a API: a entrega recomeça das linhas gravadas.
4. **Não apague linhas** de `esteira."OutboxMessage"`: cada uma é uma mensagem ainda não entregue.

## Publicar a própria Esteira com ela fora

`esteira-api` e `esteira-frontend` ficam fora do esquema de Entrega (ADR-0025). O `esteira-frontend` ainda não tem `.gitlab-ci.yml`, então o caminho abaixo vale só para a API, cujo `.gitlab-ci.yml` declara `ESTEIRA_FALLBACK=true`, a pipeline não chama a Esteira e o merge é manual no GitLab. É por isso que uma Esteira quebrada consegue publicar a própria correção.

1. Branch `hotfix/*` a partir da `main`, correção com teste, MR, aprovação humana no GitLab e merge manual. A pipeline da `main` faz só CI.
2. No GitLab, rode uma pipeline manual na `main` com as variáveis:
   - `PIPELINE_PROCESS=fluxo`
   - `FLUXO_SHA`: o SHA completo (40 caracteres) do commit da `main` em que a pipeline roda
   - `ENTREGA_ID` e `FLUXO_ID`: obrigatórias para o controlador; sem a Esteira no caminho, um identificador seu do incidente
   - `PIPELINE_ENV`: `qa` é o padrão. `production` é o Atalho e exige `ATALHO_POR` e `ATALHO_MOTIVO`
3. Os gates de segurança da pipeline continuam valendo.

Limites do `template-ci` v1.0.0 (README, "Fora desta versão"):

- `promocao` e `rollback` não são suportados, e ainda não há overlay de `hml`: a ida manual a produção é o `fluxo` com `PIPELINE_ENV=production`, que constrói a imagem de novo.
- Este caminho **não foi ensaiado de ponta a ponta** no GitLab real, e as variáveis e o overlay de produção da Esteira não estão descritos aqui. Ensaie antes de precisar.

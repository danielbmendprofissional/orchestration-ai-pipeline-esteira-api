using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Entregas.Liberacao
{
    // E7.5 (spec 09, "Leitor de divergência"; critérios 18 e 19): lê o estado real dos flags de produção e o compara com o banco. Nunca corrige:
    // só abre/resolve DivergenciaDeFlag (o humano usa Reaplicar) e nunca escreve no cluster nem no GitLab além de pedir a Ação `ler-flags`
    // (pipeline `flag` com FLAG_READ_ONLY=true, que o executor dispara). Uma passada conclui as leituras em curso e depois pede as novas.
    public sealed class LeitorDeDivergenciaDeFlag(
        IOpcoesDaOrquestracao opcoes, ILiberacaoRepositorio liberacoes, IAcaoBotRepositorio acoes, ContextoGitLabDaAcao contexto, IGitLab gitlab,
        IUnitOfWork uow, IAuditoria auditoria, IPublishEndpoint publicador, TimeProvider relogio, ILogger<LeitorDeDivergenciaDeFlag> log)
    {
        public const string CodigoIncompleta = "flag.leitura-incompleta";
        public const string Artefato = "flags-real.json";
        private const string NomeDoJob = "flag";
        // Pipeline de leitura que não termina nesse prazo vira leitura incompleta (senão ela bloquearia as próximas).
        private static readonly TimeSpan PrazoDaLeitura = TimeSpan.FromMinutes(60);

        public async Task ExecutarAsync(CancellationToken ct = default)
        {
            if (!opcoes.E7Ligada)
                return;

            await ConcluirLeiturasAsync(ct);
            await PedirLeiturasAsync(ct);
        }

        // Conclui as Ações `ler-flags` em `executando`: pipeline verde -> baixa o artefato, compara e confirma; qualquer falha de leitura -> Ação `falhou`
        // com flag.leitura-incompleta (nada de divergência); GitLab fora no status ou pipeline ainda rodando -> segue para a próxima passada.
        public async Task ConcluirLeiturasAsync(CancellationToken ct = default)
        {
            if (!opcoes.E7Ligada)
                return;

            // DescartarRastreamento desanexa TODAS as entidades da lista: depois de um descarte, cada Ação seguinte é recarregada por Id
            // (nova instância rastreada), senão o Confirmar/Falhar + SaveChanges dela não persistiria, sem erro.
            var descartou = false;
            foreach (var listada in await acoes.ListarEmExecucaoPorTipoAsync(TipoAcaoBot.LerFlags, ct))
            {
                var acao = listada;
                try
                {
                    if (descartou)
                    {
                        if (await acoes.ObterAsync(listada.Id, ct) is not { } recarregada)
                            continue;
                        acao = recarregada;
                    }

                    await ConcluirAsync(acao, ct);
                }
                catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
                {
                    log.LogInformation("Leitura de flags {Acao}: outra gravação concluiu antes; o vencedor prevalece.", acao.PublicId);
                    uow.DescartarRastreamento();
                    descartou = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning("Leitura de flags {Acao} falhou ({Tipo}); segue na próxima passada.", acao.PublicId, ex.GetType().Name);
                    uow.DescartarRastreamento();
                    descartou = true;
                }
            }

            // Ação `pedida` cuja mensagem se perdeu nunca vira `executando`: passado o prazo vira incompleta (senão bloqueia o Projeto para sempre).
            descartou = false;
            foreach (var listada in await acoes.ListarPedidasPorTipoAsync(TipoAcaoBot.LerFlags, ct))
            {
                var acao = listada;
                try
                {
                    if (descartou)
                    {
                        if (await acoes.ObterAsync(listada.Id, ct) is not { } recarregada)
                            continue;
                        acao = recarregada;
                    }

                    var agora = relogio.GetUtcNow().UtcDateTime;
                    if (agora - acao.PedidaEm <= PrazoDaLeitura)
                        continue;

                    // Pedida -> Falhou não é transição do domínio: passa por executando, como se o executor a tivesse começado.
                    var iniciada = acao.Iniciar(agora);
                    if (!iniciada.IsSuccess)
                    {
                        log.LogWarning("Leitura de flags {Acao} pedida: transição para executando recusada ({Codigo}); nada gravado.", acao.PublicId, iniciada.Errors[0].Code);
                        continue;
                    }

                    await IncompletaAsync(acao, "a ação não foi executada no prazo", agora);
                }
                catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
                {
                    log.LogInformation("Leitura de flags {Acao}: outra gravação concluiu antes; o vencedor prevalece.", acao.PublicId);
                    uow.DescartarRastreamento();
                    descartou = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning("Leitura de flags {Acao} pedida falhou ({Tipo}); segue na próxima passada.", acao.PublicId, ex.GetType().Name);
                    uow.DescartarRastreamento();
                    descartou = true;
                }
            }
        }

        // Pede a leitura de cada Projeto com linha de flag, sem leitura em curso e com Fluxo vigente em produção.
        public async Task PedirLeiturasAsync(CancellationToken ct = default)
        {
            if (!opcoes.E7Ligada)
                return;

            foreach (var projetoId in await liberacoes.ListarProjetosComFlagAsync(ct))
            {
                try
                {
                    if (await acoes.ExisteEmCursoDoProjetoAsync(projetoId, TipoAcaoBot.LerFlags, ct))
                        continue;
                    if (await liberacoes.ObterFluxoVigenteEmProducaoAsync(projetoId, ct) is not { } fluxo)
                        continue;

                    var pedida = await PedidoDeLeituraDeFlags.PedirAsync(
                        acoes, publicador, fluxo.AplicacaoId, projetoId, fluxo.FluxoId, fluxo.PessoaId, relogio.GetUtcNow().UtcDateTime, ct);
                    if (pedida is not null)
                        await uow.SaveChangesAsync();
                }
                catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
                {
                    log.LogInformation("Leitura de flags do Projeto {Projeto}: outra passada pediu antes.", projetoId);
                    uow.DescartarRastreamento();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning("Pedido de leitura de flags do Projeto {Projeto} falhou ({Tipo}); segue na próxima passada.", projetoId, ex.GetType().Name);
                    uow.DescartarRastreamento();
                }
            }
        }

        private async Task ConcluirAsync(AcaoBotEntity acao, CancellationToken ct)
        {
            var agora = relogio.GetUtcNow().UtcDateTime;
            if (await contexto.ResolverAsync(acao, ct) is not { } doGitLab)
            {
                await IncompletaAsync(acao, "o contexto do GitLab não resolve", agora);
                return;
            }

            // Pipeline ainda não registrada: dentro do prazo espera o registro; passado o prazo a leitura não pode ficar presa.
            if (acao.PipelineId is not { } pipelineId)
            {
                if (agora - acao.AtualizadaEm > PrazoDaLeitura)
                    await IncompletaAsync(acao, "a pipeline não foi registrada no prazo", agora);
                return;
            }

            var pipeline = await gitlab.ObterPipelineAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, pipelineId, ct);
            if (!pipeline.IsSuccess)
            {
                log.LogWarning("Leitura de flags {Acao}: pipeline {Pipeline} não lida ({Codigo}); tenta de novo na próxima passada.",
                    acao.PublicId, pipelineId, pipeline.Errors[0].Code);
                return;
            }

            var status = pipeline.Value.Status;
            if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase))
            {
                await IncompletaAsync(acao, $"a pipeline {status}", agora);
                return;
            }

            if (!string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
            {
                if (agora - acao.AtualizadaEm > PrazoDaLeitura)
                    await IncompletaAsync(acao, "a pipeline passou do prazo", agora);
                return;
            }

            var jobs = await gitlab.ListarJobsDaPipelineAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, pipelineId, ct);
            if (!jobs.IsSuccess)
            {
                await IncompletaAsync(acao, jobs.Errors[0].Code, agora);
                return;
            }

            var job = jobs.Value.FirstOrDefault(j => string.Equals(j.Nome, NomeDoJob, StringComparison.OrdinalIgnoreCase))
                ?? jobs.Value.FirstOrDefault(j => j.Nome.Contains(NomeDoJob, StringComparison.OrdinalIgnoreCase));
            if (job is null || !string.Equals(job.Status, "success", StringComparison.OrdinalIgnoreCase))
            {
                await IncompletaAsync(acao, "o job flag não terminou com sucesso", agora);
                return;
            }

            var conteudo = await gitlab.ObterArtefatoDoJobAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, job.Id, Artefato, ct);
            if (!conteudo.IsSuccess)
            {
                await IncompletaAsync(acao, conteudo.Errors[0].Code, agora);
                return;
            }

            var real = FlagsReais.Interpretar(conteudo.Value);
            if (!real.IsSuccess)
            {
                await IncompletaAsync(acao, real.Errors[0].Code, agora);
                return;
            }

            await CompararAsync(acao, real.Value, agora, ct);
            var confirmada = acao.Confirmar(agora);
            if (!confirmada.IsSuccess)
                log.LogWarning("Leitura de flags {Acao}: transição para confirmada recusada ({Codigo}).", acao.PublicId, confirmada.Errors[0].Code);
            await uow.SaveChangesAsync();
        }

        private async Task CompararAsync(AcaoBotEntity acao, IReadOnlyDictionary<string, bool> real, DateTime agora, CancellationToken ct)
        {
            foreach (var linha in await liberacoes.ListarFlagsParaLeituraAsync(acao.ProjetoId, ct))
            {
                // Pipeline de aplicação em curso: o banco já tem a intenção e o cluster ainda não.
                if (linha.Estado == EstadoDoFlag.Aplicando || linha.AtualizadoEm > acao.PedidaEm)
                    continue;

                var valorReal = FlagsReais.Valor(real, linha.CodigoFatia);
                var diverge = FlagsReais.Diverge(linha.Ligado, valorReal);
                var aberta = await liberacoes.ObterDivergenciaAbertaAsync(acao.ProjetoId, linha.CodigoFatia, ct);
                var esperado = linha.Ligado ? ValorDoFlag.Ligado : ValorDoFlag.Desligado;
                var dados = new DadosDoRegistro(acao.AplicacaoId, CategoriaAuditoria.Liberacao, OrigemAuditoria.Pipeline, ObjetoCodigo: linha.CodigoFatia,
                    Verbo: diverge ? "detectou divergência do flag em produção" : "resolveu a divergência do flag em produção");

                if (diverge && aberta is null)
                {
                    var divergencia = DivergenciaDeFlagEntity.Criar(acao.ProjetoId, linha.CodigoFatia, esperado, valorReal, agora);
                    await liberacoes.AdicionarDivergenciaAsync(divergencia, ct);
                    auditoria.Registrar("DivergenciaDeFlag", divergencia.PublicId, AcaoAuditoria.Criou, null,
                        new { projeto = acao.ProjetoId, fatia = divergencia.CodigoFatia, esperado = esperado.ToString(), real = valorReal.ToString() }, dados);
                    log.LogWarning("Divergência de flag em produção: Projeto {Projeto}, Fatia {Fatia}, banco {Esperado}, cluster {Real}.",
                        acao.ProjetoId, divergencia.CodigoFatia, esperado, valorReal);
                }
                else if (!diverge && aberta is not null)
                {
                    aberta.Resolver(agora);
                    auditoria.Registrar("DivergenciaDeFlag", aberta.PublicId, AcaoAuditoria.Alterou, new { resolvida = false }, new { resolvida = true }, dados);
                    log.LogInformation("Divergência de flag resolvida: Projeto {Projeto}, Fatia {Fatia}.", acao.ProjetoId, aberta.CodigoFatia);
                }
            }
        }

        // Leitura que não conseguiu o estado real: fica registrada na Ação (`falhou`) e a próxima passada pede outra. Nada de divergência.
        private async Task IncompletaAsync(AcaoBotEntity acao, string motivo, DateTime agora)
        {
            log.LogWarning("Leitura de flags {Acao} incompleta ({Motivo}); será pedida de novo na próxima passada.", acao.PublicId, motivo);
            var falhou = acao.Falhar(CodigoIncompleta, agora);
            if (!falhou.IsSuccess)
            {
                log.LogWarning("Leitura de flags {Acao}: transição para falhou recusada ({Codigo}); nada gravado.", acao.PublicId, falhou.Errors[0].Code);
                return;
            }

            await uow.SaveChangesAsync();
        }
    }
}

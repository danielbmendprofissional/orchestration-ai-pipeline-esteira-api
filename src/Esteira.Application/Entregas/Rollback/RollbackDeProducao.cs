using Esteira.Application.Common.Extensions;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;

namespace Esteira.Application.Entregas.Rollback
{
    // E6.3. Primeiro valida TUDO (Projeto sem rollback aberto, Fluxo em produção, alvo, `contract`, trava inversa, motivo); só depois grava, na
    // transação de quem chamou: RollbackDoProjeto, RevertidoEm, flags e Liberações do Fluxo, Ação `reverter` (outbox) e auditoria. Recusa = nada gravado.
    public sealed class RollbackDeProducao(
        IRollbackRepositorio rollbacks, ILiberacaoRepositorio liberacoes, IProjetoRepositorio projetos, IAcaoBotRepositorio acoes,
        IUnitOfWork uow, IAuditoria auditoria, IPublishEndpoint publicador, TimeProvider relogio,
        IOcupacaoAmbienteRepositorio? ocupacoes = null) : IRollbackDeProducao
    {
        // O que se decidiu para um Fluxo antes de gravar qualquer coisa.
        private sealed record Plano(FluxoEntity Fluxo, AlvoDoRollback Alvo, bool ContractIgnorado, RollbackDoProjetoEntity Rollback);

        public async Task<Result> PedirAsync(
            ContextoDoRollback contexto, FluxoEntity fluxo, string? motivo, bool ignorarContract, string? motivoContract, CancellationToken cancellationToken = default)
        {
            var planos = await PlanejarAsync(contexto, [fluxo], motivo, ignorarContract, motivoContract, false, cancellationToken);
            return planos.IsSuccess ? await GravarAsync(contexto, planos.Value, cancellationToken) : Result.Falha([.. planos.Errors]);
        }

        public async Task<Result> VoltarEntregaAsync(
            ContextoDoRollback contexto, EntregaEntity entrega, string? motivo, bool ignorarContract, string? motivoContract, CancellationToken cancellationToken = default)
        {
            var publicados = entrega.Fluxos
                .Where(RegrasDoRollback.EhPublicadoParaVoltar).ToList();
            if (publicados.Count == 0)
                return Result.Falha(RollbackErros.EntregaSemFluxoPublicado);

            var planos = await PlanejarAsync(contexto, publicados, motivo, ignorarContract, motivoContract, true, cancellationToken);
            return planos.IsSuccess ? await GravarAsync(contexto, planos.Value, cancellationToken) : Result.Falha([.. planos.Errors]);
        }

        // E6.4. Idempotente: a reentrega do webhook (rollback já no destino) não repete nada. Quem chama grava tudo num SaveChanges.
        public async Task<Result> AoFimDaPipelineAsync(AcaoBotEntity acao, bool sucesso, CancellationToken cancellationToken = default)
        {
            if (acao.Tipo != TipoAcaoBot.Reverter || acao.FluxoId is not { } fluxoId)
                return Result.Sucesso();

            var rollback = await rollbacks.ObterAbertoDoProjetoAsync(acao.ProjetoId, cancellationToken);
            if (rollback is null || rollback.FluxoRevertidoId != fluxoId)
                return Result.Sucesso();
            if (rollback.Estado == (sucesso ? EstadoDoRollback.Concluido : EstadoDoRollback.Falhou))
                return Result.Sucesso();

            var agora = relogio.GetUtcNow().UtcDateTime;
            // O consumer normalmente já levou a `executando`; se a gravação dele se perdeu, o fim da pipeline vale como o início.
            var iniciado = rollback.Estado == EstadoDoRollback.Pedido ? rollback.Iniciar(agora) : Result.Sucesso();
            var fim = !iniciado.IsSuccess ? iniciado : sucesso ? rollback.Concluir(agora) : rollback.Falhar(agora);
            if (!fim.IsSuccess)
                return fim;

            var fluxo = await FluxoDoProjetoAsync(acao.ProjetoId, fluxoId, cancellationToken);
            await ResolverFlagsAsync(acao.ProjetoId, fluxo, sucesso, agora, cancellationToken);

            if (sucesso)
            {
                // O rollback seguinte da cadeia só é pedido ao consumer depois que este concluiu.
                foreach (var seguinte in (await acoes.ListarDependentesAsync(acao.Id, cancellationToken)).Where(a => a.Estado == EstadoAcaoBot.Pedida))
                    await publicador.Publish(
                        new AcaoBotPedida(seguinte.PublicId, EnumKebab.Texto(seguinte.Tipo), string.Empty, seguinte.ChaveIdempotencia), cancellationToken);

                // A Esteira lê o cluster (divergência) pelo Fluxo alvo: a prd dele está concluida, a do revertido pode ter falhado.
                var daEsteira = (await projetos.ProjetosDaAplicacaoAsync(acao.AplicacaoId, cancellationToken)).Any(p => p.Id == acao.ProjetoId && p.DaPropriaEsteira);
                if (!daEsteira && !await acoes.ExisteEmCursoDoProjetoAsync(acao.ProjetoId, TipoAcaoBot.LerFlags, cancellationToken))
                    await Liberacao.PedidoDeLeituraDeFlags.PedirAsync(
                        acoes, publicador, acao.AplicacaoId, acao.ProjetoId, rollback.FluxoAlvoId, acao.PedidaPorPessoaId, agora, cancellationToken);
            }
            else
            {
                await PararACadeiaAsync(acao, agora, cancellationToken);
            }

            if (fluxo is not null)
                auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou, null,
                    new { acao = sucesso ? "rollback-concluido" : "rollback-falhou", shaAlvo = rollback.ShaAlvo },
                    new DadosDoRegistro(acao.AplicacaoId, CategoriaAuditoria.Entrega, OrigemAuditoria.Pipeline,
                        Verbo: sucesso ? "concluiu o rollback em produção" : "falhou o rollback em produção", ObjetoCodigo: rollback.ShaAlvo));
            return Result.Sucesso();
        }

        // Falha: o rollback seguinte (e os que esperam por ele) nunca vai rodar. A Ação dele é cancelada, o rollback vira `falhou` (o humano o reexecuta)
        // e o flag dele fica `falhou`. Nada é restaurado.
        private async Task PararACadeiaAsync(AcaoBotEntity acao, DateTime agora, CancellationToken ct)
        {
            var seguintes = (await acoes.ListarDependentesAsync(acao.Id, ct)).Where(a => a.Estado == EstadoAcaoBot.Pedida).ToList();
            for (var i = 0; i < seguintes.Count; i++)
            {
                var seguinte = seguintes[i];
                if (!seguinte.Cancelar(agora).IsSuccess || seguinte.FluxoId is not { } fluxoId)
                    continue;

                if (await rollbacks.ObterAbertoDoProjetoAsync(seguinte.ProjetoId, ct) is { } rollback && rollback.FluxoRevertidoId == fluxoId)
                    _ = rollback.CancelarNaCadeia();
                await ResolverFlagsAsync(seguinte.ProjetoId, await FluxoDoProjetoAsync(seguinte.ProjetoId, fluxoId, ct), false, agora, ct);
                seguintes.AddRange((await acoes.ListarDependentesAsync(seguinte.Id, ct)).Where(a => a.Estado == EstadoAcaoBot.Pedida));
            }
        }

        private async Task<FluxoEntity?> FluxoDoProjetoAsync(long projetoId, long fluxoId, CancellationToken ct)
            => (await rollbacks.ListarFluxosDoProjetoAsync(projetoId, ct)).FirstOrDefault(f => f.Id == fluxoId);

        // `aplicado` (a pipeline aplicou o estado completo) ou `falhou` nas linhas de flag das Fatias com flag do Fluxo revertido; o valor (desligado) não muda.
        private async Task ResolverFlagsAsync(long projetoId, FluxoEntity? fluxo, bool sucesso, DateTime agora, CancellationToken ct)
        {
            foreach (var fatia in fluxo?.Fatias.Where(f => f.ComFlag) ?? [])
                if (await liberacoes.ObterFlagAsync(projetoId, fatia.CodigoFatia, ct) is { } flag)
                    _ = sucesso ? flag.MarcarAplicado(agora) : flag.MarcarFalhou(agora);
        }

        // E6.4: só rollback `falhou` do Fluxo; tentativa + 1 e Ação nova (chave nova). O flag que a falha deixou `falhou` volta a `aplicando`.
        public async Task<Result> ReexecutarAsync(ContextoDoRollback contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default)
        {
            var rollback = await rollbacks.ObterAbertoDoProjetoAsync(fluxo.ProjetoId, cancellationToken);
            if (rollback is null || rollback.FluxoRevertidoId != fluxo.Id || rollback.Estado != EstadoDoRollback.Falhou)
                return Result.Falha(RollbackErros.ReexecucaoInvalida);

            var agora = relogio.GetUtcNow().UtcDateTime;
            var reexecutado = rollback.Reexecutar();
            if (!reexecutado.IsSuccess)
                return reexecutado;

            foreach (var fatia in fluxo.Fatias.Where(f => f.ComFlag))
                if (await liberacoes.ObterFlagAsync(fluxo.ProjetoId, fatia.CodigoFatia, cancellationToken) is { Estado: EstadoDoFlag.Falhou } flag)
                    flag.DesligarPorRollback(contexto.Sub, agora);

            var acao = AcaoBotEntity.CriarDeFluxo(
                contexto.AplicacaoId, fluxo.ProjetoId, fluxo.Id, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, rollback.Tentativa,
                contexto.PessoaId, agora, rollback.Motivo, shaAlvo: rollback.ShaAlvo);
            if (!acao.IsSuccess)
                return Result.Falha([.. acao.Errors]);

            await acoes.AdicionarAsync(acao.Value, cancellationToken);
            await publicador.Publish(new AcaoBotPedida(acao.Value.PublicId, EnumKebab.Texto(TipoAcaoBot.Reverter), string.Empty, acao.Value.ChaveIdempotencia), cancellationToken);
            auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou, null,
                new { acao = "reexecutou-rollback", shaAlvo = rollback.ShaAlvo, tentativa = rollback.Tentativa },
                new DadosDoRegistro(contexto.AplicacaoId, CategoriaAuditoria.Entrega, UsuarioNome: contexto.Nome,
                    Verbo: "Reexecutou o rollback do Fluxo", ObjetoCodigo: rollback.ShaAlvo));
            return Result.Sucesso();
        }

        // E6.4 (critério 15): a correção (Fluxo posterior ao revertido) concluiu a prd depois do rollback `concluido`: a trava "em rollback" termina.
        public async Task<Result> AoConcluirCorrecaoAsync(
            Esteira.Application.Entregas.Orquestracao.ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default)
        {
            var rollback = await rollbacks.ObterAbertoDoProjetoAsync(fluxo.ProjetoId, cancellationToken);
            if (rollback is null || rollback.Estado != EstadoDoRollback.Concluido || fluxo.Id == rollback.FluxoRevertidoId)
                return Result.Sucesso();

            // Só um Fluxo publicado DEPOIS do revertido (ordem de publicação, não de Id) é a correção: o Fluxo alvo ou um antigo que conclui a prd de novo
            // (reaplicar rótulo, reconciliador) não encerra a trava.
            var revertido = (await rollbacks.ListarFluxosDoProjetoAsync(fluxo.ProjetoId, cancellationToken)).FirstOrDefault(f => f.Id == rollback.FluxoRevertidoId);
            if (revertido is null || RegrasDoRollback.ChaveDePublicacao(fluxo).CompareTo(RegrasDoRollback.ChaveDePublicacao(revertido)) <= 0)
                return Result.Sucesso();

            var encerrado = rollback.Encerrar(fluxo.Id, relogio.GetUtcNow().UtcDateTime);
            if (!encerrado.IsSuccess)
                return encerrado;

            auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou, null,
                new { acao = "encerrou-rollback", shaAlvo = rollback.ShaAlvo },
                new DadosDoRegistro(contexto.AplicacaoId, CategoriaAuditoria.Entrega, contexto.Origem,
                    Verbo: "A correção publicou: o Projeto saiu de rollback", ObjetoCodigo: rollback.ShaAlvo));
            return Result.Sucesso();
        }

        private async Task<Result<List<Plano>>> PlanejarAsync(
            ContextoDoRollback contexto, IReadOnlyList<FluxoEntity> fluxos, string? motivo, bool ignorarContract, string? motivoContract,
            bool daEntrega, CancellationToken ct)
        {
            if (ignorarContract && !contexto.EhMor)
                return Result<List<Plano>>.Falha(RollbackErros.IgnorarContractSoMor);

            var projetosDaAplicacao = await projetos.ProjetosDaAplicacaoAsync(contexto.AplicacaoId, ct);
            // E6.5 (critério 19, ADR-0025): o Projeto da própria Esteira fica fora do esquema; nunca recebe Ação de rollback. Voltar a Entrega só o ignora.
            var daEsteira = projetosDaAplicacao.Where(p => p.DaPropriaEsteira).Select(p => p.Id).ToHashSet();
            if (!daEntrega && fluxos.Any(f => daEsteira.Contains(f.ProjetoId)))
                return Result<List<Plano>>.Falha(RollbackErros.ProjetoDaEsteira);
            if (daEntrega)
            {
                fluxos = [.. fluxos.Where(f => !daEsteira.Contains(f.ProjetoId))];
                if (!RegrasDoRollback.PodeVoltarEntrega(fluxos.Count))
                    return Result<List<Plano>>.Falha(RollbackErros.EntregaSemFluxoPublicado);
            }
            var nomes = projetosDaAplicacao.ToDictionary(p => p.Id, p => p.Nome);
            string Nome(long id) => nomes.GetValueOrDefault(id, id.ToString());
            var arestas = (await projetos.DependenciasDaAplicacaoAsync(contexto.AplicacaoId, ct)).Select(d => (d.ProjetoId, d.DependeDeProjetoId)).ToList();
            var naDecisao = fluxos.Select(f => f.ProjetoId).ToHashSet();
            var agora = relogio.GetUtcNow().UtcDateTime;

            // Ordem inversa à dependência: quem depende dos outros (o front) sai antes de quem é dependência (a API). Estável pelo Projeto.
            var nivel = new Dictionary<long, int>();
            int Nivel(long projeto) => nivel.TryGetValue(projeto, out var n) ? n : nivel[projeto] =
                arestas.Where(a => a.ProjetoId == projeto && naDecisao.Contains(a.DependeDeProjetoId)).Select(a => Nivel(a.DependeDeProjetoId) + 1).DefaultIfEmpty(0).Max();
            var ordenados = fluxos.OrderByDescending(f => Nivel(f.ProjetoId)).ThenBy(f => f.ProjetoId).ToList();

            var planos = new List<Plano>();
            foreach (var fluxo in ordenados)
            {
                var feito = await PlanejarUmAsync(contexto, fluxo, motivo, ignorarContract, motivoContract, naDecisao, arestas, Nome, agora, ct);
                if (!feito.IsSuccess)
                    return Result<List<Plano>>.Falha([.. feito.Errors.Select(e => daEntrega ? new Erro(e.Code, $"Projeto {Nome(fluxo.ProjetoId)}: {e.Message}", e.Type) : e)]);
                planos.Add(feito.Value);
            }

            return Result<List<Plano>>.Sucesso(planos);
        }

        private async Task<Result<Plano>> PlanejarUmAsync(
            ContextoDoRollback contexto, FluxoEntity fluxo, string? motivo, bool ignorarContract, string? motivoContract, IReadOnlySet<long> naDecisao,
            List<(long ProjetoId, long DependeDeProjetoId)> arestas, Func<long, string> nome, DateTime agora, CancellationToken ct)
        {
            if (await rollbacks.ObterAbertoDoProjetoAsync(fluxo.ProjetoId, ct) is not null)
                return Result<Plano>.Falha(RollbackErros.ProjetoEmRollback);

            var doProjeto = await rollbacks.ListarFluxosDoProjetoAsync(fluxo.ProjetoId, ct);

            // Outro Fluxo do Projeto publicando agora (prd executando ou confirmada): o rollback e o deploy disputariam o mesmo cluster. A ocupação
            // da produção parada (aguardando confirmação, prd falhou/bloqueada) não conta.
            // A validade do Fluxo vem antes: Fluxo que nem está em produção diz `fluxo-invalido`, não `producao-ocupada`.
            var recente = RegrasDoRollback.PodeReverterNoProjeto(fluxo, doProjeto);
            if (!recente.IsSuccess)
                return Result<Plano>.Falha([.. recente.Errors]);
            if (RegrasDoRollback.OutroFluxoPublicando(fluxo, doProjeto))
                return Result<Plano>.Falha(RollbackErros.ProducaoOcupada);
            var alvo = RegrasDoRollback.EscolherAlvo(fluxo, doProjeto);
            if (!alvo.IsSuccess)
                return Result<Plano>.Falha([.. alvo.Errors]);

            var contract = RegrasDoRollback.ConferirContract(fluxo, alvo.Value, doProjeto);
            var ignorou = false;
            if (!contract.IsSuccess)
            {
                if (!ignorarContract)
                    return Result<Plano>.Falha([.. contract.Errors]);
                ignorou = true;
            }

            // Flags ligados nos Projetos que dependem deste, para as Fatias com flag do Fluxo (a regra de decidir é do domínio).
            var ligados = new HashSet<(long, string)>();
            foreach (var dependente in arestas.Where(a => a.DependeDeProjetoId == fluxo.ProjetoId).Select(a => a.ProjetoId).Distinct())
                foreach (var fatia in fluxo.Fatias.Where(f => f.ComFlag))
                    if (await liberacoes.ObterFlagAsync(dependente, fatia.CodigoFatia, ct) is { Ligado: true })
                        ligados.Add((dependente, fatia.CodigoFatia));
            var trava = RegrasDoRollback.ConferirDependenteLigado(fluxo, naDecisao, arestas, (p, c) => ligados.Contains((p, c)), nome);
            if (!trava.IsSuccess)
                return Result<Plano>.Falha([.. trava.Errors]);

            var rollback = RollbackDoProjetoEntity.Pedir(
                fluxo.ProjetoId, fluxo.EntregaId, fluxo.Id, alvo.Value.FluxoId, alvo.Value.Sha, motivo ?? string.Empty,
                contexto.Sub, contexto.Nome, agora, ignorou, motivoContract);
            return rollback.IsSuccess
                ? Result<Plano>.Sucesso(new Plano(fluxo, alvo.Value, ignorou, rollback.Value))
                : Result<Plano>.Falha([.. rollback.Errors]);
        }

        private async Task<Result> GravarAsync(ContextoDoRollback contexto, List<Plano> planos, CancellationToken ct)
        {
            var agora = relogio.GetUtcNow().UtcDateTime;
            RollbackDoProjetoEntity? anterior = null;
            AcaoBotEntity? acaoAnterior = null;

            // A Liberação é por Fatia e a linha de flag por Projeto: o que qualifica (liberada, liberando ou com falha) se decide antes de mexer,
            // para o segundo Projeto da mesma Fatia ("voltar a Entrega") ainda desligar o flag dele.
            var qualificadas = new HashSet<(long FluxoId, string Codigo)>();
            foreach (var plano in planos)
                foreach (var fatia in plano.Fluxo.Fatias.Where(f => f.ComFlag))
                    if (await liberacoes.ObterAsync(contexto.AplicacaoId, fatia.CodigoFatia, ct) is { SemFlag: false, Estado: not EstadoLiberacao.Aguardando } l
                        && l.EntregaId == plano.Fluxo.EntregaId)
                        qualificadas.Add((plano.Fluxo.Id, fatia.CodigoFatia));

            foreach (var plano in planos)
            {
                var (fluxo, alvo, rollback) = (plano.Fluxo, plano.Alvo, plano.Rollback);

                // O Id do rollback (e o da Ação, para a seguinte esperar por ela) só o banco dá: o SaveChanges é dentro da transação de quem chamou,
                // e a violação do índice único (um rollback aberto por Projeto) sobe daqui para o handler traduzir em 409.
                await rollbacks.AdicionarAsync(rollback, ct);
                await uow.SaveChangesAsync();
                anterior?.LigarProximoDaCadeia(rollback.Id);

                var revertido = fluxo.RegistrarReversao(rollback.Id, agora);
                if (!revertido.IsSuccess)
                    return revertido;

                var voltou = await DesligarFlagsEVoltarLiberacoesAsync(contexto, fluxo, qualificadas, agora, ct);
                if (!voltou.IsSuccess)
                    return voltou;

                var acao = AcaoBotEntity.CriarDeFluxo(
                    contexto.AplicacaoId, fluxo.ProjetoId, fluxo.Id, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, rollback.Tentativa,
                    contexto.PessoaId, agora, rollback.Motivo, dependeDeAcaoId: acaoAnterior?.Id, shaAlvo: alvo.Sha);
                if (!acao.IsSuccess)
                    return Result.Falha([.. acao.Errors]);

                await acoes.AdicionarAsync(acao.Value, ct);
                if (acaoAnterior is null)
                    await publicador.Publish(new AcaoBotPedida(acao.Value.PublicId, EnumKebab.Texto(TipoAcaoBot.Reverter), string.Empty, acao.Value.ChaveIdempotencia), ct);

                auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou, null,
                    new { acao = "reverteu", shaAlvo = alvo.Sha, contractIgnorado = plano.ContractIgnorado },
                    new DadosDoRegistro(contexto.AplicacaoId, CategoriaAuditoria.Entrega, UsuarioNome: contexto.Nome,
                        Verbo: "Pediu o rollback do Fluxo", ObjetoCodigo: alvo.Sha, Motivo: rollback.Motivo));
                if (plano.ContractIgnorado)
                    auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou, null,
                        new { acao = "ignorou-contract", shaAlvo = alvo.Sha },
                        new DadosDoRegistro(contexto.AplicacaoId, CategoriaAuditoria.Entrega, UsuarioNome: contexto.Nome,
                            Verbo: "Seguiu com o rollback apesar do contract aplicado", ObjetoCodigo: "Rollback.ContractIgnorado", Motivo: rollback.MotivoContract));

                anterior = rollback;
                // A Ação seguinte aponta para o Id desta: o banco o dá no SaveChanges da volta seguinte (logo depois de adicionar o próximo rollback).
                acaoAnterior = acao.Value;
            }

            return Result.Sucesso();
        }

        // Fatias com flag do Fluxo cuja Liberação está liberada, liberando ou com falha: flag do Projeto desligado e a Liberação volta a aguardando
        // (ADR-0025). O Projeto da própria Esteira não tem linha de flag. Fatia de Fluxo cuja prd falhou nunca chegou a ser liberada: nada a desfazer
        // (ela segue Pronta para Entrega, estado derivado do MR).
        private async Task<Result> DesligarFlagsEVoltarLiberacoesAsync(
            ContextoDoRollback contexto, FluxoEntity fluxo, IReadOnlySet<(long FluxoId, string Codigo)> qualificadas, DateTime agora, CancellationToken ct)
        {
            var daEsteira = (await projetos.ProjetosDaAplicacaoAsync(contexto.AplicacaoId, ct)).Where(p => p.DaPropriaEsteira).Select(p => p.Id).ToHashSet();
            if (daEsteira.Contains(fluxo.ProjetoId))
                return Result.Sucesso();

            foreach (var fatia in fluxo.Fatias.Where(f => f.ComFlag && qualificadas.Contains((fluxo.Id, f.CodigoFatia))))
            {
                var liberacao = await liberacoes.ObterAsync(contexto.AplicacaoId, fatia.CodigoFatia, ct);
                var voltou = liberacao?.VoltarPorRollback() ?? Result.Sucesso();
                if (!voltou.IsSuccess)
                    return voltou;

                (await liberacoes.ObterFlagAsync(fluxo.ProjetoId, fatia.CodigoFatia, ct))?.DesligarPorRollback(contexto.Sub, agora);
            }

            return Result.Sucesso();
        }
    }
}

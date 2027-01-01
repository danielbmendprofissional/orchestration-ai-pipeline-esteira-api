using Esteira.Application.Common.Extensions;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;

namespace Esteira.Application.Entregas.Liberacao
{
    // E7.3: o fim da pipeline `liberacao` e a Reexecução. Só mudam entidades (e publicam no outbox): quem chama grava tudo num SaveChanges.
    public sealed partial class ControleDeFlags
    {
        public async Task<Result> AoFimDaPipelineAsync(AcaoBotEntity acao, bool sucesso, CancellationToken cancellationToken = default)
        {
            if (acao.Tipo is not (TipoAcaoBot.Liberar or TipoAcaoBot.AplicarFlags) || acao.FluxoId is not { } fluxoId)
                return Result.Sucesso();
            if (acoes is null || auditoria is null || publicador is null)
                throw new InvalidOperationException("ControleDeFlags sem as dependências do fim da pipeline.");

            var entrega = await liberacoes.ObterEntregaDoFluxoAsync(fluxoId, cancellationToken);
            var agora = relogio.GetUtcNow().UtcDateTime;
            var codigos = CodigosDaAcao(acao);
            var afetadas = codigos.ToList();
            foreach (var codigo in codigos)
                await ResolverFlagAsync(acao.ProjetoId, codigo, sucesso, agora, cancellationToken);
            await TratarDependentesAsync(acao, sucesso, agora, afetadas, cancellationToken);

            // Sem a Entrega não há Liberação a atualizar, mas o flag não pode ficar `aplicando` (travaria Desligar/Reaplicar/Reexecutar)
            // e as Ações dependentes seguem o mesmo destino da Ação (resolvidos acima).
            if (entrega is null)
                return Result.Sucesso();

            // E7.4: AplicarFlags (Desligar e Reaplicar) só aplica o flag; a Fatia já está onde o comando a deixou.
            // E7b: exceto a Fatia `liberando` liberada depois, que não tem Ação Liberar: o AplicarFlags é a Liberação dela.
            foreach (var codigo in afetadas)
            {
                var liberacao = await liberacoes.ObterAsync(entrega.AplicacaoId, codigo, cancellationToken);
                if (liberacao is null)
                    continue;
                if (acao.Tipo == TipoAcaoBot.AplicarFlags && !(liberacao.LiberadaDepois && liberacao.Estado == EstadoLiberacao.Liberando))
                    continue;

                if (!sucesso)
                    _ = liberacao.MarcarFalhaAoLiberar();
                else if (await TodosOsFlagsAplicadosAsync(entrega, codigo, cancellationToken))
                    _ = liberacao.MarcarLiberada(agora, await FicouEmParteAsync(entrega, codigo, cancellationToken));
            }

            var daEntrega = await liberacoes.ListarDaEntregaAsync(entrega.Id, cancellationToken);
            entrega.EncerrarSeConcluida([.. daEntrega.Where(l => l.DecididaEm is not null && !l.LiberadaDepois).Select(l => l.Estado)]);

            auditoria.Registrar("Entrega", entrega.PublicId, AcaoAuditoria.Alterou, null, new { fatias = afetadas, resultado = sucesso ? "aplicado" : "falhou" },
                new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Liberacao, OrigemAuditoria.Pipeline,
                    Verbo: sucesso ? "aplicou o flag em produção" : "falhou ao aplicar o flag em produção", ObjetoCodigo: string.Join(',', afetadas)));
            return Result.Sucesso();
        }

        public async Task<Result> ReexecutarLiberacaoAsync(
            EntregaEntity entrega, string codigoFatia, ContextoDaLiberacao contexto, CancellationToken cancellationToken = default)
        {
            if (projetos is null || acoes is null || uow is null || auditoria is null || publicador is null)
                throw new InvalidOperationException("ControleDeFlags sem as dependências da Reexecução.");

            var codigo = (codigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            var liberacao = await liberacoes.ObterAsync(contexto.AplicacaoId, codigo, cancellationToken);
            if (liberacao is null || liberacao.EntregaId != entrega.Id)
                return Result.Falha(LiberacaoErros.ReexecucaoInvalida);

            var reexecutada = liberacao.Reexecutar();
            if (!reexecutada.IsSuccess)
                return reexecutada;

            var agora = relogio.GetUtcNow().UtcDateTime;
            var projetosDaAplicacao = await projetos.ProjetosDaAplicacaoAsync(contexto.AplicacaoId, cancellationToken);
            var daEsteira = projetosDaAplicacao.Where(p => p.DaPropriaEsteira).Select(p => p.Id).ToHashSet();

            // Só o Projeto que ainda não aplicou a Fatia ganha nova Ação; o que aplicou fica como está.
            var pendentes = new List<(FluxoEntity Fluxo, AlvoDeFlag Alvo)>();
            foreach (var fluxo in entrega.Fluxos.Where(f => f.Vivo && !daEsteira.Contains(f.ProjetoId) && f.Fatias.Any(x => x.CodigoFatia == codigo && x.ComFlag)))
            {
                var flag = await liberacoes.ObterFlagAsync(fluxo.ProjetoId, codigo, cancellationToken);
                if (flag is null || flag.Estado == EstadoDoFlag.Aplicado)
                    continue;

                var reaplicado = flag.Reaplicar(contexto.Sub, agora);
                if (!reaplicado.IsSuccess)
                    return reaplicado;
                pendentes.Add((fluxo, new AlvoDeFlag(codigo, fluxo.ProjetoId)));
            }

            if (pendentes.Count == 0)
            {
                // Todos os Projetos já aplicaram: não há pipeline a esperar.
                var liberada = liberacao.MarcarLiberada(agora, await FicouEmParteAsync(entrega, codigo, cancellationToken));
                if (!liberada.IsSuccess)
                    return liberada;

                // Nenhuma pipeline vai reavaliar a Entrega: se esta era a última Fatia a esperar, ela conclui agora.
                var daEntrega = await liberacoes.ListarDaEntregaAsync(entrega.Id, cancellationToken);
                entrega.EncerrarSeConcluida([.. daEntrega.Where(l => l.DecididaEm is not null && !l.LiberadaDepois).Select(l => l.Estado)]);
            }
            else
            {
                var arestas = (await projetos.DependenciasDaAplicacaoAsync(contexto.AplicacaoId, cancellationToken))
                    .Where(d => !daEsteira.Contains(d.ProjetoId) && !daEsteira.Contains(d.DependeDeProjetoId))
                    .Select(d => (d.ProjetoId, d.DependeDeProjetoId)).ToList();
                // E7b: a Fatia liberada depois não tem Fluxo de liberação a refazer (o processo `liberacao` rodaria smoke e ZAP): reaplica o flag.
                var tipo = liberacao.LiberadaDepois ? TipoAcaoBot.AplicarFlags : TipoAcaoBot.Liberar;
                var pedidas = await PedirAcoesAsync(contexto, pendentes, arestas, agora, cancellationToken, tipo);
                if (!pedidas.IsSuccess)
                    return pedidas;
            }

            auditoria.Registrar("Entrega", entrega.PublicId, AcaoAuditoria.Alterou, null, new { fatia = codigo },
                new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Liberacao, UsuarioNome: contexto.Nome,
                    Verbo: "reexecutou a Liberação", ObjetoCodigo: codigo));
            return Result.Sucesso();
        }

        // Sucesso: pede ao consumer as Ações dependentes. Falha: cancela-as (e as que esperam por elas), marca o flag delas `falhou` e acrescenta os códigos a `afetadas`.
        private async Task TratarDependentesAsync(AcaoBotEntity acao, bool sucesso, DateTime agora, List<string> afetadas, CancellationToken ct)
        {
            if (acoes is null || publicador is null)
                throw new InvalidOperationException("ControleDeFlags sem as dependências do fim da pipeline.");

            var dependentes = (await acoes.ListarDependentesAsync(acao.Id, ct)).Where(a => a.Estado == EstadoAcaoBot.Pedida).ToList();
            for (var i = 0; i < dependentes.Count; i++)
            {
                var dependente = dependentes[i];
                if (sucesso)
                {
                    // O Projeto dependente só é pedido ao consumer depois que este confirmou (a Ação confirma na mesma gravação).
                    await publicador.Publish(
                        new AcaoBotPedida(dependente.PublicId, EnumKebab.Texto(dependente.Tipo), string.Empty, dependente.ChaveIdempotencia), ct);
                    continue;
                }

                // A Ação de que dependia falhou: nunca vai rodar. O flag dele fica `falhou` (a intenção segue no banco) até a Reexecução.
                if (!dependente.Cancelar(agora).IsSuccess)
                    continue;
                foreach (var codigo in CodigosDaAcao(dependente))
                {
                    await ResolverFlagAsync(dependente.ProjetoId, codigo, false, agora, ct);
                    if (!afetadas.Contains(codigo))
                        afetadas.Add(codigo);
                }

                // Cadeia (Ações que esperam por mais de uma dependência ficam em fila): quem esperava esta também nunca vai rodar.
                dependentes.AddRange((await acoes.ListarDependentesAsync(dependente.Id, ct)).Where(a => a.Estado == EstadoAcaoBot.Pedida));
            }
        }

        private static List<string> CodigosDaAcao(AcaoBotEntity acao)
            => [.. (acao.Comentario ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

        private async Task ResolverFlagAsync(long projetoId, string codigo, bool sucesso, DateTime agora, CancellationToken ct)
        {
            var flag = await liberacoes.ObterFlagAsync(projetoId, codigo, ct);
            if (flag is null)
                return;

            // Evento tardio (o flag já foi para outro estado por outro comando): não mexe.
            _ = sucesso ? flag.MarcarAplicado(agora) : flag.MarcarFalhou(agora);

            // A pipeline aplicou o que o banco pede: a divergência aberta sai agora, sem esperar a leitura periódica.
            if (sucesso && await liberacoes.ObterDivergenciaAbertaAsync(projetoId, codigo, ct) is { } divergencia)
                divergencia.Resolver(agora);
        }

        // ADR-0029: algum Projeto que leva a Fatia com flag ficou desligado.
        private async Task<bool> FicouEmParteAsync(EntregaEntity entrega, string codigo, CancellationToken ct)
        {
            foreach (var fluxo in entrega.Fluxos.Where(f => f.Vivo && f.Fatias.Any(x => x.CodigoFatia == codigo && x.ComFlag)))
                if (await liberacoes.ObterFlagAsync(fluxo.ProjetoId, codigo, ct) is { Ligado: false })
                    return true;

            return false;
        }

        // A Fatia só fica liberada quando o flag aplicou em todos os Projetos controlados que a levam (o do front espera o da api).
        private async Task<bool> TodosOsFlagsAplicadosAsync(EntregaEntity entrega, string codigo, CancellationToken ct)
        {
            foreach (var fluxo in entrega.Fluxos.Where(f => f.Vivo && f.Fatias.Any(x => x.CodigoFatia == codigo && x.ComFlag)))
            {
                var flag = await liberacoes.ObterFlagAsync(fluxo.ProjetoId, codigo, ct);
                if (flag is not null && flag.Estado != EstadoDoFlag.Aplicado)
                    return false;
            }

            return true;
        }
    }
}

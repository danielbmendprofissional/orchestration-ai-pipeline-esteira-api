using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MassTransit;

namespace Esteira.Application.Entregas.Liberacao
{
    // Sem referência a EF: a unicidade AplicacaoId+CodigoFatia (reentrega simultânea do webhook) é o índice único do banco e sobe como
    // ViolacaoDeUnicidadeException no SaveChanges de quem chamou, que a traduz em 409.
    // As dependências depois do relógio só a decisão da Liberação usa (E7.2); AoPublicarFatiaAsync não precisa delas.
    public sealed partial class ControleDeFlags(IOpcoesDaOrquestracao opcoes, ILiberacaoRepositorio liberacoes, TimeProvider relogio,
        IProjetoRepositorio? projetos = null, IAcaoBotRepositorio? acoes = null, INotasRepositorio? notas = null,
        IUnitOfWork? uow = null, IAuditoria? auditoria = null, IPublishEndpoint? publicador = null,
        Esteira.Application.Entregas.Rollback.IRollbackRepositorio? rollbacks = null, IFatiaExcluidaRepositorio? exclusoes = null, IReservaDeFatias? reserva = null) : IControleDeFlags
    {
        public async Task<Result> AoPublicarFatiaAsync(FluxoEntity fluxo, CancellationToken cancellationToken = default)
        {
            if (!opcoes.E7Ligada || !fluxo.Vivo)
                return Result.Sucesso();

            var entrega = await liberacoes.ObterEntregaAsync(fluxo.EntregaId, cancellationToken);
            if (entrega is null)
                return Result.Sucesso();

            var agora = relogio.GetUtcNow().UtcDateTime;
            foreach (var fatia in fluxo.Fatias.OrderBy(f => f.CodigoFatia, StringComparer.Ordinal))
            {
                var fluxosDaFatia = entrega.Fluxos.Where(f => f.Vivo && f.Fatias.Any(x => x.CodigoFatia == fatia.CodigoFatia)).ToList();
                if (fluxosDaFatia.Any(f => f.Etapa(EtapaDoFluxo.Prd).Estado != EstadoEtapa.Concluido))
                    continue;
                if (await liberacoes.ObterAsync(entrega.AplicacaoId, fatia.CodigoFatia, cancellationToken) is not null)
                    continue;

                // Fatia sem flag em algum Fluxo conta como sem flag só se nenhum Fluxo dela tem flag.
                var semFlag = fluxosDaFatia.All(f => f.Fatias.Single(x => x.CodigoFatia == fatia.CodigoFatia).ComFlag == false);
                await liberacoes.AdicionarAsync(LiberacaoDaFatiaEntity.Criar(entrega.AplicacaoId, entrega.Id, fatia.CodigoFatia, semFlag, agora), cancellationToken);
            }

            return Result.Sucesso();
        }
    }
}

namespace Esteira.Application.Entregas.Liberacao
{
    public static class FlagErrosE6
    {
        public static readonly Erro ProjetoEmRollback = new("flag.projeto-em-rollback",
            "O Projeto está em rollback: Liberar, Desligar e Reaplicar flag nele esperam a correção ser publicada.", TipoErro.Conflict);
    }

    // E6.5 (critério 14): do pedido do rollback até a correção concluir a prd o Projeto está em rollback e os flags dele ficam parados.
    public sealed partial class ControleDeFlags
    {
        // Só os Projetos que a operação toca: os dos Fluxos que têm alguma das Fatias. Outro Projeto da Entrega, fora de rollback, segue operável.
        private async Task<Result> ConferirProjetoEmRollbackAsync(EntregaEntity entrega, IEnumerable<string> fatias, CancellationToken cancellationToken)
        {
            if (!opcoes.E6Ligada || rollbacks is null)
                return Result.Sucesso();

            var codigos = fatias.Select(f => (f ?? string.Empty).Trim().ToUpperInvariant()).ToHashSet();
            foreach (var projetoId in entrega.Fluxos
                .Where(f => f.Fatias.Any(x => codigos.Contains(x.CodigoFatia.ToUpperInvariant())))
                .Select(f => f.ProjetoId).Distinct())
                if (await rollbacks.ObterAbertoDoProjetoAsync(projetoId, cancellationToken) is not null)
                    return Result.Falha(FlagErrosE6.ProjetoEmRollback);

            return Result.Sucesso();
        }
    }
}

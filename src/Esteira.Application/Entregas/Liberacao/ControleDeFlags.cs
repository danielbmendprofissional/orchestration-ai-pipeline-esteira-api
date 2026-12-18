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
        IUnitOfWork? uow = null, IAuditoria? auditoria = null, IPublishEndpoint? publicador = null) : IControleDeFlags
    {
        public async Task<Result> AoPublicarFatiaAsync(FluxoEntity fluxo, CancellationToken cancellationToken = default)
        {
            if (!opcoes.E7Ligada || fluxo.Superado)
                return Result.Sucesso();

            var entrega = await liberacoes.ObterEntregaAsync(fluxo.EntregaId, cancellationToken);
            if (entrega is null)
                return Result.Sucesso();

            var agora = relogio.GetUtcNow().UtcDateTime;
            foreach (var fatia in fluxo.Fatias.OrderBy(f => f.CodigoFatia, StringComparer.Ordinal))
            {
                var fluxosDaFatia = entrega.Fluxos.Where(f => !f.Superado && f.Fatias.Any(x => x.CodigoFatia == fatia.CodigoFatia)).ToList();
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

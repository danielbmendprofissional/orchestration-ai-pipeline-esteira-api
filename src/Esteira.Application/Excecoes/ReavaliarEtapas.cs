using Esteira.Application.Analises;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Eventos;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Excecoes
{
    // Etapa `bloqueada` por `resultado.bloqueado` (tracking) e os identificadores públicos para o evento.
    public sealed record EtapaParaReavaliar(EtapaFluxoEntity Etapa, long FluxoId, Guid FluxoPublicId, Guid EntregaPublicId, AmbienteDeploy Ambiente);

    // Análises (com Achados) da última pipeline que gravou escopo `deploy` no Ambiente e a decisão que ela tomou (antes das Exceções novas).
    public sealed record UltimoDeploy(long PipelineGitLabId, IReadOnlyList<AnaliseEntity> Analises, AvaliacaoDoGate? DecisaoAnterior);

    // Leitura com tracking para a reavaliação (EsteiraContext): a Etapa que o Desbloquear vai mexer é a mesma que o UnitOfWork grava.
    public interface IReavaliacaoRepositorio
    {
        // Etapas dos Fluxos da Aplicação com Estado `bloqueada` e CodigoFalha `resultado.bloqueado` cujo Ambiente está na lista.
        Task<IReadOnlyList<EtapaParaReavaliar>> ListarEtapasBloqueadasPorResultadoAsync(
            long aplicacaoId, IReadOnlyCollection<AmbienteDeploy> ambientes, CancellationToken cancellationToken = default);

        // Nulo = nenhuma Análise de deploy no Ambiente.
        Task<UltimoDeploy?> ObterUltimoDeployAsync(long fluxoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default);

        // As Análises que barraram a Etapa: as da última pipeline, seja a do gate (antes do deploy) ou a do deploy. Base do lote.
        Task<IReadOnlyList<AnaliseEntity>> ListarAnalisesDoBloqueioAsync(long fluxoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default);
    }

    // "Reavaliar a Etapa" (spec 04-excecoes.md): chamada depois do commit que ativa Exceção (aprovar ou lote).
    public interface IReavaliadorDeEtapas
    {
        // Devolve quantas Etapas voltaram a `aguardando-aprovacao`. Nunca lança por conflito de concorrência.
        Task<int> ReavaliarAsync(long aplicacaoId, IReadOnlyCollection<AmbienteDeploy> ambientes, CancellationToken cancellationToken = default);
    }

    // Revogar ou vencer nunca passa por aqui (nunca rebloqueia). Só tira Etapa de `resultado.bloqueado`; `gate.bloqueado` fica até a reexecução.
    public sealed class ReavaliarEtapasHandler(
        IReavaliacaoRepositorio repositorio,
        IEntregaRepositorio entregas,
        IAplicacaoRepositorio aplicacoes,
        IAnaliseRepositorio analises,
        IExcecoesVigentesQuery excecoes,
        IUnitOfWork unitOfWork,
        IAuditoria auditoria,
        TimeProvider relogio,
        IAcessoAplicacaoQuery? acesso = null,
        IPublicadorDeEventos? eventos = null,
        ILogger<ReavaliarEtapasHandler>? log = null) : IReavaliadorDeEtapas
    {
        // A primeira + uma reaplicação depois de reler o vencedor (token da Etapa, E1b).
        private const int Tentativas = 2;

        public async Task<int> ReavaliarAsync(long aplicacaoId, IReadOnlyCollection<AmbienteDeploy> ambientes, CancellationToken cancellationToken = default)
        {
            var candidatas = await repositorio.ListarEtapasBloqueadasPorResultadoAsync(aplicacaoId, ambientes, cancellationToken);
            var liberadas = 0;
            foreach (var candidata in candidatas)
            {
                if (await ReavaliarAsync(aplicacaoId, candidata, cancellationToken))
                {
                    liberadas++;
                    await PublicarAsync(aplicacaoId, candidata, cancellationToken);
                }
            }

            return liberadas;
        }

        private async Task<bool> ReavaliarAsync(long aplicacaoId, EtapaParaReavaliar candidata, CancellationToken ct)
        {
            var etapa = candidata.Etapa;
            var cobertas = await excecoes.ObterChavesCobertasAsync(aplicacaoId, candidata.Ambiente, ct);
            var politica = await aplicacoes.ObterPoliticaAsync(aplicacaoId, ParaPolitica(candidata.Ambiente), ct);
            if (politica is null)
                return false;

            for (var tentativa = 1; tentativa <= Tentativas; tentativa++)
            {
                var ultimo = await repositorio.ObterUltimoDeployAsync(candidata.FluxoId, candidata.Ambiente, ct);
                if (ultimo is null || ultimo.Analises.Count == 0)
                    return false;

                // O resultado mais novo (outra pipeline) prevalece: a avaliação parte sempre da última Análise gravada.
                var avaliacao = AvaliadorDoGate.Avaliar(ultimo.Analises, politica, cobertas, MomentoDoGate.Resultado);
                if (avaliacao.Decisao == DecisaoGate.Bloqueado)
                    return false;

                var antes = Estado(etapa, ultimo.DecisaoAnterior);
                var em = relogio.GetUtcNow().UtcDateTime;
                if (!etapa.Desbloquear(em).IsSuccess)
                    return false;

                await analises.RegistrarDecisaoAsync(candidata.FluxoId, candidata.Ambiente, MomentoDoGate.Resultado, avaliacao, ultimo.PipelineGitLabId, em, ct);
                auditoria.Registrar("EtapaFluxo", etapa.PublicId, AcaoAuditoria.Alterou, antes, Estado(etapa, avaliacao),
                    new DadosDoRegistro(aplicacaoId, CategoriaAuditoria.Excecao, ObjetoCodigo: EnumKebab.Texto(etapa.Etapa)));
                try
                {
                    await unitOfWork.SaveChangesAsync();
                    log?.LogInformation("Reavaliação: Etapa {Etapa} do Fluxo {FluxoId} voltou a aguardando-aprovacao depois das Exceções", EnumKebab.Texto(etapa.Etapa), candidata.FluxoPublicId);
                    return true;
                }
                catch (ConcorrenciaOtimistaException)
                {
                    // Outro gravou a Etapa antes: solta o pendente, relê o vencedor e reaplica (o Desbloquear recusa se ela já não é mais desta regra).
                    analises.DescartarPendentes();
                    await entregas.RecarregarAsync(etapa, ct);
                }
            }

            return false;
        }

        private static object Estado(EtapaFluxoEntity etapa, AvaliacaoDoGate? decisao) => new
        {
            estado = EnumKebab.Texto(etapa.Estado),
            codigoFalha = etapa.CodigoFalha,
            decisao = decisao is null ? null : EnumKebab.Texto(decisao.Decisao),
            contagem = decisao?.Contagem
        };

        private static AmbientePolitica ParaPolitica(AmbienteDeploy a) => a switch
        {
            AmbienteDeploy.Qa => AmbientePolitica.Qa,
            AmbienteDeploy.Hml => AmbientePolitica.Hml,
            _ => AmbientePolitica.Producao
        };

        // Depois do commit. Falha do tempo real nunca desfaz a decisão (o front recarrega ao reconectar).
        private async Task PublicarAsync(long aplicacaoId, EtapaParaReavaliar c, CancellationToken ct)
        {
            if (eventos is null || acesso is null)
                return;
            try
            {
                var aplicacao = await acesso.ObterPublicIdAsync(aplicacaoId, ct);
                if (aplicacao is null)
                    return;
                await eventos.PublicarAsync(
                    new EntregaAtualizada(aplicacao.Value, c.EntregaPublicId, c.FluxoPublicId, EnumKebab.Texto(c.Etapa.Etapa), EnumKebab.Texto(c.Etapa.Estado)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning(ex, "Reavaliação: falha ao publicar entrega.atualizada");
            }
        }
    }
}

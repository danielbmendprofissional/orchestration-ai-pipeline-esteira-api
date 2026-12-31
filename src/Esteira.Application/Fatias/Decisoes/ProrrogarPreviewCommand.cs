using System.Globalization;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using MediatR;

namespace Esteira.Application.Fatias.Decisoes
{
    // Prorroga a validade do preview: roda de novo o pipeline `preview` da branch da MR com PREVIEW_TTL_DIAS. O template
    // regrava a data de expiração; aprovar ou reprovar a Fatia continua apagando o preview.
    public sealed record ProrrogarPreviewCommand(Guid AplicacaoId, string Codigo, int Dias) : IRequest<Result<PreviewProrrogadoDto>>;

    public sealed record PreviewProrrogadoDto(string Codigo, int Dias);

    public sealed class ProrrogarPreviewHandler(
        PreparadorDeDecisao preparador, IProjetoRepositorio projetos, IAplicacaoRepositorio aplicacoes, IGitLab gitlab,
        IUnitOfWork uow, IAuditoria auditoria) : IRequestHandler<ProrrogarPreviewCommand, Result<PreviewProrrogadoDto>>
    {
        public const int MaximoDeDias = 365;

        private static readonly Erro DiasInvalidos = new(
            "preview.dias-invalidos", "A validade do preview vai de 1 a 365 dias.", TipoErro.Validation);
        private static readonly Erro SemPreview = new(
            "preview.sem-preview", "Esta Fatia não tem preview aberto para prorrogar.", TipoErro.Conflict);

        public async Task<Result<PreviewProrrogadoDto>> Handle(ProrrogarPreviewCommand request, CancellationToken cancellationToken)
        {
            if (request.Dias is < 1 or > MaximoDeDias)
                return DiasInvalidos;

            var preparada = await preparador.PrepararAsync(request.AplicacaoId, request.Codigo, OperacaoAplicacao.AbrirReview, cancellationToken);
            if (!preparada.IsSuccess)
                return Result<PreviewProrrogadoDto>.Falha(preparada.Errors.ToArray());

            var p = preparada.Value;
            var fronts = p.MrsAbertas.Where(m => m.Repositorio == RepositorioFatia.Frontend)
                .GroupBy(m => m.ProjetoId).Select(g => g.First()).ToList();
            var aplicacao = await aplicacoes.ObterAsync(p.AplicacaoId, cancellationToken);
            if (fronts.Count == 0 || aplicacao is null)
                return SemPreview;

            var cadastrados = await projetos.ProjetosDaAplicacaoAsync(p.AplicacaoId, cancellationToken);
            foreach (var mr in fronts)
            {
                var projeto = cadastrados.FirstOrDefault(x => x.Id == mr.ProjetoId && x.Stack == Stack.Angular);
                if (projeto is null)
                    return SemPreview;

                var grupo = aplicacao.GrupoGitLabCaminho;
                var daMr = await gitlab.ObterMergeRequestAsync(grupo, projeto.ProjetoGitLabId, mr.Iid, cancellationToken);
                if (!daMr.IsSuccess)
                    return Result<PreviewProrrogadoDto>.Falha(daMr.Errors.ToArray());

                var token = await gitlab.CriarTriggerTokenAsync(grupo, projeto.ProjetoGitLabId, $"esteira-preview-{p.Fatia.Codigo}", cancellationToken);
                if (!token.IsSuccess)
                    return Result<PreviewProrrogadoDto>.Falha(token.Errors.ToArray());

                try
                {
                    var pipeline = await gitlab.CriarPipelinePorTriggerAsync(
                        grupo, projeto.ProjetoGitLabId, token.Value.Token, daMr.Value.BranchOrigem,
                        new Dictionary<string, string>
                        {
                            ["PIPELINE_PROCESS"] = "preview",
                            ["PIPELINE_TITULO"] = $"Prorrogar o preview — {p.Fatia.Codigo}",
                            ["PREVIEW_FATIA"] = p.Fatia.Codigo.ToLowerInvariant(),
                            ["PREVIEW_TTL_DIAS"] = request.Dias.ToString(CultureInfo.InvariantCulture),
                        }, cancellationToken);
                    if (!pipeline.IsSuccess)
                        return Result<PreviewProrrogadoDto>.Falha(pipeline.Errors.ToArray());
                }
                finally
                {
                    await gitlab.ApagarTriggerTokenAsync(grupo, projeto.ProjetoGitLabId, token.Value.Id, CancellationToken.None);
                }
            }

            auditoria.Registrar("Aplicacao", aplicacao.PublicId, AcaoAuditoria.Alterou, null, new { fatia = p.Fatia.Codigo, dias = request.Dias },
                new DadosDoRegistro(p.AplicacaoId, CategoriaAuditoria.Fatias, Verbo: "prorrogou o preview", ObjetoCodigo: p.Fatia.Codigo));
            await uow.SaveChangesAsync();
            return Result<PreviewProrrogadoDto>.Sucesso(new PreviewProrrogadoDto(p.Fatia.Codigo, request.Dias));
        }
    }
}

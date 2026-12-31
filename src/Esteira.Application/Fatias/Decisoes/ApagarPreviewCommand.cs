using Esteira.Application.Aplicacoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Fatias;
using MediatR;

namespace Esteira.Application.Fatias.Decisoes
{
    // Apaga o preview antes da hora: dispara o `preview-destroy` do template e solta o pedido de review,
    // para a Fatia voltar a "sem preview" e dar para pedir de novo. A merge request não muda.
    public sealed record ApagarPreviewCommand(Guid AplicacaoId, string Codigo) : IRequest<Result<PreviewApagadoDto>>;

    public sealed record PreviewApagadoDto(string Codigo);

    public sealed class ApagarPreviewHandler(
        PreparadorDeDecisao preparador, IProjetoRepositorio projetos, IAplicacaoRepositorio aplicacoes, IAcaoBotRepositorio acoes,
        IGitLab gitlab, IUnitOfWork uow, IAuditoria auditoria, TimeProvider relogio) : IRequestHandler<ApagarPreviewCommand, Result<PreviewApagadoDto>>
    {
        private static readonly Erro SemPreview = new(
            "preview.sem-preview", "Esta Fatia não tem preview no ar para apagar.", TipoErro.Conflict);
        private static readonly Erro Subindo = new(
            "preview.subindo", "O preview ainda está subindo. Apague depois que ele ficar pronto.", TipoErro.Conflict);

        public async Task<Result<PreviewApagadoDto>> Handle(ApagarPreviewCommand request, CancellationToken cancellationToken)
        {
            var preparada = await preparador.PrepararAsync(request.AplicacaoId, request.Codigo, OperacaoAplicacao.AbrirReview, cancellationToken);
            if (!preparada.IsSuccess)
                return Result<PreviewApagadoDto>.Falha(preparada.Errors.ToArray());

            var p = preparada.Value;
            var pedidos = (await acoes.ListarDaFatiaAsync(p.AplicacaoId, p.Fatia.Codigo, cancellationToken))
                .Where(a => a.Tipo == TipoAcaoBot.AbrirReview).ToList();
            if (pedidos.Any(a => a.Estado is EstadoAcaoBot.Pedida or EstadoAcaoBot.Executando))
                return Subindo;

            var aplicacao = await aplicacoes.ObterAsync(p.AplicacaoId, cancellationToken);
            var prontos = pedidos.Where(a => a.Estado == EstadoAcaoBot.Confirmada).ToList();
            if (aplicacao is null || prontos.Count == 0)
                return SemPreview;

            var cadastrados = await projetos.ProjetosDaAplicacaoAsync(p.AplicacaoId, cancellationToken);
            var fronts = prontos.Select(a => a.ProjetoId).Distinct()
                .Select(id => cadastrados.FirstOrDefault(x => x.Id == id && x.Stack == Stack.Angular))
                .Where(x => x is not null).Select(x => x!).ToList();
            if (fronts.Count == 0)
                return SemPreview;

            var grupo = aplicacao.GrupoGitLabCaminho;
            foreach (var projeto in fronts)
            {
                var token = await gitlab.CriarTriggerTokenAsync(grupo, projeto.ProjetoGitLabId, $"esteira-preview-{p.Fatia.Codigo}", cancellationToken);
                if (!token.IsSuccess)
                    return Result<PreviewApagadoDto>.Falha(token.Errors.ToArray());

                try
                {
                    var pipeline = await gitlab.CriarPipelinePorTriggerAsync(
                        grupo, projeto.ProjetoGitLabId, token.Value.Token, "main",
                        new Dictionary<string, string>
                        {
                            ["PIPELINE_PROCESS"] = "preview-destroy",
                            ["PIPELINE_TITULO"] = $"Apagar o preview — {p.Fatia.Codigo}",
                            ["PREVIEW_FATIA"] = p.Fatia.Codigo.ToLowerInvariant(),
                        }, cancellationToken);
                    if (!pipeline.IsSuccess)
                        return Result<PreviewApagadoDto>.Falha(pipeline.Errors.ToArray());
                }
                finally
                {
                    await gitlab.ApagarTriggerTokenAsync(grupo, projeto.ProjetoGitLabId, token.Value.Id, CancellationToken.None);
                }
            }

            var agora = relogio.GetUtcNow().UtcDateTime;
            foreach (var pedido in prontos)
                pedido.SoltarPreview(agora);

            auditoria.Registrar("Aplicacao", aplicacao.PublicId, AcaoAuditoria.Alterou, null, new { fatia = p.Fatia.Codigo },
                new DadosDoRegistro(p.AplicacaoId, CategoriaAuditoria.Fatias, Verbo: "apagou o preview", ObjetoCodigo: p.Fatia.Codigo));
            await uow.SaveChangesAsync();
            return Result<PreviewApagadoDto>.Sucesso(new PreviewApagadoDto(p.Fatia.Codigo));
        }
    }
}

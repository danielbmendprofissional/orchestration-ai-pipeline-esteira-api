using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using MediatR;

namespace Esteira.Application.Entregas.Queries.Abertura
{
    // Como está a `main` de cada Projeto de código: a Entrega só abre com a pipeline MAIS RECENTE dela verde. A tela usa para avisar antes.
    // `Estado`: verde | rodando | manual | falhou | sem-pipeline | indisponivel.
    public sealed record MainDoProjetoDto(Guid ProjetoId, string Nome, string Repositorio, string Estado, string? Link);

    public sealed record ObterMainQuery(Guid Aplicacao) : IRequest<Result<IReadOnlyList<MainDoProjetoDto>>>;

    public sealed class ObterMainHandler(
        IPainelAplicacaoQuery aplicacoes, IAberturaQuery abertura, IAcessoAplicacaoQuery acesso, IAutorizacaoAplicacao autorizacao,
        IUsuarioAtual usuario, IGitLab gitlab, LinksDoGitLab links)
        : IRequestHandler<ObterMainQuery, Result<IReadOnlyList<MainDoProjetoDto>>>
    {
        private const string Referencia = "main";

        public async Task<Result<IReadOnlyList<MainDoProjetoDto>>> Handle(ObterMainQuery request, CancellationToken cancellationToken)
        {
            var visiveis = await aplicacoes.ListarVisiveisAsync(usuario.Id, usuario.EhMor, cancellationToken);
            var app = visiveis.FirstOrDefault(a => a.Id == request.Aplicacao);
            var id = app is null ? null : await acesso.ResolverIdAsync(app.Id, cancellationToken);
            if (app is null || id is null)
                return Result<IReadOnlyList<MainDoProjetoDto>>.Falha(AutorizacaoAplicacao.NaoEncontrada);

            var permissao = await autorizacao.ObterAcessoAsync(id.Value, cancellationToken);
            if (!permissao.EhMor && !permissao.TemPapel)
                return Result<IReadOnlyList<MainDoProjetoDto>>.Falha(AutorizacaoAplicacao.NaoEncontrada);

            var projetos = (await abertura.ListarProjetosAsync(app.Id, cancellationToken))
                .Where(p => p.Repositorio is not null && p.Grupo is not null).ToList();

            // Só HTTP do GitLab em paralelo; nenhuma leitura de banco aqui dentro.
            var lidas = await Task.WhenAll(projetos.Select(p => LerAsync(app, p, cancellationToken)));
            return Result<IReadOnlyList<MainDoProjetoDto>>.Sucesso(lidas);
        }

        private async Task<MainDoProjetoDto> LerAsync(AplicacaoNoPainel app, ProjetoDaAbertura projeto, CancellationToken ct)
        {
            var repositorio = projeto.Repositorio!.Value;
            var lida = await gitlab.ObterUltimaPipelineAsync(projeto.Grupo!, projeto.ProjetoGitLabId, Referencia, ct);
            var estado = !lida.IsSuccess ? "indisponivel" : lida.Value?.Status switch
            {
                null => "sem-pipeline",
                "success" => "verde",
                "manual" => "manual",
                "running" or "pending" or "created" or "waiting_for_resource" or "preparing" or "scheduled" or "canceling" or "waiting_for_callback"
                    => "rodando",
                _ => "falhou",
            };
            var link = lida.IsSuccess && lida.Value is { } pipeline ? links.Pipeline(app.CaminhoDe(repositorio), pipeline.Id) : null;
            return new MainDoProjetoDto(projeto.Id, projeto.Nome, PainelErros.Texto(repositorio), estado, link);
        }
    }
}

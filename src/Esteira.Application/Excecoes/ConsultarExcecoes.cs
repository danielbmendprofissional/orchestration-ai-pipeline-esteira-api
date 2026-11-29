using Esteira.Application.Common.Paginacao;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using MediatR;

namespace Esteira.Application.Excecoes
{
    public sealed record ListarExcecoesQuery(PaginacaoDto Paginacao, string? Grupo, Guid? AplicacaoId, string? Busca) : IRequest<Result<PaginaDto<ExcecaoDto>>>;

    public sealed record ContarExcecoesQuery(string? Grupo, Guid? AplicacaoId, string? Busca) : IRequest<Result<ContagensDeExcecaoDto>>;

    public sealed record ObterExcecaoQuery(Guid Id) : IRequest<Result<ExcecaoDetalheDto>>;

    // Quem vê: papel qualquer na Aplicação da Exceção ou MOR. O escopo da lista e das contagens é aplicado na consulta (sub + MOR).
    public sealed class ConsultarExcecoesHandler(IExcecaoQuery query, IAutorizacaoAplicacao autorizacao, IUsuarioAtual usuario, TimeProvider relogio) :
        IRequestHandler<ListarExcecoesQuery, Result<PaginaDto<ExcecaoDto>>>,
        IRequestHandler<ContarExcecoesQuery, Result<ContagensDeExcecaoDto>>,
        IRequestHandler<ObterExcecaoQuery, Result<ExcecaoDetalheDto>>
    {
        private DateOnly Hoje => DateOnly.FromDateTime(relogio.GetUtcNow().UtcDateTime);

        public async Task<Result<PaginaDto<ExcecaoDto>>> Handle(ListarExcecoesQuery request, CancellationToken cancellationToken)
        {
            var filtro = Filtro(request.Grupo, request.AplicacaoId, request.Busca);
            if (filtro is null)
                return ExcecaoErros.GrupoInvalido;

            return await query.ListarAsync(request.Paginacao, filtro, usuario.Id, usuario.EhMor, Hoje, cancellationToken);
        }

        public async Task<Result<ContagensDeExcecaoDto>> Handle(ContarExcecoesQuery request, CancellationToken cancellationToken)
        {
            var filtro = Filtro(request.Grupo, request.AplicacaoId, request.Busca);
            if (filtro is null)
                return ExcecaoErros.GrupoInvalido;

            return Result<ContagensDeExcecaoDto>.Sucesso(await query.ContarAsync(filtro, usuario.Id, usuario.EhMor, Hoje, cancellationToken));
        }

        public async Task<Result<ExcecaoDetalheDto>> Handle(ObterExcecaoQuery request, CancellationToken cancellationToken)
        {
            // Inexistente e sem acesso à Aplicação do registro: o mesmo 404.
            var aplicacaoId = await query.AplicacaoDaExcecaoAsync(request.Id, cancellationToken);
            if (aplicacaoId is null)
                return ExcecaoErros.NaoEncontrada;

            var acesso = await autorizacao.ObterAcessoAsync(aplicacaoId.Value, cancellationToken);
            if (!acesso.EhMor && !acesso.TemPapel)
                return ExcecaoErros.NaoEncontrada;

            var detalhe = await query.ObterAsync(request.Id, Hoje, cancellationToken);
            return detalhe is null ? ExcecaoErros.NaoEncontrada : Result<ExcecaoDetalheDto>.Sucesso(detalhe);
        }

        // Nulo = grupo desconhecido. Sem grupo, todas.
        private static FiltroDeExcecoes? Filtro(string? grupo, Guid? aplicacaoId, string? busca)
        {
            var g = string.IsNullOrWhiteSpace(grupo) ? GruposDeExcecao.Todas : grupo.Trim().ToLowerInvariant();
            return GruposDeExcecao.Valido(g) ? new FiltroDeExcecoes(g, aplicacaoId, string.IsNullOrWhiteSpace(busca) ? null : busca.Trim()) : null;
        }
    }
}

using Esteira.Application.Common.Paginacao;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using MediatR;

namespace Esteira.Application.Aguardando
{
    public sealed record ListarAguardandoQuery(PaginacaoDto Paginacao, Guid? AplicacaoId) : IRequest<Result<PaginaDto<ItemDaCaixaDto>>>;

    // GET /aguardando. A caixa é calculada na leitura e já sai ordenada (seção, mais antigo); aqui só se recorta a página.
    public sealed class ListarAguardandoHandler(MontadorDaCaixa montador, IUsuarioAtual usuario)
        : IRequestHandler<ListarAguardandoQuery, Result<PaginaDto<ItemDaCaixaDto>>>
    {
        public async Task<Result<PaginaDto<ItemDaCaixaDto>>> Handle(ListarAguardandoQuery request, CancellationToken cancellationToken)
        {
            var todos = await montador.MontarAsync(usuario.Id, usuario.EhMor, request.AplicacaoId, cancellationToken);
            var pagina = Math.Max(1, request.Paginacao.Pagina);
            var tamanho = Math.Clamp(request.Paginacao.TamanhoPagina, 1, PaginacaoDto.TamanhoMaximo);

            return Result<PaginaDto<ItemDaCaixaDto>>.Sucesso(new PaginaDto<ItemDaCaixaDto>
            {
                Itens = todos.Skip((pagina - 1) * tamanho).Take(tamanho).ToList(),
                Pagina = pagina,
                TamanhoPagina = tamanho,
                Total = todos.Count
            });
        }
    }
}

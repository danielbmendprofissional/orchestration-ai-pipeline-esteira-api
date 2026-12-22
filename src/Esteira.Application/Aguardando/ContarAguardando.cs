using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using MediatR;

namespace Esteira.Application.Aguardando
{
    // `Total`: todos os itens da caixa; `Decisoes`: só os da seção Decisões (o contador do menu).
    public sealed record ContagemDaCaixaDto(int Total, int Decisoes);

    public sealed record ContarAguardandoQuery : IRequest<Result<ContagemDaCaixaDto>>;

    // GET /aguardando/contagem: sem paginar, a mesma caixa da lista.
    public sealed class ContarAguardandoHandler(MontadorDaCaixa montador, IUsuarioAtual usuario)
        : IRequestHandler<ContarAguardandoQuery, Result<ContagemDaCaixaDto>>
    {
        public async Task<Result<ContagemDaCaixaDto>> Handle(ContarAguardandoQuery request, CancellationToken cancellationToken)
        {
            var itens = await montador.MontarAsync(usuario.Id, usuario.EhMor, null, cancellationToken);
            return Result<ContagemDaCaixaDto>.Sucesso(new ContagemDaCaixaDto(itens.Count, itens.Count(i => i.Secao == "decisoes")));
        }
    }
}

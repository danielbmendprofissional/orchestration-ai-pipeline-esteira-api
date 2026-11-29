using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using MediatR;

namespace Esteira.Application.Aplicacoes.Queries.ObterPermissoesGlobais
{
    public sealed record ObterPermissoesGlobaisQuery : IRequest<Result<PermissoesGlobaisAplicacao>>;

    // podeVer (A1b): MOR ou ao menos um papel em alguma Aplicação.
    public sealed class ObterPermissoesGlobaisHandler(IAutorizacaoAplicacao autorizacao)
        : IRequestHandler<ObterPermissoesGlobaisQuery, Result<PermissoesGlobaisAplicacao>>
    {
        public async Task<Result<PermissoesGlobaisAplicacao>> Handle(ObterPermissoesGlobaisQuery request, CancellationToken cancellationToken)
        {
            var podeCriar = autorizacao.PodeCriar();
            var podeVer = podeCriar || await autorizacao.TemAlgumPapelAsync(cancellationToken);

            return Result<PermissoesGlobaisAplicacao>.Sucesso(new PermissoesGlobaisAplicacao(podeCriar, podeVer));
        }
    }
}

using Esteira.Application.Aplicacoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Liberacao
{
    // ADR-0029: onde o flag da Fatia está ligado em produção, para a pessoa escolher o que desligar.
    public sealed record FlagsDaFatiaQuery(Guid AplicacaoId, string? CodigoFatia) : IRequest<Result<FlagsDaFatiaDto>>;

    public sealed record FlagDoProjetoDto(Guid ProjetoId, string Nome, string Stack, bool Ligado);

    public sealed record FlagsDaFatiaDto(bool PodeDesligar, IReadOnlyList<FlagDoProjetoDto> Projetos);

    public sealed class FlagsDaFatiaHandler(
        IAutorizacaoAplicacao autorizacao, IAcessoAplicacaoQuery acesso, IProjetoRepositorio projetos, ILiberacaoRepositorio liberacoes)
        : IRequestHandler<FlagsDaFatiaQuery, Result<FlagsDaFatiaDto>>
    {
        public async Task<Result<FlagsDaFatiaDto>> Handle(FlagsDaFatiaQuery request, CancellationToken cancellationToken)
        {
            var id = await acesso.ResolverIdAsync(request.AplicacaoId, cancellationToken);
            if (id is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(id.Value, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return AutorizacaoAplicacao.NaoEncontrada;

            var codigo = (request.CodigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            var liberacao = await liberacoes.ObterAsync(id.Value, codigo, cancellationToken);
            var entrega = liberacao is null ? null : await liberacoes.ObterEntregaAsync(liberacao.EntregaId, cancellationToken);
            if (liberacao is null || entrega is null)
                return Result<FlagsDaFatiaDto>.Sucesso(new FlagsDaFatiaDto(false, []));

            var cadastrados = await projetos.ProjetosDaAplicacaoAsync(id.Value, cancellationToken);
            var lista = new List<FlagDoProjetoDto>();
            foreach (var fluxo in entrega.Fluxos.Where(f => f.Vivo && f.Fatias.Any(x => x.CodigoFatia == codigo && x.ComFlag)))
            {
                var projeto = cadastrados.FirstOrDefault(p => p.Id == fluxo.ProjetoId);
                if (projeto is null || projeto.DaPropriaEsteira)
                    continue;
                if (await liberacoes.ObterFlagAsync(fluxo.ProjetoId, codigo, cancellationToken) is { } flag)
                    lista.Add(new FlagDoProjetoDto(projeto.PublicId, projeto.Nome, projeto.Stack == Stack.Angular ? "front" : "api", flag.Ligado));
            }

            var pode = permissao.Pode(OperacaoAplicacao.AlterarFlag) && liberacao.PodeDesligar().IsSuccess && lista.Any(x => x.Ligado);
            return Result<FlagsDaFatiaDto>.Sucesso(new FlagsDaFatiaDto(pode, lista));
        }
    }
}

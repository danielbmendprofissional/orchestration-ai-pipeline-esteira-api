using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Notas
{
    // E5.2: leitura das Notas do Fluxo. Qualquer papel na Aplicação (ou MOR) lê; Entrega/Fluxo inexistente e sem papel respondem o mesmo 404.
    // `permissoes` sai do mesmo predicado das rotas (papel + estado), para a tela nunca mostrar botão que a rota recusa.
    public sealed class ObterNotasHandler(IEntregaQuery entregas, IAutorizacaoAplicacao autorizacao, INotasQuery notas)
        : IRequestHandler<ObterNotasQuery, Result<NotasDoFluxoDto>>
    {
        public async Task<Result<NotasDoFluxoDto>> Handle(ObterNotasQuery request, CancellationToken cancellationToken)
        {
            var leitura = await entregas.ObterAsync(request.EntregaId, cancellationToken);
            var fluxo = leitura?.Entrega.Fluxos.FirstOrDefault(f => f.PublicId == request.FluxoId);
            if (leitura is null || fluxo is null)
                return EntregaErros.NaoEncontrada;

            var acesso = await autorizacao.ObterAcessoAsync(leitura.Entrega.AplicacaoId, cancellationToken);
            if (!acesso.Pode(OperacaoAplicacao.Ver))
                return EntregaErros.NaoEncontrada;

            var estado = RegrasDasNotas.Estado(fluxo);
            var lidas = await notas.ObterAsync(fluxo.Id, cancellationToken);
            var escreve = acesso.Pode(OperacaoAplicacao.EditarNotas) && estado != "indisponivel" && !fluxo.Superado;

            var lista = estado == "indisponivel"
                ? []
                : lidas.Notas.Select(n => new NotaDto(
                    n.CodigoFatia, n.Titulo, n.Texto, EnumKebab.Texto(n.Origem), n.EditadaPorNome, n.EditadaEm, n.Versao)).ToList();
            var mudancas = lidas.Insumo is { } i
                ? new MudancasTecnicasDto(
                    [.. i.Endpoints.Select(e => new EndpointMudadoDto(e.Metodo, e.Caminho, e.Mudanca, e.Resumo))],
                    [.. i.Rotas.Select(r => new RotaMudadaDto(r.Caminho, r.Mudanca))],
                    [.. i.Screenshots.Select(s => new ScreenshotDto(s.Rota, s.Url))],
                    i.RecebidoEm)
                : null;

            return Result<NotasDoFluxoDto>.Sucesso(new NotasDoFluxoDto(estado, lista, mudancas, new PermissoesDasNotasDto(escreve, escreve && estado == "pendente")));
        }
    }

    // E5.2: Gerar (cria as Notas que faltam, nunca sobrescreve). Membro, Aprovador técnico ou MOR. O GitLab fora do ar volta como 503
    // `notas.leitura-indisponivel`, sem gravar nada.
    public sealed class GerarNotasHandler(IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IGeradorDeNotas gerador)
        : IRequestHandler<GerarNotasCommand, Result>
    {
        public async Task<Result> Handle(GerarNotasCommand request, CancellationToken cancellationToken)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(request.EntregaId, cancellationToken);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == request.FluxoId);
            if (entrega is null || fluxo is null)
                return Result.Falha(EntregaErros.NaoEncontrada);

            var acesso = await autorizacao.ObterAcessoAsync(entrega.AplicacaoId, cancellationToken);
            if (!acesso.Pode(OperacaoAplicacao.Ver))
                return Result.Falha(EntregaErros.NaoEncontrada);
            if (!acesso.Pode(OperacaoAplicacao.EditarNotas))
                return Result.Falha(AutorizacaoAplicacao.PapelInsuficiente);

            if (!RegrasDasNotas.HmlComecou(fluxo))
                return Result.Falha(NotasErros.FluxoSemHml);
            if (fluxo.Superado)
                return Result.Falha(NotasErros.FluxoSuperado);

            return await gerador.GerarAsync(entrega.AplicacaoId, fluxo, cancellationToken);
        }
    }
}

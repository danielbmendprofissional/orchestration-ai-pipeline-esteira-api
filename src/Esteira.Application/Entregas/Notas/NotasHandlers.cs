using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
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
            var escreve = acesso.Pode(OperacaoAplicacao.EditarNotas) && estado != "indisponivel" && fluxo.Vivo;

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

            if (!RegrasDasNotas.Comecou(fluxo))
                return Result.Falha(NotasErros.FluxoNaoComecou);
            if (!fluxo.Vivo)
                return Result.Falha(RegrasDasNotas.RecusaDeEscrita(fluxo));

            return await gerador.GerarAsync(entrega.AplicacaoId, fluxo, cancellationToken);
        }
    }

    // E5.3: caminho comum de Editar e Regenerar. Entrega/Fluxo inexistente e sem papel respondem o mesmo 404; papel sem EditarNotas, 403;
    // Fluxo Superado, 409; Nota inexistente, 404. Devolve o contexto para o handler gravar.
    internal static class EscritaDeNota
    {
        public sealed record Contexto(EntregaEntity Entrega, FluxoEntity Fluxo, NotaDeEntregaEntity Nota);

        public static async Task<(Contexto? Contexto, Result? Falha)> ResolverAsync(
            IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, INotasRepositorio notas,
            Guid entregaId, Guid fluxoId, string codigoFatia, CancellationToken ct)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(entregaId, ct);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == fluxoId);
            if (entrega is null || fluxo is null)
                return (null, Result.Falha(EntregaErros.NaoEncontrada));

            var acesso = await autorizacao.ObterAcessoAsync(entrega.AplicacaoId, ct);
            if (!acesso.Pode(OperacaoAplicacao.Ver))
                return (null, Result.Falha(EntregaErros.NaoEncontrada));
            if (!acesso.Pode(OperacaoAplicacao.EditarNotas))
                return (null, Result.Falha(AutorizacaoAplicacao.PapelInsuficiente));
            if (!fluxo.Vivo)
                return (null, Result.Falha(RegrasDasNotas.RecusaDeEscrita(fluxo)));

            var codigo = (codigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            var nota = await notas.ObterPorCodigoAsync(fluxo.Id, codigo, ct);
            if (nota is null)
                return (null, Result.Falha(NotasErros.NaoEncontrada));
            // E7: a Nota da Fatia selecionada para liberar não aceita mais escrita (antes de gastar a leitura do GitLab na regeneração).
            return nota.TravadaEm is not null ? (null, Result.Falha(NotaDeEntregaEntity.Travada)) : (new Contexto(entrega, fluxo, nota), null);
        }

        // Só metadados: o texto (editado ou montado) nunca vai à auditoria nem ao log.
        public static void Auditar(IAuditoria auditoria, Contexto c, string verbo, int versaoAntes, OrigemDaNota origemAntes, string nome)
            => auditoria.Registrar("NotaDeEntrega", c.Nota.PublicId, AcaoAuditoria.Alterou,
                new { fluxoId = c.Fluxo.PublicId, codigoFatia = c.Nota.CodigoFatia, versao = versaoAntes, origem = EnumKebab.Texto(origemAntes) },
                new { fluxoId = c.Fluxo.PublicId, codigoFatia = c.Nota.CodigoFatia, versao = c.Nota.Versao, origem = EnumKebab.Texto(c.Nota.Origem) },
                new DadosDoRegistro(c.Entrega.AplicacaoId, CategoriaAuditoria.Entrega, UsuarioNome: nome, Verbo: verbo, ObjetoCodigo: c.Nota.CodigoFatia));

        // Quem perdeu a corrida do token (Versao) recebe 409; o estado rastreado fica obsoleto e é descartado.
        public static async Task<Result> SalvarAsync(IUnitOfWork uow)
        {
            try
            {
                await uow.SaveChangesAsync();
                return Result.Sucesso();
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                uow.DescartarRastreamento();
                return Result.Falha(NotasErros.ConflitoDeEdicao);
            }
        }
    }

    // E5.3: edição do texto. `Versao` tem de ser a atual (senão 409) e é o token no UPDATE: edição × edição e edição × regeneração com a
    // mesma versão, uma vence e a outra recebe 409. O texto nunca vai ao log nem à auditoria.
    public sealed class EditarNotaHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, INotasRepositorio notas, IUnitOfWork uow,
        IAuditoria auditoria, IUsuarioAtual usuario, TimeProvider relogio) : IRequestHandler<EditarNotaCommand, Result>
    {
        public async Task<Result> Handle(EditarNotaCommand request, CancellationToken cancellationToken)
        {
            var (c, falha) = await EscritaDeNota.ResolverAsync(
                entregas, autorizacao, notas, request.EntregaId, request.FluxoId, request.CodigoFatia, cancellationToken);
            if (c is null)
                return falha!;

            if (request.Versao != c.Nota.Versao)
                return Result.Falha(NotasErros.ConflitoDeEdicao);

            var versaoAntes = c.Nota.Versao;
            var origemAntes = c.Nota.Origem;
            var editou = c.Nota.Editar(request.Texto ?? string.Empty, usuario.Id, usuario.Nome, relogio.GetUtcNow().UtcDateTime);
            if (!editou.IsSuccess)
                // O domínio classifica como Validation (400); o contrato da rota é 422 (corpo bem formado, texto recusado), como Failure no mapa da Api.
                return Result.Falha([.. editou.Errors.Select(e => new Erro(e.Code, e.Message, TipoErro.Failure))]);

            EscritaDeNota.Auditar(auditoria, c, "Editou a Nota de entrega", versaoAntes, origemAntes, usuario.Nome);
            return await EscritaDeNota.SalvarAsync(uow);
        }
    }

    // E5.3: volta ao texto montado (relê mapa e spec). GitLab fora -> 503 sem alterar a Nota. A Nota é lida ANTES da montagem: a Versao
    // lida é o token, então uma edição que grave durante a leitura do GitLab faz esta regeneração perder (409).
    public sealed class RegenerarNotaHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, INotasRepositorio notas, IGeradorDeNotas gerador, IUnitOfWork uow,
        IAuditoria auditoria, IUsuarioAtual usuario) : IRequestHandler<RegenerarNotaCommand, Result>
    {
        public async Task<Result> Handle(RegenerarNotaCommand request, CancellationToken cancellationToken)
        {
            var (c, falha) = await EscritaDeNota.ResolverAsync(
                entregas, autorizacao, notas, request.EntregaId, request.FluxoId, request.CodigoFatia, cancellationToken);
            if (c is null)
                return falha!;

            var montada = await gerador.MontarAsync(c.Entrega.AplicacaoId, c.Nota.CodigoFatia, cancellationToken);
            if (!montada.IsSuccess)
                return Result.Falha([.. montada.Errors]);

            var versaoAntes = c.Nota.Versao;
            var origemAntes = c.Nota.Origem;
            var regenerou = c.Nota.Regenerar(montada.Value.Titulo, montada.Value.Texto);
            if (!regenerou.IsSuccess)
                return regenerou;

            EscritaDeNota.Auditar(auditoria, c, "Regenerou a Nota de entrega", versaoAntes, origemAntes, usuario.Nome);
            return await EscritaDeNota.SalvarAsync(uow);
        }
    }
}

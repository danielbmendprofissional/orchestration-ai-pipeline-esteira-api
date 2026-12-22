using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using MediatR;

namespace Esteira.Application.Entregas.Hotfixes
{
    // E3c.4 (spec 16, critérios 10-14): aprovar, reprovar e reabrir a MR `hotfix/*` de um pedido. `Texto` é o motivo no aprovar e o
    // comentário no reprovar; é texto da pessoa (nunca vai para log nem mensagem). Só registra a Ação do bot: quem escreve no GitLab é o executor.
    public sealed record DecidirHotfixCommand(Guid AplicacaoId, long Issue, TipoAcaoBot Tipo, string? Texto = null) : IRequest<Result<AcoesPedidasDto>>;

    public static class HotfixErros
    {
        public static readonly Erro NaoEncontrado = new(
            "hotfix.nao-encontrado", "Pedido de hotfix não encontrado nesta Aplicação.", TipoErro.NotFound);

        public static readonly Erro SemMrAberta = new(
            "hotfix.sem-mr-aberta", "O hotfix precisa ter merge request aberta.", TipoErro.Conflict);

        public static readonly Erro SemMrFechada = new(
            "hotfix.sem-mr-fechada", "O hotfix precisa ter merge request fechada para reabrir.", TipoErro.Conflict);

        public static readonly Erro CiNaoVerde = new(
            "hotfix.ci-nao-verde", "A merge request do hotfix não tem pipeline verde.", TipoErro.Conflict);

        public static readonly Erro DecisaoEmAndamento = new(
            "hotfix.decisao-em-andamento", "Já há uma decisão (aprovar, reprovar ou reabrir) deste hotfix em andamento.", TipoErro.Conflict);

        public static readonly Erro ComentarioInvalido = new(
            "hotfix.comentario-invalido", "O comentário é obrigatório e deve ter de 1 a 2000 caracteres.", TipoErro.Validation);
    }

    // Mesmo desenho das decisões da Fatia: o handler abre e fecha a transação por causa da corrida (trava por pedido e chave única).
    public sealed class DecidirHotfixHandler(
        IAcessoAplicacaoQuery acesso, IAutorizacaoAplicacao autorizacao, IPedidoDeHotfixRepositorio pedidos,
        IAplicacaoRepositorio aplicacoes, IProjetoRepositorio projetos, IPessoaRepositorio pessoas,
        IUsuarioAtual usuario, IGitLab gitlab, IAcaoBotRepositorio acoes,
        IUnitOfWork uow, IAuditoria auditoria, IPublishEndpoint publicador, TimeProvider relogio)
        : IRequestHandler<DecidirHotfixCommand, Result<AcoesPedidasDto>>
    {
        private sealed record Alvo(long AplicacaoId, PedidoDeHotfixEntity Pedido, ProjetoEntity Projeto, long MrIid);

        public async Task<Result<AcoesPedidasDto>> Handle(DecidirHotfixCommand request, CancellationToken cancellationToken)
        {
            // Antes de qualquer leitura: Ação que terminar depois daqui correu junto com este pedido.
            var inicio = relogio.GetUtcNow().UtcDateTime;

            var id = await acesso.ResolverIdAsync(request.AplicacaoId, cancellationToken);
            if (id is null)
                return Falha(AutorizacaoAplicacao.NaoEncontrada);
            var autorizado = await autorizacao.AutorizarAsync(id.Value, OperacaoAplicacao.DecidirFatia, cancellationToken);
            if (!autorizado.IsSuccess)
                return Result<AcoesPedidasDto>.Falha([.. autorizado.Errors]);

            var pedido = await pedidos.ObterAsync(id.Value, request.Issue, cancellationToken);
            if (pedido is null)
                return Falha(HotfixErros.NaoEncontrado);
            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Falha(DecisaoErros.PessoaNaoRegistrada);

            var autoaprovacao = false;
            string? motivo = null;
            string? comentario = null;
            if (request.Tipo == TipoAcaoBot.Aprovar)
            {
                motivo = string.IsNullOrWhiteSpace(request.Texto) ? null : request.Texto;
                var pode = pedido.ValidarAprovacao(pessoa, usuario.EhMor, motivo);
                if (!pode.IsSuccess)
                    return Result<AcoesPedidasDto>.Falha([.. pode.Errors]);
                autoaprovacao = pode.Value;
            }
            else if (request.Tipo == TipoAcaoBot.Reprovar)
            {
                comentario = request.Texto;
                if (string.IsNullOrWhiteSpace(comentario) || comentario.Length > AcaoBotEntity.ComentarioMaximo)
                    return Falha(HotfixErros.ComentarioInvalido);
            }

            var aplicacao = await aplicacoes.ObterAsync(id.Value, cancellationToken);
            var projeto = (await projetos.ProjetosDaAplicacaoAsync(id.Value, cancellationToken)).FirstOrDefault(p => p.Id == pedido.ProjetoId);
            if (aplicacao is null || projeto is null)
                return Falha(HotfixErros.NaoEncontrado);
            if (aplicacao.WorkspaceGitLabId is not { } workspace)
                return Falha(PainelErros.SemWorkspace);

            var mr = await LerMrAsync(request.Tipo, aplicacao.GrupoGitLabCaminho, workspace, projeto, pedido.IssueNumero, cancellationToken);
            if (!mr.IsSuccess)
                return Result<AcoesPedidasDto>.Falha([.. mr.Errors]);

            return await RegistrarAsync(
                new Alvo(id.Value, pedido, projeto, mr.Value), request.Tipo, pessoa, comentario, motivo, autoaprovacao, inicio, cancellationToken);
        }

        // Estado fresco do GitLab: a mesma MR que o GET /hotfixes mostra. Devolve o iid sobre o qual a decisão age.
        private async Task<Result<long>> LerMrAsync(
            TipoAcaoBot tipo, string grupo, long workspace, ProjetoEntity projeto, long issue, CancellationToken ct)
        {
            var issues = await gitlab.ListarIssuesAsync(grupo, workspace, ct);
            if (!issues.IsSuccess)
                return Result<long>.Falha([.. issues.Errors]);
            var mrs = await gitlab.ListarMergeRequestsAsync(grupo, projeto.ProjetoGitLabId, ct);
            if (!mrs.IsSuccess)
                return Result<long>.Falha([.. mrs.Errors]);

            // Issue fechada sai do bloco da tela (a não ser com a MR na `main`, que já não se decide).
            var lido = DerivadorDeHotfix.Derivar(
                    issues.Value.Where(i => i.Iid == issue && !string.Equals(i.Estado, "closed", StringComparison.OrdinalIgnoreCase)),
                    mrs.Value.Select(m => (RepositorioFatia.Api, m)))
                .FirstOrDefault();

            if (tipo == TipoAcaoBot.Reabrir)
                return lido?.MrFechada is { } fechada ? Result<long>.Sucesso(fechada.Iid) : HotfixErros.SemMrFechada;

            if (lido is not { Estado: EstadoDoHotfix.MrAberta, Mr: { } aberta })
                return HotfixErros.SemMrAberta;
            if (tipo == TipoAcaoBot.Reprovar)
                return Result<long>.Sucesso(aberta.Iid);

            // A listagem não traz o pipeline: só a leitura da MR individual.
            var atual = await gitlab.ObterMergeRequestAsync(grupo, projeto.ProjetoGitLabId, aberta.Iid, ct);
            if (!atual.IsSuccess)
                return Result<long>.Falha([.. atual.Errors]);
            if (!string.Equals(atual.Value.Estado, "opened", StringComparison.OrdinalIgnoreCase))
                return HotfixErros.SemMrAberta;
            return string.Equals(atual.Value.StatusPipeline, "success", StringComparison.OrdinalIgnoreCase)
                ? Result<long>.Sucesso(aberta.Iid)
                : HotfixErros.CiNaoVerde;
        }

        private async Task<Result<AcoesPedidasDto>> RegistrarAsync(
            Alvo alvo, TipoAcaoBot tipo, PessoaEntity pessoa, string? comentario, string? motivo, bool autoaprovacao,
            DateTime inicio, CancellationToken ct)
        {
            var (aplicacaoId, pedido, projeto, mrIid) = alvo;
            var chave = string.Empty;
            await uow.BeginTransactionAsync();
            try
            {
                // Trava por pedido antes de reler: decisões concorrentes se enfileiram e a segunda enxerga a primeira.
                await acoes.TravarFatiaAsync(aplicacaoId, $"hotfix-{pedido.Id}", ct);
                var historico = await acoes.ListarDoHotfixAsync(pedido.Id, ct);

                bool Terminou(AcaoBotEntity a) => a.Estado is EstadoAcaoBot.Confirmada or EstadoAcaoBot.Falhou or EstadoAcaoBot.Cancelada;

                // Só a Ação que já tinha terminado quando este pedido chegou conta como tentativa gasta: reprovar de novo depois de
                // reabrir é uma Ação nova; a que correu junto com este pedido cai na mesma chave.
                var tentativa = 1 + historico.Count(a => a.Tipo == tipo && a.ProjetoId == projeto.Id && a.MrIid == mrIid
                    && Terminou(a) && a.AtualizadaEm < inicio);
                chave = AcaoBotEntity.MontarChaveDeHotfix(aplicacaoId, pedido.Id, tipo, projeto.Id, mrIid, tentativa);

                if (await acoes.ObterPorChaveAsync(chave, ct) is { } existente)
                {
                    await uow.RollbackAsync();
                    return Resposta(existente, projeto);
                }

                if (historico.Any(a => !Terminou(a) || a.AtualizadaEm >= inicio))
                {
                    await uow.RollbackAsync();
                    return Falha(HotfixErros.DecisaoEmAndamento);
                }

                var criada = AcaoBotEntity.CriarDeHotfix(
                    aplicacaoId, pedido.Id, projeto.Id, mrIid, tipo, tentativa, pessoa.Id, comentario, relogio.GetUtcNow().UtcDateTime);
                if (!criada.IsSuccess)
                {
                    await uow.RollbackAsync();
                    return Result<AcoesPedidasDto>.Falha([.. criada.Errors]);
                }

                var acao = criada.Value;
                await acoes.AdicionarAsync(acao, ct);
                var verbo = tipo switch
                {
                    TipoAcaoBot.Aprovar => "aprovou a MR do hotfix",
                    TipoAcaoBot.Reprovar => "reprovou a MR do hotfix",
                    _ => "reabriu a MR do hotfix",
                };
                auditoria.Registrar("AcaoBot", acao.PublicId, AcaoAuditoria.Criou, null, new
                {
                    Issue = pedido.IssueNumero, Tipo = EnumKebab.Texto(acao.Tipo), Estado = EnumKebab.Texto(acao.Estado),
                    acao.ProjetoId, acao.MrIid, acao.ChaveIdempotencia
                }, new DadosDoRegistro(aplicacaoId, CategoriaAuditoria.Entrega, Verbo: verbo, ObjetoCodigo: $"#{pedido.IssueNumero}",
                    ObjetoNome: pedido.Motivo, Motivo: comentario ?? motivo, Autoaprovacao: autoaprovacao));
                await publicador.Publish(new AcaoBotPedida(acao.PublicId, EnumKebab.Texto(acao.Tipo), string.Empty, acao.ChaveIdempotencia), ct);

                await uow.SaveChangesAsync();
                await uow.CommitAsync();
                return Resposta(acao, projeto);
            }
            catch (ViolacaoDeUnicidadeException violacao) when ((violacao.Restricao ?? string.Empty).Contains("ChaveIdempotencia", StringComparison.OrdinalIgnoreCase))
            {
                // A outra requisição gravou primeiro: desfaz a nossa e devolve a Ação que ganhou.
                await uow.RollbackAsync();
                if (await acoes.ObterPorChaveAsync(chave, ct) is not { } vencedora)
                    throw;

                return Resposta(vencedora, projeto);
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }
        }

        private static Result<AcoesPedidasDto> Falha(Erro erro) => Result<AcoesPedidasDto>.Falha(erro);

        private static Result<AcoesPedidasDto> Resposta(AcaoBotEntity acao, ProjetoEntity projeto)
            => Result<AcoesPedidasDto>.Sucesso(new AcoesPedidasDto([new AcaoPedidaDto(
                acao.PublicId, EnumKebab.Texto(acao.Tipo), EnumKebab.Texto(acao.Estado),
                PainelErros.Texto(projeto.Stack == Stack.Angular ? RepositorioFatia.Frontend : RepositorioFatia.Api), acao.MrIid)]));
    }
}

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
    // E3c.5 (spec 16, critérios 15-19): abre a Entrega do pedido Pronto para Entrega. Devolve o PublicId da Entrega.
    public sealed record AbrirEntregaDeHotfixCommand(Guid AplicacaoId, long Issue) : IRequest<Result<Guid>>;

    // Não aplica `projeto-em-rollback`, `projeto-com-fluxo-parado` nem `projeto-com-limpeza-pendente` (o hotfix passa por cima);
    // `main-vermelha` continua. Dois pedidos juntos: o índice único por pedido deixa um só e o outro responde 409.
    public sealed class AbrirEntregaDeHotfixHandler(
        IAcessoAplicacaoQuery acesso, IAutorizacaoAplicacao autorizacao, IAplicacaoRepositorio aplicacoes, IProjetoRepositorio projetos,
        IPessoaRepositorio pessoas, IPedidoDeHotfixRepositorio pedidos, IEntregaRepositorio entregas, IAcaoBotRepositorio acoes,
        IGitLab gitlab, IHistoricoDoGitLab historico, IUsuarioAtual usuario, IUnitOfWork uow, IAuditoria auditoria,
        IPublishEndpoint publicador, TimeProvider relogio)
        : IRequestHandler<AbrirEntregaDeHotfixCommand, Result<Guid>>
    {
        private const string RefPrincipal = "main";
        private const string CodigoSemVerde = "gitlab.sem-pipeline-verde";

        private static readonly Erro NaoPronto = new(
            "hotfix.nao-pronto", "O pedido de hotfix não está Pronto para Entrega: a MR precisa estar mergeada no repositório do Projeto.", TipoErro.Conflict);

        private static readonly Erro SemPipelineVerde = new(
            "hotfix.correcao-sem-pipeline-verde",
            "O último SHA verde da main ainda não contém o merge da correção. Aguarde a pipeline da main passar e abra a Entrega de novo.", TipoErro.Conflict);

        private static readonly Erro JaAberta = new(
            "hotfix.entrega-ja-aberta", "Este pedido de hotfix já tem uma Entrega aberta.", TipoErro.Conflict);

        public async Task<Result<Guid>> Handle(AbrirEntregaDeHotfixCommand request, CancellationToken cancellationToken)
        {
            var id = await acesso.ResolverIdAsync(request.AplicacaoId, cancellationToken);
            if (id is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(id.Value, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return AutorizacaoAplicacao.NaoEncontrada;
            if (!permissao.Pode(OperacaoAplicacao.AbrirEntrega))
                return AutorizacaoAplicacao.PapelInsuficiente;

            var pedido = await pedidos.ObterAsync(id.Value, request.Issue, cancellationToken);
            if (pedido is null)
                return HotfixErros.NaoEncontrado;
            if (await pedidos.ObterEntregaDoPedidoAsync(pedido.Id, cancellationToken) is not null)
                return JaAberta;

            var aplicacao = await aplicacoes.ObterAsync(id.Value, cancellationToken);
            var projeto = (await projetos.ProjetosDaAplicacaoAsync(id.Value, cancellationToken)).FirstOrDefault(p => p.Id == pedido.ProjetoId);
            if (aplicacao is null || projeto is null)
                return HotfixErros.NaoEncontrado;
            if (aplicacao.WorkspaceGitLabId is not { } workspace)
                return PainelErros.SemWorkspace;

            var grupo = aplicacao.GrupoGitLabCaminho;
            var issues = await gitlab.ListarIssuesAsync(grupo, workspace, cancellationToken);
            if (!issues.IsSuccess)
                return Result<Guid>.Falha([.. issues.Errors]);
            var mrs = await gitlab.ListarMergeRequestsAsync(grupo, projeto.ProjetoGitLabId, cancellationToken);
            if (!mrs.IsSuccess)
                return Result<Guid>.Falha([.. mrs.Errors]);

            // Só vale o repositório do Projeto do pedido; issue fechada com a MR na `main` continua Pronta.
            var lido = DerivadorDeHotfix.Derivar(
                    issues.Value.Where(i => i.Iid == pedido.IssueNumero),
                    mrs.Value.Select(m => (projeto.Stack == Stack.Angular ? RepositorioFatia.Frontend : RepositorioFatia.Api, m)))
                .FirstOrDefault();
            if (lido is not { Estado: EstadoDoHotfix.ProntoParaEntrega, Mr: { } mergeada })
                return NaoPronto;

            var mr = await gitlab.ObterMergeRequestAsync(grupo, projeto.ProjetoGitLabId, mergeada.Iid, cancellationToken);
            if (!mr.IsSuccess)
                return Result<Guid>.Falha([.. mr.Errors]);

            var verde = await gitlab.ObterUltimoShaVerdeAsync(grupo, projeto.ProjetoGitLabId, RefPrincipal, cancellationToken);
            if (!verde.IsSuccess)
                return verde.Errors[0].Code == CodigoSemVerde
                    ? Result<Guid>.Falha(new Erro("entrega.main-vermelha", verde.Errors[0].Message, TipoErro.Conflict))
                    : Result<Guid>.Falha([.. verde.Errors]);

            // Sem o SHA do merge não há como provar que a `main` verde já tem a correção.
            if (string.IsNullOrWhiteSpace(mr.Value.ShaDoMerge))
                return SemPipelineVerde;
            var contem = await historico.ContemCommitAsync(grupo, projeto.ProjetoGitLabId, mr.Value.ShaDoMerge, verde.Value, cancellationToken);
            if (!contem.IsSuccess)
                return Result<Guid>.Falha([.. contem.Errors]);
            if (!contem.Value)
                return SemPipelineVerde;

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return DecisaoErros.PessoaNaoRegistrada;

            var qa = await projetos.ObterAmbienteAsync(projeto.Id, AmbienteDeploy.Qa, cancellationToken);
            var agora = relogio.GetUtcNow().UtcDateTime;
            var entrega = EntregaEntity.AbrirHotfix(aplicacao, pessoa, projeto, qa?.Habilitado ?? false, pedido, agora);
            if (!entrega.IsSuccess)
                return Result<Guid>.Falha([.. entrega.Errors]);

            var fluxo = entrega.Value.Fluxos[0];
            var registrado = fluxo.RegistrarSha(verde.Value);
            if (!registrado.IsSuccess)
                return Result<Guid>.Falha([.. registrado.Errors]);

            await uow.BeginTransactionAsync();
            try
            {
                await entregas.AdicionarAsync(entrega.Value, cancellationToken);
                auditoria.Registrar("Entrega", entrega.Value.PublicId, AcaoAuditoria.Criou, null,
                    new { entrega.Value.AplicacaoId, Tipo = "hotfix", Issue = pedido.IssueNumero, Fluxos = 1 },
                    new DadosDoRegistro(id.Value, CategoriaAuditoria.Entrega, UsuarioNome: usuario.Nome, Verbo: "abriu a Entrega do hotfix",
                        ObjetoCodigo: entrega.Value.PublicId.ToString(), ObjetoNome: pedido.Motivo));

                // A Ação aponta para o Fluxo: o Id vem do banco, dentro desta mesma transação.
                await uow.SaveChangesAsync();
                var acao = AcaoBotEntity.CriarDeFluxo(
                    aplicacao.Id, projeto.Id, fluxo.Id, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa,
                    fluxo.Etapa(EtapaDoFluxo.Qa).TentativasDeDisparo, pessoa.Id, agora);
                if (!acao.IsSuccess)
                {
                    await uow.RollbackAsync();
                    return Result<Guid>.Falha([.. acao.Errors]);
                }

                await acoes.AdicionarAsync(acao.Value, cancellationToken);
                await publicador.Publish(
                    new AcaoBotPedida(acao.Value.PublicId, EnumKebab.Texto(acao.Value.Tipo), string.Empty, acao.Value.ChaveIdempotencia),
                    cancellationToken);
                await uow.SaveChangesAsync();
                await uow.CommitAsync();
                return Result<Guid>.Sucesso(entrega.Value.PublicId);
            }
            catch (Exception ex) when (ex is ViolacaoDeUnicidadeException or ConcorrenciaOtimistaException)
            {
                await uow.RollbackAsync();
                uow.DescartarRastreamento();

                // Quem ganhou a corrida ocupa o pedido; sem vencedor o erro não era esta corrida.
                if (await pedidos.ObterEntregaDoPedidoAsync(pedido.Id, cancellationToken) is null)
                    throw;
                return JaAberta;
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }
        }
    }
}

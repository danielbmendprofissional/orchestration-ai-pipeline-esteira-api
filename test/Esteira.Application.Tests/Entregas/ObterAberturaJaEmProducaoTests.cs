using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Queries.Abertura;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // O aviso "já está em produção" lê o GitLab por MR: as leituras têm de correr juntas, ou a tela espera a soma delas.
    public class ObterAberturaJaEmProducaoTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact]
        public async Task Le_as_MRs_em_paralelo_e_mantem_a_ordem_das_Fatias()
        {
            var app = new AplicacaoNoPainel(Guid.NewGuid(), "Alfa", "ALF", "g", 10, "g/alfa-workspace",
                [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/alfa-api")]);
            var apiId = Guid.NewGuid();
            var apps = Substitute.For<IPainelAplicacaoQuery>();
            var painel = Substitute.For<IPainelDeFatias>();
            var entregas = Substitute.For<IEntregasDasFatiasQuery>();
            var abertura = Substitute.For<IAberturaQuery>();
            var acesso = Substitute.For<IAcessoAplicacaoQuery>();
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            var usuario = Substitute.For<IUsuarioAtual>();
            var gitlab = Substitute.For<IGitLab>();
            var historico = Substitute.For<IHistoricoDoGitLab>();
            usuario.Id.Returns("sub-1");
            apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns([app]);
            acesso.ResolverIdAsync(app.Id, Arg.Any<CancellationToken>()).Returns(7);
            autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            entregas.ListarAsync(app.Id, Arg.Any<CancellationToken>()).Returns(new Dictionary<string, Guid>());
            abertura.ListarProjetosAsync(app.Id, Arg.Any<CancellationToken>()).Returns(
                [new ProjetoDaAbertura(apiId, "alfa-api", RepositorioFatia.Api, [], ["1.0.0"], ShaEmProducao: "prd", ProjetoGitLabId: 1, Grupo: "g")]);
            painel.ObterAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>()).Returns(
                new ResultadoDoPainel(app.Id.ToString(), SituacaoDoPainel.Ok, [Fatia("A1", 1), Fatia("A2", 2), Fatia("A3", 3)], DateTimeOffset.UtcNow, false, null));

            // Cada leitura só responde depois de as três terem começado: em sequência, o teste estoura o tempo.
            var comecaram = 0;
            var todas = new TaskCompletionSource();
            gitlab.ObterMergeRequestAsync("g", 1, Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(async c =>
            {
                if (Interlocked.Increment(ref comecaram) == 3)
                    todas.SetResult();
                await todas.Task;
                var iid = c.ArgAt<long>(2);
                return Result<MergeRequestDaAcaoGitLabDto>.Sucesso(new MergeRequestDaAcaoGitLabDto(iid, "merged", "f", null, null, $"sha{iid}"));
            });
            historico.ContemCommitAsync("g", 1, Arg.Any<string>(), "prd", Arg.Any<CancellationToken>())
                .Returns(c => Result<bool>.Sucesso(c.ArgAt<string>(2) != "sha2"));

            var guardadas = new List<ContencaoEmProducaoEntity>();
            var contencoes = Substitute.For<IContencaoEmProducaoRepositorio>();
            contencoes.ListarAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(_ => guardadas.ToList());
            contencoes.GravarAsync(Arg.Any<IReadOnlyCollection<ContencaoEmProducaoEntity>>(), Arg.Any<CancellationToken>())
                .Returns(c => { guardadas.AddRange(c.Arg<IReadOnlyCollection<ContencaoEmProducaoEntity>>()); return Task.CompletedTask; });
            var handler = new ObterAberturaHandler(apps, painel, entregas, abertura, acesso, autorizacao, usuario, gitlab: gitlab, historico: historico, contencoes: contencoes);

            var r = await handler.Handle(new ObterAberturaQuery(app.Id), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

            r.Value.Avisos.JaEmProducao.Select(x => x.Fatia).Should().Equal("A1", "A3");

            // Segunda abertura: tudo guardado, nenhuma chamada ao GitLab.
            gitlab.ClearReceivedCalls();
            historico.ClearReceivedCalls();
            var denovo = await handler.Handle(new ObterAberturaQuery(app.Id), Ct);

            denovo.Value.Avisos.JaEmProducao.Select(x => x.Fatia).Should().Equal("A1", "A3");
            gitlab.ReceivedCalls().Should().BeEmpty();
            historico.ReceivedCalls().Should().BeEmpty();
        }

        private static FatiaLida Fatia(string codigo, long iid) => new(
            codigo, $"Título {codigo}", "—", true, [RepositorioFatia.Api], "baixo", true, null, 7,
            new ResultadoDeEstado(EstadoDaFatia.ProntaParaEntrega, null, false, false), false,
            new DetalheDaFatia(null, null, [], [], [new MrDaGaveta(RepositorioFatia.Api, iid, "t", "merged", "f", null)]));
    }
}

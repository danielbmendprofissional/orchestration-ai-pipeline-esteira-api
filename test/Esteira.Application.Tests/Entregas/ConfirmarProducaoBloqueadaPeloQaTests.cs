using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Analises;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Eventos;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // Confirmar a produção recusa na hora quando o que o qa achou já bloqueia pela Política.
    [Trait("Fatia", "E2")]
    public class ConfirmarProducaoBloqueadaPeloQaTests
    {
        private static readonly DateTime T0 = new(2026, 12, 29, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact, DisplayName("Achado crítico do qa sem Exceção: a confirmação é recusada e nada é gravado")]
        public async Task Recusa()
        {
            var projeto = ProjetoEntity.Criar(0, 101, "g/api", "api", Stack.Dotnet);
            var entrega = EntregaEntity.Abrir(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, PessoaEntity.Criar("sub", "Quem", "a@x.com", T0),
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value;
            var entregas = Substitute.For<IEntregaRepositorio>();
            entregas.ObterPorPublicIdAsync(entrega.PublicId, Arg.Any<CancellationToken>()).Returns(entrega);
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.ObterAcessoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));
            var analise = AnaliseEntity.Criar(0, AmbienteDeploy.Qa, EscopoAnalise.Artefato, null, "semgrep", TipoAnalise.Ferramenta,
                VereditoAnalise.Reprovado, null, 1, T0, [new NovoAchado(SeveridadeAchado.Critica, "Injeção", "r1", "a.cs", 1, "d")]).Value;
            var analises = Substitute.For<IAnaliseRepositorio>();
            analises.ListarArtefatoDoQaAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns([analise]);
            var aplicacoes = Substitute.For<IAplicacaoRepositorio>();
            aplicacoes.ObterPoliticaAsync(Arg.Any<long>(), AmbientePolitica.Producao, Arg.Any<CancellationToken>())
                .Returns(PoliticaSeveridadeEntity.Criar(1, AmbientePolitica.Producao, 0, 0, 10, 10, ModoPolitica.Bloqueia).Value);
            var excecoes = Substitute.For<IExcecoesVigentesQuery>();
            excecoes.ObterChavesCobertasAsync(Arg.Any<long>(), AmbienteDeploy.Producao, Arg.Any<CancellationToken>()).Returns(new HashSet<string>());
            var opcoes = Substitute.For<IOpcoesDaEntrega>();
            opcoes.E1bLigada.Returns(true);
            var uow = Substitute.For<IUnitOfWork>();
            var handler = new DecidirEtapaHandler(entregas, autorizacao, Substitute.For<IAcessoAplicacaoQuery>(), Substitute.For<IPessoaRepositorio>(),
                uow, Substitute.For<IAuditoria>(), Substitute.For<IUsuarioAtual>(), TimeProvider.System, Substitute.For<IPublicadorDeEventos>(),
                analises: analises, aplicacoes: aplicacoes, excecoes: excecoes, opcoes: opcoes);

            var r = await handler.Handle(new ConfirmarProducaoCommand(entrega.PublicId, entrega.Fluxos[0].PublicId, null), Ct);

            r.Errors.Single().Code.Should().Be("aprovacao.producao-bloqueada");
            await uow.DidNotReceive().SaveChangesAsync();
        }
    }
}

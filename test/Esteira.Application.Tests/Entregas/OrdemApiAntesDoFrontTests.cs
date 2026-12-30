using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Eventos;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Application.Entregas;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // ADR-0028: a API sempre anda antes do front.
    [Trait("Fatia", "E6")]
    public class OrdemApiAntesDoFrontTests
    {
        private const string Sha = "0123456789012345678901234567890123456789";
        private static readonly DateTime T0 = new(2026, 12, 29, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private readonly ProjetoEntity _api = Id(ProjetoEntity.Criar(7, 101, "grupo/api", "api", Stack.Dotnet), 10);
        private readonly ProjetoEntity _web = Id(ProjetoEntity.Criar(7, 102, "grupo/web", "web", Stack.Angular), 11);
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly EntregaEntity _entrega;

        public OrdemApiAntesDoFrontTests()
        {
            _entrega = Id(EntregaEntity.Abrir(
                Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7), Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3),
                [
                    new FluxoDaEntrega(_api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]),
                    new FluxoDaEntrega(_web, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])
                ], T0).Value, 20);
            Id(_entrega.Fluxos[0], 30).RegistrarSha(Sha);
            Id(_entrega.Fluxos[1], 31).RegistrarSha(Sha);
            _projetos.DependenciasDaAplicacaoAsync(7, Arg.Any<CancellationToken>())
                .Returns(new List<DependenciaProjetoEntity> { DependenciaProjetoEntity.Criar(11, 10).Value });
            _projetos.ObterPorIdAsync(10, Arg.Any<CancellationToken>()).Returns(_api);
        }

        private static void PorEmAprovacao(FluxoEntity fluxo)
        {
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(1, T0.AddMinutes(1));
            qa.AplicarStatusDaPipeline("success", T0.AddMinutes(2));
        }

        [Fact, DisplayName("Aprovar o qa do front antes do da API é recusado e nada é gravado")]
        public async Task FrontNaoAprovaAntes()
        {
            PorEmAprovacao(_entrega.Fluxos[0]);
            PorEmAprovacao(_entrega.Fluxos[1]);
            var entregas = Substitute.For<IEntregaRepositorio>();
            entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));
            var uow = Substitute.For<IUnitOfWork>();
            var handler = new DecidirEtapaHandler(entregas, autorizacao, Substitute.For<IAcessoAplicacaoQuery>(), Substitute.For<IPessoaRepositorio>(),
                uow, Substitute.For<IAuditoria>(), Substitute.For<IUsuarioAtual>(), TimeProvider.System, Substitute.For<IPublicadorDeEventos>(),
                projetos: _projetos);

            var r = await handler.Handle(new AprovarEtapaCommand(_entrega.PublicId, _entrega.Fluxos[1].PublicId, "qa", null), Ct);

            r.Errors.Single().Code.Should().Be("aprovacao.aguarda-outro-projeto");
            r.Errors.Single().Message.Should().Be("Aprove antes o api nesta etapa.");
            await uow.DidNotReceive().SaveChangesAsync();
        }

        private (LiberadorDoQaDependente Liberador, IAcaoBotRepositorio Acoes) Liberador()
        {
            var opcoes = Substitute.For<IOpcoesDaOrquestracao>();
            opcoes.E4Ligada.Returns(true);
            var consultas = Substitute.For<IConsultasDaOrquestracao>();
            consultas.ListarEntregasAbertasComQaNaoIniciadoAsync(Arg.Any<CancellationToken>()).Returns([_entrega]);
            var acoes = Substitute.For<IAcaoBotRepositorio>();
            return (new LiberadorDoQaDependente(opcoes, consultas, _projetos, acoes, Substitute.For<IUnitOfWork>(),
                Substitute.For<IPublishEndpoint>(), TimeProvider.System), acoes);
        }

        [Fact, DisplayName("O qa do front não dispara enquanto o deploy da API no qa não termina")]
        public async Task FrontEspera()
        {
            var (liberador, acoes) = Liberador();

            await liberador.ExecutarAsync(Ct);

            await acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("Com a API no ar no qa, o qa do front dispara uma vez")]
        public async Task FrontDisparaDepois()
        {
            PorEmAprovacao(_entrega.Fluxos[0]);
            var (liberador, acoes) = Liberador();

            await liberador.ExecutarAsync(Ct);

            await acoes.ReceivedWithAnyArgs(1).AdicionarAsync(default!, default);
        }
    }
}

using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Commands.Abrir;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E1a.1: a Entrega ganha `Nome` opcional (nulo nas antigas); o comando o grava e a leitura o expõe.
    [Trait("Fatia", "E1a")]
    public class NomeDaEntregaE1aTests
    {
        private static readonly DateTime T0 = new(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static T Id<T>(T e, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(e, id);
            return e;
        }

        private static readonly AplicacaoEntity App = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
        private static readonly PessoaEntity Pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
        private static readonly ProjetoEntity Projeto = Id(ProjetoEntity.Criar(7, 101, "g/api", "api", Stack.Dotnet), 10);

        private static IReadOnlyList<FluxoDaEntrega> Fluxos()
            => [new FluxoDaEntrega(Projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])];

        [Fact]
        public void Entrega_aberta_sem_nome_fica_com_nome_nulo()
        {
            EntregaEntity.Abrir(App, Pessoa, Fluxos(), T0).Value.Nome.Should().BeNull();
        }

        [Fact]
        public void Entrega_aberta_com_nome_guarda_o_nome()
        {
            EntregaEntity.Abrir(App, Pessoa, Fluxos(), T0, "Sprint 42").Value.Nome.Should().Be("Sprint 42");
        }

        [Fact]
        public async Task O_comando_sem_nome_continua_valido_e_com_nome_o_entrega_nasce_nomeada()
        {
            var acesso = Substitute.For<IAcessoAplicacaoQuery>();
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            var aplicacoes = Substitute.For<IAplicacaoRepositorio>();
            var projetos = Substitute.For<IProjetoRepositorio>();
            var pessoas = Substitute.For<IPessoaRepositorio>();
            var entregas = Substitute.For<IEntregaRepositorio>();
            var usuario = Substitute.For<IUsuarioAtual>();
            var publicId = Guid.NewGuid();
            usuario.Id.Returns("sub-1");
            acesso.ResolverIdAsync(publicId, Arg.Any<CancellationToken>()).Returns(7);
            autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            aplicacoes.ObterAsync(7, Arg.Any<CancellationToken>()).Returns(App);
            pessoas.ObterPorSubAsync("sub-1", Arg.Any<CancellationToken>()).Returns(Pessoa);
            projetos.ObterPorPublicIdAsync(Projeto.PublicId, Arg.Any<CancellationToken>()).Returns(Projeto);
            projetos.ObterAmbienteAsync(10, AmbienteDeploy.Qa, Arg.Any<CancellationToken>())
                .Returns(AmbienteProjetoEntity.Criar(10, AmbienteDeploy.Qa, true).Value);
            var h = new AbrirEntregaHandler(acesso, autorizacao, aplicacoes, projetos, pessoas, entregas, usuario, Substitute.For<IAuditoria>(), new FakeRelogio(T0));
            var fluxos = new[] { new FluxoParaAbrir(Projeto.PublicId, TipoMudanca.Minor, [new FatiaParaAbrir("B2", true)]) };

            (await h.Handle(new AbrirEntregaCommand(publicId, fluxos), Ct)).IsSuccess.Should().BeTrue();
            (await h.Handle(new AbrirEntregaCommand(publicId, fluxos, "Sprint 42"), Ct)).IsSuccess.Should().BeTrue();

            await entregas.Received(1).AdicionarAsync(Arg.Is<EntregaEntity>(e => e.Nome == null), Arg.Any<CancellationToken>());
            await entregas.Received(1).AdicionarAsync(Arg.Is<EntregaEntity>(e => e.Nome == "Sprint 42"), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task A_leitura_da_entrega_expoe_o_nome_e_nulo_nas_antigas()
        {
            var gitlab = Substitute.For<IUrlDoGitLab>();
            gitlab.Base.Returns("https://gitlab.exemplo.com/");
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            var query = Substitute.For<IEntregaQuery>();
            var nomeada = Id(EntregaEntity.Abrir(App, Pessoa, Fluxos(), T0, "Sprint 42").Value, 20);
            var antiga = Id(EntregaEntity.Abrir(App, Pessoa, Fluxos(), T0).Value, 21);
            foreach (var e in new[] { nomeada, antiga })
                query.ObterAsync(e.PublicId, Arg.Any<CancellationToken>()).Returns(
                    new EntregaParaLeitura(e, Guid.NewGuid(), "App", "Fulano", [new ProjetoDoFluxo(10, Guid.NewGuid(), "api", "g/api")]));
            var h = new ObterEntregaHandler(query, autorizacao, gitlab);

            (await h.Handle(new ObterEntregaQuery(nomeada.PublicId), Ct)).Value.Nome.Should().Be("Sprint 42");
            (await h.Handle(new ObterEntregaQuery(antiga.PublicId), Ct)).Value.Nome.Should().BeNull();
        }

        private sealed class FakeRelogio(DateTime agora) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(agora, TimeSpan.Zero);
        }
    }
}

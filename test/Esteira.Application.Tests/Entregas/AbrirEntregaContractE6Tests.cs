using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Commands.Abrir;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E6.1 (critério 20): a Abertura grava ComContract por Fatia do Fluxo; campo opcional, ausente = false.
    [Trait("Fatia", "E6")]
    public class AbrirEntregaContractE6Tests
    {
        private const long AplicacaoId = 7;

        private sealed class FakeRelogio(DateTime agora) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(agora, TimeSpan.Zero);
        }
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);

        private static T DefinirId<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        [Fact, DisplayName("20: Fatia com comContract é gravada com ComContract true; as demais, false")]
        public async Task GravaComContract()
        {
            var acesso = Substitute.For<IAcessoAplicacaoQuery>();
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            var aplicacoes = Substitute.For<IAplicacaoRepositorio>();
            var projetos = Substitute.For<IProjetoRepositorio>();
            var pessoas = Substitute.For<IPessoaRepositorio>();
            var entregas = Substitute.For<IEntregaRepositorio>();
            var usuario = Substitute.For<IUsuarioAtual>();
            var publicId = Guid.NewGuid();
            var projeto = DefinirId(ProjetoEntity.Criar(AplicacaoId, 110, "g/p", "p", Stack.Dotnet), 10);
            usuario.Id.Returns("sub-1");
            acesso.ResolverIdAsync(publicId, Arg.Any<CancellationToken>()).Returns(AplicacaoId);
            autorizacao.ObterAcessoAsync(AplicacaoId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            aplicacoes.ObterAsync(AplicacaoId, Arg.Any<CancellationToken>()).Returns(DefinirId(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AplicacaoId));
            pessoas.ObterPorSubAsync("sub-1", Arg.Any<CancellationToken>()).Returns(DefinirId(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3));
            projetos.ObterPorPublicIdAsync(projeto.PublicId, Arg.Any<CancellationToken>()).Returns(projeto);
            projetos.ObterAmbienteAsync(projeto.Id, AmbienteDeploy.Qa, Arg.Any<CancellationToken>())
                .Returns(AmbienteProjetoEntity.Criar(projeto.Id, AmbienteDeploy.Qa, true).Value);
            EntregaEntity? gravada = null;
            await entregas.AdicionarAsync(Arg.Do<EntregaEntity>(e => gravada = e), Arg.Any<CancellationToken>());
            var handler = new AbrirEntregaHandler(acesso, autorizacao, aplicacoes, projetos, pessoas, entregas, usuario, Substitute.For<IAuditoria>(), new FakeRelogio(T0));

            var r = await handler.Handle(new AbrirEntregaCommand(publicId,
                [new FluxoParaAbrir(projeto.PublicId, TipoMudanca.Minor, [new FatiaParaAbrir("B2", true, ComContract: true), new FatiaParaAbrir("B3", false)])]),
                TestContext.Current.CancellationToken);

            r.IsSuccess.Should().BeTrue();
            gravada!.Fluxos[0].Fatias.Select(f => (f.CodigoFatia, f.ComContract)).Should().Equal(("B2", true), ("B3", false));
        }
    }
}

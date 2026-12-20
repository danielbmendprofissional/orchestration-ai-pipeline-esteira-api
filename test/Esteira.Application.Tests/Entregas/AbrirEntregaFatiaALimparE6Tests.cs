using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Cancelamento;
using Esteira.Application.Entregas.Commands.Abrir;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E6.2 (critério 3): Fatia cancelada com destino `reverter` fica fora da seleção de Entrega nova (entrega.fatia-a-limpar).
    [Trait("Fatia", "E6")]
    public class AbrirEntregaFatiaALimparE6Tests
    {
        private const long AplicacaoId = 7;
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);

        private sealed class FakeRelogio(DateTime agora) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(agora, TimeSpan.Zero);
        }

        private static T DefinirId<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private async Task<(Result<Guid> Resultado, List<EntregaEntity> Gravadas)> Abrir(IReadOnlyList<string> abertos, bool e6Ligada = true)
        {
            var acesso = Substitute.For<IAcessoAplicacaoQuery>();
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            var aplicacoes = Substitute.For<IAplicacaoRepositorio>();
            var projetos = Substitute.For<IProjetoRepositorio>();
            var pessoas = Substitute.For<IPessoaRepositorio>();
            var entregas = Substitute.For<IEntregaRepositorio>();
            var usuario = Substitute.For<IUsuarioAtual>();
            var cancelamentos = Substitute.For<ICancelamentoDeFatiaRepositorio>();
            var opcoes = Substitute.For<IOpcoesDaOrquestracao>();
            opcoes.E6Ligada.Returns(e6Ligada);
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
            cancelamentos.CodigosAbertosAsync(AplicacaoId, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(abertos);
            var gravadas = new List<EntregaEntity>();
            await entregas.AdicionarAsync(Arg.Do<EntregaEntity>(e => gravadas.Add(e)), Arg.Any<CancellationToken>());
            var handler = new AbrirEntregaHandler(acesso, autorizacao, aplicacoes, projetos, pessoas, entregas, usuario, Substitute.For<IAuditoria>(), new FakeRelogio(T0),
                cancelamentos: cancelamentos, orquestracao: opcoes);

            var r = await handler.Handle(new AbrirEntregaCommand(publicId,
                [new FluxoParaAbrir(projeto.PublicId, TipoMudanca.Minor, [new FatiaParaAbrir("B2", true), new FatiaParaAbrir("B3", false)])]),
                TestContext.Current.CancellationToken);
            return (r, gravadas);
        }

        [Fact, DisplayName("3: Fatia com CancelamentoDeFatia reverter aberto recusa a Entrega: 409 entrega.fatia-a-limpar, nada gravado")]
        public async Task RecusaFatiaALimpar()
        {
            var (r, gravadas) = await Abrir(["B3"]);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("entrega.fatia-a-limpar", TipoErro.Conflict));
            r.Errors[0].Message.Should().Contain("B3");
            gravadas.Should().BeEmpty();
        }

        [Fact, DisplayName("3: sem cancelamento aberto (absorver é só rastro) a Entrega abre normalmente")]
        public async Task AbreSemAbertos()
        {
            var (r, gravadas) = await Abrir([]);

            r.IsSuccess.Should().BeTrue();
            gravadas.Should().ContainSingle();
        }

        [Fact, DisplayName("18: com Features:E6 desligada a Fatia a limpar não recusa a abertura")]
        public async Task E6DesligadaNaoRecusa()
        {
            var (r, gravadas) = await Abrir(["B3"], e6Ligada: false);

            r.IsSuccess.Should().BeTrue();
            gravadas.Should().ContainSingle();
        }
    }
}

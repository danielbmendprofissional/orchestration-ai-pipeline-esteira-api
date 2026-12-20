using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Commands.Abrir;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;
using System.Reflection;

namespace Esteira.Application.Tests.Entregas
{
    // E1a.4, critério 16: dentro da transação do AbrirEntregaCommand a Aplicação é bloqueada e as Fatias são rechecadas;
    // quem perdeu a corrida recebe `entrega.fatia-em-entrega` (409), nunca 500. Só com `ReservarFatias` (a abertura por seleção).
    [Trait("Fatia", "E1a")]
    public class AbrirEntregaReservaE1aTests
    {
        private const long AplicacaoId = 7;
        private static readonly DateTime T0 = new(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IReservaDeFatias _reserva = Substitute.For<IReservaDeFatias>();
        private readonly Guid _aplicacaoPublicId = Guid.NewGuid();
        private readonly ProjetoEntity _api = DefinirId(ProjetoEntity.Criar(AplicacaoId, 110, "g/p10", "p10", Stack.Dotnet), 10);

        public AbrirEntregaReservaE1aTests()
        {
            _usuario.Id.Returns("sub-1");
            _acesso.ResolverIdAsync(_aplicacaoPublicId, Arg.Any<CancellationToken>()).Returns(AplicacaoId);
            _autorizacao.ObterAcessoAsync(AplicacaoId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            _aplicacoes.ObterAsync(AplicacaoId, Arg.Any<CancellationToken>())
                .Returns(DefinirId(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AplicacaoId));
            _pessoas.ObterPorSubAsync("sub-1", Arg.Any<CancellationToken>())
                .Returns(DefinirId(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3));
            _projetos.ObterPorPublicIdAsync(_api.PublicId, Arg.Any<CancellationToken>()).Returns(_api);
            _projetos.ObterAmbienteAsync(_api.Id, AmbienteDeploy.Qa, Arg.Any<CancellationToken>())
                .Returns(AmbienteProjetoEntity.Criar(_api.Id, AmbienteDeploy.Qa, true).Value);
        }

        private sealed class FakeRelogio(DateTime agora) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(agora, TimeSpan.Zero);
        }

        private static T DefinirId<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private AbrirEntregaCommand Comando(bool reservar) => new(
            _aplicacaoPublicId,
            [new FluxoParaAbrir(_api.PublicId, TipoMudanca.Minor, [new FatiaParaAbrir("B2", true), new FatiaParaAbrir("B3", true)])],
            "Nome", reservar);

        private Task<Result<Guid>> Abrir(bool reservar)
            => new AbrirEntregaHandler(_acesso, _autorizacao, _aplicacoes, _projetos, _pessoas, _entregas, _usuario, _auditoria, new FakeRelogio(T0), reserva: _reserva)
                .Handle(Comando(reservar), Ct);

        [Fact]
        public async Task Fatia_que_o_vencedor_ja_gravou_e_409_fatia_em_entrega_e_nada_e_adicionado()
        {
            _reserva.TravarEListarEmEntregaAsync(AplicacaoId, Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(["B3"]));

            var r = await Abrir(true);

            r.IsSuccess.Should().BeFalse();
            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("entrega.fatia-em-entrega", TipoErro.Conflict));
            r.Errors[0].Message.Should().Contain("B3");
            await _entregas.DidNotReceive().AdicionarAsync(Arg.Any<EntregaEntity>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task Sem_conflito_trava_a_Aplicacao_com_os_codigos_e_abre()
        {
            _reserva.TravarEListarEmEntregaAsync(AplicacaoId, Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>([]));

            var r = await Abrir(true);

            r.IsSuccess.Should().BeTrue();
            await _reserva.Received(1).TravarEListarEmEntregaAsync(
                AplicacaoId, Arg.Is<IReadOnlyList<string>>(c => c.OrderBy(x => x).SequenceEqual(new[] { "B2", "B3" })), Arg.Any<CancellationToken>());
            await _entregas.Received(1).AdicionarAsync(Arg.Any<EntregaEntity>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task ReservarFatias_sem_IReservaDeFatias_configurada_falha_alto_em_vez_de_abrir_sem_lock()
        {
            var handler = new AbrirEntregaHandler(_acesso, _autorizacao, _aplicacoes, _projetos, _pessoas, _entregas, _usuario, _auditoria, new FakeRelogio(T0));

            var acao = () => handler.Handle(Comando(true), Ct);

            await acao.Should().ThrowAsync<InvalidOperationException>();
            await _entregas.DidNotReceive().AdicionarAsync(Arg.Any<EntregaEntity>(), Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task Chamada_sem_ReservarFatias_nao_trava_nada()
        {
            var r = await Abrir(false);

            r.IsSuccess.Should().BeTrue();
            await _reserva.DidNotReceive().TravarEListarEmEntregaAsync(
                Arg.Any<long>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
        }
    }
}

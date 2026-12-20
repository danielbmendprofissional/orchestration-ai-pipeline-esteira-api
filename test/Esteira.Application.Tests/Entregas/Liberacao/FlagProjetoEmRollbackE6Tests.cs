using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Entregas.Rollback;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E6.5 (critério 14): com o Projeto em rollback, Liberar, Desligar e Reaplicar flag nele são recusados com 409 flag.projeto-em-rollback.
    [Trait("Fatia", "E6")]
    public class FlagProjetoEmRollbackE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, EntregaId = 20, Api = 10;
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";

        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IRollbackRepositorio _rollbacks = Substitute.For<IRollbackRepositorio>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly EntregaEntity _entrega;

        public FlagProjetoEmRollbackE6Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var api = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), Api);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa, [new FluxoDaEntrega(api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, EntregaId);
            Id(_entrega.Fluxos[0], 30);
            typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.EntregaId))!.SetValue(_entrega.Fluxos[0], EntregaId);

            _opcoes.E7Ligada.Returns(true);
            _opcoes.E6Ligada.Returns(true);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([api]);
            _liberacoes.ObterEntregaAsync(EntregaId, Arg.Any<CancellationToken>()).Returns(_entrega);
            var l = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B3", semFlag: false, T0);
            l.Decidir("sub-0", "Outro", T0).IsSuccess.Should().BeTrue();
            l.MarcarLiberada(T0).IsSuccess.Should().BeTrue();
            _liberacoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(l);
            _rollbacks.ObterAbertoDoProjetoAsync(Api, Arg.Any<CancellationToken>())
                .Returns(RollbackDoProjetoEntity.Pedir(Api, 19, 29, 28, Sha, "motivo do rollback", "sub-9", "Beltrano", T0).Value);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private ControleDeFlags Controle()
            => new(_opcoes, _liberacoes, TimeProvider.System, _projetos, Substitute.For<IAcaoBotRepositorio>(), Substitute.For<INotasRepositorio>(),
                Substitute.For<IUnitOfWork>(), Substitute.For<IAuditoria>(), Substitute.For<IPublishEndpoint>(), _rollbacks);

        private static ContextoDaLiberacao Contexto() => new(AppId, 4, "sub-9", "Beto", false);

        [Fact, DisplayName("14: Liberar com o Projeto em rollback é recusado: flag.projeto-em-rollback")]
        public async Task Liberar()
        {
            var r = await Controle().DecidirLiberacaoAsync(_entrega, ["B3"], Contexto(), Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.projeto-em-rollback", TipoErro.Conflict));
        }

        [Fact, DisplayName("14: Desligar com o Projeto em rollback é recusado: flag.projeto-em-rollback")]
        public async Task Desligar()
        {
            var r = await Controle().DesligarAsync("B3", "O usuario reportou erro no pagamento", Contexto(), Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.projeto-em-rollback", TipoErro.Conflict));
        }

        [Fact, DisplayName("14: Reaplicar com o Projeto em rollback é recusado: flag.projeto-em-rollback")]
        public async Task Reaplicar()
        {
            var r = await Controle().ReaplicarAsync("B3", Contexto(), Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.projeto-em-rollback", TipoErro.Conflict));
        }

        [Fact, DisplayName("19: sem Features:E6 a trava não existe (Desligar segue até a regra seguinte)")]
        public async Task SemE6()
        {
            _opcoes.E6Ligada.Returns(false);

            var r = await Controle().DesligarAsync("B3", "O usuario reportou erro no pagamento", Contexto(), Ct);

            r.Errors.Should().NotContain(e => e.Code == "flag.projeto-em-rollback");
        }
    }
}

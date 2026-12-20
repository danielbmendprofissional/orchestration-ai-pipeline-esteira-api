using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E6: o Fluxo cancelado (desvinculado) não é alvo de flag: Liberar depois ignora o Projeto dele.
    [Trait("Fatia", "E6")]
    public class LiberarDepoisFluxoCanceladoE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, EntregaId = 20, Api = 10, Front = 11;

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        [Fact, DisplayName("E6: Liberar depois com o Fluxo do front cancelado só liga o flag e aplica na api")]
        public async Task IgnoraProjetoDoFluxoCancelado()
        {
            var liberacoes = Substitute.For<ILiberacaoRepositorio>();
            var projetos = Substitute.For<IProjetoRepositorio>();
            var acoes = Substitute.For<IAcaoBotRepositorio>();
            var opcoes = Substitute.For<IOpcoesDaOrquestracao>();
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var api = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), Api);
            var front = Id(ProjetoEntity.Criar(AppId, 102, "g/front", "front", Stack.Angular), Front);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
            [
                new FluxoDaEntrega(api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]),
                new FluxoDaEntrega(front, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])
            ], T0).Value, EntregaId);
            typeof(EntregaEntity).GetProperty(nameof(EntregaEntity.LiberacaoDecididaEm))!.SetValue(entrega, T0.AddDays(1));
            Id(entrega.Fluxos[0], 30);
            Id(entrega.Fluxos[1], 31);
            foreach (var f in entrega.Fluxos)
                typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.EntregaId))!.SetValue(f, EntregaId);
            entrega.Fluxos[1].Cancelar(DestinoDoCodigo.Absorver, "motivo com mais de dez caracteres", "sub-x", "Fulano", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([api, front]);
            projetos.DependenciasDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([]);
            var lib = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B2", semFlag: false, T0);
            liberacoes.ObterAsync(AppId, "B2", Arg.Any<CancellationToken>()).Returns(lib);
            liberacoes.ObterEntregaAsync(EntregaId, Arg.Any<CancellationToken>()).Returns(entrega);
            var flags = new List<FlagDoAmbienteEntity>();
            liberacoes.When(l => l.AdicionarFlagAsync(Arg.Any<FlagDoAmbienteEntity>(), Arg.Any<CancellationToken>())).Do(c => flags.Add(c.ArgAt<FlagDoAmbienteEntity>(0)));
            var adicionadas = new List<AcaoBotEntity>();
            acoes.When(a => a.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>())).Do(c => adicionadas.Add(c.ArgAt<AcaoBotEntity>(0)));

            var controle = new ControleDeFlags(opcoes, liberacoes, TimeProvider.System, projetos, acoes, Substitute.For<INotasRepositorio>(),
                Substitute.For<IUnitOfWork>(), Substitute.For<IAuditoria>(), Substitute.For<IPublishEndpoint>());
            var r = await controle.LiberarDepoisAsync("B2", new ContextoDaLiberacao(AppId, 4, "sub-9", "Beto", false, null), Ct);

            r.IsSuccess.Should().BeTrue();
            flags.Should().ContainSingle().Which.ProjetoId.Should().Be(Api);
            adicionadas.Should().ContainSingle().Which.ProjetoId.Should().Be(Api);
        }
    }
}

using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Entregas.Orquestracao;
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
    // E7 (nit da review): um Projeto que depende de 2+ Projetos da mesma decisão espera por TODOS (a Ação guarda uma só dependência; a espera é transitiva).
    [Trait("Fatia", "E7")]
    public class DependenciasMultiplasE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, EntregaId = 20, A = 10, C = 11, B = 12;

        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly INotasRepositorio _notas = Substitute.For<INotasRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly EntregaEntity _entrega;
        private readonly List<AcaoBotEntity> _adicionadas = [];
        private long _proximoId = 500;

        public DependenciasMultiplasE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 2);
            var a = Id(ProjetoEntity.Criar(AppId, 101, "g/a", "a", Stack.Dotnet), A);
            var c = Id(ProjetoEntity.Criar(AppId, 102, "g/c", "c", Stack.Angular), C);
            var b = Id(ProjetoEntity.Criar(AppId, 103, "g/b", "b", Stack.Dotnet), B);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
            [
                new FluxoDaEntrega(a, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]),
                new FluxoDaEntrega(c, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]),
                new FluxoDaEntrega(b, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])
            ], T0).Value, EntregaId);
            for (var i = 0; i < 3; i++)
            {
                Id(_entrega.Fluxos[i], 30 + i);
                typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.EntregaId))!.SetValue(_entrega.Fluxos[i], EntregaId);
            }

            _opcoes.E7Ligada.Returns(true);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([a, c, b]);
            _projetos.DependenciasDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>())
                .Returns(new[] { (C, A), (C, B) }.Select(x => DependenciaProjetoEntity.Criar(x.Item1, x.Item2).Value).ToList());
            _liberacoes.ObterAsync(AppId, "B2", Arg.Any<CancellationToken>())
                .Returns(LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B2", false, T0));
            _liberacoes.ListarFlagsDeProducaoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns([]);
            _acoes.When(x => x.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>())).Do(x => _adicionadas.Add(x.ArgAt<AcaoBotEntity>(0)));
            _uow.SaveChangesAsync().Returns(_ =>
            {
                foreach (var x in _adicionadas.Where(x => x.Id == 0))
                    Id(x, _proximoId++);
                return 1;
            });
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        [Fact, DisplayName("E7: Projeto que depende de dois Projetos selecionados só roda depois dos dois (espera transitiva, só a primeira é pedida)")]
        public async Task EsperaPorTodasAsDependencias()
        {
            foreach (var f in _entrega.Fluxos)
            {
                f.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0).IsSuccess.Should().BeTrue();
                f.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            }
            var controle = new ControleDeFlags(_opcoes, _liberacoes, new Relogio(), _projetos, _acoes, _notas, _uow, _auditoria, _publicador);

            var r = await controle.DecidirLiberacaoAsync(_entrega, ["B2"], new ContextoDaLiberacao(AppId, 3, "sub-9", "Beto", false), Ct);

            r.IsSuccess.Should().BeTrue();
            var daA = _adicionadas.Single(x => x.ProjetoId == A);
            var daB = _adicionadas.Single(x => x.ProjetoId == B);
            var daC = _adicionadas.Single(x => x.ProjetoId == C);
            var porId = _adicionadas.ToDictionary(x => x.Id);
            bool Espera(AcaoBotEntity x, AcaoBotEntity alvo)
            {
                for (var atual = x; atual.DependeDeAcaoId is { } d; atual = porId[d])
                    if (d == alvo.Id)
                        return true;
                return false;
            }
            daA.DependeDeAcaoId.Should().BeNull();
            Espera(daC, daA).Should().BeTrue();
            Espera(daC, daB).Should().BeTrue();
            var pedidas = _publicador.ReceivedCalls().Where(x => x.GetMethodInfo().Name == nameof(IPublishEndpoint.Publish) && x.GetArguments()[0] is AcaoBotPedida)
                .Select(x => ((AcaoBotPedida)x.GetArguments()[0]!).ChaveIdempotencia).ToList();
            pedidas.Should().Equal(daA.ChaveIdempotencia);
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddMinutes(30));
        }
    }
}

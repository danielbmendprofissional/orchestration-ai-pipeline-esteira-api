using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Analises;
using Esteira.Application.Analises.Gate;
using Esteira.Application.Analises.Resultado;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Pipeline;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Notas
{
    // E5.4 (spec 08-notas-de-entrega.md, criterios 5, 6, 7, 14): campo opcional `notas` do `esteira-resultado`.
    [Trait("Fatia", "E5")]
    public class RegistrarResultadoNotasE5Tests
    {
        private const string Caminho = "grupo/api";
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private const string Segredo = "texto-secreto-de-terceiro";
        private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IProjetoPorCaminhoQuery _porCaminho = Substitute.For<IProjetoPorCaminhoQuery>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IAnaliseRepositorio _analises = Substitute.For<IAnaliseRepositorio>();
        private readonly IExcecoesVigentesQuery _excecoes = Substitute.For<IExcecoesVigentesQuery>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();
        private readonly IOpcoesDaOrquestracao _orquestracao = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly IInsumoDasNotasRepositorio _insumos = Substitute.For<IInsumoDasNotasRepositorio>();
        private readonly CapturaDeLog _log = new();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public RegistrarResultadoNotasE5Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            _fluxo.RegistrarSha(Sha);
            _fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(555, T0);
            _fluxo.Etapa(EtapaDoFluxo.Hml).IniciarExecucao(555, T0);
            _fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(555, T0);

            _opcoes.E1bLigada.Returns(true);
            _orquestracao.E5Ligada.Returns(true);
            _porCaminho.ObterIdAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(10L);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            foreach (var a in new[] { AmbienteDeploy.Qa, AmbienteDeploy.Hml, AmbienteDeploy.Producao })
                _projetos.ObterAmbienteAsync(10, a, Arg.Any<CancellationToken>()).Returns(AmbienteProjetoEntity.Criar(10, a, true).Value);
            foreach (var a in new[] { AmbientePolitica.Qa, AmbientePolitica.Hml, AmbientePolitica.Producao })
                _aplicacoes.ObterPoliticaAsync(7, a, Arg.Any<CancellationToken>()).Returns(PoliticaSeveridadeEntity.Padrao(7, a));
            _excecoes.ObterChavesCobertasAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()));
            _uow.SaveChangesAsync().Returns(Task.FromResult(1));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private RegistrarResultadoHandler Handler()
            => new(_porCaminho, _entregas, _projetos, _aplicacoes, _analises, _excecoes, _uow, new Relogio(), null, null, _opcoes, _log,
                _insumos, _orquestracao);

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0);
        }

        private sealed class CapturaDeLog : ILogger<RegistrarResultadoHandler>
        {
            public List<string> Linhas { get; } = [];
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => Linhas.Add(formatter(state, exception) + exception);
        }

        private static GateCorpo Corpo(Guid entrega, Guid fluxo, string process, string env, GateNotasCorpo? notas)
            => new(process, env, entrega.ToString(), fluxo.ToString(), Sha, Caminho, "555",
                [new GateAnaliseCorpo("smoke", "ferramenta", "deploy", "aprovado", "k8s-a", null, [])], notas);

        private GateCorpo CorpoQa(GateNotasCorpo? notas) => Corpo(_entrega.PublicId, _fluxo.PublicId, "fluxo", "qa", notas);

        private static GateNotasCorpo NotasValidas() => new(
            [new GateEndpointCorpo("GET", "/api/x", "adicionado", "resumo")],
            [new GateRotaCorpo("/entregas", "alterado")],
            [new GateScreenshotCorpo("/entregas", "https://img.exemplo/a.png")]);

        [Fact, DisplayName("5: qa com notas validas grava o insumo do Fluxo (RecebidoEm = agora) sem mudar a decisao nem a Etapa")]
        public async Task Qa_GravaInsumo()
        {
            InsumoDasNotasEntity? gravado = null;
            _insumos.AdicionarAsync(Arg.Do<InsumoDasNotasEntity>(i => gravado = i), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

            var r = await Handler().ExecutarAsync(Caminho, CorpoQa(NotasValidas()), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Decisao.Should().Be("liberado");
            gravado.Should().NotBeNull();
            gravado!.FluxoId.Should().Be(30);
            gravado.RecebidoEm.Should().Be(T0);
            gravado.Endpoints.Should().ContainSingle().Which.Should().Be(new EndpointMudado("GET", "/api/x", "adicionado", "resumo"));
            gravado.Rotas.Should().ContainSingle().Which.Should().Be(new RotaMudada("/entregas", "alterado"));
            gravado.Screenshots.Should().ContainSingle().Which.Should().Be(new ScreenshotDaRota("/entregas", "https://img.exemplo/a.png"));
            _fluxo.Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.Executando);
        }

        [Fact, DisplayName("5: hml (promocao) com notas validas tambem grava o insumo")]
        public async Task Hml_GravaInsumo()
        {
            var r = await Handler().ExecutarAsync(Caminho, Corpo(_entrega.PublicId, _fluxo.PublicId, "promocao", "hml", NotasValidas()), Ct);

            r.IsSuccess.Should().BeTrue();
            await _insumos.Received(1).AdicionarAsync(Arg.Is<InsumoDasNotasEntity>(i => i.FluxoId == 30), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("5: ja existe insumo no Fluxo: substitui (ultima gravacao vence) em vez de adicionar outro")]
        public async Task Existente_Substitui()
        {
            var antigo = InsumoDasNotasEntity.Criar(30, [new EndpointMudado("GET", "/velho", "removido", null)], [], [], T0.AddDays(-1)).Value;
            _insumos.ObterAsync(30, Arg.Any<CancellationToken>()).Returns(antigo);

            var r = await Handler().ExecutarAsync(Caminho, CorpoQa(NotasValidas()), Ct);

            r.IsSuccess.Should().BeTrue();
            antigo.Endpoints.Should().ContainSingle().Which.Caminho.Should().Be("/api/x");
            antigo.RecebidoEm.Should().Be(T0);
            await _insumos.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        public static IEnumerable<TheoryDataRow<string>> Invalidos => [
            new("endpoints-201"), new("rotas-201"), new("screenshots-21"), new("mudanca-endpoint"), new("mudanca-rota"),
            new("url-http"), new("url-longa"), new("endpoint-nulo"), new("metodo-vazio")];

        private static GateNotasCorpo NotasInvalidas(string caso)
        {
            var e = new GateEndpointCorpo("GET", "/a", "adicionado", null);
            var r = new GateRotaCorpo("/r", "alterado");
            var s = new GateScreenshotCorpo("/r", "https://x.exemplo/a.png");
            return caso switch
            {
                "endpoints-201" => new(Enumerable.Repeat(e, 201).ToList(), [], []),
                "rotas-201" => new([], Enumerable.Repeat(r, 201).ToList(), []),
                "screenshots-21" => new([], [], Enumerable.Repeat(s, 21).ToList()),
                "mudanca-endpoint" => new([e with { Mudanca = "renomeado" }], [], []),
                "mudanca-rota" => new([], [r with { Mudanca = "x" }], []),
                "url-http" => new([], [], [s with { Url = "http://x.exemplo/a.png" }]),
                "url-longa" => new([], [], [s with { Url = "https://x.exemplo/" + new string('a', 500) }]),
                "endpoint-nulo" => new([null!], [], []),
                _ => new([e with { Metodo = " " }], [], [])
            };
        }

        [Theory, MemberData(nameof(Invalidos)), DisplayName("6: notas fora dos limites/formato recusa o corpo todo com 422 pipeline.corpo-invalido, sem gravar nada")]
        public async Task Invalido_Recusa(string caso)
        {
            var r = await Handler().ExecutarAsync(Caminho, CorpoQa(NotasInvalidas(caso)), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors.Single().Code.Should().Be("pipeline.corpo-invalido");
            r.Errors.Single().Should().Be(PorteiroDaPipeline.CorpoInvalido, "o mesmo erro (e o mesmo 422) do resto do corpo");
            await _uow.DidNotReceive().SaveChangesAsync();
            await _analises.DidNotReceiveWithAnyArgs().SubstituirAsync(default, default, default, default, default!, default);
            await _insumos.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("6: notas em production (env fora de qa/hml) recusa o corpo todo com 422, sem gravar nada")]
        public async Task Production_Recusa()
        {
            var r = await Handler().ExecutarAsync(Caminho, Corpo(_entrega.PublicId, _fluxo.PublicId, "promocao", "production", NotasValidas()), Ct);

            r.Errors.Single().Code.Should().Be("pipeline.corpo-invalido");
            await _uow.DidNotReceive().SaveChangesAsync();
            await _insumos.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("7: sem o campo notas nada muda: nao toca no insumo (um anterior permanece)")]
        public async Task SemCampo_NaoToca()
        {
            var r = await Handler().ExecutarAsync(Caminho, CorpoQa(null), Ct);

            r.IsSuccess.Should().BeTrue();
            await _insumos.DidNotReceiveWithAnyArgs().ObterAsync(default, default);
            await _insumos.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("14: Features:E5 desligada aceita o campo (ate o invalido) e descarta, sem erro e sem gravar insumo")]
        public async Task FlagDesligada_Descarta()
        {
            _orquestracao.E5Ligada.Returns(false);

            var valido = await Handler().ExecutarAsync(Caminho, CorpoQa(NotasValidas()), Ct);
            var invalido = await Handler().ExecutarAsync(Caminho, CorpoQa(NotasInvalidas("url-http")), Ct);

            valido.IsSuccess.Should().BeTrue();
            invalido.IsSuccess.Should().BeTrue();
            await _insumos.DidNotReceiveWithAnyArgs().ObterAsync(default, default);
            await _insumos.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("5: violacao de unicidade na criacao (outro resultado gravou antes) refaz como substituicao: sem erro, ultima vence")]
        public async Task Unicidade_RefazComoSubstituicao()
        {
            var vencedor = InsumoDasNotasEntity.Criar(30, [], [], [], T0.AddMinutes(-1)).Value;
            _insumos.ObterAsync(30, Arg.Any<CancellationToken>()).Returns(null, vencedor);
            _uow.SaveChangesAsync().Returns(Task.FromException<int>(new ViolacaoDeUnicidadeException("ix_insumo")), Task.FromResult(1));

            var r = await Handler().ExecutarAsync(Caminho, CorpoQa(NotasValidas()), Ct);

            r.IsSuccess.Should().BeTrue();
            _insumos.Received(1).DescartarPendentes();
            vencedor.Endpoints.Should().ContainSingle();
            vencedor.RecebidoEm.Should().Be(T0);
        }

        [Fact, DisplayName("5/14: texto de terceiro das notas nunca vai a log, nem na recusa nem no sucesso")]
        public async Task Log_SemConteudo()
        {
            var comSegredo = new GateNotasCorpo([new GateEndpointCorpo("GET", Segredo, "adicionado", Segredo)], [], [new GateScreenshotCorpo(Segredo, "http://" + Segredo)]);
            var valido = new GateNotasCorpo([new GateEndpointCorpo("GET", Segredo, "adicionado", Segredo)], [], []);

            await Handler().ExecutarAsync(Caminho, CorpoQa(comSegredo), Ct);
            await Handler().ExecutarAsync(Caminho, CorpoQa(valido), Ct);

            _log.Linhas.Should().NotContain(l => l.Contains(Segredo));
        }
    }
}

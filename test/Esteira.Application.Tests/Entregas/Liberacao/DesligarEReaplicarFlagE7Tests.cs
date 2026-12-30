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
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E7.4 (critérios 14, 15 e 16): IControleDeFlags.DesligarAsync e ReaplicarAsync com repositórios falsos.
    // Entrega 20 com api (10) e front (11, depende da api): B2 (api + frontend), B3 (só api), B5 (só front), todas já liberadas com o flag ligado e aplicado.
    [Trait("Fatia", "E7")]
    public class DesligarEReaplicarFlagE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, EntregaId = 20, Api = 10, Front = 11;
        private const string Motivo = "O usuario reportou erro no pagamento";

        private sealed class RelogioFixo : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddHours(1));
        }

        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly INotasRepositorio _notas = Substitute.For<INotasRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly EntregaEntity _entrega;
        private readonly Dictionary<string, LiberacaoDaFatiaEntity> _lib = [];
        private readonly List<FlagDoAmbienteEntity> _flags = [];
        private readonly List<AcaoBotEntity> _acoesAdicionadas = [];
        private readonly List<(string Entidade, object? Depois, DadosDoRegistro Dados)> _auditado = [];
        private long _proximoIdAcao = 500;

        public DesligarEReaplicarFlagE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var api = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), Api);
            var front = Id(ProjetoEntity.Criar(AppId, 102, "g/front", "front", Stack.Angular), Front);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
            [
                new FluxoDaEntrega(api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B3", true)]),
                new FluxoDaEntrega(front, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B5", true)])
            ], T0).Value, EntregaId);
            Id(_entrega.Fluxos[0], 30);
            Id(_entrega.Fluxos[1], 31);
            foreach (var f in _entrega.Fluxos)
                typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.EntregaId))!.SetValue(f, EntregaId);

            _opcoes.E7Ligada.Returns(true);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([api, front]);
            _projetos.DependenciasDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>())
                .Returns([DependenciaProjetoEntity.Criar(Front, Api).Value]);

            _liberacoes.ObterAsync(AppId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c => _lib.GetValueOrDefault(c.ArgAt<string>(1)));
            _liberacoes.ObterEntregaAsync(EntregaId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _liberacoes.ObterFlagAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(c => _flags.FirstOrDefault(f => f.ProjetoId == c.ArgAt<long>(0) && f.CodigoFatia == c.ArgAt<string>(1)));
            _liberacoes.ListarDaEntregaAsync(EntregaId, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<LiberacaoDaFatiaEntity>)[.. _lib.Values]);
            _acoes.When(a => a.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>())).Do(c => _acoesAdicionadas.Add(c.ArgAt<AcaoBotEntity>(0)));
            _uow.SaveChangesAsync().Returns(_ =>
            {
                foreach (var a in _acoesAdicionadas.Where(a => a.Id == 0))
                    Id(a, _proximoIdAcao++);
                return 1;
            });
            _auditoria.When(a => a.Registrar(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<AcaoAuditoria>(), Arg.Any<object?>(), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>()))
                .Do(c => _auditado.Add((c.ArgAt<string>(0), c.ArgAt<object?>(4), c.ArgAt<DadosDoRegistro>(5))));

            Liberada("B2", (Api, true), (Front, true));
            Liberada("B3", (Api, true));
            Liberada("B5", (Front, true));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private LiberacaoDaFatiaEntity Liberada(string codigo, params (long Projeto, bool Ligado)[] linhas)
        {
            var l = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, codigo, semFlag: false, T0);
            l.Decidir("sub-0", "Outro", T0).IsSuccess.Should().BeTrue();
            l.MarcarLiberada(T0).IsSuccess.Should().BeTrue();
            _lib[codigo] = l;
            foreach (var (projeto, ligado) in linhas)
                Linha(projeto, codigo, ligado);
            return l;
        }

        private FlagDoAmbienteEntity Linha(long projeto, string codigo, bool ligado, EstadoDoFlag estado = EstadoDoFlag.Aplicado)
        {
            var f = FlagDoAmbienteEntity.Criar(projeto, codigo, ligado, "sub-0", T0);
            if (estado == EstadoDoFlag.Aplicado)
                f.MarcarAplicado(T0);
            else if (estado == EstadoDoFlag.Falhou)
                f.MarcarFalhou(T0);
            _flags.RemoveAll(x => x.ProjetoId == projeto && x.CodigoFatia == codigo);
            _flags.Add(f);
            return f;
        }

        private FlagDoAmbienteEntity Flag(long projeto, string codigo) => _flags.Single(f => f.ProjetoId == projeto && f.CodigoFatia == codigo);

        private static ContextoDaLiberacao Contexto() => new(AppId, 4, "sub-9", "Beto", false);

        private ControleDeFlags Controle()
            => new(_opcoes, _liberacoes, new RelogioFixo(), _projetos, _acoes, _notas, _uow, _auditoria, _publicador);

        private Task<Result> Desligar(string codigo, string? motivo = Motivo) => Controle().DesligarAsync(codigo, motivo, Contexto(), Ct);

        private Task<Result> Reaplicar(string codigo) => Controle().ReaplicarAsync(codigo, Contexto(), Ct);

        private List<AcaoBotEntity> Pedidas() => _acoesAdicionadas;

        private List<AcaoBotPedida> PublicadasAoConsumer()
            => [.. _publicador.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IPublishEndpoint.Publish) && c.GetArguments()[0] is AcaoBotPedida)
                .Select(c => (AcaoBotPedida)c.GetArguments()[0]!)];

        [Fact, DisplayName("14: Desligar a Fatia liberada grava Ligado=false e aplicando, devolve a Fatia a aguardando e grava a Ação AplicarFlags")]
        public async Task DesligaFatiaLiberada()
        {
            var r = await Desligar(" b3 ");

            r.IsSuccess.Should().BeTrue();
            var flag = Flag(Api, "B3");
            (flag.Ligado, flag.Estado, flag.AtualizadoPorSub).Should().Be((false, EstadoDoFlag.Aplicando, "sub-9"));
            _lib["B3"].Estado.Should().Be(EstadoLiberacao.Aguardando);
            var acao = Pedidas().Should().ContainSingle().Subject;
            (acao.Tipo, acao.ProjetoId, acao.FluxoId, acao.Ambiente, acao.Comentario, acao.DependeDeAcaoId, acao.PedidaPorPessoaId)
                .Should().Be((TipoAcaoBot.AplicarFlags, Api, (long?)30, (AmbienteDeploy?)AmbienteDeploy.Producao, (string?)"B3", (long?)null, 4L));
            acao.ChaveIdempotencia.Should().Be($"{AppId}:30:aplicar-flags:producao:0");
            PublicadasAoConsumer().Select(p => p.ChaveIdempotencia).Should().Equal(acao.ChaveIdempotencia);
        }

        [Fact, DisplayName("14: Desligar audita (categoria Liberação) com o motivo, na mesma transação")]
        public async Task DesligarAudita()
        {
            await Desligar("B3");

            var (entidade, depois, dados) = _auditado.Should().ContainSingle().Subject;
            entidade.Should().Be("Entrega");
            dados.Categoria.Should().Be(CategoriaAuditoria.Liberacao);
            dados.Verbo.Should().Contain("desligou");
            System.Text.Json.JsonSerializer.Serialize(depois).Should().Contain(Motivo);
        }

        [Fact, DisplayName("14: Fatia em falha-ao-liberar também desliga")]
        public async Task DesligaFalhaAoLiberar()
        {
            var f = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B3", false, T0);
            f.Decidir("sub-0", "Outro", T0).IsSuccess.Should().BeTrue();
            f.MarcarFalhaAoLiberar().IsSuccess.Should().BeTrue();
            _lib["B3"] = f;
            Linha(Api, "B3", true, EstadoDoFlag.Falhou);

            var r = await Desligar("B3");

            r.IsSuccess.Should().BeTrue();
            f.Estado.Should().Be(EstadoLiberacao.Aguardando);
            Flag(Api, "B3").Ligado.Should().BeFalse();
        }

        [Theory, DisplayName("14: sem motivo, 400 e nada é gravado")]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task SemMotivo(string? motivo)
        {
            var r = await Desligar("B3", motivo);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.motivo-obrigatorio", TipoErro.Validation));
            Pedidas().Should().BeEmpty();
            (Flag(Api, "B3").Ligado, _lib["B3"].Estado).Should().Be((true, EstadoLiberacao.Liberada));
        }

        [Theory, DisplayName("E7.4 review C2: motivo fora de 10 a 2000 caracteres (após trim) é 400 flag.motivo-invalido e nada é gravado")]
        [InlineData("curto")]
        [InlineData("  curto     ")]
        public async Task MotivoForaDoLimite(string motivo)
        {
            var r = await Desligar("B3", motivo);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.motivo-invalido", TipoErro.Validation));
            Pedidas().Should().BeEmpty();
            (Flag(Api, "B3").Ligado, _lib["B3"].Estado).Should().Be((true, EstadoLiberacao.Liberada));
        }

        [Fact, DisplayName("E7.4 review C2: motivo acima de 2000 caracteres é 400 flag.motivo-invalido")]
        public async Task MotivoGrandeDemais()
        {
            var r = await Desligar("B3", new string('a', 2001));

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.motivo-invalido", TipoErro.Validation));
            Pedidas().Should().BeEmpty();
        }

        [Fact, DisplayName("14: Fatia que não está ligada (aguardando) responde 409 flag.nao-esta-ligada e nada é gravado")]
        public async Task FatiaNaoLigada()
        {
            _lib["B3"] = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B3", false, T0);

            var r = await Desligar("B3");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.nao-esta-ligada", TipoErro.Conflict));
            Pedidas().Should().BeEmpty();
            Flag(Api, "B3").Ligado.Should().BeTrue();
        }

        [Fact, DisplayName("14: Fatia sem Liberação (desconhecida) responde 409 flag.nao-esta-ligada")]
        public async Task FatiaDesconhecida()
        {
            var r = await Desligar("Z9");

            r.Errors[0].Code.Should().Be("flag.nao-esta-ligada");
        }

        [Fact, DisplayName("14: flag em aplicação recusa o Desligar: 409 flag.em-aplicacao")]
        public async Task EmAplicacao()
        {
            Linha(Api, "B3", true, EstadoDoFlag.Aplicando);

            var r = await Desligar("B3");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.em-aplicacao", TipoErro.Conflict));
            Pedidas().Should().BeEmpty();
        }

        [Fact, DisplayName("ADR-0029: quem escolhe o Projeto desliga só a API, com o front ligado; a Fatia fica liberada em parte")]
        public async Task DesligaSoAApi()
        {
            var api = (await _projetos.ProjetosDaAplicacaoAsync(AppId, Ct)).Single(p => p.Id == Api);

            var r = await Controle().DesligarAsync("B2", Motivo, Contexto() with { SoNoProjeto = api.PublicId }, Ct);

            r.IsSuccess.Should().BeTrue();
            (Flag(Api, "B2").Ligado, Flag(Front, "B2").Ligado).Should().Be((false, true));
            _lib["B2"].Estado.Should().Be(EstadoLiberacao.LiberadaEmParte);
            Pedidas().Should().ContainSingle(a => a.ProjetoId == Api);
        }

        [Fact, DisplayName("14: Fatia api + frontend desliga os dois Projetos; a Ação da api espera a do front (o dependente sai primeiro)")]
        public async Task DesligaOsDoisNaOrdemInversa()
        {
            var r = await Desligar("B2");

            r.IsSuccess.Should().BeTrue();
            Pedidas().Should().HaveCount(2);
            var doFront = Pedidas().Single(a => a.ProjetoId == Front);
            var daApi = Pedidas().Single(a => a.ProjetoId == Api);
            doFront.DependeDeAcaoId.Should().BeNull();
            daApi.DependeDeAcaoId.Should().Be(doFront.Id).And.NotBe(0);
            (Flag(Api, "B2").Ligado, Flag(Front, "B2").Ligado).Should().Be((false, false));
            PublicadasAoConsumer().Select(p => p.ChaveIdempotencia).Should().Equal(doFront.ChaveIdempotencia);
        }

        [Fact, DisplayName("15: desligar a Fatia no Projeto de que outro depende, com a mesma Fatia ligada nele: 409 flag.dependente-ligada")]
        public async Task TravaInversa()
        {
            // B3 só tem Fluxo na api; o front (que depende da api) ainda tem o flag de B3 ligado.
            Linha(Front, "B3", true);

            var r = await Desligar("B3");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.dependente-ligada", TipoErro.Conflict));
            r.Errors[0].Message.Should().Contain("B3").And.Contain("front");
            Pedidas().Should().BeEmpty();
            (Flag(Api, "B3").Ligado, Flag(Api, "B3").Estado, _lib["B3"].Estado).Should().Be((true, EstadoDoFlag.Aplicado, EstadoLiberacao.Liberada));
        }

        [Fact, DisplayName("15: dependente com a mesma Fatia desligada não trava")]
        public async Task DependenteDesligadoNaoTrava()
        {
            Linha(Front, "B3", false);

            (await Desligar("B3")).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("15: o Projeto dependente (front) desliga sem trava")]
        public async Task DependenteDesliga()
        {
            (await Desligar("B5")).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("16: Reaplicar grava a Ação AplicarFlags com o estado atual do banco, sem mudar Ligado nem a Fatia")]
        public async Task Reaplica()
        {
            var f = Linha(Api, "B3", true, EstadoDoFlag.Falhou);

            var r = await Reaplicar("b3");

            r.IsSuccess.Should().BeTrue();
            (f.Ligado, f.Estado).Should().Be((true, EstadoDoFlag.Aplicando));
            _lib["B3"].Estado.Should().Be(EstadoLiberacao.Liberada);
            var acao = Pedidas().Should().ContainSingle().Subject;
            (acao.Tipo, acao.ProjetoId, acao.Comentario, acao.FluxoId).Should().Be((TipoAcaoBot.AplicarFlags, Api, (string?)"B3", (long?)30));
            PublicadasAoConsumer().Should().ContainSingle();
            _auditado.Should().ContainSingle().Which.Dados.Verbo.Should().Contain("reaplicou");
        }

        [Fact, DisplayName("16: Reaplicar uma Fatia desligada reaplica Ligado=false (o banco manda)")]
        public async Task ReaplicaDesligada()
        {
            _lib["B3"] = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B3", false, T0);
            var f = Linha(Api, "B3", false, EstadoDoFlag.Falhou);

            (await Reaplicar("B3")).IsSuccess.Should().BeTrue();

            (f.Ligado, f.Estado).Should().Be((false, EstadoDoFlag.Aplicando));
            Pedidas().Should().ContainSingle().Which.Tipo.Should().Be(TipoAcaoBot.AplicarFlags);
            _lib["B3"].Estado.Should().Be(EstadoLiberacao.Aguardando);
        }

        [Fact, DisplayName("16: Reaplicar com o flag aplicando recusa: 409 flag.em-aplicacao")]
        public async Task ReaplicarEmAplicacao()
        {
            Linha(Api, "B3", true, EstadoDoFlag.Aplicando);

            var r = await Reaplicar("B3");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.em-aplicacao", TipoErro.Conflict));
            Pedidas().Should().BeEmpty();
        }

        [Fact, DisplayName("16: Reaplicar Fatia api + frontend: uma Ação por Projeto, a do front depende da da api")]
        public async Task ReaplicaOsDois()
        {
            (await Reaplicar("B2")).IsSuccess.Should().BeTrue();

            var daApi = Pedidas().Single(a => a.ProjetoId == Api);
            var doFront = Pedidas().Single(a => a.ProjetoId == Front);
            (daApi.DependeDeAcaoId, doFront.DependeDeAcaoId).Should().Be(((long?)null, (long?)daApi.Id));
        }

        [Fact, DisplayName("16: Fatia sem estado de flag (nunca liberada) responde 409 flag.sem-estado")]
        public async Task SemEstado()
        {
            _lib["B3"] = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B3", false, T0);
            _flags.RemoveAll(f => f.CodigoFatia == "B3");

            var r = await Reaplicar("B3");

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("flag.sem-estado", TipoErro.Conflict));
        }

        [Fact, DisplayName("16: Fatia em falha-ao-liberar reexecuta a Liberar (tentativa +1) em vez de AplicarFlags")]
        public async Task FalhaAoLiberarReexecuta()
        {
            var l = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B3", false, T0);
            l.Decidir("sub-0", "Outro", T0);
            l.MarcarFalhaAoLiberar();
            _lib["B3"] = l;
            Linha(Api, "B3", true, EstadoDoFlag.Falhou);
            _acoes.ObterPorChaveAsync($"{AppId}:30:liberar:producao:0", Arg.Any<CancellationToken>())
                .Returns(AcaoBotEntity.CriarDeFluxo(AppId, Api, 30, TipoAcaoBot.Liberar, AmbienteDeploy.Producao, 0, 3, T0, "B3").Value);

            var r = await Reaplicar("B3");

            r.IsSuccess.Should().BeTrue();
            l.Estado.Should().Be(EstadoLiberacao.Liberando);
            var acao = Pedidas().Should().ContainSingle().Subject;
            (acao.Tipo, acao.ChaveIdempotencia).Should().Be((TipoAcaoBot.Liberar, $"{AppId}:30:liberar:producao:1"));
        }
    }
}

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
    // E7b.4 (critérios 10 e 11): IControleDeFlags.ExcluirAsync com repositórios falsos.
    // Entrega 20 (aberta pela pessoa 3) com api (10), front (11, depende da api) e a própria Esteira (12): B2 (api + frontend), B3 (só api),
    // B5 (só front), B6 (sem flag), B7 (só a própria Esteira); todas aguardando.
    [Trait("Fatia", "E7b")]
    public class ExcluirE7bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, EntregaId = 20, Api = 10, Front = 11, Esteira = 12;

        private sealed class RelogioFixo : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddDays(3));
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
        private readonly List<FlagDoAmbienteEntity> _flagsAdicionados = [];
        private readonly List<AcaoBotEntity> _acoesAdicionadas = [];
        private readonly List<(object? Depois, DadosDoRegistro Dados)> _auditado = [];
        private long _proximoIdAcao = 500;

        public ExcluirE7bTests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var api = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), Api);
            var front = Id(ProjetoEntity.Criar(AppId, 102, "g/front", "front", Stack.Angular), Front);
            var esteira = Id(ProjetoEntity.Criar(AppId, 103, "g/esteira-api", "esteira", Stack.Dotnet), Esteira);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
            [
                new FluxoDaEntrega(api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B3", true), new FatiaDaEntrega("B6", false)]),
                new FluxoDaEntrega(front, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B5", true)]),
                new FluxoDaEntrega(esteira, true, TipoMudanca.Minor, [new FatiaDaEntrega("B7", true)])
            ], T0).Value, EntregaId);
            DecisaoDaEntrega(T0.AddDays(1)); // a Entrega de origem já teve a decisão da Liberação da E7 (as Fatias aguardando nascem dela)
            Id(_entrega.Fluxos[0], 30);
            Id(_entrega.Fluxos[1], 31);
            Id(_entrega.Fluxos[2], 32);
            foreach (var f in _entrega.Fluxos)
                typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.EntregaId))!.SetValue(f, EntregaId);

            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([api, front, esteira]);
            _projetos.DependenciasDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([DependenciaProjetoEntity.Criar(Front, Api).Value]);

            _liberacoes.ObterAsync(AppId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c => _lib.GetValueOrDefault(c.ArgAt<string>(1)));
            _liberacoes.ObterEntregaAsync(EntregaId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _liberacoes.ObterFlagAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(c => _flags.FirstOrDefault(f => f.ProjetoId == c.ArgAt<long>(0) && f.CodigoFatia == c.ArgAt<string>(1)));
            _liberacoes.When(l => l.AdicionarFlagAsync(Arg.Any<FlagDoAmbienteEntity>(), Arg.Any<CancellationToken>()))
                .Do(c => { _flags.Add(c.ArgAt<FlagDoAmbienteEntity>(0)); _flagsAdicionados.Add(c.ArgAt<FlagDoAmbienteEntity>(0)); });
            _acoes.When(a => a.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>())).Do(c => _acoesAdicionadas.Add(c.ArgAt<AcaoBotEntity>(0)));
            _uow.SaveChangesAsync().Returns(_ =>
            {
                foreach (var a in _acoesAdicionadas.Where(a => a.Id == 0))
                    Id(a, _proximoIdAcao++);
                return 1;
            });
            _auditoria.When(a => a.Registrar(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<AcaoAuditoria>(), Arg.Any<object?>(), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>()))
                .Do(c => _auditado.Add((c.ArgAt<object?>(4), c.ArgAt<DadosDoRegistro>(5))));

            foreach (var codigo in new[] { "B2", "B3", "B5", "B7" })
                _lib[codigo] = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, codigo, semFlag: false, T0);
            _lib["B6"] = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B6", semFlag: true, T0);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static ContextoDaLiberacao Contexto(long pessoa = 4, bool mor = false, string? motivo = null)
            => new(AppId, pessoa, "sub-9", "Beto", mor, motivo);

        private Task<Result> Excluir(string codigo, string? motivo = "Fatia substituída por outra abordagem")
            => new ControleDeFlags(_opcoes, _liberacoes, new RelogioFixo(), _projetos, _acoes, _notas, _uow, _auditoria, _publicador)
                .ExcluirAsync(codigo, motivo, Contexto(), Ct);

        private void DecisaoDaEntrega(DateTime? em)
            => typeof(EntregaEntity).GetProperty(nameof(EntregaEntity.LiberacaoDecididaEm))!.SetValue(_entrega, em);

        [Fact, DisplayName("10: Entrega de origem sem a decisão da Liberação da E7: 409 liberacao.fatia-nao-aguarda, sem gravar")]
        public async Task EntregaSemDecisao()
        {
            DecisaoDaEntrega(null);

            var r = await Excluir("B3");

            r.Errors.Should().ContainSingle(e => e.Code == "liberacao.fatia-nao-aguarda" && e.Type == TipoErro.Conflict
                && e.Message == "A Entrega desta Fatia ainda não teve a decisão da Liberação; decida pela tela da Entrega.");
            _lib["B3"].Estado.Should().Be(EstadoLiberacao.Aguardando);
            _auditado.Should().BeEmpty();
        }

        private FlagDoAmbienteEntity Flag(long projeto, string codigo) => _flags.Single(f => f.ProjetoId == projeto && f.CodigoFatia == codigo);

        private void SemEfeitos()
        {
            _flagsAdicionados.Should().BeEmpty();
            _acoesAdicionadas.Should().BeEmpty();
            _auditado.Should().BeEmpty();
            _lib.Values.Should().OnlyContain(l => !l.LiberadaDepois);
        }

        [Fact, DisplayName("10: Excluir B3 aguardando com flag: excluida com motivo, nome e data; não mexe em flag nem Ação; audita na categoria Liberacao")]
        public async Task Exclui()
        {
            var flag = FlagDoAmbienteEntity.Criar(Api, "B3", false, "sub-0", T0);
            flag.MarcarAplicado(T0);
            _flags.Add(flag);

            var r = await Excluir(" b3 ");

            r.IsSuccess.Should().BeTrue();
            var lib = _lib["B3"];
            (lib.Estado, lib.ExcluidaPorSub, lib.ExcluidaPorNome, lib.MotivoExclusao, lib.ExcluidaEm).Should()
                .Be((EstadoLiberacao.Excluida, "sub-9", "Beto", "Fatia substituída por outra abordagem", T0.AddDays(3)));
            (flag.Ligado, flag.Estado).Should().Be((false, EstadoDoFlag.Aplicado));
            _flagsAdicionados.Should().BeEmpty();
            _acoesAdicionadas.Should().BeEmpty();
            _auditado.Should().ContainSingle(a => a.Dados.Categoria == CategoriaAuditoria.Liberacao && a.Dados.Verbo == "excluiu a Fatia" && a.Dados.ObjetoCodigo == "B3");
        }

        [Fact, DisplayName("11: Fatia inexistente ou fora de aguardando (liberando, liberada): 409 liberacao.fatia-nao-aguarda, sem gravar")]
        public async Task NaoAguarda()
        {
            _lib["B3"].Decidir("sub-0", "Outro", T0).IsSuccess.Should().BeTrue();
            _lib["B2"].LiberarDepois("sub-0", "Outro", T0).IsSuccess.Should().BeTrue();
            _lib["B2"].MarcarLiberada(T0).IsSuccess.Should().BeTrue();

            foreach (var codigo in new[] { "B3", "B2", "B9" })
                (await Excluir(codigo)).Errors.Should().ContainSingle(e => e.Code == "liberacao.fatia-nao-aguarda" && e.Type == TipoErro.Conflict);
            _lib["B3"].Estado.Should().Be(EstadoLiberacao.Liberando);
            _auditado.Should().BeEmpty();
        }

        [Fact, DisplayName("11: Fatia sem flag: 422 liberacao.fatia-invalida")]
        public async Task SemFlag()
        {
            var r = await Excluir("B6");

            r.Errors.Should().ContainSingle(e => e.Code == "liberacao.fatia-invalida" && e.Type == TipoErro.Failure);
            _lib["B6"].Estado.Should().Be(EstadoLiberacao.Liberada);
        }

        [Theory, DisplayName("11: motivo ausente ou fora de 10 a 2000: 400 exclusao.motivo-invalido, sem gravar")]
        [InlineData(null)]
        [InlineData("   ")]
        [InlineData("curto")]
        public async Task MotivoInvalido(string? motivo)
        {
            var r = await Excluir("B3", motivo);

            r.Errors.Should().ContainSingle(e => e.Code == "exclusao.motivo-invalido" && e.Type == TipoErro.Validation);
            _lib["B3"].Estado.Should().Be(EstadoLiberacao.Aguardando);
            _auditado.Should().BeEmpty();
        }

        [Fact, DisplayName("15: flag da Fatia em aplicando: 409 flag.em-aplicacao, sem gravar")]
        public async Task EmAplicacao()
        {
            _flags.Add(FlagDoAmbienteEntity.Criar(Api, "B3", false, "sub-0", T0));

            var r = await Excluir("B3");

            r.Errors.Should().ContainSingle(e => e.Code == "flag.em-aplicacao" && e.Type == TipoErro.Conflict);
            _lib["B3"].Estado.Should().Be(EstadoLiberacao.Aguardando);
            _auditado.Should().BeEmpty();
        }
    }
}

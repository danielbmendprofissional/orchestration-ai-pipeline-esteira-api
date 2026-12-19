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
    // E7b.2 (critérios 3, 6, 7, 8, 9 e 19): IControleDeFlags.LiberarDepoisAsync com repositórios falsos.
    // Entrega 20 (aberta pela pessoa 3) com api (10), front (11, depende da api) e a própria Esteira (12): B2 (api + frontend), B3 (só api),
    // B5 (só front), B6 (sem flag), B7 (só a própria Esteira); todas aguardando.
    [Trait("Fatia", "E7b")]
    public class LiberarDepoisE7bTests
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

        public LiberarDepoisE7bTests()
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

        private void DecisaoDaEntrega(DateTime? em)
            => typeof(EntregaEntity).GetProperty(nameof(EntregaEntity.LiberacaoDecididaEm))!.SetValue(_entrega, em);

        [Fact, DisplayName("3: Entrega de origem sem a decisão da Liberação da E7: 409 liberacao.fatia-nao-aguarda, sem gravar")]
        public async Task EntregaSemDecisao()
        {
            DecisaoDaEntrega(null);

            var r = await LiberarDepois("B2");

            r.Errors.Should().ContainSingle(e => e.Code == "liberacao.fatia-nao-aguarda" && e.Type == TipoErro.Conflict
                && e.Message == "A Entrega desta Fatia ainda não teve a decisão da Liberação; decida pela tela da Entrega.");
            SemEfeitos();
            _lib["B2"].Estado.Should().Be(EstadoLiberacao.Aguardando);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static ContextoDaLiberacao Contexto(long pessoa = 4, bool mor = false, string? motivo = null)
            => new(AppId, pessoa, "sub-9", "Beto", mor, motivo);

        private Task<Result> LiberarDepois(string codigo, ContextoDaLiberacao? contexto = null)
            => new ControleDeFlags(_opcoes, _liberacoes, new RelogioFixo(), _projetos, _acoes, _notas, _uow, _auditoria, _publicador)
                .LiberarDepoisAsync(codigo, contexto ?? Contexto(), Ct);

        private FlagDoAmbienteEntity Flag(long projeto, string codigo) => _flags.Single(f => f.ProjetoId == projeto && f.CodigoFatia == codigo);

        private void SemEfeitos()
        {
            _flagsAdicionados.Should().BeEmpty();
            _acoesAdicionadas.Should().BeEmpty();
            _auditado.Should().BeEmpty();
            _lib.Values.Should().OnlyContain(l => !l.LiberadaDepois);
        }

        [Fact, DisplayName("3: Liberar depois B2 liga o flag e aplicando na api e no front, vai a liberando com LiberadaDepois, e grava AplicarFlags (front espera a api)")]
        public async Task LiberaDepois()
        {
            var r = await LiberarDepois("B2");

            r.IsSuccess.Should().BeTrue();
            foreach (var p in new[] { Api, Front })
                (Flag(p, "B2").Ligado, Flag(p, "B2").Estado).Should().Be((true, EstadoDoFlag.Aplicando));
            var lib = _lib["B2"];
            (lib.Estado, lib.LiberadaDepois, lib.DecididaPorSub, lib.DecididaPorNome, lib.Autoaprovacao).Should().Be((EstadoLiberacao.Liberando, true, "sub-9", "Beto", false));
            _acoesAdicionadas.Should().HaveCount(2).And.OnlyContain(a => a.Tipo == TipoAcaoBot.AplicarFlags);
            var daApi = _acoesAdicionadas.Single(a => a.ProjetoId == Api);
            var doFront = _acoesAdicionadas.Single(a => a.ProjetoId == Front);
            daApi.DependeDeAcaoId.Should().BeNull();
            doFront.DependeDeAcaoId.Should().Be(daApi.Id);
            await _publicador.Received(1).Publish(Arg.Any<AcaoBotPedida>(), Arg.Any<CancellationToken>());
            _entrega.Situacao.Should().Be(SituacaoEntrega.Aberta);
            _auditado.Should().ContainSingle(a => a.Dados.Categoria == CategoriaAuditoria.Liberacao && a.Dados.Verbo!.Contains("depois"));
        }

        [Fact, DisplayName("6: Fatia que não está aguardando (ou não existe): 409 liberacao.fatia-nao-aguarda, sem gravar")]
        public async Task NaoAguarda()
        {
            _lib["B3"].Decidir("sub-0", "Outro", T0).IsSuccess.Should().BeTrue();

            var liberando = await LiberarDepois("B3");
            var inexistente = await LiberarDepois("B9");

            foreach (var r in new[] { liberando, inexistente })
                r.Errors.Should().ContainSingle(e => e.Code == "liberacao.fatia-nao-aguarda" && e.Type == TipoErro.Conflict);
            _flagsAdicionados.Should().BeEmpty();
            _acoesAdicionadas.Should().BeEmpty();
            _lib["B3"].LiberadaDepois.Should().BeFalse();
        }

        [Fact, DisplayName("6: Fatia sem flag: 422 liberacao.fatia-invalida, sem gravar")]
        public async Task SemFlag()
        {
            var r = await LiberarDepois("B6");

            r.Errors.Should().ContainSingle(e => e.Code == "liberacao.fatia-invalida" && e.Type == TipoErro.Failure);
            SemEfeitos();
        }

        [Fact, DisplayName("7: o front depende da api e a Fatia não está liberada na api: 409 flag.dependencia-nao-liberada, sem gravar")]
        public async Task TravaDeDependencia()
        {
            // Só trava onde há linha de flag no Projeto de que depende (sem linha, a Fatia não tem Fluxo ali): a api tem B5 desligada.
            var api = FlagDoAmbienteEntity.Criar(Api, "B5", false, "sub-0", T0);
            api.MarcarAplicado(T0);
            _flags.Add(api);
            var r = await LiberarDepois("B5");

            r.Errors.Should().ContainSingle(e => e.Code == "flag.dependencia-nao-liberada" && e.Type == TipoErro.Conflict);
            SemEfeitos();
        }

        [Fact, DisplayName("7: a Fatia já liberada na api deixa o front seguir")]
        public async Task DependenciaJaLiberada()
        {
            var api = FlagDoAmbienteEntity.Criar(Api, "B5", true, "sub-0", T0);
            api.MarcarAplicado(T0);
            _flags.Add(api);

            var r = await LiberarDepois("B5");

            r.IsSuccess.Should().BeTrue();
            _acoesAdicionadas.Should().ContainSingle(a => a.ProjetoId == Front && a.Tipo == TipoAcaoBot.AplicarFlags);
        }

        [Fact, DisplayName("8: quem abriu a Entrega de origem não libera: 403 aprovacao.quem-abriu-nao-decide")]
        public async Task QuemAbriuNaoLibera()
        {
            var r = await LiberarDepois("B3", Contexto(pessoa: 3));

            r.Errors.Should().ContainSingle(e => e.Code == "aprovacao.quem-abriu-nao-decide" && e.Type == TipoErro.Forbidden);
            SemEfeitos();
        }

        [Theory, DisplayName("8: o MOR que abriu a Entrega exige motivo de 10 a 2000 caracteres")]
        [InlineData(null)]
        [InlineData("curto")]
        public async Task MorSemMotivo(string? motivo)
        {
            var r = await LiberarDepois("B3", Contexto(pessoa: 3, mor: true, motivo: motivo));

            r.Errors.Should().ContainSingle(e => e.Code == "liberacao.motivo-invalido");
            SemEfeitos();
        }

        [Fact, DisplayName("8: o MOR que abriu a Entrega libera com autoaprovação e motivo, registrados na Fatia e na auditoria")]
        public async Task MorAutoaprova()
        {
            var r = await LiberarDepois("B3", Contexto(pessoa: 3, mor: true, motivo: "Correção urgente liberada pelo MOR"));

            r.IsSuccess.Should().BeTrue();
            (_lib["B3"].Autoaprovacao, _lib["B3"].MotivoAutoaprovacao).Should().Be((true, "Correção urgente liberada pelo MOR"));
            _auditado.Should().ContainSingle(a => a.Depois!.ToString()!.Contains("Correção urgente"));
        }

        [Fact, DisplayName("9: flag da Fatia aplicando: 409 flag.em-aplicacao, sem gravar")]
        public async Task EmAplicacao()
        {
            _flags.Add(FlagDoAmbienteEntity.Criar(Api, "B3", false, "sub-0", T0));

            var r = await LiberarDepois("B3");

            r.Errors.Should().ContainSingle(e => e.Code == "flag.em-aplicacao" && e.Type == TipoErro.Conflict);
            _acoesAdicionadas.Should().BeEmpty();
            _lib["B3"].LiberadaDepois.Should().BeFalse();
        }

        [Fact, DisplayName("19: Fatia só do Projeto da própria Esteira fica liberada na chamada, sem flag e sem Ação")]
        public async Task SoDaEsteira()
        {
            var r = await LiberarDepois("B7");

            r.IsSuccess.Should().BeTrue();
            (_lib["B7"].Estado, _lib["B7"].LiberadaDepois).Should().Be((EstadoLiberacao.Liberada, true));
            _flagsAdicionados.Should().BeEmpty();
            _acoesAdicionadas.Should().BeEmpty();
            await _publicador.DidNotReceive().Publish(Arg.Any<AcaoBotPedida>(), Arg.Any<CancellationToken>());
        }
    }
}

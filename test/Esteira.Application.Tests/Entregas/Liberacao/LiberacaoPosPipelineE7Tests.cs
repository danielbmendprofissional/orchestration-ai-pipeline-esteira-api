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
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E7.3 (critérios 9, 11, 12 e 13): o fim da pipeline `liberacao` (webhook) e a Reexecução da Liberação. Repositórios falsos.
    // Entrega com api (10) e front (11, depende da api): B2 (api + front) e B3 (só api), já decididas (liberando, flags aplicando);
    // Ação Liberar da api (id 500, executando, "B2,B3") e a do front (id 501, pedida, depende da 500, "B2").
    [Trait("Fatia", "E7")]
    public class LiberacaoPosPipelineE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, EntregaId = 20, Api = 10, Front = 11;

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
        private readonly Dictionary<(long, string), FlagDoAmbienteEntity> _flags = [];
        private readonly Dictionary<string, AcaoBotEntity> _acoesPorChave = [];
        private readonly List<AcaoBotEntity> _acoesAdicionadas = [];
        private readonly List<(string Entidade, DadosDoRegistro Dados)> _auditado = [];
        private readonly AcaoBotEntity _acaoApi, _acaoFront;
        private long _proximoIdAcao = 700;

        public LiberacaoPosPipelineE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var api = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), Api);
            var front = Id(ProjetoEntity.Criar(AppId, 102, "g/front", "front", Stack.Angular), Front);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
            [
                new FluxoDaEntrega(api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B3", true)]),
                new FluxoDaEntrega(front, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])
            ], T0).Value, EntregaId);
            Id(_entrega.Fluxos[0], 30);
            Id(_entrega.Fluxos[1], 31);
            foreach (var f in _entrega.Fluxos)
            {
                typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.EntregaId))!.SetValue(f, EntregaId);
                f.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0);
                f.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1));
            }

            _opcoes.E7Ligada.Returns(true);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([api, front]);
            _projetos.DependenciasDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([DependenciaProjetoEntity.Criar(Front, Api).Value]);

            _entrega.RegistrarDecisaoDeLiberacao("sub-9", T0.AddMinutes(5)).IsSuccess.Should().BeTrue();
            foreach (var codigo in new[] { "B2", "B3" })
            {
                var l = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, codigo, false, T0);
                l.Decidir("sub-9", "Beto", T0.AddMinutes(5));
                _lib[codigo] = l;
            }
            foreach (var (p, c) in new[] { (Api, "B2"), (Api, "B3"), (Front, "B2") })
                _flags[(p, c)] = FlagDoAmbienteEntity.Criar(p, c, true, "sub-9", T0.AddMinutes(5));

            _acaoApi = Id(AcaoBotEntity.CriarDeFluxo(AppId, Api, 30, TipoAcaoBot.Liberar, AmbienteDeploy.Producao, 0, 3, T0, "B2,B3").Value, 500);
            _acaoApi.Iniciar(T0);
            _acaoApi.RegistrarPipeline(9601);
            _acaoFront = Id(AcaoBotEntity.CriarDeFluxo(AppId, Front, 31, TipoAcaoBot.Liberar, AmbienteDeploy.Producao, 0, 3, T0, "B2", dependeDeAcaoId: 500).Value, 501);
            _acoesPorChave[_acaoApi.ChaveIdempotencia] = _acaoApi;
            _acoesPorChave[_acaoFront.ChaveIdempotencia] = _acaoFront;

            _liberacoes.ObterEntregaDoFluxoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_entrega);
            _liberacoes.ObterEntregaAsync(EntregaId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _liberacoes.ObterAsync(AppId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c => _lib.GetValueOrDefault(c.ArgAt<string>(1)));
            _liberacoes.ListarDaEntregaAsync(EntregaId, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<LiberacaoDaFatiaEntity>)[.. _lib.Values]);
            _liberacoes.ObterFlagAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c => _flags.GetValueOrDefault((c.ArgAt<long>(0), c.ArgAt<string>(1))));
            _acoes.ListarDependentesAsync(500, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<AcaoBotEntity>)[_acaoFront]);
            _acoes.ObterPorChaveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c => _acoesPorChave.GetValueOrDefault(c.ArgAt<string>(0)));
            _acoes.When(a => a.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>())).Do(c =>
            {
                var a = c.ArgAt<AcaoBotEntity>(0);
                _acoesAdicionadas.Add(a);
                _acoesPorChave[a.ChaveIdempotencia] = a;
            });
            _uow.SaveChangesAsync().Returns(_ =>
            {
                foreach (var a in _acoesAdicionadas.Where(a => a.Id == 0))
                    Id(a, _proximoIdAcao++);
                return 1;
            });
            _auditoria.When(a => a.Registrar(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<AcaoAuditoria>(), Arg.Any<object?>(), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>()))
                .Do(c => _auditado.Add((c.ArgAt<string>(0), c.ArgAt<DadosDoRegistro>(5))));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private ControleDeFlags Controle()
            => new(_opcoes, _liberacoes, new Relogio(), _projetos, _acoes, _notas, _uow, _auditoria, _publicador);

        private static ContextoDaLiberacao Contexto() => new(AppId, 3, "sub-9", "Beto", false);

        private List<string> Pedidas()
            => [.. _publicador.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IPublishEndpoint.Publish) && c.GetArguments()[0] is AcaoBotPedida { Tipo: not "ler-flags" })
                .Select(c => ((AcaoBotPedida)c.GetArguments()[0]!).ChaveIdempotencia)];

        private async Task ApiTerminou(bool sucesso)
            => (await Controle().AoFimDaPipelineAsync(_acaoApi, sucesso, Ct)).IsSuccess.Should().BeTrue();

        [Fact, DisplayName("E7: falha da api cancela também a Ação que espera pela do front (cadeia transitiva) e marca o flag dela como falhou")]
        public async Task FalhaCancelaACadeia()
        {
            var acaoB3 = Id(AcaoBotEntity.CriarDeFluxo(AppId, 12, 32, TipoAcaoBot.Liberar, AmbienteDeploy.Producao, 0, 3, T0, "B3", dependeDeAcaoId: 501).Value, 502);
            _flags[(12, "B3")] = FlagDoAmbienteEntity.Criar(12, "B3", true, "sub-9", T0.AddMinutes(5));
            _acoes.ListarDependentesAsync(501, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<AcaoBotEntity>)[acaoB3]);

            await ApiTerminou(false);

            _acaoFront.Estado.Should().Be(EstadoAcaoBot.Cancelada);
            acaoB3.Estado.Should().Be(EstadoAcaoBot.Cancelada);
            _flags[(12, "B3")].Estado.Should().Be(EstadoDoFlag.Falhou);
        }

        [Theory, DisplayName("E7: Entrega do Fluxo não encontrada: os flags da Ação são resolvidos mesmo assim (não ficam aplicando para sempre)")]
        [InlineData(true, EstadoDoFlag.Aplicado)]
        [InlineData(false, EstadoDoFlag.Falhou)]
        public async Task EntregaSumidaResolveFlag(bool sucesso, EstadoDoFlag esperado)
        {
            _liberacoes.ObterEntregaDoFluxoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns((EntregaEntity?)null);

            await ApiTerminou(sucesso);

            _flags[(Api, "B2")].Estado.Should().Be(esperado);
            _flags[(Api, "B3")].Estado.Should().Be(esperado);
        }

        [Fact, DisplayName("E7 review: Entrega sumida e falha da api: a Ação dependente é cancelada e o flag dela marcado como falhou")]
        public async Task EntregaSumidaFalhaCancelaDependente()
        {
            _liberacoes.ObterEntregaDoFluxoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns((EntregaEntity?)null);

            await ApiTerminou(false);

            _acaoFront.Estado.Should().Be(EstadoAcaoBot.Cancelada);
            _flags[(Front, "B2")].Estado.Should().Be(EstadoDoFlag.Falhou);
        }

        [Fact, DisplayName("E7 review: Entrega sumida e sucesso da api: a Ação dependente é pedida ao consumer")]
        public async Task EntregaSumidaSucessoPublicaDependente()
        {
            _liberacoes.ObterEntregaDoFluxoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns((EntregaEntity?)null);

            await ApiTerminou(true);

            Pedidas().Should().Equal(_acaoFront.ChaveIdempotencia);
        }

        [Fact, DisplayName("11: pipeline da api success: flags aplicados, B3 (só api) liberada, B2 segue liberando e a Ação do front é pedida ao consumer")]
        public async Task SucessoDaApi()
        {
            await ApiTerminou(true);

            _flags[(Api, "B2")].Estado.Should().Be(EstadoDoFlag.Aplicado);
            _flags[(Api, "B3")].Estado.Should().Be(EstadoDoFlag.Aplicado);
            _flags[(Front, "B2")].Estado.Should().Be(EstadoDoFlag.Aplicando);
            _lib["B3"].Estado.Should().Be(EstadoLiberacao.Liberada);
            _lib["B2"].Estado.Should().Be(EstadoLiberacao.Liberando, "o front ainda não aplicou");
            _entrega.Situacao.Should().Be(SituacaoEntrega.Aberta);
            Pedidas().Should().Equal(_acaoFront.ChaveIdempotencia);
        }

        [Fact, DisplayName("11: pipeline do front success depois da api: B2 liberada, nenhuma selecionada liberando, Entrega concluida e encerrada")]
        public async Task SucessoDoFrontConcluiAEntrega()
        {
            await ApiTerminou(true);
            _acaoFront.IniciarAposDependencia(_acaoApi.Confirmar(T0.AddMinutes(9)).IsSuccess ? _acaoApi : null, T0.AddMinutes(9)).IsSuccess.Should().BeTrue();
            _acaoFront.RegistrarPipeline(9602);

            var r = await Controle().AoFimDaPipelineAsync(_acaoFront, true, Ct);

            r.IsSuccess.Should().BeTrue();
            _flags[(Front, "B2")].Estado.Should().Be(EstadoDoFlag.Aplicado);
            _lib["B2"].Estado.Should().Be(EstadoLiberacao.Liberada);
            _entrega.Situacao.Should().Be(SituacaoEntrega.Encerrada);
            _entrega.EstadoComLiberacao([EstadoLiberacao.Liberada, EstadoLiberacao.Liberada]).Estado.Should().Be(EstadoEntrega.Concluida);
        }

        [Fact, DisplayName("11: reentrega do fim da pipeline é idempotente: nada muda, nenhuma segunda Ação é pedida além da primeira")]
        public async Task ReentregaIdempotente()
        {
            await ApiTerminou(true);

            var r = await Controle().AoFimDaPipelineAsync(_acaoApi, true, Ct);

            r.IsSuccess.Should().BeTrue();
            _lib["B3"].Estado.Should().Be(EstadoLiberacao.Liberada);
            _flags[(Api, "B2")].Estado.Should().Be(EstadoDoFlag.Aplicado);
        }

        [Fact, DisplayName("12: pipeline da api failed: flags falhou com Ligado=true, Fatias falha-ao-liberar, Ação do front cancelada, Entrega bloqueada-ou-falha, nada restaurado")]
        public async Task FalhaDaApi()
        {
            await ApiTerminou(false);

            _flags[(Api, "B2")].Estado.Should().Be(EstadoDoFlag.Falhou);
            _flags[(Api, "B3")].Estado.Should().Be(EstadoDoFlag.Falhou);
            _flags.Values.Should().OnlyContain(f => f.Ligado, "o banco guarda a intenção; nada é restaurado sozinho");
            _flags[(Front, "B2")].Estado.Should().Be(EstadoDoFlag.Falhou, "a Ação do front nunca vai rodar");
            _acaoFront.Estado.Should().Be(EstadoAcaoBot.Cancelada);
            _lib["B2"].Estado.Should().Be(EstadoLiberacao.FalhaAoLiberar);
            _lib["B3"].Estado.Should().Be(EstadoLiberacao.FalhaAoLiberar);
            _entrega.Situacao.Should().Be(SituacaoEntrega.Aberta);
            _entrega.EstadoComLiberacao([EstadoLiberacao.FalhaAoLiberar, EstadoLiberacao.FalhaAoLiberar]).Estado.Should().Be(EstadoEntrega.BloqueadaOuFalha);
            Pedidas().Should().BeEmpty();
        }

        [Fact, DisplayName("11/12: o fim da pipeline é auditado na categoria Liberação, na mesma transação")]
        public async Task Audita()
        {
            await ApiTerminou(true);

            _auditado.Should().NotBeEmpty().And.OnlyContain(a => a.Dados.Categoria == CategoriaAuditoria.Liberacao && a.Dados.AplicacaoId == AppId);
        }

        [Fact, DisplayName("11: Ação que não é Liberar não é tratada aqui (E7.4): sucesso sem mudar nada")]
        public async Task OutroTipoNaoMuda()
        {
            var outra = Id(AcaoBotEntity.CriarDeFluxo(AppId, Api, 30, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, 0, 3, T0).Value, 900);

            var r = await Controle().AoFimDaPipelineAsync(outra, true, Ct);

            r.IsSuccess.Should().BeTrue();
            _flags.Values.Should().OnlyContain(f => f.Estado == EstadoDoFlag.Aplicando);
        }

        // ---- Reexecutar (critério 13) ----

        private async Task FalhouTudo()
        {
            await ApiTerminou(false);
            _acaoApi.Falhar("acao-bot.pipeline-falhou", T0.AddMinutes(8));
            _auditado.Clear();
        }

        [Fact, DisplayName("13: Reexecutar Fatia falha-ao-liberar grava nova Ação Liberar (tentativa +1) por Projeto, a do front dependente da da api, e volta a Fatia a liberando")]
        public async Task Reexecuta()
        {
            await FalhouTudo();

            var r = await Controle().ReexecutarLiberacaoAsync(_entrega, "B2", Contexto(), Ct);

            r.IsSuccess.Should().BeTrue();
            _lib["B2"].Estado.Should().Be(EstadoLiberacao.Liberando);
            _lib["B3"].Estado.Should().Be(EstadoLiberacao.FalhaAoLiberar, "só a Fatia escolhida");
            _acoesAdicionadas.Should().HaveCount(2);
            var daApi = _acoesAdicionadas.Single(a => a.ProjetoId == Api);
            var doFront = _acoesAdicionadas.Single(a => a.ProjetoId == Front);
            daApi.ChaveIdempotencia.Should().Be($"{AppId}:30:liberar:producao:1");
            doFront.ChaveIdempotencia.Should().Be($"{AppId}:31:liberar:producao:1");
            (daApi.Comentario, doFront.Comentario, daApi.DependeDeAcaoId).Should().Be(("B2", "B2", (long?)null));
            doFront.DependeDeAcaoId.Should().Be(daApi.Id).And.NotBe(0);
            _flags[(Api, "B2")].Estado.Should().Be(EstadoDoFlag.Aplicando);
            _flags[(Front, "B2")].Estado.Should().Be(EstadoDoFlag.Aplicando);
            _flags.Values.Should().OnlyContain(f => f.Ligado);
            Pedidas().Should().Equal(daApi.ChaveIdempotencia);
            _auditado.Should().ContainSingle().Which.Dados.Categoria.Should().Be(CategoriaAuditoria.Liberacao);
        }

        [Fact, DisplayName("13: Projeto que já aplicou a Fatia não é refeito: só o que falhou ganha nova Ação, sem dependência")]
        public async Task ReexecutaSoOQueFalhou()
        {
            await ApiTerminou(true);
            _acaoApi.Confirmar(T0.AddMinutes(8));
            _acaoFront.IniciarAposDependencia(_acaoApi, T0.AddMinutes(9));
            _acaoFront.RegistrarPipeline(9602);
            (await Controle().AoFimDaPipelineAsync(_acaoFront, false, Ct)).IsSuccess.Should().BeTrue();
            _lib["B2"].Estado.Should().Be(EstadoLiberacao.FalhaAoLiberar);
            _publicador.ClearReceivedCalls();

            var r = await Controle().ReexecutarLiberacaoAsync(_entrega, "B2", Contexto(), Ct);

            r.IsSuccess.Should().BeTrue();
            var nova = _acoesAdicionadas.Where(a => a.Tipo != TipoAcaoBot.LerFlags).Should().ContainSingle().Subject;
            (nova.ProjetoId, nova.DependeDeAcaoId, nova.ChaveIdempotencia).Should().Be((Front, (long?)null, $"{AppId}:31:liberar:producao:1"));
            _flags[(Api, "B2")].Estado.Should().Be(EstadoDoFlag.Aplicado);
            Pedidas().Should().Equal(nova.ChaveIdempotencia);
        }

        [Fact, DisplayName("E7.4 review C1: Reexecutar sem Projeto pendente libera a Fatia e reavalia a Entrega (encerra, Concluida)")]
        public async Task ReexecutaSemPendenteReavaliaAEntrega()
        {
            _lib["B2"].MarcarLiberada(T0).IsSuccess.Should().BeTrue();
            _lib["B3"].MarcarFalhaAoLiberar().IsSuccess.Should().BeTrue();
            _flags[(Api, "B3")].MarcarAplicado(T0).IsSuccess.Should().BeTrue();

            var r = await Controle().ReexecutarLiberacaoAsync(_entrega, "B3", Contexto(), Ct);

            r.IsSuccess.Should().BeTrue();
            _lib["B3"].Estado.Should().Be(EstadoLiberacao.Liberada);
            _acoesAdicionadas.Should().BeEmpty();
            _entrega.Situacao.Should().Be(SituacaoEntrega.Encerrada);
        }

        [Theory, DisplayName("13: Fatia fora de falha-ao-liberar (liberando, liberada, aguardando) ou de outra Entrega: 409 liberacao.reexecucao-invalida, nada gravado")]
        [InlineData("liberando")]
        [InlineData("liberada")]
        [InlineData("aguardando")]
        [InlineData("outra-entrega")]
        [InlineData("inexistente")]
        public async Task ReexecucaoInvalida(string situacao)
        {
            switch (situacao)
            {
                case "liberada": _lib["B3"].MarcarLiberada(T0).IsSuccess.Should().BeTrue(); break;
                case "aguardando": _lib["B3"] = LiberacaoDaFatiaEntity.Criar(AppId, EntregaId, "B3", false, T0); break;
                case "outra-entrega": _lib["B3"] = LiberacaoDaFatiaEntity.Criar(AppId, 99, "B3", false, T0); break;
                case "inexistente": _lib.Remove("B3"); break;
            }

            var r = await Controle().ReexecutarLiberacaoAsync(_entrega, "B3", Contexto(), Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("liberacao.reexecucao-invalida", TipoErro.Conflict));
            _acoesAdicionadas.Should().BeEmpty();
            _auditado.Should().BeEmpty();
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddMinutes(30));
        }
    }
}

using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Esteira.Application.Tests.Entregas
{
    // E4.5 (critério 15): Reexecutar uma Etapa falhou. O orquestrador grava a Ação `reexecutar` (tentativa + 1) e mantém a ocupação;
    // o handler decide o papel (Aprovador técnico em qa/hml, Publicador em prd, MOR em todas) e roda tudo numa transação.
    [Trait("Fatia", "E4")]
    public class ReexecutarEtapaE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ProjetoId = 10;
        private static readonly ContextoDaOrquestracao Contexto = new(AppId, PessoaId);

        private sealed class RelogioFixo(DateTime utc) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
        }

        private sealed class OpcoesFalsas(bool ligada) : IOpcoesDaOrquestracao
        {
            public bool E4Ligada { get; } = ligada;
        }

        private readonly IOcupacaoAmbienteRepositorio _ocupacoes = Substitute.For<IOcupacaoAmbienteRepositorio>();
        private readonly IFilaAmbienteRepositorio _fila = Substitute.For<IFilaAmbienteRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IOrquestradorDoFluxo _falso = Substitute.For<IOrquestradorDoFluxo>();
        private readonly List<AcaoBotEntity> _pedidas = [];
        private readonly List<string> _ordem = [];
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public ReexecutarEtapaE4Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);

            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => _pedidas.Add(a)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _usuario.Id.Returns("sub-bia");
            _pessoas.ObterPorSubAsync("sub-bia", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-bia", "Fulana", "f@x.com", T0), PessoaId));
            _falso.Ativo.Returns(true);
            _falso.ReexecutarAsync(Arg.Any<ContextoDaOrquestracao>(), Arg.Any<FluxoEntity>(), Arg.Any<EtapaFluxoEntity>(), Arg.Any<CancellationToken>())
                .Returns(_ => { _ordem.Add("orquestrador"); return Task.FromResult(Result.Sucesso()); });
            _uow.BeginTransactionAsync().Returns(_ => { _ordem.Add("begin"); return Task.CompletedTask; });
            _uow.SaveChangesAsync().Returns(_ => { _ordem.Add("save"); return Task.FromResult(1); });
            _uow.CommitAsync().Returns(_ => { _ordem.Add("commit"); return Task.CompletedTask; });
            _uow.RollbackAsync().Returns(_ => { _ordem.Add("rollback"); return Task.CompletedTask; });
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private OrquestradorDoFluxo Orquestrador(bool ligada = true)
            => new(new OpcoesFalsas(ligada), _ocupacoes, _fila, _acoes, _entregas, _projetos, _uow, _auditoria, _publicador, new RelogioFixo(T0.AddHours(2)));

        private void Falhou(EtapaDoFluxo etapa)
        {
            var e = _fluxo.Etapa(etapa);
            e.IniciarExecucao(1, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            e.AplicarStatusDaPipeline("failed", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            e.Estado.Should().Be(EstadoEtapa.Falhou);
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private ReexecutarEtapaHandler Handler() => new(_entregas, _autorizacao, _pessoas, _falso, _uow, _usuario);

        [Fact, DisplayName("15: Reexecutar a prd falhou grava a Ação reexecutar (tentativa 1), sobe a tentativa da Etapa e mantém a ocupação")]
        public async Task ReexecutaMantendoOcupacao()
        {
            Falhou(EtapaDoFluxo.Prd);
            var etapa = _fluxo.Etapa(EtapaDoFluxo.Prd);

            var r = await Orquestrador().ReexecutarAsync(Contexto, _fluxo, etapa, Ct);

            r.IsSuccess.Should().BeTrue();
            etapa.TentativasDeDisparo.Should().Be(1);
            etapa.Estado.Should().Be(EstadoEtapa.Falhou);  // quem leva a executando é o esteira-abrir da nova pipeline
            var acao = _pedidas.Should().ContainSingle().Subject;
            (acao.Tipo, acao.Ambiente, acao.FluxoId, acao.AplicacaoId, acao.PedidaPorPessoaId)
                .Should().Be((TipoAcaoBot.Reexecutar, AmbienteDeploy.Producao, (long?)_fluxo.Id, AppId, PessoaId));
            acao.ChaveIdempotencia.Should().Be($"{AppId}:{_fluxo.Id}:reexecutar:producao:1");
            await _publicador.Received(1).Publish(
                Arg.Is<AcaoBotPedida>(m => m.AcaoId == acao.PublicId && m.Tipo == "reexecutar" && m.ChaveIdempotencia == acao.ChaveIdempotencia),
                Arg.Any<CancellationToken>());
            await _ocupacoes.DidNotReceiveWithAnyArgs().LiberarAsync(default, default, default, default);
            await _ocupacoes.DidNotReceiveWithAnyArgs().ReservarAsync(default, default, default, default, default);
        }

        [Theory, DisplayName("15: o Ambiente da Ação segue a Etapa (qa, hml)")]
        [InlineData(EtapaDoFluxo.Qa, AmbienteDeploy.Qa, "qa")]
        [InlineData(EtapaDoFluxo.Hml, AmbienteDeploy.Hml, "hml")]
        public async Task AmbienteSegueAEtapa(EtapaDoFluxo etapa, AmbienteDeploy ambiente, string nome)
        {
            Falhou(etapa);

            (await Orquestrador().ReexecutarAsync(Contexto, _fluxo, _fluxo.Etapa(etapa), Ct)).IsSuccess.Should().BeTrue();

            var acao = _pedidas.Should().ContainSingle().Subject;
            acao.Ambiente.Should().Be(ambiente);
            acao.ChaveIdempotencia.Should().Be($"{AppId}:{_fluxo.Id}:reexecutar:{nome}:1");
        }

        [Fact, DisplayName("15: Reexecutar de novo (a nova pipeline falhou outra vez) usa a tentativa 2 na chave")]
        public async Task SegundaTentativa()
        {
            Falhou(EtapaDoFluxo.Hml);
            var etapa = _fluxo.Etapa(EtapaDoFluxo.Hml);
            await Orquestrador().ReexecutarAsync(Contexto, _fluxo, etapa, Ct);

            (await Orquestrador().ReexecutarAsync(Contexto, _fluxo, etapa, Ct)).IsSuccess.Should().BeTrue();

            _pedidas.Select(a => a.ChaveIdempotencia).Should().Equal($"{AppId}:{_fluxo.Id}:reexecutar:hml:1", $"{AppId}:{_fluxo.Id}:reexecutar:hml:2");
        }

        [Theory, DisplayName("E4 review r2: segunda chamada enquanto a Ação reexecutar da tentativa está Pedida/Executando é 409 etapa.reexecucao-invalida (sem segundo deploy)")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ReexecucaoEmCurso_SegundaChamadaRecusada(bool executando)
        {
            Falhou(EtapaDoFluxo.Hml);
            var etapa = _fluxo.Etapa(EtapaDoFluxo.Hml);
            await Orquestrador().ReexecutarAsync(Contexto, _fluxo, etapa, Ct);
            var primeira = _pedidas.Should().ContainSingle().Subject;
            if (executando)
                primeira.Iniciar(T0.AddHours(2)).IsSuccess.Should().BeTrue();
            _acoes.ObterPorChaveAsync(primeira.ChaveIdempotencia, Arg.Any<CancellationToken>()).Returns(primeira);

            var r = await Orquestrador().ReexecutarAsync(Contexto, _fluxo, etapa, Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("etapa.reexecucao-invalida");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            _pedidas.Should().ContainSingle();
            etapa.TentativasDeDisparo.Should().Be(1);
        }

        [Fact, DisplayName("E4 review r2: Ação reexecutar já concluída (Confirmada) não bloqueia a próxima tentativa")]
        public async Task ReexecucaoConcluida_NaoBloqueia()
        {
            Falhou(EtapaDoFluxo.Hml);
            var etapa = _fluxo.Etapa(EtapaDoFluxo.Hml);
            await Orquestrador().ReexecutarAsync(Contexto, _fluxo, etapa, Ct);
            var primeira = _pedidas.Single();
            primeira.Iniciar(T0.AddHours(2)).IsSuccess.Should().BeTrue();
            primeira.Confirmar(T0.AddHours(2)).IsSuccess.Should().BeTrue();
            _acoes.ObterPorChaveAsync(primeira.ChaveIdempotencia, Arg.Any<CancellationToken>()).Returns(primeira);

            (await Orquestrador().ReexecutarAsync(Contexto, _fluxo, etapa, Ct)).IsSuccess.Should().BeTrue();

            etapa.TentativasDeDisparo.Should().Be(2);
        }
        [Theory, DisplayName("E4 review r5: Ação Confirmada com a pipeline nova ainda não reportada na Etapa (esteira-abrir não chegou) segue em curso; depois que a nova pipeline falha, libera")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ConfirmadaSemEsteiraAbrir_SegueEmCurso(bool novaPipelineJaFalhou)
        {
            Falhou(EtapaDoFluxo.Hml);
            var etapa = _fluxo.Etapa(EtapaDoFluxo.Hml);
            await Orquestrador().ReexecutarAsync(Contexto, _fluxo, etapa, Ct);
            var primeira = _pedidas.Single();
            primeira.Iniciar(T0.AddHours(2)).IsSuccess.Should().BeTrue();
            primeira.RegistrarPipeline(777);
            primeira.Confirmar(T0.AddHours(2)).IsSuccess.Should().BeTrue();
            _acoes.ObterPorChaveAsync(primeira.ChaveIdempotencia, Arg.Any<CancellationToken>()).Returns(primeira);
            if (novaPipelineJaFalhou)
            {
                etapa.IniciarExecucao(777, T0.AddHours(3)).IsSuccess.Should().BeTrue();
                etapa.AplicarStatusDaPipeline("failed", T0.AddHours(4)).IsSuccess.Should().BeTrue();
            }

            var r = await Orquestrador().ReexecutarAsync(Contexto, _fluxo, etapa, Ct);

            r.IsSuccess.Should().Be(novaPipelineJaFalhou);
            _pedidas.Should().HaveCount(novaPipelineJaFalhou ? 2 : 1);
        }


        [Fact, DisplayName("15: Etapa que não falhou recebe 409 etapa.reexecucao-invalida e nada é gravado")]
        public async Task EtapaQueNaoFalhou()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(1, T0.AddMinutes(1));

            var r = await Orquestrador().ReexecutarAsync(Contexto, _fluxo, _fluxo.Etapa(EtapaDoFluxo.Qa), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("etapa.reexecucao-invalida");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            _pedidas.Should().BeEmpty();
            _fluxo.Etapa(EtapaDoFluxo.Qa).TentativasDeDisparo.Should().Be(0);
        }

        [Fact, DisplayName("20: Features:E4 desligada: o orquestrador não reexecuta nem grava Ação")]
        public async Task FlagDesligada()
        {
            Falhou(EtapaDoFluxo.Prd);

            var r = await Orquestrador(ligada: false).ReexecutarAsync(Contexto, _fluxo, _fluxo.Etapa(EtapaDoFluxo.Prd), Ct);

            r.Errors[0].Code.Should().Be("etapa.reexecucao-invalida");
            _pedidas.Should().BeEmpty();
            _fluxo.Etapa(EtapaDoFluxo.Prd).TentativasDeDisparo.Should().Be(0);
        }

        [Fact, DisplayName("15: Fluxo Superado não reexecuta (409 etapa.reexecucao-invalida)")]
        public async Task FluxoSuperado()
        {
            Falhou(EtapaDoFluxo.Qa);
            _fluxo.Superar(99, T0.AddMinutes(5));

            var r = await Orquestrador().ReexecutarAsync(Contexto, _fluxo, _fluxo.Etapa(EtapaDoFluxo.Qa), Ct);

            r.Errors[0].Code.Should().Be("etapa.reexecucao-invalida");
            _pedidas.Should().BeEmpty();
        }

        [Theory, DisplayName("15: Aprovador técnico reexecuta qa e hml; Publicador a prd; MOR todas; o papel trocado recebe 403")]
        [InlineData("qa", false, PapelAplicacao.AprovadorTecnico, true)]
        [InlineData("hml", false, PapelAplicacao.AprovadorTecnico, true)]
        [InlineData("prd", false, PapelAplicacao.AprovadorTecnico, false)]
        [InlineData("prd", false, PapelAplicacao.Publicador, true)]
        [InlineData("qa", false, PapelAplicacao.Publicador, false)]
        [InlineData("hml", false, PapelAplicacao.Publicador, false)]
        [InlineData("qa", true, null, true)]
        [InlineData("hml", true, null, true)]
        [InlineData("prd", true, null, true)]
        [InlineData("prd", false, PapelAplicacao.Membro, false)]
        public async Task PapelPorEtapa(string etapa, bool mor, PapelAplicacao? papel, bool pode)
        {
            Entrar(mor, papel is null ? [] : [PapelAplicacao.Analista, papel.Value]);

            var r = await Handler().Handle(new ReexecutarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, etapa), Ct);

            r.IsSuccess.Should().Be(pode);
            if (pode)
                await _falso.Received(1).ReexecutarAsync(Contexto, _fluxo, _fluxo.Etapa(Enum.Parse<EtapaDoFluxo>(etapa, true)), Arg.Any<CancellationToken>());
            else
            {
                r.Errors[0].Code.Should().Be("aprovacao.sem-permissao");
                r.Errors[0].Type.Should().Be(TipoErro.Forbidden);
                await _falso.DidNotReceiveWithAnyArgs().ReexecutarAsync(default!, default!, default!, default);
            }
        }

        [Fact, DisplayName("15: o handler roda o orquestrador dentro da transação: begin, orquestrador, save, commit")]
        public async Task NaTransacao()
        {
            Entrar(false, PapelAplicacao.AprovadorTecnico);

            var r = await Handler().Handle(new ReexecutarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "qa"), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Should().Equal("begin", "orquestrador", "save", "commit");
        }

        [Fact, DisplayName("15: Etapa que não falhou: o handler devolve 409 etapa.reexecucao-invalida com rollback")]
        public async Task RecusaDoOrquestradorDesfaz()
        {
            Entrar(false, PapelAplicacao.AprovadorTecnico);
            _falso.ReexecutarAsync(default!, default!, default!, default)
                .ReturnsForAnyArgs(Task.FromResult(Result.Falha(OrquestracaoErros.ReexecucaoInvalida)));
            _ordem.Clear();

            var r = await Handler().Handle(new ReexecutarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "qa"), Ct);

            r.Errors[0].Code.Should().Be("etapa.reexecucao-invalida");
            _ordem.Should().Equal("begin", "rollback");
        }

        [Fact, DisplayName("15: perder a corrida da Etapa vira 409 etapa.reexecucao-invalida (nunca 500), com rollback")]
        public async Task PerdeACorrida()
        {
            Entrar(false, PapelAplicacao.AprovadorTecnico);
            _uow.SaveChangesAsync().ThrowsAsync(new ConcorrenciaOtimistaException());

            var r = await Handler().Handle(new ReexecutarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "qa"), Ct);

            r.Errors[0].Should().Be(OrquestracaoErros.ReexecucaoInvalida);
            _ordem.Should().Contain("rollback").And.NotContain("commit");
        }

        [Fact, DisplayName("15: sem papel na Aplicação e Entrega ou Fluxo inexistente recebem o mesmo 404")]
        public async Task Sem404()
        {
            Entrar(false);

            var semPapel = await Handler().Handle(new ReexecutarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "qa"), Ct);
            var semEntrega = await Handler().Handle(new ReexecutarEtapaCommand(Guid.NewGuid(), _fluxo.PublicId, "qa"), Ct);
            var semFluxo = await Handler().Handle(new ReexecutarEtapaCommand(_entrega.PublicId, Guid.NewGuid(), "qa"), Ct);

            semPapel.Errors[0].Type.Should().Be(TipoErro.NotFound);
            semEntrega.Errors[0].Should().Be(semPapel.Errors[0]);
            semFluxo.Errors[0].Should().Be(semPapel.Errors[0]);
            _ordem.Should().BeEmpty();
        }
    }
}

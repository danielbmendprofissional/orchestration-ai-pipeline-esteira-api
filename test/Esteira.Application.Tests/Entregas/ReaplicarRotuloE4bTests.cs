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

namespace Esteira.Application.Tests.Entregas
{
    // E4b.6 (critérios 14): POST rotulo/reaplicar. Publicador ou MOR; só com o rótulo falhou, número e prd concluída; trava de segundo clique.
    [Trait("Fatia", "E4b")]
    public class ReaplicarRotuloE4bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ProjetoId = 10, FluxoId = 30;

        private sealed class OpcoesFalsas : IOpcoesDaOrquestracao
        {
            public bool E4Ligada => true;
            public bool E4bLigada => true;
            public int PrazoDaReexecucaoMinutos => 15;
        }

        private sealed class Relogio : TimeProvider
        {
            public DateTime Agora { get; set; } = T0.AddHours(2);
            public override DateTimeOffset GetUtcNow() => new(Agora, TimeSpan.Zero);
        }

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly Dictionary<string, AcaoBotEntity> _gravadas = [];
        private readonly Relogio _relogio = new();
        private readonly ProjetoEntity _projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public ReaplicarRotuloE4bTests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], FluxoId);
            _fluxo.RegistrarSha("0123456789abcdef0123456789abcdef01234567");
            _fluxo.AtribuirVersao(VersaoPublicada.Criar("1.0.0").Value).IsSuccess.Should().BeTrue();
            ConcluirProducao();

            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, _entrega.PublicId));
            _usuario.Id.Returns("sub-bia");
            _pessoas.ObterPorSubAsync("sub-bia", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-bia", "Fulana", "f@x.com", T0), PessoaId));
            var projetos = Substitute.For<IProjetoRepositorio>();
            projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_projeto);
            _acoes.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>()).Returns(ci =>
            {
                var a = ci.Arg<AcaoBotEntity>();
                _gravadas[a.ChaveIdempotencia] = a;
                return Task.CompletedTask;
            });
            _acoes.ObterPorChaveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(ci => _gravadas.GetValueOrDefault(ci.Arg<string>()));
            _orquestrador = new OrquestradorDoFluxo(new OpcoesFalsas(), Substitute.For<IOcupacaoAmbienteRepositorio>(), Substitute.For<IFilaAmbienteRepositorio>(),
                _acoes, _entregas, projetos, _uow, _auditoria, _publicador, _relogio);
            Entrar(false, PapelAplicacao.Publicador);
        }

        private readonly OrquestradorDoFluxo _orquestrador;

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private void ConcluirProducao()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T0);
            _fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T0);
            _fluxo.AplicarAprovacao(T0);
            var quem = Id(PessoaEntity.Criar("sub-x", "X", "x@x.com", T0), 99);
            _fluxo.Etapa(EtapaDoFluxo.Prd).Confirmar(quem, 3, true, null, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(500, T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
        }

        private AcaoBotEntity AcaoDaTentativa(int tentativa, EstadoAcaoBot estado, DateTime atualizadaEm)
        {
            var a = AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.Rotular, AmbienteDeploy.Producao, tentativa, PessoaId, T0).Value;
            a.Iniciar(atualizadaEm);
            if (estado == EstadoAcaoBot.Confirmada) { a.RegistrarPipeline(900); a.Confirmar(atualizadaEm); }
            if (estado == EstadoAcaoBot.Falhou) a.Falhar("acao-bot.falhou", atualizadaEm);
            _gravadas[a.ChaveIdempotencia] = a;
            return a;
        }

        private Task<Result> Chamar(Guid? entregaId = null, Guid? fluxoId = null)
            => new ReaplicarRotuloHandler(_entregas, _autorizacao, _pessoas, _acoes, _orquestrador, _uow, _auditoria, _usuario, new OpcoesFalsas(), _relogio)
                .Handle(new ReaplicarRotuloCommand(entregaId ?? _entrega.PublicId, fluxoId ?? _fluxo.PublicId), Ct);

        [Fact, DisplayName("14: rótulo falhou (webhook): Publicador reaplica: tentativa+1, falha limpa, Ação nova, auditoria com o nome, commit")]
        public async Task Reaplica()
        {
            _fluxo.RegistrarRotuloFalhou(T0.AddMinutes(10));

            var r = await Chamar();

            r.IsSuccess.Should().BeTrue();
            _fluxo.TentativasDeRotulo.Should().Be(1);
            _fluxo.RotuloFalhouEm.Should().BeNull();
            await _acoes.Received(1).AdicionarAsync(Arg.Is<AcaoBotEntity>(a =>
                a.Tipo == TipoAcaoBot.Rotular && a.ChaveIdempotencia == $"{AppId}:{FluxoId}:rotular:producao:1" && a.Estado == EstadoAcaoBot.Pedida), Arg.Any<CancellationToken>());
            _auditoria.Received(1).Registrar("Fluxo", _fluxo.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.UsuarioNome == "Fulana" && d.AplicacaoId == AppId && d.Categoria == CategoriaAuditoria.Entrega));
            await _uow.Received(1).SaveChangesAsync();
            await _uow.Received(1).CommitAsync();
        }

        [Fact, DisplayName("14: Ação rotular esgotada (falhou) sem webhook também reaplica; MOR sem papel reaplica")]
        public async Task AcaoFalhouEMor()
        {
            AcaoDaTentativa(0, EstadoAcaoBot.Falhou, T0.AddMinutes(10));
            Entrar(true);

            var r = await Chamar();

            r.IsSuccess.Should().BeTrue();
            _fluxo.TentativasDeRotulo.Should().Be(1);
            await _acoes.Received(1).AdicionarAsync(Arg.Is<AcaoBotEntity>(a => a.ChaveIdempotencia.EndsWith(":rotular:producao:1")), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("14: fora do estado falhou (pendente, aplicado) ou prd não concluída: 409 rotulo.reaplicacao-invalida, nada gravado")]
        public async Task ForaDoEstado()
        {
            // pendente: sem falha e sem Ação
            await ConferirRecusa();

            _fluxo.RegistrarRotuloAplicado(T0.AddMinutes(20));
            await ConferirRecusa();
        }

        [Fact, DisplayName("14: Fluxo Superado com rótulo falho: 409 rotulo.reaplicacao-invalida (nenhuma Ação seria criada), nada gravado")]
        public async Task Superado()
        {
            _fluxo.RegistrarRotuloFalhou(T0.AddMinutes(10));
            _fluxo.Superar(99, T0.AddMinutes(11)).IsSuccess.Should().BeTrue();

            await ConferirRecusa();
        }

        [Fact, DisplayName("14: rótulo falhou mas a prd não concluiu: 409")]
        public async Task PrdNaoConcluida()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 21);
            var fluxo = Id(entrega.Fluxos[0], 31);
            fluxo.AtribuirVersao(VersaoPublicada.Criar("1.0.0").Value);
            fluxo.RegistrarRotuloFalhou(T0);
            _entregas.ObterPorPublicIdAsync(entrega.PublicId, Arg.Any<CancellationToken>()).Returns(entrega);

            var r = await Chamar(entrega.PublicId, fluxo.PublicId);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rotulo.reaplicacao-invalida", TipoErro.Conflict));
            fluxo.TentativasDeRotulo.Should().Be(0);
        }

        private async Task ConferirRecusa()
        {
            var r = await Chamar();
            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rotulo.reaplicacao-invalida", TipoErro.Conflict));
            _fluxo.TentativasDeRotulo.Should().Be(0);
            await _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("14: segundo clique logo depois: 409 (Ação nova ainda pedida), uma só Ação")]
        public async Task SegundoClique()
        {
            _fluxo.RegistrarRotuloFalhou(T0.AddMinutes(10));
            (await Chamar()).IsSuccess.Should().BeTrue();

            var r = await Chamar();

            r.Errors[0].Code.Should().Be("rotulo.reaplicacao-invalida");
            _fluxo.TentativasDeRotulo.Should().Be(1);
            await _acoes.Received(1).AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("14: falha rápida da tentativa atual (webhook com data anterior ao relógio da API): reaplica na hora, sem esperar o prazo")]
        public async Task FalhaRapidaDaTentativaAtual()
        {
            _fluxo.RegistrarRotuloFalhou(T0.AddMinutes(10));
            (await Chamar()).IsSuccess.Should().BeTrue();
            var nova = _gravadas[$"{AppId}:{FluxoId}:rotular:producao:1"];
            nova.Iniciar(_relogio.Agora); nova.RegistrarPipeline(901); nova.Confirmar(_relogio.Agora);
            _fluxo.RegistrarRotuloFalhou(_relogio.Agora.AddMinutes(-1)); // o job falhou em segundos; relógio do GitLab atrás do da API

            (await Chamar()).IsSuccess.Should().BeTrue();
            _fluxo.TentativasDeRotulo.Should().Be(2);
        }

        [Fact, DisplayName("14: pipeline criada e nenhum resultado (webhook perdido): preso em aplicando; reaplica só depois do prazo")]
        public async Task PresoSemWebhook()
        {
            AcaoDaTentativa(0, EstadoAcaoBot.Confirmada, _relogio.Agora);

            await ConferirRecusa();

            _relogio.Agora = _relogio.Agora.AddMinutes(20);
            (await Chamar()).IsSuccess.Should().BeTrue();
            _fluxo.TentativasDeRotulo.Should().Be(1);
            await _acoes.Received(1).AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("14: sem papel de Publicador: 403; sem papel na Aplicação, Entrega ou Fluxo inexistente: 404")]
        public async Task Permissoes()
        {
            _fluxo.RegistrarRotuloFalhou(T0.AddMinutes(10));

            Entrar(false, PapelAplicacao.AprovadorTecnico);
            (await Chamar()).Errors[0].Type.Should().Be(TipoErro.Forbidden);

            Entrar(false);
            (await Chamar()).Errors[0].Type.Should().Be(TipoErro.NotFound);

            Entrar(false, PapelAplicacao.Publicador);
            (await Chamar(entregaId: Guid.NewGuid())).Errors[0].Type.Should().Be(TipoErro.NotFound);
            (await Chamar(fluxoId: Guid.NewGuid())).Errors[0].Type.Should().Be(TipoErro.NotFound);
            _fluxo.TentativasDeRotulo.Should().Be(0);
        }

        [Fact, DisplayName("14: corrida perdida na gravação (token do Fluxo ou chave da Ação): 409 rotulo.reaplicacao-invalida e rollback")]
        public async Task CorridaPerdida()
        {
            _fluxo.RegistrarRotuloFalhou(T0.AddMinutes(10));
            _uow.SaveChangesAsync().Returns<Task>(_ => throw new ConcorrenciaOtimistaException());

            var r = await Chamar();

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rotulo.reaplicacao-invalida", TipoErro.Conflict));
            await _uow.Received(1).RollbackAsync();
        }
    }
}

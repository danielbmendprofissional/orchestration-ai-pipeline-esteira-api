using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Analises;
using Esteira.Application.Eventos;
using Esteira.Application.Excecoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Excecoes
{
    // E2b.2 (spec 04-excecoes.md, "Reavaliar a Etapa"; critérios 6 a 8): portas substituídas.
    [Trait("Fatia", "E2b")]
    public class ReavaliarEtapasTests
    {
        private const long AplicacaoId = 7;
        private const long Pipeline = 555;
        private static readonly DateTime T0 = new(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IReavaliacaoRepositorio _repo = Substitute.For<IReavaliacaoRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IAnaliseRepositorio _analises = Substitute.For<IAnaliseRepositorio>();
        private readonly IExcecoesVigentesQuery _excecoes = Substitute.For<IExcecoesVigentesQuery>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly List<EventoDeTempoReal> _publicados = [];
        private readonly EtapaFluxoEntity _etapa;
        private readonly Guid _fluxoPublicId = Guid.NewGuid();
        private readonly Guid _entregaPublicId = Guid.NewGuid();
        private readonly Guid _aplicacaoPublicId = Guid.NewGuid();
        private UltimoDeploy? _ultimo;

        public ReavaliarEtapasTests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AplicacaoId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AplicacaoId, 101, "grupo/api", "api", Stack.Dotnet), 10);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            _etapa = Id(entrega.Fluxos[0], 30).Etapa(EtapaDoFluxo.Qa);
            _etapa.IniciarExecucao(Pipeline, T0);
            _etapa.Bloquear("resultado.bloqueado", T0);

            _ultimo = new UltimoDeploy(Pipeline, [Analise(("r1", SeveridadeAchado.Critica), ("r2", SeveridadeAchado.Alta))],
                new AvaliacaoDoGate(DecisaoGate.Bloqueado, new ContagemDeSeveridade(1, 1, 0, 0), "resultado.bloqueado"));
            _repo.ListarEtapasBloqueadasPorResultadoAsync(AplicacaoId, Arg.Any<IReadOnlyCollection<AmbienteDeploy>>(), Arg.Any<CancellationToken>())
                .Returns(_ => [new EtapaParaReavaliar(_etapa, 30, _fluxoPublicId, _entregaPublicId, AmbienteDeploy.Qa)]);
            _repo.ObterUltimoDeployAsync(30, AmbienteDeploy.Qa, Arg.Any<CancellationToken>()).Returns(_ => _ultimo);
            _aplicacoes.ObterPoliticaAsync(AplicacaoId, AmbientePolitica.Qa, Arg.Any<CancellationToken>())
                .Returns(PoliticaSeveridadeEntity.Padrao(AplicacaoId, AmbientePolitica.Qa));
            Cobertas("opengrep:r1", "opengrep:r2");
            _uow.SaveChangesAsync().Returns(Task.FromResult(1));
            _acesso.ObterPublicIdAsync(AplicacaoId, Arg.Any<CancellationToken>()).Returns(_aplicacaoPublicId);
            _eventos.PublicarAsync(Arg.Any<EventoDeTempoReal>(), Arg.Any<CancellationToken>()).Returns(c =>
            {
                _publicados.Add(c.Arg<EventoDeTempoReal>());
                return Task.CompletedTask;
            });
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static AnaliseEntity Analise(params (string Regra, SeveridadeAchado Sev)[] achados)
            => AnaliseEntity.Criar(30, AmbienteDeploy.Qa, EscopoAnalise.Deploy, "k8s-a", "opengrep", TipoAnalise.Ferramenta, VereditoAnalise.Reprovado, null, Pipeline, T0,
                achados.Select(a => new NovoAchado(a.Sev, "titulo", a.Regra, null, null, null)).ToList()).Value;

        private void Cobertas(params string[] chaves)
            => _excecoes.ObterChavesCobertasAsync(AplicacaoId, AmbienteDeploy.Qa, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlySet<string>>(chaves.ToHashSet()));

        // Simula o que o vencedor da corrida deixou gravado: o Reload do EF troca o estado local pelo do banco.
        private void Reler(EstadoEtapa estado, string? codigo, Action? tambem = null)
            => _entregas.RecarregarAsync(_etapa, Arg.Any<CancellationToken>()).Returns(_ =>
            {
                typeof(EtapaFluxoEntity).GetProperty(nameof(EtapaFluxoEntity.Estado))!.SetValue(_etapa, estado);
                typeof(EtapaFluxoEntity).GetProperty(nameof(EtapaFluxoEntity.CodigoFalha))!.SetValue(_etapa, codigo);
                tambem?.Invoke();
                return Task.CompletedTask;
            });

        private ReavaliarEtapasHandler Handler()
            => new(_repo, _entregas, _aplicacoes, _analises, _excecoes, _uow, _auditoria, new Relogio(), _acesso, _eventos);

        private Task<int> Reavaliar() => Handler().ReavaliarAsync(AplicacaoId, [AmbienteDeploy.Qa], Ct);

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddMinutes(30));
        }

        [Fact, DisplayName("8: cobertas cobrem tudo -> Etapa volta a aguardando-aprovacao, decisão regravada com a contagem depois das Exceções e evento publicado")]
        public async Task Desbloqueia()
        {
            var liberadas = await Reavaliar();

            liberadas.Should().Be(1);
            _etapa.Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
            await _analises.Received(1).RegistrarDecisaoAsync(30, AmbienteDeploy.Qa, MomentoDoGate.Resultado,
                Arg.Is<AvaliacaoDoGate>(a => a.Decisao == DecisaoGate.Liberado && a.Contagem == new ContagemDeSeveridade(0, 0, 0, 0)),
                Pipeline, T0.AddMinutes(30), Arg.Any<CancellationToken>());
            await _uow.Received(1).SaveChangesAsync();
            _publicados.Should().ContainSingle().Which.Should().Be(
                new EntregaAtualizada(_aplicacaoPublicId, _entregaPublicId, _fluxoPublicId, "qa", "aguardando-aprovacao"));
        }

        [Fact, DisplayName("8: ainda excede a Política (Exceção cobre só parte) -> Etapa segue bloqueada, nada gravado nem publicado")]
        public async Task AindaExcede()
        {
            Cobertas("opengrep:r1");

            (await Reavaliar()).Should().Be(0);

            _etapa.Estado.Should().Be(EstadoEtapa.Bloqueada);
            await _analises.DidNotReceiveWithAnyArgs().RegistrarDecisaoAsync(default, default, default, default!, default, default);
            await _uow.DidNotReceive().SaveChangesAsync();
            _publicados.Should().BeEmpty();
        }

        [Fact, DisplayName("8: Etapa bloqueada por gate.bloqueado nunca é mexida, mesmo se a porta a devolver")]
        public async Task GateBloqueadoNaoMexe()
        {
            Reler(EstadoEtapa.Bloqueada, "gate.bloqueado");
            await _entregas.RecarregarAsync(_etapa, Ct);

            (await Reavaliar()).Should().Be(0);

            _etapa.Estado.Should().Be(EstadoEtapa.Bloqueada);
            await _uow.DidNotReceive().SaveChangesAsync();
            _publicados.Should().BeEmpty();
        }

        [Fact, DisplayName("6/7: as cobertas vêm da porta no Ambiente da Etapa (Exceção vigente, nada além dela)")]
        public async Task UsaCobertasDoAmbienteDaEtapa()
        {
            await Reavaliar();

            await _excecoes.Received(1).ObterChavesCobertasAsync(AplicacaoId, AmbienteDeploy.Qa, Arg.Any<CancellationToken>());
            await _repo.Received(1).ListarEtapasBloqueadasPorResultadoAsync(AplicacaoId,
                Arg.Is<IReadOnlyCollection<AmbienteDeploy>>(a => a.SequenceEqual(new[] { AmbienteDeploy.Qa })), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("Sem Análise de deploy no Ambiente: nada a reavaliar")]
        public async Task SemDeploy()
        {
            _ultimo = null;

            (await Reavaliar()).Should().Be(0);

            _etapa.Estado.Should().Be(EstadoEtapa.Bloqueada);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("15: grava antes/depois na Auditoria (categoria Excecao) na mesma gravação da Etapa")]
        public async Task Auditoria()
        {
            await Reavaliar();

            _auditoria.Received(1).Registrar("EtapaFluxo", _etapa.PublicId, AcaoAuditoria.Alterou,
                Arg.Is<object>(o => o.ToString()!.Contains("bloqueada") && o.ToString()!.Contains("Critica = 1")),
                Arg.Is<object>(o => o.ToString()!.Contains("aguardando-aprovacao") && o.ToString()!.Contains("Critica = 0")),
                Arg.Is<DadosDoRegistro>(d => d.AplicacaoId == AplicacaoId && d.Categoria == CategoriaAuditoria.Excecao));
        }

        [Fact, DisplayName("8: falha ao publicar entrega.atualizada não desfaz a decisão nem derruba a chamada")]
        public async Task FalhaDoPublicador()
        {
            _eventos.PublicarAsync(Arg.Any<EventoDeTempoReal>(), Arg.Any<CancellationToken>()).Returns<Task>(_ => throw new InvalidOperationException("rabbit fora"));

            var liberadas = await Reavaliar();

            liberadas.Should().Be(1);
            _etapa.Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
            await _uow.Received(1).SaveChangesAsync();
        }

        [Fact, DisplayName("12: conflito de concorrência, vencedor reexecutou a Etapa (executando) -> reaplica uma vez, vê que não é mais dela, sem erro nem evento")]
        public async Task ConflitoVencedorReexecutou()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());
            Reler(EstadoEtapa.Executando, null);

            (await Reavaliar()).Should().Be(0);

            _etapa.Estado.Should().Be(EstadoEtapa.Executando);
            _analises.Received(1).DescartarPendentes();
            await _uow.Received(1).SaveChangesAsync();
            _publicados.Should().BeEmpty();
        }

        [Fact, DisplayName("12: conflito e a Etapa segue bloqueada por resultado -> reaplica uma vez e grava")]
        public async Task ConflitoReaplica()
        {
            var chamadas = 0;
            _uow.SaveChangesAsync().Returns(_ => ++chamadas == 1 ? throw new ConcorrenciaOtimistaException() : Task.FromResult(1));
            Reler(EstadoEtapa.Bloqueada, "resultado.bloqueado");

            (await Reavaliar()).Should().Be(1);

            _etapa.Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
            await _uow.Received(2).SaveChangesAsync();
            _publicados.Should().ContainSingle();
        }

        [Fact, DisplayName("12: conflito e o vencedor é um resultado novo que ainda excede -> o resultado novo prevalece, Etapa segue bloqueada")]
        public async Task ConflitoResultadoNovoPrevalece()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());
            Reler(EstadoEtapa.Bloqueada, "resultado.bloqueado", () => _ultimo = new UltimoDeploy(Pipeline + 1, [Analise(("r9", SeveridadeAchado.Critica))],
                new AvaliacaoDoGate(DecisaoGate.Bloqueado, new ContagemDeSeveridade(1, 0, 0, 0), "resultado.bloqueado")));

            (await Reavaliar()).Should().Be(0);

            _etapa.Estado.Should().Be(EstadoEtapa.Bloqueada);
            await _uow.Received(1).SaveChangesAsync();
            _publicados.Should().BeEmpty();
        }

        [Fact, DisplayName("12: dois conflitos seguidos desistem sem exceção (nunca 500)")]
        public async Task DoisConflitos()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());
            Reler(EstadoEtapa.Bloqueada, "resultado.bloqueado");

            (await Reavaliar()).Should().Be(0);

            await _uow.Received(2).SaveChangesAsync();
            _publicados.Should().BeEmpty();
        }
    }
}

using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // X6 (critério 8): enquanto a rota Reexecutar fosse recusar a Etapa (trava de segundo clique ou Projeto da própria Esteira),
    // a leitura da Entrega devolve podeReexecutar falso.
    [Trait("Fatia", "X6")]
    public class PodeReexecutarNaLeituraX6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, ProjetoId = 10;
        private const long PipelineVelha = 1, PipelineNova = 2;

        private sealed class Opcoes(int prazo) : IOpcoesDeAprovacao, IOpcoesDaOrquestracao
        {
            public bool E3Ligada => true;
            public bool E4Ligada => true;
            public int PrazoDaReexecucaoMinutos => prazo;
        }

        private sealed class Relogio(DateTime agora) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(agora, TimeSpan.Zero);
        }

        private readonly IEntregaQuery _query = Substitute.For<IEntregaQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public PodeReexecutarNaLeituraX6Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            foreach (var e in _fluxo.Etapas) Id(e, 300 + (long)e.Etapa);
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        // A Etapa falhou na pipeline velha e já foi reexecutada uma vez (tentativa 1).
        private void FalhouDepoisDeReexecutar()
        {
            var qa = _fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(PipelineVelha, T0.AddMinutes(1));
            qa.AplicarStatusDaPipeline("failed", T0.AddMinutes(2));
            qa.Reexecutar(T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
        }

        private AcaoBotEntity Acao(EstadoAcaoBot estado, long? pipeline = null)
        {
            var acao = AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, _fluxo.Id, TipoAcaoBot.Reexecutar, AmbienteDeploy.Qa, 1, 4, T0.AddMinutes(3)).Value;
            if (estado != EstadoAcaoBot.Pedida)
                acao.Iniciar(T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
            if (pipeline is { } id)
                acao.RegistrarPipeline(id);
            if (estado == EstadoAcaoBot.Confirmada)
                acao.Confirmar(T0.AddMinutes(4)).IsSuccess.Should().BeTrue();
            if (estado == EstadoAcaoBot.Falhou)
                acao.Falhar("gitlab.indisponivel", T0.AddMinutes(4)).IsSuccess.Should().BeTrue();
            return acao;
        }

        private async Task<FluxoDaEntregaDto> Ler(IReadOnlyList<AcaoBotEntity> reexecucoes, bool daPropriaEsteira = false, int minutos = 5, int prazo = 15)
        {
            _query.ObterAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(
                _entrega, Guid.NewGuid(), "App", "Quem Abriu",
                [new ProjetoDoFluxo(ProjetoId, Guid.NewGuid(), "api", "g/api", daPropriaEsteira)],
                new OrquestracaoDaLeitura([], [], [], new Dictionary<long, Guid>(), Reexecucoes: reexecucoes)));
            var opcoes = new Opcoes(prazo);
            var handler = new ObterEntregaHandler(_query, _autorizacao, Substitute.For<IUrlDoGitLab>(),
                Substitute.For<IPessoaRepositorio>(), Substitute.For<IUsuarioAtual>(), opcoes, opcoes, new Relogio(T0.AddMinutes(minutos)));

            var r = await handler.Handle(new ObterEntregaQuery(_entrega.PublicId), Ct);

            r.IsSuccess.Should().BeTrue();
            return r.Value.Fluxos.Single();
        }

        private static void DeveSer(FluxoDaEntregaDto f, bool pode)
        {
            f.Etapas.Single(e => e.Etapa == "qa").PodeReexecutar.Should().Be(pode);
            f.Permissoes.PodeReexecutar.Should().Be(pode);
        }

        [Fact, DisplayName("8: Projeto da própria Esteira com Etapa falhou: podeReexecutar falso, como a rota")]
        public async Task PropriaEsteira()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(PipelineVelha, T0.AddMinutes(1));
            _fluxo.Etapa(EtapaDoFluxo.Qa).AplicarStatusDaPipeline("failed", T0.AddMinutes(2));

            DeveSer(await Ler([], daPropriaEsteira: true), false);
        }

        [Theory, DisplayName("8: reexecução pedida ou executando: podeReexecutar falso")]
        [InlineData(EstadoAcaoBot.Pedida)]
        [InlineData(EstadoAcaoBot.Executando)]
        public async Task EmCurso(EstadoAcaoBot estado)
        {
            FalhouDepoisDeReexecutar();

            DeveSer(await Ler([Acao(estado)]), false);
        }

        [Theory, DisplayName("8: confirmada com a pipeline nova ainda fora da Etapa: falso dentro do prazo, verdadeiro depois")]
        [InlineData(5, 15, false)]
        [InlineData(20, 15, true)]
        [InlineData(20, 30, false)]
        [InlineData(20, 0, true)]
        public async Task Confirmada(int minutos, int prazo, bool pode)
        {
            FalhouDepoisDeReexecutar();

            DeveSer(await Ler([Acao(EstadoAcaoBot.Confirmada, PipelineNova)], minutos: minutos, prazo: prazo), pode);
        }

        [Theory, DisplayName("8: sem trava (a Ação falhou, ou a pipeline dela já é a da Etapa): podeReexecutar verdadeiro")]
        [InlineData(EstadoAcaoBot.Falhou, null)]
        [InlineData(EstadoAcaoBot.Confirmada, PipelineVelha)]
        public async Task SemTrava(EstadoAcaoBot estado, long? pipeline)
        {
            FalhouDepoisDeReexecutar();

            DeveSer(await Ler([Acao(estado, pipeline)]), true);
        }
    }
}

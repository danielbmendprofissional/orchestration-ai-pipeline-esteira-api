using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E4.8 (critério 26): a leitura devolve, por Fatia de Fluxo Superado cujo flag estava ligado no qa, flagLigadoNoQaAteOProximoDeploy
    // true, até o deploy do Fluxo que o superou (o qa dele sai de nao-iniciado/executando/falhou) desligá-lo (feature_flags é o estado completo do Ambiente).
    [Trait("Fatia", "E4")]
    public class ObterEntregaFlagNoQaE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, ProjetoId = 10, SuperadorId = 50;
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";

        private sealed class OpcoesFalsas(bool e4) : IOpcoesDaOrquestracao
        {
            public bool E4Ligada { get; } = e4;
        }

        private readonly IEntregaQuery _query = Substitute.For<IEntregaQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IUrlDoGitLab _gitlab = Substitute.For<IUrlDoGitLab>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public ObterEntregaFlagNoQaE4Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B3", false)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Publicador]));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private const long QaEtapaId = 301;

        private async Task<FluxoDaEntregaDto> Ler(QaDoSuperador? qaDoSuperador, bool deployNoSuperado = false, bool e4 = true)
        {
            var qa = qaDoSuperador is { } s ? new Dictionary<long, QaDoSuperador> { [SuperadorId] = s } : new Dictionary<long, QaDoSuperador>();
            IReadOnlyList<DeployDaLeitura> deploys = deployNoSuperado ? [new DeployDaLeitura(QaEtapaId, "d1", 0, EstadoDeploy.Concluido)] : [];
            var o = new OrquestracaoDaLeitura([], [], deploys, new Dictionary<long, Guid> { [SuperadorId] = Guid.NewGuid() }, qa);
            _query.ObterAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(new EntregaParaLeitura(
                _entrega, Guid.NewGuid(), "App", "Quem Abriu", [new ProjetoDoFluxo(ProjetoId, Guid.NewGuid(), "api", "g/api")], o));
            var handler = new ObterEntregaHandler(_query, _autorizacao, _gitlab, orquestracao: new OpcoesFalsas(e4));

            var r = await handler.Handle(new ObterEntregaQuery(_entrega.PublicId), Ct);

            r.IsSuccess.Should().BeTrue();
            return r.Value.Fluxos.Single();
        }

        // O Superado só teve o flag ligado no qa se o deploy dele lá aconteceu (Etapa qa aguardando-aprovacao ou Deploy concluído):
        // o Sha é gravado já na abertura e não prova isso.
        private void Superar(bool qaDeployado)
        {
            Id(_fluxo.Etapa(EtapaDoFluxo.Qa), QaEtapaId);
            _fluxo.RegistrarSha(Sha).IsSuccess.Should().BeTrue();
            if (qaDeployado)
            {
                _fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(1, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
                _fluxo.Etapa(EtapaDoFluxo.Qa).AplicarStatusDaPipeline("success", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            }
            _fluxo.Superar(SuperadorId, T0.AddMinutes(9)).IsSuccess.Should().BeTrue();
        }

        [Theory, DisplayName("26: Superado que recebeu o deploy no qa e superador ainda sem deploy (nao-iniciado, executando, falhou, bloqueada, pulada): true")]
        [InlineData(EstadoEtapa.NaoIniciado)]
        [InlineData(EstadoEtapa.Executando)]
        [InlineData(EstadoEtapa.Falhou)]
        [InlineData(EstadoEtapa.Bloqueada)]
        [InlineData(EstadoEtapa.Pulada)]
        public async Task LigadoAteODeploy(EstadoEtapa qaDoSuperador)
        {
            Superar(qaDeployado: true);

            var f = await Ler(new QaDoSuperador(qaDoSuperador, false));

            f.Fatias.Single(x => x.Codigo == "B2").FlagLigadoNoQaAteOProximoDeploy.Should().BeTrue();
            f.Fatias.Single(x => x.Codigo == "B3").FlagLigadoNoQaAteOProximoDeploy.Should().BeFalse();  // Fatia sem flag
        }

        [Theory, DisplayName("26: superador com deploy no qa (aguardando-aprovacao, concluido ou Deploy concluído mesmo com a Etapa falhou): false")]
        [InlineData(EstadoEtapa.AguardandoAprovacao, false)]
        [InlineData(EstadoEtapa.Concluido, false)]
        [InlineData(EstadoEtapa.Falhou, true)]
        public async Task DesligadoDepoisDoDeploy(EstadoEtapa qaDoSuperador, bool deployConcluido)
        {
            Superar(qaDeployado: true);

            var f = await Ler(new QaDoSuperador(qaDoSuperador, deployConcluido));

            f.Fatias.Should().OnlyContain(x => !x.FlagLigadoNoQaAteOProximoDeploy);
        }

        [Fact, DisplayName("26: Superado com Sha mas sem deploy no qa (build quebrou): o flag nunca ficou ligado")]
        public async Task SupersadoSemDeploy()
        {
            Superar(qaDeployado: false);

            (await Ler(new QaDoSuperador(EstadoEtapa.Executando, false))).Fatias.Should().OnlyContain(x => !x.FlagLigadoNoQaAteOProximoDeploy);
        }

        [Fact, DisplayName("26: Superado com Deploy concluído no qa (Etapa falhou depois) conta como ligado")]
        public async Task SuperadoComDeployConcluido()
        {
            Superar(qaDeployado: false);

            (await Ler(new QaDoSuperador(EstadoEtapa.Executando, false), deployNoSuperado: true)).Fatias.Single(x => x.Codigo == "B2")
                .FlagLigadoNoQaAteOProximoDeploy.Should().BeTrue();
        }

        [Fact, DisplayName("26: Fluxo vivo (não Superado) e Features:E4 desligada: false")]
        public async Task VivoOuFlagDesligada()
        {
            _fluxo.RegistrarSha(Sha);
            (await Ler(null)).Fatias.Should().OnlyContain(x => !x.FlagLigadoNoQaAteOProximoDeploy);

            Superar(qaDeployado: true);
            (await Ler(new QaDoSuperador(EstadoEtapa.Executando, false), e4: false)).Fatias.Should().OnlyContain(x => !x.FlagLigadoNoQaAteOProximoDeploy);
        }
    }
}

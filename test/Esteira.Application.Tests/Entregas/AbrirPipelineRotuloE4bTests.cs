using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Pipeline;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E4b.5 (critérios 10 e 11): `esteira-abrir` com process=rotulo. Portas substituídas.
    [Trait("Fatia", "E4b")]
    public class AbrirPipelineRotuloE4bTests
    {
        private const string Caminho = "grupo/api";
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private const string Versao = "1.2.0";
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IProjetoPorCaminhoQuery _porCaminho = Substitute.For<IProjetoPorCaminhoQuery>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IOcupacaoAmbienteRepositorio _ocupacoes = Substitute.For<IOcupacaoAmbienteRepositorio>();
        private readonly IDestinosDaPipelineQuery _destinos = Substitute.For<IDestinosDaPipelineQuery>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly ITetoCustoDaAplicacaoQuery _teto = Substitute.For<ITetoCustoDaAplicacaoQuery>();
        private readonly Esteira.Application.Aplicacoes.IOpcoesDosAgentes _opcoesAgentes = Substitute.For<Esteira.Application.Aplicacoes.IOpcoesDosAgentes>();
        private readonly IOrquestradorDoFluxo _orquestrador = Substitute.For<IOrquestradorDoFluxo>();
        private readonly IDeployRepositorio _deploys = Substitute.For<IDeployRepositorio>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public AbrirPipelineRotuloE4bTests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            foreach (var (etapa, i) in _fluxo.Etapas.Select((e, i) => (e, i)))
                Id(etapa, 300 + i);

            _fluxo.RegistrarSha(Sha).IsSuccess.Should().BeTrue();
            _fluxo.AtribuirVersao(VersaoPublicada.Criar(Versao).Value).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(5, T0).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(5)).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Concluido);

            _porCaminho.ObterIdAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(10L);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _orquestrador.Ativo.Returns(true);
            _opcoes.E4bLigada.Returns(true);
            _destinos.ListarAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<DestinoNaResposta>>([]));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private AbrirPipelineHandler Handler() => new(_porCaminho, _entregas, _projetos, _ocupacoes, _destinos, _uow, new Relogio(), _teto, _opcoesAgentes,
            opcoesDaOrquestracao: _opcoes, orquestrador: _orquestrador, deploys: _deploys);

        private AbrirPipelineEntrada Entrada(string? versao = Versao, string sha = Sha, string env = "")
            => new("rotulo", env, _entrega.PublicId, _fluxo.PublicId, sha, Caminho, "77", versao, null, null, false);

        private static void Recusou(Result<AbrirPipelineResposta> r, string codigo, TipoErro tipo = TipoErro.Conflict)
        {
            r.IsSuccess.Should().BeFalse();
            r.Errors.Should().ContainSingle().Which.Should().Match<Erro>(e => e.Code == codigo && e.Type == tipo);
        }

        private async Task NadaMudou()
        {
            await _uow.DidNotReceive().SaveChangesAsync();
            await _ocupacoes.DidNotReceiveWithAnyArgs().ReservarAsync(default, default, default, default, default);
            await _deploys.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
            _fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Concluido);
        }

        [Fact, DisplayName("10: rotulo com versão, sha e prd concluida responde 200 mínimo sem mudar Etapa, ocupação nem Deploy")]
        public async Task Rotulo_Aceito()
        {
            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.FeatureFlags.Should().BeEmpty();
            r.Value.Destinos.Should().BeEmpty();
            await NadaMudou();
        }

        [Fact, DisplayName("10: o mesmo corpo repetido também responde 200")]
        public async Task Rotulo_Idempotente()
        {
            (await Handler().ExecutarAsync(Entrada(), Ct)).IsSuccess.Should().BeTrue();
            (await Handler().ExecutarAsync(Entrada(), Ct)).IsSuccess.Should().BeTrue();
            await NadaMudou();
        }

        [Fact, DisplayName("11: versao diferente da gravada recusa 409 pipeline.versao-diferente")]
        public async Task VersaoDiferente()
        {
            Recusou(await Handler().ExecutarAsync(Entrada(versao: "1.3.0"), Ct), "pipeline.versao-diferente");
            Recusou(await Handler().ExecutarAsync(Entrada(versao: null), Ct), "pipeline.versao-diferente");
            await NadaMudou();
        }

        [Fact, DisplayName("11: Fluxo sem número recusa 409 pipeline.sem-versao")]
        public async Task SemVersao()
        {
            SemNumero();
            Recusou(await Handler().ExecutarAsync(Entrada(), Ct), "pipeline.sem-versao");
        }

        private void SemNumero()
        {
            typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.Versao))!.SetValue(_fluxo, null);
        }

        [Fact, DisplayName("11: prd não concluida recusa 409 pipeline.producao-nao-concluida")]
        public async Task PrdNaoConcluida()
        {
            // Concluido não volta atrás pelo domínio: força o estado de uma prd ainda executando.
            typeof(EtapaFluxoEntity).GetProperty(nameof(EtapaFluxoEntity.Estado))!.SetValue(_fluxo.Etapa(EtapaDoFluxo.Prd), EstadoEtapa.Executando);

            Recusou(await Handler().ExecutarAsync(Entrada(), Ct), "pipeline.producao-nao-concluida");
        }

        [Fact, DisplayName("11: sha diferente recusa 409 pipeline.sha-diferente")]
        public async Task ShaDiferente()
        {
            Recusou(await Handler().ExecutarAsync(Entrada(sha: "ffffffffffffffffffffffffffffffffffffffff"), Ct), "pipeline.sha-diferente");
            await NadaMudou();
        }

        [Fact, DisplayName("11: Fluxo Superado recusa 409 pipeline.fluxo-superado")]
        public async Task Superado()
        {
            _fluxo.Superar(99, T0.AddHours(1));
            Recusou(await Handler().ExecutarAsync(Entrada(), Ct), "pipeline.fluxo-superado");
        }

        [Fact, DisplayName("10: Features:E4b desligado trata rotulo como processo desconhecido")]
        public async Task FlagDesligada()
        {
            _opcoes.E4bLigada.Returns(false);
            Recusou(await Handler().ExecutarAsync(Entrada(), Ct), "pipeline.processo-nao-suportado", TipoErro.Failure);
        }

        [Fact, DisplayName("10: rotulo com env preenchido é processo não suportado")]
        public async Task EnvPreenchido()
        {
            Recusou(await Handler().ExecutarAsync(Entrada(env: "production"), Ct), "pipeline.processo-nao-suportado", TipoErro.Failure);
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddMinutes(30));
        }
    }
}

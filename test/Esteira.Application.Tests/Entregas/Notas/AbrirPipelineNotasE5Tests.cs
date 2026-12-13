using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Notas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Pipeline;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Esteira.Application.Tests.Entregas.Notas
{
    // E5.2 (critério 1, 2): o `esteira-abrir` do hml dispara a geração das Notas DEPOIS do commit da Etapa; falha de leitura não trava o Fluxo.
    [Trait("Fatia", "E5")]
    public class AbrirPipelineNotasE5Tests
    {
        private const string Caminho = "grupo/api";
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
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
        private readonly IOpcoesDaEntrega _opcoesEntrega = Substitute.For<IOpcoesDaEntrega>();
        private readonly IGeradorDeNotas _gerador = Substitute.For<IGeradorDeNotas>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;
        private readonly ProjetoEntity _projeto;

        public AbrirPipelineNotasE5Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            _projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            foreach (var (etapa, i) in _fluxo.Etapas.Select((e, i) => (e, i)))
                Id(etapa, 300 + i);
            _fluxo.RegistrarSha(Sha).IsSuccess.Should().BeTrue();

            _porCaminho.ObterIdAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(10L);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _projetos.ObterPorIdAsync(10, Arg.Any<CancellationToken>()).Returns(_projeto);
            foreach (var a in new[] { AmbienteDeploy.Qa, AmbienteDeploy.Hml, AmbienteDeploy.Producao })
                _projetos.ObterAmbienteAsync(10, a, Arg.Any<CancellationToken>()).Returns(AmbienteProjetoEntity.Criar(10, a, true).Value);
            _ocupacoes.ReservarAsync(default, default, default, default, default).ReturnsForAnyArgs(Result.Sucesso());
            _destinos.ListarAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<DestinoNaResposta>>([]));
            _orquestrador.Ativo.Returns(true);
            _orquestrador.AoSuperarAsync(default!, default!, default).ReturnsForAnyArgs(Result.Sucesso());
            _opcoes.E5Ligada.Returns(true);
            _opcoesEntrega.E1bLigada.Returns(true);
            _gerador.GerarAsync(default, default!, default).ReturnsForAnyArgs(Result.Sucesso());
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private AbrirPipelineHandler Handler() => new(_porCaminho, _entregas, _projetos, _ocupacoes, _destinos, _uow, new Relogio(), _teto, _opcoesAgentes,
            opcoes: _opcoesEntrega, orquestrador: _orquestrador, deploys: _deploys, opcoesDaOrquestracao: _opcoes, geradorDeNotas: _gerador);

        private AbrirPipelineEntrada Entrada(string process = "promocao", string env = "hml")
            => new(process, env, _entrega.PublicId, _fluxo.PublicId, Sha, Caminho, "1", null, null, null, false);

        [Fact, DisplayName("1: hml aceito com Features:E5: gera as Notas depois de gravar a Etapa, com a Aplicação e o Fluxo")]
        public async Task GeraDepoisDoCommit()
        {
            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.IsSuccess.Should().BeTrue();
            Received.InOrder(() =>
            {
                _uow.SaveChangesAsync();
                _gerador.GerarAsync(_entrega.AplicacaoId, _fluxo, Arg.Any<CancellationToken>());
            });
        }

        [Fact, DisplayName("14: Features:E5 desligada: o hml é aceito e nenhuma Nota é gerada")]
        public async Task FlagDesligada()
        {
            _opcoes.E5Ligada.Returns(false);

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.IsSuccess.Should().BeTrue();
            await _gerador.DidNotReceiveWithAnyArgs().GerarAsync(default, default!, default);
        }

        [Fact, DisplayName("1: só o hml gera: qa e production não disparam a geração")]
        public async Task SoOHml()
        {
            (await Handler().ExecutarAsync(Entrada("fluxo", "qa"), Ct)).IsSuccess.Should().BeTrue();
            await _gerador.DidNotReceiveWithAnyArgs().GerarAsync(default, default!, default);
        }

        [Fact, DisplayName("1: Projeto da própria Esteira fica fora do esquema: nada é gerado")]
        public async Task ProjetoDaPropriaEsteira()
        {
            var propria = Id(ProjetoEntity.Criar(7, 102, "grupo/esteira-api", "esteira-api", Stack.Dotnet), 10);
            _projetos.ObterPorIdAsync(10, Arg.Any<CancellationToken>()).Returns(propria);

            (await Handler().ExecutarAsync(Entrada(), Ct)).IsSuccess.Should().BeTrue();
            await _gerador.DidNotReceiveWithAnyArgs().GerarAsync(default, default!, default);
        }

        [Fact, DisplayName("2: geração que falha (GitLab fora) não trava o esteira-abrir: 200 com a Etapa gravada")]
        public async Task FalhaDaGeracaoNaoTravaOFluxo()
        {
            _gerador.GerarAsync(default, default!, default).ReturnsForAnyArgs(Result.Falha(NotasErros.LeituraIndisponivel));

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Hml).Estado.Should().Be(EstadoEtapa.Executando);
        }

        [Fact, DisplayName("2: exceção inesperada na geração também não trava o esteira-abrir")]
        public async Task ExcecaoDaGeracaoNaoTravaOFluxo()
        {
            _gerador.GerarAsync(default, default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("boom"));

            var r = await Handler().ExecutarAsync(Entrada(), Ct);

            r.IsSuccess.Should().BeTrue();
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0);
        }
    }
}

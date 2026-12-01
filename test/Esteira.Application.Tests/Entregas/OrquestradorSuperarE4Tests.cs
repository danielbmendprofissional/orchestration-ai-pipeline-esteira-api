using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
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

namespace Esteira.Application.Tests.Entregas
{
    // E4.4 (critério 11): AoSuperarAsync no esteira-abrir do qa: Fluxos mais velhos do Projeto com o qa não aprovado ficam Superados.
    [Trait("Fatia", "E4")]
    public class OrquestradorSuperarE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ProjetoId = 10;
        private static readonly ContextoDaOrquestracao Contexto = new(AppId, PessoaId);

        // Cada leitura do relógio avança um segundo: a ordem de chegada na fila é a ordem das chamadas.
        private sealed class RelogioAvancando : TimeProvider
        {
            private int _n;
            public override DateTimeOffset GetUtcNow() => new(T0.AddSeconds(_n++), TimeSpan.Zero);
        }

        private sealed class OpcoesFalsas(bool ligada) : IOpcoesDaOrquestracao
        {
            public bool E4Ligada { get; } = ligada;
        }

        private sealed class Ocupacoes : IOcupacaoAmbienteRepositorio
        {
            public List<OcupacaoAmbienteEntity> Linhas { get; } = [];

            public Task<OcupacaoAmbienteEntity?> ObterAsync(long projetoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default)
                => Task.FromResult(Linhas.FirstOrDefault(o => o.ProjetoId == projetoId && o.Ambiente == ambiente));

            public async Task<Result> ReservarAsync(long projetoId, AmbienteDeploy ambiente, long fluxoId, DateTime quando, CancellationToken cancellationToken = default)
            {
                var atual = await ObterAsync(projetoId, ambiente, cancellationToken);
                var r = OcupacaoAmbienteEntity.Reservar(atual, projetoId, ambiente, fluxoId, quando);
                if (!r.IsSuccess)
                    return Result.Falha([.. r.Errors]);
                if (r.Value is { } nova && !ReferenceEquals(nova, atual))
                    Linhas.Add(nova);
                return Result.Sucesso();
            }

            public async Task<Result> LiberarAsync(long projetoId, AmbienteDeploy ambiente, long fluxoId, CancellationToken cancellationToken = default)
            {
                var atual = await ObterAsync(projetoId, ambiente, cancellationToken);
                if (atual is null)
                    return Result.Sucesso();
                var r = atual.Liberar(fluxoId);
                if (r.IsSuccess)
                    Linhas.Remove(atual);
                return r;
            }
        }

        private sealed class Filas : IFilaAmbienteRepositorio
        {
            public List<FilaAmbienteEntity> Linhas { get; } = [];

            public Task<IReadOnlyList<FilaAmbienteEntity>> ListarAsync(long projetoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default)
                => Task.FromResult<IReadOnlyList<FilaAmbienteEntity>>(Linhas
                    .Where(f => f.ProjetoId == projetoId && f.Ambiente == ambiente).OrderBy(f => f.EntrouEm).ThenBy(f => f.Id).ToList());

            public Task AdicionarAsync(FilaAmbienteEntity entrada, CancellationToken cancellationToken = default)
            {
                Linhas.Add(entrada);
                return Task.CompletedTask;
            }

            public void Remover(FilaAmbienteEntity entrada) => Linhas.Remove(entrada);
        }

        private readonly Ocupacoes _ocupacoes = new();
        private readonly Filas _fila = new();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly List<AcaoBotEntity> _pedidas = [];
        private readonly ProjetoEntity _projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
        private readonly PessoaEntity _pessoa = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
        private readonly AplicacaoEntity _aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
        private readonly Dictionary<long, FluxoParaDisparo> _porId = [];
        private long _proximoId = 30;

        private readonly List<EntregaEntity> _entregasAbertas = [];
        private readonly IConsultasDaOrquestracao _consultas = Substitute.For<IConsultasDaOrquestracao>();
        private readonly ProjetoEntity _outroProjeto = Id(ProjetoEntity.Criar(AppId, 102, "grupo/web", "web", Stack.Angular), 11);

        public OrquestradorSuperarE4Tests()
        {
            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_projeto);
            _entregas.ObterFluxoParaDisparoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(c => _porId.GetValueOrDefault(c.ArgAt<long>(0)));
            _consultas.ListarEntregasAbertasComFluxosAnterioresAsync(ProjetoId, Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(c => Task.FromResult<IReadOnlyList<EntregaEntity>>(_entregasAbertas.Where(e => e.Situacao == SituacaoEntrega.Aberta).ToList()));
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => _pedidas.Add(a)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private OrquestradorDoFluxo Orquestrador(bool ligada = true)
            => new(new OpcoesFalsas(ligada), _ocupacoes, _fila, _acoes, _entregas, _projetos, _uow, _auditoria, _publicador, new RelogioAvancando(), _consultas);

        // Entrega aberta com um Fluxo no Projeto da API (e, se pedido, outro no Projeto web). Etapas nao-iniciado.
        private (EntregaEntity Entrega, FluxoEntity Api, FluxoEntity? Web) Entrega(long fluxoApiId, bool comWeb = false)
        {
            var itens = new List<FluxoDaEntrega> { new(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]) };
            if (comWeb)
                itens.Add(new FluxoDaEntrega(_outroProjeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("F2", false)]));
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _pessoa, itens, T0).Value, fluxoApiId + 1000);
            var api = Id(entrega.Fluxos[0], fluxoApiId);
            var web = comWeb ? Id(entrega.Fluxos[1], fluxoApiId + 500) : null;
            api.RegistrarSha("0123456789abcdef0123456789abcdef01234567");
            _porId[api.Id] = new FluxoParaDisparo(api, entrega.PublicId);
            _entregasAbertas.Add(entrega);
            return (entrega, api, web);
        }

        private FluxoEntity Novo(long id)
        {
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _pessoa, [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, id + 1000);
            return Id(entrega.Fluxos[0], id);
        }

        private static void QaComPipeline(FluxoEntity fluxo, string status)
        {
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(8123, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            if (status != "executando")
                qa.AplicarStatusDaPipeline(status, T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("11: Fluxo mais velho com o qa falhou fica Superado, a Entrega encerra e a Ação cancelar-pipeline guarda a pipeline do qa")]
        public async Task QaFalhouFicaSuperado()
        {
            var (entrega, velho, _) = Entrega(30);
            QaComPipeline(velho, "failed");
            var novo = Novo(31);

            var r = await Orquestrador().AoSuperarAsync(Contexto, novo, Ct);

            r.IsSuccess.Should().BeTrue();
            velho.Superado.Should().BeTrue();
            velho.SuperadoPorFluxoId.Should().Be(31);
            entrega.Situacao.Should().Be(SituacaoEntrega.Encerrada);
            var acao = _pedidas.Should().ContainSingle().Subject;
            (acao.Tipo, acao.FluxoId, acao.PipelineId, acao.ProjetoId, acao.AplicacaoId).Should().Be((TipoAcaoBot.CancelarPipeline, (long?)30, (long?)8123, ProjetoId, AppId));
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.AcaoId == acao.PublicId && m.Tipo == "cancelar-pipeline"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("11: qa nao-iniciado (sem pipeline) também é Superado; a Ação só apaga a tag (PipelineId nulo)")]
        public async Task QaNaoIniciadoSemPipeline()
        {
            var (_, velho, _) = Entrega(30);

            var r = await Orquestrador().AoSuperarAsync(Contexto, Novo(31), Ct);

            r.IsSuccess.Should().BeTrue();
            velho.Superado.Should().BeTrue();
            _pedidas.Should().ContainSingle().Which.PipelineId.Should().BeNull();
        }

        [Theory, DisplayName("11: Fluxo com o qa concluido ou pulada não é afetado")]
        [InlineData("concluido")]
        [InlineData("pulada")]
        public async Task QaAprovadoSegue(string estado)
        {
            var (entrega, velho, _) = Entrega(30);
            var qa = velho.Etapa(EtapaDoFluxo.Qa);
            if (estado == "pulada")
                qa.Pular("Chefe", "motivo", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            else
            {
                QaComPipeline(velho, "success");
                qa.Aprovar(Id(PessoaEntity.Criar("sub-z", "Z", "z@x.com", T0), 99), 3, false, null, T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
            }

            var r = await Orquestrador().AoSuperarAsync(Contexto, Novo(31), Ct);

            r.IsSuccess.Should().BeTrue();
            velho.Superado.Should().BeFalse();
            entrega.Situacao.Should().Be(SituacaoEntrega.Aberta);
            _pedidas.Should().BeEmpty();
        }

        [Fact, DisplayName("11: Fluxo mais novo que o novo (maior Id) não é Superado")]
        public async Task MaisNovoNaoEhSuperado()
        {
            var (_, outro, _) = Entrega(40);

            var r = await Orquestrador().AoSuperarAsync(Contexto, Novo(31), Ct);

            r.IsSuccess.Should().BeTrue();
            outro.Superado.Should().BeFalse();
            _pedidas.Should().BeEmpty();
        }

        [Fact, DisplayName("11: a Entrega só encerra quando todos os Fluxos estão Superados; sobrando um vivo ela continua aberta")]
        public async Task EntregaComFluxoVivoContinua()
        {
            var (entrega, velhoApi, web) = Entrega(30, comWeb: true);
            QaComPipeline(velhoApi, "failed");

            var r = await Orquestrador().AoSuperarAsync(Contexto, Novo(31), Ct);

            r.IsSuccess.Should().BeTrue();
            velhoApi.Superado.Should().BeTrue();
            web!.Superado.Should().BeFalse();
            entrega.Situacao.Should().Be(SituacaoEntrega.Aberta);
        }

        [Fact, DisplayName("11: o Fluxo Superado solta o hml que ocupava e sai da fila")]
        public async Task SoltaOcupacaoESaiDaFila()
        {
            var (_, velho, _) = Entrega(30);
            QaComPipeline(velho, "failed");
            (await _ocupacoes.ReservarAsync(ProjetoId, AmbienteDeploy.Hml, 30, T0, Ct)).IsSuccess.Should().BeTrue();
            var (_, naFila, _) = Entrega(32);
            QaComPipeline(naFila, "failed");
            var ocupacao = await _ocupacoes.ObterAsync(ProjetoId, AmbienteDeploy.Hml, Ct);
            await _fila.AdicionarAsync(FilaAmbienteEntity.Entrar(ocupacao, [], ProjetoId, AmbienteDeploy.Hml, 32, T0).Value!, Ct);

            var r = await Orquestrador().AoSuperarAsync(Contexto, Novo(33), Ct);

            r.IsSuccess.Should().BeTrue();
            _ocupacoes.Linhas.Should().BeEmpty();
            _fila.Linhas.Should().BeEmpty();
        }

        [Fact, DisplayName("22: com Features:E4 desligada é inerte")]
        public async Task Desligada_Inerte()
        {
            var (_, velho, _) = Entrega(30);

            var r = await Orquestrador(ligada: false).AoSuperarAsync(Contexto, Novo(31), Ct);

            r.IsSuccess.Should().BeTrue();
            velho.Superado.Should().BeFalse();
            _pedidas.Should().BeEmpty();
        }
    }
}

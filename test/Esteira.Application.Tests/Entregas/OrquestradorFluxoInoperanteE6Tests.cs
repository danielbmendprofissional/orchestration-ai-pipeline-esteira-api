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
    // E6.5 (critérios 14 e 18): Fluxo cancelado ou revertido sai da fila (nunca é promovido) e não é Reexecutado. Mesmos fakes em memória da E4.3.
    [Trait("Fatia", "E6")]
    public class OrquestradorFluxoInoperanteE6Tests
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
            // Simula o vencedor da corrida que já soltou a linha: a reserva responde ambiente.ocupado e o Ambiente já está livre.
            public int OcupadoSemOcupante { get; set; }

            public Task<OcupacaoAmbienteEntity?> ObterAsync(long projetoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default)
                => Task.FromResult(Linhas.FirstOrDefault(o => o.ProjetoId == projetoId && o.Ambiente == ambiente));

            public async Task<Result> ReservarAsync(long projetoId, AmbienteDeploy ambiente, long fluxoId, DateTime quando, CancellationToken cancellationToken = default)
            {
                if (OcupadoSemOcupante > 0)
                {
                    OcupadoSemOcupante--;
                    return Result.Falha(OcupacaoAmbienteEntity.Ocupado());
                }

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

        public OrquestradorFluxoInoperanteE6Tests()
        {
            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_projeto);
            _entregas.ObterFluxoParaDisparoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(c => _porId.GetValueOrDefault(c.ArgAt<long>(0)));
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => _pedidas.Add(a)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }


        private OrquestradorDoFluxo Orquestrador(bool ligada = true)
            => new(new OpcoesFalsas(ligada), _ocupacoes, _fila, _acoes, _entregas, _projetos, _uow, _auditoria, _publicador, new RelogioAvancando());

        // Um Fluxo novo do mesmo Projeto, com qa/hml/prd nao-iniciado.
        private FluxoEntity NovoFluxo()
        {
            var id = _proximoId++;
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _pessoa,
                [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], T0).Value, id + 1000);
            var fluxo = Id(entrega.Fluxos[0], id);
            fluxo.RegistrarSha("0123456789abcdef0123456789abcdef01234567");
            _porId[id] = new FluxoParaDisparo(fluxo, entrega.PublicId);
            _entregas.ObterPorPublicIdAsync(entrega.PublicId, Arg.Any<CancellationToken>()).Returns(entrega);
            return fluxo;
        }

        private void Aprovada(FluxoEntity fluxo, EtapaDoFluxo etapa)
        {
            var e = fluxo.Etapa(etapa);
            e.IniciarExecucao(1, T0.AddMinutes(1));
            e.AplicarStatusDaPipeline("success", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            e.Aprovar(Id(PessoaEntity.Criar("sub-z", "Z", "z@x.com", T0), 99), 3, false, null, T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
            fluxo.AplicarAprovacao(T0.AddMinutes(3));
        }

        private async Task Ocupar(FluxoEntity fluxo, AmbienteDeploy ambiente)
            => (await _ocupacoes.ReservarAsync(ProjetoId, ambiente, fluxo.Id, T0, Ct)).IsSuccess.Should().BeTrue();

        private async Task Enfileirar(FluxoEntity fluxo, AmbienteDeploy ambiente, DateTime entrouEm)
        {
            var ocupacao = await _ocupacoes.ObterAsync(ProjetoId, ambiente, Ct);
            var entrada = FilaAmbienteEntity.Entrar(ocupacao, [], ProjetoId, ambiente, fluxo.Id, entrouEm).Value!;
            await _fila.AdicionarAsync(entrada, Ct);
        }

        private static void Cancelado(FluxoEntity fluxo)
            => fluxo.Cancelar(DestinoDoCodigo.Absorver, "motivo com mais de dez caracteres", "sub-x", "Fulano", T0.AddMinutes(30)).IsSuccess.Should().BeTrue();

        private static void Revertido(FluxoEntity fluxo)
        {
            var prd = fluxo.Etapa(EtapaDoFluxo.Prd);
            prd.IniciarExecucao(1, T0.AddMinutes(20));
            prd.AplicarStatusDaPipeline("failed", T0.AddMinutes(21));
            fluxo.RegistrarReversao(500, T0.AddMinutes(30)).IsSuccess.Should().BeTrue();
        }

        [Theory, DisplayName("14/18: a fila descarta o Fluxo cancelado ou revertido e promove o seguinte")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FilaDescartaInoperante(bool revertido)
        {
            var ocupante = NovoFluxo();
            await Ocupar(ocupante, AmbienteDeploy.Hml);
            var inoperante = NovoFluxo();
            Aprovada(inoperante, EtapaDoFluxo.Qa);
            await Enfileirar(inoperante, AmbienteDeploy.Hml, T0.AddMinutes(5));
            var valido = NovoFluxo();
            Aprovada(valido, EtapaDoFluxo.Qa);
            await Enfileirar(valido, AmbienteDeploy.Hml, T0.AddMinutes(6));
            if (revertido)
                Revertido(inoperante);
            else
                Cancelado(inoperante);

            var r = await Orquestrador().AoLiberarAsync(Contexto, ProjetoId, AmbienteDeploy.Hml, Ct);

            r.IsSuccess.Should().BeTrue();
            _ocupacoes.Linhas.Should().ContainSingle(o => o.Ambiente == AmbienteDeploy.Hml).Which.FluxoId.Should().Be(valido.Id);
            _pedidas.Should().ContainSingle().Which.FluxoId.Should().Be(valido.Id);
        }

        [Fact, DisplayName("18: Reexecutar a Etapa que falhou de Fluxo revertido é recusado: etapa.reexecucao-invalida")]
        public async Task ReexecutarRevertidoRecusa()
        {
            var fluxo = NovoFluxo();
            Revertido(fluxo);

            var r = await Orquestrador().ReexecutarAsync(Contexto, fluxo, fluxo.Etapa(EtapaDoFluxo.Prd), Ct);

            r.Errors[0].Code.Should().Be("etapa.reexecucao-invalida");
            _pedidas.Should().BeEmpty();
        }
    }
}

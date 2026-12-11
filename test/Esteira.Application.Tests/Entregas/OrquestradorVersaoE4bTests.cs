using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Orquestracao;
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
    // E4b.2 (critérios 1, 2, 3 e 17): o número X.Y.Z nasce na reserva da produção, na mesma transação, sob Features:E4b (e Features:E4).
    [Trait("Fatia", "E4b")]
    public class OrquestradorVersaoE4bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ProjetoId = 10;
        private static readonly ContextoDaOrquestracao Contexto = new(AppId, PessoaId);

        private sealed class RelogioAvancando : TimeProvider
        {
            private int _n;
            public override DateTimeOffset GetUtcNow() => new(T0.AddSeconds(_n++), TimeSpan.Zero);
        }

        private sealed class OpcoesFalsas(bool e4, bool e4b) : IOpcoesDaOrquestracao
        {
            public bool E4Ligada { get; } = e4;
            public bool E4bLigada { get; } = e4b;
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
        private readonly ProjetoEntity _projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
        private readonly PessoaEntity _pessoa = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
        private readonly AplicacaoEntity _aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
        private readonly Dictionary<long, FluxoParaDisparo> _porId = [];
        private long _proximoId = 30;
        private string[] _versoes = [];

        public OrquestradorVersaoE4bTests()
        {
            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_projeto);
            _entregas.ObterFluxoParaDisparoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(c => _porId.GetValueOrDefault(c.ArgAt<long>(0)));
            _acoes.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _entregas.ListarVersoesDoProjetoAsync(ProjetoId, Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<string>>(_versoes));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private OrquestradorDoFluxo Orquestrador(bool e4 = true, bool e4b = true)
            => new(new OpcoesFalsas(e4, e4b), _ocupacoes, _fila, _acoes, _entregas, _projetos, _uow, _auditoria, _publicador, new RelogioAvancando());

        private FluxoEntity NovoFluxo(TipoMudanca tipo = TipoMudanca.Minor)
        {
            var id = _proximoId++;
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _pessoa,
                [new FluxoDaEntrega(_projeto, true, tipo, [new FatiaDaEntrega("B2", false)])], T0).Value, id + 1000);
            var fluxo = Id(entrega.Fluxos[0], id);
            fluxo.RegistrarSha("0123456789abcdef0123456789abcdef01234567");
            _porId[id] = new FluxoParaDisparo(fluxo, entrega.PublicId);
            return fluxo;
        }

        private async Task Ocupar(FluxoEntity fluxo, AmbienteDeploy ambiente)
            => (await _ocupacoes.ReservarAsync(ProjetoId, ambiente, fluxo.Id, T0, Ct)).IsSuccess.Should().BeTrue();

        private async Task Enfileirar(FluxoEntity fluxo, AmbienteDeploy ambiente, DateTime entrouEm)
        {
            var ocupacao = await _ocupacoes.ObterAsync(ProjetoId, ambiente, Ct);
            var entrada = FilaAmbienteEntity.Entrar(ocupacao, [], ProjetoId, ambiente, fluxo.Id, entrouEm).Value!;
            await _fila.AdicionarAsync(entrada, Ct);
        }

        [Theory, DisplayName("1: confirmar a produção livre num Projeto sem versão grava 1.0.0, qualquer que seja o tipo")]
        [InlineData(TipoMudanca.Minor)]
        [InlineData(TipoMudanca.Major)]
        public async Task PrimeiraVersao(TipoMudanca tipo)
        {
            var fluxo = NovoFluxo(tipo);

            var r = await Orquestrador().AoConfirmarProducaoAsync(Contexto, fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            fluxo.Versao.Should().Be("1.0.0");
            _ocupacoes.Linhas.Should().ContainSingle(o => o.Ambiente == AmbienteDeploy.Producao && o.FluxoId == fluxo.Id);
        }

        [Theory, DisplayName("2: com versões no Projeto, soma sobre a maior (numérica, não por texto): minor X.Y+1.0, major X+1.0.0")]
        [InlineData(TipoMudanca.Minor, "1.11.0")]
        [InlineData(TipoMudanca.Major, "2.0.0")]
        public async Task SomaSobreAMaior(TipoMudanca tipo, string esperada)
        {
            _versoes = ["1.9.0", "1.10.3", "0.20.0"];
            var fluxo = NovoFluxo(tipo);

            (await Orquestrador().AoConfirmarProducaoAsync(Contexto, fluxo, Ct)).IsSuccess.Should().BeTrue();

            fluxo.Versao.Should().Be(esperada);
        }

        [Fact, DisplayName("1: o Atalho (qa e hml puladas) reserva a produção e grava o número")]
        public async Task Atalho()
        {
            _versoes = ["3.2.0"];
            var fluxo = NovoFluxo();
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("Chefe", "incidente em produção", T0).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Hml).Pular("Chefe", "incidente em produção", T0).IsSuccess.Should().BeTrue();

            (await Orquestrador().AoConfirmarProducaoAsync(Contexto, fluxo, Ct)).IsSuccess.Should().BeTrue();

            fluxo.Versao.Should().Be("3.3.0");
        }

        [Fact, DisplayName("3: Fluxo na fila da produção não recebe número; promovido, calcula sobre as versões gravadas naquele momento")]
        public async Task FilaSemNumeroEPromovidoComVersoesDeAgora()
        {
            _versoes = ["1.4.0"];
            var ocupante = NovoFluxo();
            await Ocupar(ocupante, AmbienteDeploy.Producao);
            var espera = NovoFluxo();

            (await Orquestrador().AoConfirmarProducaoAsync(Contexto, espera, Ct)).IsSuccess.Should().BeTrue();

            _fila.Linhas.Should().ContainSingle(f => f.FluxoId == espera.Id && f.Ambiente == AmbienteDeploy.Producao);
            espera.Versao.Should().BeNull();

            // Enquanto esperava, o ocupante publicou a 2.0.0.
            _versoes = ["1.4.0", "2.0.0"];
            (await Orquestrador().AoLiberarAsync(Contexto, ProjetoId, AmbienteDeploy.Producao, Ct)).IsSuccess.Should().BeTrue();

            _ocupacoes.Linhas.Should().ContainSingle(o => o.Ambiente == AmbienteDeploy.Producao && o.FluxoId == espera.Id);
            espera.Versao.Should().Be("2.1.0");
        }

        [Fact, DisplayName("16: Features:E4b desligada: comportamento da E4, nenhum número gravado")]
        public async Task FlagE4bDesligada()
        {
            _versoes = ["1.0.0"];
            var fluxo = NovoFluxo();

            (await Orquestrador(e4b: false).AoConfirmarProducaoAsync(Contexto, fluxo, Ct)).IsSuccess.Should().BeTrue();

            fluxo.Versao.Should().BeNull();
            _ocupacoes.Linhas.Should().ContainSingle(o => o.Ambiente == AmbienteDeploy.Producao);
            await _entregas.DidNotReceive().ListarVersoesDoProjetoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("16: Features:E4b ligada com Features:E4 desligada: nada acontece")]
        public async Task SemE4NaoHaNumero()
        {
            var fluxo = NovoFluxo();

            (await Orquestrador(e4: false, e4b: true).AoConfirmarProducaoAsync(Contexto, fluxo, Ct)).IsSuccess.Should().BeTrue();

            fluxo.Versao.Should().BeNull();
            _ocupacoes.Linhas.Should().BeEmpty();
        }

        [Fact, DisplayName("17: Projeto da própria Esteira (ESTEIRA_FALLBACK) não recebe número")]
        public async Task ProjetoDaPropriaEsteira()
        {
            var fallback = Id(ProjetoEntity.Criar(AppId, 102, "grupo/esteira-api", "esteira-api", Stack.Dotnet), ProjetoId);
            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(fallback);
            var fluxo = NovoFluxo();

            (await Orquestrador().AoConfirmarProducaoAsync(Contexto, fluxo, Ct)).IsSuccess.Should().BeTrue();

            fluxo.Versao.Should().BeNull();
        }
    }
}

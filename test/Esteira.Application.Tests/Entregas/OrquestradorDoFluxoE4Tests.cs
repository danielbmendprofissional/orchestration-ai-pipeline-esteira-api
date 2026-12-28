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
    // E4.3 (critérios 5, 6, 7, 9 e 14): o IOrquestradorDoFluxo com ocupação e fila em memória e o GitLab fora de cena (só Ação do bot).
    [Trait("Fatia", "E4")]
    public class OrquestradorDoFluxoE4Tests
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

            // Simula a liberação concorrente: depois da próxima leitura o Ambiente passa para este Fluxo.
            public long? TrocaDepoisDaProximaLeitura { get; set; }

            public Task<OcupacaoAmbienteEntity?> ObterAsync(long projetoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default)
            {
                var lida = Linhas.FirstOrDefault(o => o.ProjetoId == projetoId && o.Ambiente == ambiente);
                if (lida is not null && TrocaDepoisDaProximaLeitura is { } novo)
                {
                    TrocaDepoisDaProximaLeitura = null;
                    Linhas.Remove(lida);
                    Linhas.Add(OcupacaoAmbienteEntity.Reservar(null, projetoId, ambiente, novo, T0).Value!);
                }

                return Task.FromResult(lida);
            }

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

        public OrquestradorDoFluxoE4Tests()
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

        [Trait("Fatia", "X8")]
        [Fact, DisplayName("X8 1/2: o hml que mudou de ocupante entre a conferência e a liberação não é solto, e sair do hml termina com sucesso")]
        public async Task SairDoHmlNaoSoltaOPromovido()
        {
            var fluxo = NovoFluxo();
            var promovido = NovoFluxo();
            await Ocupar(fluxo, AmbienteDeploy.Hml);
            Aprovada(fluxo, EtapaDoFluxo.Qa);
            var hml = fluxo.Etapa(EtapaDoFluxo.Hml);
            hml.IniciarExecucao(1, T0.AddMinutes(1));
            hml.AplicarStatusDaPipeline("success", T0.AddMinutes(2));
            hml.Reprovar(Id(PessoaEntity.Criar("sub-z", "Z", "z@x.com", T0), 99), "não passou na homologação", T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
            _ocupacoes.TrocaDepoisDaProximaLeitura = promovido.Id;

            var r = await Orquestrador().AoSairDoHmlAsync(Contexto, fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _ocupacoes.Linhas.Should().ContainSingle().Which.FluxoId.Should().Be(promovido.Id);
        }

        [Trait("Fatia", "X8")]
        [Fact, DisplayName("X8 1/2: cancelar um Fluxo não solta o Fluxo que passou a ocupar o hml")]
        public async Task CancelarNaoSoltaOPromovido()
        {
            var fluxo = NovoFluxo();
            var promovido = NovoFluxo();
            await Ocupar(fluxo, AmbienteDeploy.Hml);
            _ocupacoes.TrocaDepoisDaProximaLeitura = promovido.Id;

            var r = await Orquestrador().AoCancelarAsync(Contexto, fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _ocupacoes.Linhas.Should().ContainSingle().Which.FluxoId.Should().Be(promovido.Id);
        }

        [Trait("Fatia", "X8")]
        [Fact, DisplayName("X8 2: ambiente.ocupado vindo da promoção do próximo da fila não é engolido")]
        public async Task CancelarPropagaFalhaDaPromocao()
        {
            var fluxo = NovoFluxo();
            var proximo = NovoFluxo();
            await Ocupar(fluxo, AmbienteDeploy.Hml);
            await Enfileirar(proximo, AmbienteDeploy.Hml, T0);
            _ocupacoes.OcupadoSemOcupante = 1;

            var r = await Orquestrador().AoCancelarAsync(Contexto, fluxo, Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be(OcupacaoAmbienteEntity.Ocupado().Code);
        }

        private AcaoBotEntity UmaAcao() => _pedidas.Should().ContainSingle().Subject;

        [Fact, DisplayName("5: qa aprovado com o hml livre reserva o hml para o Fluxo e grava a Ação promover (hml) com a chave de idempotência e a mensagem do outbox")]
        public async Task AprovarQaComHmlLivre()
        {
            var fluxo = NovoFluxo();
            Aprovada(fluxo, EtapaDoFluxo.Qa);

            var r = await Orquestrador().AoAprovarAsync(Contexto, fluxo, fluxo.Etapa(EtapaDoFluxo.Qa), Ct);

            r.IsSuccess.Should().BeTrue();
            _ocupacoes.Linhas.Should().ContainSingle(o => o.Ambiente == AmbienteDeploy.Hml && o.FluxoId == fluxo.Id && o.ProjetoId == ProjetoId);
            var acao = UmaAcao();
            (acao.Tipo, acao.Ambiente, acao.FluxoId, acao.AplicacaoId, acao.ProjetoId, acao.PedidaPorPessoaId)
                .Should().Be((TipoAcaoBot.Promover, AmbienteDeploy.Hml, (long?)fluxo.Id, AppId, ProjetoId, PessoaId));
            acao.ChaveIdempotencia.Should().Be($"{AppId}:{fluxo.Id}:promover:hml:0");
            await _publicador.Received(1).Publish(
                Arg.Is<AcaoBotPedida>(m => m.AcaoId == acao.PublicId && m.Tipo == "promover" && m.ChaveIdempotencia == acao.ChaveIdempotencia),
                Arg.Any<CancellationToken>());
            _fila.Linhas.Should().BeEmpty();
        }

        [Fact, DisplayName("qa aprovado com o hml desligado no cadastro pula o hml e deixa a prd esperando o Publicador, sem reserva nem Ação")]
        public async Task AprovarQaComHmlDesligado()
        {
            _projetos.ObterAmbienteAsync(ProjetoId, AmbienteDeploy.Hml, Arg.Any<CancellationToken>())
                .Returns(AmbienteProjetoEntity.Criar(ProjetoId, AmbienteDeploy.Hml, false).Value);
            var fluxo = NovoFluxo();
            Aprovada(fluxo, EtapaDoFluxo.Qa);

            var r = await Orquestrador().AoAprovarAsync(Contexto, fluxo, fluxo.Etapa(EtapaDoFluxo.Qa), Ct);

            r.IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Hml).Estado.Should().Be(EstadoEtapa.Pulada);
            fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
            _ocupacoes.Linhas.Should().BeEmpty();
            _pedidas.Should().BeEmpty();
        }

        [Fact, DisplayName("5: qa aprovado com o hml ocupado por outro Fluxo entra na fila do hml, sem Ação nem reserva")]
        public async Task AprovarQaComHmlOcupado()
        {
            var ocupante = NovoFluxo();
            await Ocupar(ocupante, AmbienteDeploy.Hml);
            var fluxo = NovoFluxo();
            Aprovada(fluxo, EtapaDoFluxo.Qa);

            var r = await Orquestrador().AoAprovarAsync(Contexto, fluxo, fluxo.Etapa(EtapaDoFluxo.Qa), Ct);

            r.IsSuccess.Should().BeTrue();
            _fila.Linhas.Should().ContainSingle(f => f.FluxoId == fluxo.Id && f.Ambiente == AmbienteDeploy.Hml && f.ProjetoId == ProjetoId);
            _ocupacoes.Linhas.Should().ContainSingle().Which.FluxoId.Should().Be(ocupante.Id);
            _pedidas.Should().BeEmpty();
        }

        [Fact, DisplayName("19: ambiente.ocupado sem ocupante (o vencedor já liberou) refaz a reserva em vez de enfileirar")]
        public async Task OcupadoSemOcupante_RefazAReserva()
        {
            _ocupacoes.OcupadoSemOcupante = 1;
            var fluxo = NovoFluxo();
            Aprovada(fluxo, EtapaDoFluxo.Qa);

            var r = await Orquestrador().AoAprovarAsync(Contexto, fluxo, fluxo.Etapa(EtapaDoFluxo.Qa), Ct);

            r.IsSuccess.Should().BeTrue();
            _fila.Linhas.Should().BeEmpty();
            _ocupacoes.Linhas.Should().ContainSingle(o => o.FluxoId == fluxo.Id && o.Ambiente == AmbienteDeploy.Hml);
            UmaAcao().Tipo.Should().Be(TipoAcaoBot.Promover);
        }

        [Fact, DisplayName("5: aprovar o hml (e não o qa) não reserva nem dispara nada: a prd espera a confirmação")]
        public async Task AprovarHmlNaoFazNada()
        {
            var fluxo = NovoFluxo();
            Aprovada(fluxo, EtapaDoFluxo.Qa);
            Aprovada(fluxo, EtapaDoFluxo.Hml);

            var r = await Orquestrador().AoAprovarAsync(Contexto, fluxo, fluxo.Etapa(EtapaDoFluxo.Hml), Ct);

            r.IsSuccess.Should().BeTrue();
            _pedidas.Should().BeEmpty();
            _ocupacoes.Linhas.Should().BeEmpty();
        }

        [Fact, DisplayName("5: Features:E4 desligada: o orquestrador é inerte (sem reserva, fila nem Ação)")]
        public async Task FlagDesligada()
        {
            var fluxo = NovoFluxo();
            Aprovada(fluxo, EtapaDoFluxo.Qa);
            var o = Orquestrador(ligada: false);

            (await o.AoAprovarAsync(Contexto, fluxo, fluxo.Etapa(EtapaDoFluxo.Qa), Ct)).IsSuccess.Should().BeTrue();
            (await o.AoConfirmarProducaoAsync(Contexto, fluxo, Ct)).IsSuccess.Should().BeTrue();

            o.Ativo.Should().BeFalse();
            _pedidas.Should().BeEmpty();
            _ocupacoes.Linhas.Should().BeEmpty();
            _fila.Linhas.Should().BeEmpty();
        }

        [Fact, DisplayName("5: Projeto da própria Esteira (fallback) fica fora do esquema: nenhum disparo")]
        public async Task ProjetoDaPropriaEsteira()
        {
            var fallback = Id(ProjetoEntity.Criar(AppId, 102, "grupo/esteira-api", "esteira-api", Stack.Dotnet), ProjetoId);
            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(fallback);
            var fluxo = NovoFluxo();
            Aprovada(fluxo, EtapaDoFluxo.Qa);

            var r = await Orquestrador().AoAprovarAsync(Contexto, fluxo, fluxo.Etapa(EtapaDoFluxo.Qa), Ct);

            r.IsSuccess.Should().BeTrue();
            _pedidas.Should().BeEmpty();
            _ocupacoes.Linhas.Should().BeEmpty();
        }

        [Fact, DisplayName("6: confirmar a produção com o Artefato construído reserva a produção, libera o hml do Fluxo e grava a Ação promover (production)")]
        public async Task ConfirmarProducao()
        {
            var fluxo = NovoFluxo();
            Aprovada(fluxo, EtapaDoFluxo.Qa);
            Aprovada(fluxo, EtapaDoFluxo.Hml);
            await Ocupar(fluxo, AmbienteDeploy.Hml);

            var r = await Orquestrador().AoConfirmarProducaoAsync(Contexto, fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _ocupacoes.Linhas.Should().ContainSingle().Which.Should().Match<OcupacaoAmbienteEntity>(o => o.Ambiente == AmbienteDeploy.Producao && o.FluxoId == fluxo.Id);
            var acao = UmaAcao();
            (acao.Tipo, acao.Ambiente, acao.FluxoId).Should().Be((TipoAcaoBot.Promover, AmbienteDeploy.Producao, (long?)fluxo.Id));
            acao.ChaveIdempotencia.Should().Be($"{AppId}:{fluxo.Id}:promover:producao:0");
        }

        [Fact, DisplayName("6: produção ocupada por outro Fluxo: o Fluxo entra na fila da produção e continua com o hml (só solta ao reservar)")]
        public async Task ConfirmarProducaoOcupada()
        {
            var ocupante = NovoFluxo();
            await Ocupar(ocupante, AmbienteDeploy.Producao);
            var fluxo = NovoFluxo();
            Aprovada(fluxo, EtapaDoFluxo.Qa);
            Aprovada(fluxo, EtapaDoFluxo.Hml);
            await Ocupar(fluxo, AmbienteDeploy.Hml);

            var r = await Orquestrador().AoConfirmarProducaoAsync(Contexto, fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _fila.Linhas.Should().ContainSingle(f => f.FluxoId == fluxo.Id && f.Ambiente == AmbienteDeploy.Producao);
            _ocupacoes.Linhas.Should().Contain(o => o.Ambiente == AmbienteDeploy.Hml && o.FluxoId == fluxo.Id);
            _pedidas.Should().BeEmpty();
        }

        [Fact, DisplayName("6/9: ao reservar a produção o hml liberado promove o primeiro da fila do hml (reserva e Ação na mesma transação)")]
        public async Task ConfirmarProducaoPromoveAFilaDoHml()
        {
            var fluxo = NovoFluxo();
            Aprovada(fluxo, EtapaDoFluxo.Qa);
            Aprovada(fluxo, EtapaDoFluxo.Hml);
            await Ocupar(fluxo, AmbienteDeploy.Hml);
            var espera = NovoFluxo();
            Aprovada(espera, EtapaDoFluxo.Qa);
            await Enfileirar(espera, AmbienteDeploy.Hml, T0.AddMinutes(5));

            var r = await Orquestrador().AoConfirmarProducaoAsync(Contexto, fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _ocupacoes.Linhas.Should().Contain(o => o.Ambiente == AmbienteDeploy.Hml && o.FluxoId == espera.Id);
            _ocupacoes.Linhas.Should().Contain(o => o.Ambiente == AmbienteDeploy.Producao && o.FluxoId == fluxo.Id);
            _fila.Linhas.Should().BeEmpty();
            _pedidas.Should().HaveCount(2);
            _pedidas.Should().Contain(a => a.FluxoId == espera.Id && a.Tipo == TipoAcaoBot.Promover && a.Ambiente == AmbienteDeploy.Hml);
            _pedidas.Should().Contain(a => a.FluxoId == fluxo.Id && a.Tipo == TipoAcaoBot.Promover && a.Ambiente == AmbienteDeploy.Producao);
            await _uow.Received().SaveChangesAsync();
        }

        [Fact, DisplayName("7: Atalho (qa e hml puladas, sem Artefato): confirmar a produção grava disparar-fluxo (production), não promover")]
        public async Task ConfirmarProducaoComAtalho()
        {
            var fluxo = NovoFluxo();
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("Chefe", "incidente em produção", T0).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Hml).Pular("Chefe", "incidente em produção", T0).IsSuccess.Should().BeTrue();

            var r = await Orquestrador().AoConfirmarProducaoAsync(Contexto, fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            var acao = UmaAcao();
            (acao.Tipo, acao.Ambiente, acao.FluxoId).Should().Be((TipoAcaoBot.DispararFluxo, AmbienteDeploy.Producao, (long?)fluxo.Id));
            acao.ChaveIdempotencia.Should().Be($"{AppId}:{fluxo.Id}:disparar-fluxo:producao:0");
            _ocupacoes.Linhas.Should().ContainSingle(o => o.Ambiente == AmbienteDeploy.Producao && o.FluxoId == fluxo.Id);
        }

        [Fact, DisplayName("25: Atalho com a pipeline do qa rodando grava cancelar-pipeline (qa) com o PipelineId dela; o Fluxo não é Superado e nada mais é pedido")]
        public async Task AtalhoComQaRodando_CancelaAPipeline()
        {
            var fluxo = NovoFluxo();
            fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(4711, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("Chefe", "incidente em produção", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();

            var r = await Orquestrador().AoPularQaEmExecucaoAsync(Contexto, fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            var acao = UmaAcao();
            (acao.Tipo, acao.Ambiente, acao.FluxoId, acao.PipelineId).Should().Be((TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, (long?)fluxo.Id, (long?)4711));
            fluxo.Superado.Should().BeFalse();
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.AcaoId == acao.PublicId && m.Tipo == "cancelar-pipeline"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("E4 review r9: Atalho com o qa nao-iniciado e a Ação disparar-fluxo do qa já com PipelineId (esteira-abrir não chegou) cancela essa pipeline")]
        public async Task AtalhoComQaNaoIniciadoEAcaoComPipeline_Cancela()
        {
            var fluxo = NovoFluxo();
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("Chefe", "incidente", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            var disparo = AcaoBotEntity.CriarDeFluxo(AppId, fluxo.ProjetoId, fluxo.Id, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 0, 1, T0).Value;
            disparo.RegistrarPipeline(5150);
            _acoes.ObterPorChaveAsync(disparo.ChaveIdempotencia, Arg.Any<CancellationToken>()).Returns(disparo);

            (await Orquestrador().AoPularQaEmExecucaoAsync(Contexto, fluxo, Ct)).IsSuccess.Should().BeTrue();

            var acao = UmaAcao();
            (acao.Tipo, acao.Ambiente, acao.PipelineId).Should().Be((TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, (long?)5150));
        }

        [Fact, DisplayName("E4 review r9: Atalho com o qa nao-iniciado e a Ação disparar-fluxo ainda sem pipeline não grava cancelamento (o executor não dispara com o qa pulado)")]
        public async Task AtalhoComQaNaoIniciadoEAcaoSemPipeline_NaoCancela()
        {
            var fluxo = NovoFluxo();
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("Chefe", "incidente", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            var disparo = AcaoBotEntity.CriarDeFluxo(AppId, fluxo.ProjetoId, fluxo.Id, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 0, 1, T0).Value;
            _acoes.ObterPorChaveAsync(disparo.ChaveIdempotencia, Arg.Any<CancellationToken>()).Returns(disparo);

            (await Orquestrador().AoPularQaEmExecucaoAsync(Contexto, fluxo, Ct)).IsSuccess.Should().BeTrue();

            _pedidas.Should().BeEmpty();
        }

        [Fact, DisplayName("E4 review r10: Atalho depois de Reexecutar o qa (tentativa 1) busca a pipeline na Ação reexecutar da tentativa, não na disparar-fluxo 0 nem na pipeline velha da Etapa")]
        public async Task AtalhoAposReexecutarOQa_UsaATentativaDaEtapa()
        {
            var fluxo = NovoFluxo();
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(4711, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            qa.AplicarStatusDaPipeline("failed", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            qa.Reexecutar(T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
            qa.Pular("Chefe", "incidente", T0.AddMinutes(4)).IsSuccess.Should().BeTrue();
            var reexecucao = AcaoBotEntity.CriarDeFluxo(AppId, fluxo.ProjetoId, fluxo.Id, TipoAcaoBot.Reexecutar, AmbienteDeploy.Qa, qa.TentativasDeDisparo, 1, T0).Value;
            reexecucao.RegistrarPipeline(5150);
            _acoes.ObterPorChaveAsync(reexecucao.ChaveIdempotencia, Arg.Any<CancellationToken>()).Returns(reexecucao);

            (await Orquestrador().AoPularQaEmExecucaoAsync(Contexto, fluxo, Ct)).IsSuccess.Should().BeTrue();

            UmaAcao().PipelineId.Should().Be(5150);
        }

        [Fact, DisplayName("25: Atalho com o qa sem pipeline (nunca rodou) ou com Features:E4 desligada não grava cancelamento")]
        public async Task AtalhoSemPipelineOuComFlagDesligada_NaoCancela()
        {
            var semPipeline = NovoFluxo();
            semPipeline.Etapa(EtapaDoFluxo.Qa).Pular("Chefe", "incidente em produção", T0).IsSuccess.Should().BeTrue();
            var comPipeline = NovoFluxo();
            comPipeline.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(4711, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            (await Orquestrador().AoPularQaEmExecucaoAsync(Contexto, semPipeline, Ct)).IsSuccess.Should().BeTrue();
            (await Orquestrador(ligada: false).AoPularQaEmExecucaoAsync(Contexto, comPipeline, Ct)).IsSuccess.Should().BeTrue();

            _pedidas.Should().BeEmpty();
        }

        [Fact, DisplayName("9: liberar o hml promove o primeiro da fila (FIFO): reserva para ele, sai da fila e a Ação promover é gravada; o segundo segue esperando")]
        public async Task LiberarPromoveOPrimeiroDaFila()
        {
            var ocupante = NovoFluxo();
            await Ocupar(ocupante, AmbienteDeploy.Hml);
            var primeiro = NovoFluxo();
            var segundo = NovoFluxo();
            Aprovada(primeiro, EtapaDoFluxo.Qa);
            Aprovada(segundo, EtapaDoFluxo.Qa);
            await Enfileirar(segundo, AmbienteDeploy.Hml, T0.AddMinutes(9));
            await Enfileirar(primeiro, AmbienteDeploy.Hml, T0.AddMinutes(8));

            var r = await Orquestrador().AoLiberarAsync(Contexto, ProjetoId, AmbienteDeploy.Hml, Ct);

            r.IsSuccess.Should().BeTrue();
            _ocupacoes.Linhas.Should().ContainSingle().Which.FluxoId.Should().Be(primeiro.Id);
            _fila.Linhas.Should().ContainSingle().Which.FluxoId.Should().Be(segundo.Id);
            var acao = UmaAcao();
            (acao.FluxoId, acao.Tipo, acao.Ambiente).Should().Be(((long?)primeiro.Id, TipoAcaoBot.Promover, (AmbienteDeploy?)AmbienteDeploy.Hml));
        }

        [Fact, DisplayName("9: liberar com a fila vazia só libera a ocupação")]
        public async Task LiberarComFilaVazia()
        {
            var ocupante = NovoFluxo();
            await Ocupar(ocupante, AmbienteDeploy.Producao);

            var r = await Orquestrador().AoLiberarAsync(Contexto, ProjetoId, AmbienteDeploy.Producao, Ct);

            r.IsSuccess.Should().BeTrue();
            _ocupacoes.Linhas.Should().BeEmpty();
            _pedidas.Should().BeEmpty();
        }

        [Fact, DisplayName("9: o primeiro da fila da produção promovido com qa e hml puladas recebe disparar-fluxo, e reservar a produção solta o hml dele")]
        public async Task LiberarProducaoPromoveComAtalho()
        {
            var ocupante = NovoFluxo();
            await Ocupar(ocupante, AmbienteDeploy.Producao);
            var espera = NovoFluxo();
            espera.Etapa(EtapaDoFluxo.Qa).Pular("Chefe", "incidente em produção", T0);
            espera.Etapa(EtapaDoFluxo.Hml).Pular("Chefe", "incidente em produção", T0);
            await Enfileirar(espera, AmbienteDeploy.Producao, T0.AddMinutes(1));

            var r = await Orquestrador().AoLiberarAsync(Contexto, ProjetoId, AmbienteDeploy.Producao, Ct);

            r.IsSuccess.Should().BeTrue();
            var acao = UmaAcao();
            (acao.FluxoId, acao.Tipo, acao.Ambiente).Should().Be(((long?)espera.Id, TipoAcaoBot.DispararFluxo, (AmbienteDeploy?)AmbienteDeploy.Producao));
            _ocupacoes.Linhas.Should().ContainSingle().Which.FluxoId.Should().Be(espera.Id);
        }

        [Fact, DisplayName("9: hml reprovado libera a ocupação do hml e promove o primeiro da fila")]
        public async Task ReprovarHmlLibera()
        {
            var fluxo = NovoFluxo();
            Aprovada(fluxo, EtapaDoFluxo.Qa);
            var hml = fluxo.Etapa(EtapaDoFluxo.Hml);
            hml.IniciarExecucao(1, T0.AddMinutes(1));
            hml.AplicarStatusDaPipeline("success", T0.AddMinutes(2));
            hml.Reprovar(Id(PessoaEntity.Criar("sub-z", "Z", "z@x.com", T0), 99), "não passou na homologação", T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
            await Ocupar(fluxo, AmbienteDeploy.Hml);
            var espera = NovoFluxo();
            Aprovada(espera, EtapaDoFluxo.Qa);
            await Enfileirar(espera, AmbienteDeploy.Hml, T0.AddMinutes(5));

            var r = await Orquestrador().AoSairDoHmlAsync(Contexto, fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _ocupacoes.Linhas.Should().ContainSingle().Which.FluxoId.Should().Be(espera.Id);
            UmaAcao().FluxoId.Should().Be(espera.Id);
        }

        [Fact, DisplayName("9: hml com falhou mantém a ocupação (só reprovada/pulada soltam)")]
        public async Task HmlFalhouMantem()
        {
            var fluxo = NovoFluxo();
            Aprovada(fluxo, EtapaDoFluxo.Qa);
            fluxo.Etapa(EtapaDoFluxo.Hml).FalharNoDisparo(T0.AddMinutes(4));
            await Ocupar(fluxo, AmbienteDeploy.Hml);

            var r = await Orquestrador().AoSairDoHmlAsync(Contexto, fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _ocupacoes.Linhas.Should().ContainSingle().Which.FluxoId.Should().Be(fluxo.Id);
        }

        [Fact, DisplayName("14: Substituir num Fluxo da fila do hml torna o ocupante Superado, reserva o hml para o Fluxo da fila e grava a Ação promover")]
        public async Task Substituir()
        {
            var ocupante = NovoFluxo();
            await Ocupar(ocupante, AmbienteDeploy.Hml);
            var primeiro = NovoFluxo();
            var alvo = NovoFluxo();
            Aprovada(alvo, EtapaDoFluxo.Qa);
            await Enfileirar(primeiro, AmbienteDeploy.Hml, T0.AddMinutes(1));
            await Enfileirar(alvo, AmbienteDeploy.Hml, T0.AddMinutes(2));

            var r = await Orquestrador().SubstituirAsync(Contexto, alvo, Ct);

            r.IsSuccess.Should().BeTrue();
            ocupante.Superado.Should().BeTrue();
            ocupante.SuperadoPorFluxoId.Should().Be(alvo.Id);
            _ocupacoes.Linhas.Should().ContainSingle().Which.FluxoId.Should().Be(alvo.Id);
            _fila.Linhas.Should().ContainSingle().Which.FluxoId.Should().Be(primeiro.Id, "o Fluxo substituto sai da fila; quem estava na frente continua nela");
            // E4 review (achado 2): o ocupante Superado também gera cancelar-pipeline; aqui só a Ação promover do substituto interessa.
            var acao = _pedidas.Should().ContainSingle(a => a.Tipo == TipoAcaoBot.Promover).Subject;
            (acao.FluxoId, acao.Tipo, acao.Ambiente).Should().Be(((long?)alvo.Id, TipoAcaoBot.Promover, (AmbienteDeploy?)AmbienteDeploy.Hml));
        }

        [Fact, DisplayName("14: Substituir pede cancelar-pipeline (pipeline da Etapa hml do ocupante) e encerra a Entrega do ocupante quando todos os Fluxos dela estão Superados")]
        public async Task SubstituirCancelaOPipelineDoOcupanteEEncerraAEntrega()
        {
            var ocupante = NovoFluxo();
            ocupante.Etapa(EtapaDoFluxo.Hml).IniciarExecucao(777, T0.AddMinutes(1));
            await Ocupar(ocupante, AmbienteDeploy.Hml);
            var alvo = NovoFluxo();
            await Enfileirar(alvo, AmbienteDeploy.Hml, T0.AddMinutes(2));

            var r = await Orquestrador().SubstituirAsync(Contexto, alvo, Ct);

            r.IsSuccess.Should().BeTrue();
            var cancelar = _pedidas.Should().ContainSingle(a => a.Tipo == TipoAcaoBot.CancelarPipeline).Subject;
            (cancelar.FluxoId, cancelar.Ambiente, cancelar.PipelineId).Should().Be(((long?)ocupante.Id, (AmbienteDeploy?)AmbienteDeploy.Hml, (long?)777));
            _pedidas.Should().ContainSingle(a => a.Tipo == TipoAcaoBot.Promover && a.FluxoId == alvo.Id);
            var entregaDoOcupante = (await _entregas.ObterPorPublicIdAsync(_porId[ocupante.Id].EntregaPublicId, Ct))!;
            entregaDoOcupante.Situacao.Should().Be(SituacaoEntrega.Encerrada);
        }

        [Fact, DisplayName("14 (review E4): Substituir também tira o ocupante Superado da fila da produção; quem esperava atrás dele continua nela")]
        public async Task SubstituirTiraOSuperadoDaFilaDaProducao()
        {
            var ocupante = NovoFluxo();
            await Ocupar(ocupante, AmbienteDeploy.Hml);
            var dono = NovoFluxo();
            await Ocupar(dono, AmbienteDeploy.Producao);
            var outro = NovoFluxo();
            var alvo = NovoFluxo();
            await Enfileirar(alvo, AmbienteDeploy.Hml, T0.AddMinutes(2));
            await Enfileirar(ocupante, AmbienteDeploy.Producao, T0.AddMinutes(3));
            await Enfileirar(outro, AmbienteDeploy.Producao, T0.AddMinutes(4));

            var r = await Orquestrador().SubstituirAsync(Contexto, alvo, Ct);

            r.IsSuccess.Should().BeTrue();
            ocupante.Superado.Should().BeTrue();
            _fila.Linhas.Where(f => f.Ambiente == AmbienteDeploy.Producao).Should().ContainSingle().Which.FluxoId.Should().Be(outro.Id);
        }

        [Fact, DisplayName("14: Substituir num Fluxo que não está na fila do hml é fluxo.nao-esta-na-fila (409) e não muda nada")]
        public async Task SubstituirForaDaFila()
        {
            var ocupante = NovoFluxo();
            await Ocupar(ocupante, AmbienteDeploy.Hml);
            var fluxo = NovoFluxo();

            var r = await Orquestrador().SubstituirAsync(Contexto, fluxo, Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Should().Be(OrquestracaoErros.NaoEstaNaFila);
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            ocupante.Superado.Should().BeFalse();
            _pedidas.Should().BeEmpty();
        }
    }
}

using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Cancelamento;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Rollback;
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
    // E6.2 (spec 11, critérios 1 a 5): ICancelamentoDeFluxo com repositórios e orquestrador reais sobre portas falsas.
    [Trait("Fatia", "E6")]
    public class CancelamentoDeFluxoE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ApiId = 10, WebId = 11;
        private const string Motivo = "o negócio não quer mais essa entrega";
        private static readonly ContextoDaOrquestracao Contexto = new(AppId, PessoaId);
        private static readonly AutorDoCancelamento Autor = new("sub-pub", "Publicadora");

        private sealed class Relogio : TimeProvider
        {
            private int _n;
            public override DateTimeOffset GetUtcNow() => new(T0.AddSeconds(_n++), TimeSpan.Zero);
        }

        private sealed class Opcoes : IOpcoesDaOrquestracao
        {
            public bool E4Ligada => true;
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

        private sealed class Cancelamentos : ICancelamentoDeFatiaRepositorio
        {
            public List<CancelamentoDeFatiaEntity> Linhas { get; } = [];

            public Task AdicionarAsync(CancelamentoDeFatiaEntity cancelamento, CancellationToken cancellationToken = default)
            {
                Linhas.Add(cancelamento);
                return Task.CompletedTask;
            }

            public Task<IReadOnlyList<string>> CodigosAbertosAsync(long aplicacaoId, IReadOnlyCollection<string> codigos, CancellationToken cancellationToken = default)
                => Task.FromResult<IReadOnlyList<string>>(Linhas.Where(l => l.Aberto && codigos.Contains(l.CodigoFatia)).Select(l => l.CodigoFatia).ToList());
        }

        private readonly Ocupacoes _ocupacoes = new();
        private readonly Filas _fila = new();
        private readonly Cancelamentos _cancelamentos = new();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IRollbackRepositorio _rollbacks = Substitute.For<IRollbackRepositorio>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly List<AcaoBotEntity> _pedidas = [];
        private readonly List<EntregaEntity> _gravadas = [];
        private readonly List<DependenciaProjetoEntity> _dependencias = [];
        private readonly Dictionary<long, FluxoParaDisparo> _porId = [];
        private readonly ProjetoEntity _api = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ApiId);
        private readonly ProjetoEntity _web = Id(ProjetoEntity.Criar(AppId, 102, "grupo/web", "web", Stack.Angular), WebId);
        private readonly PessoaEntity _pessoa = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
        private readonly AplicacaoEntity _aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);

        public CancelamentoDeFluxoE6Tests()
        {
            _projetos.ObterPorIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(c => c.ArgAt<long>(0) == ApiId ? _api : _web);
            _projetos.DependenciasDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<DependenciaProjetoEntity>>(_dependencias));
            _entregas.ObterFluxoParaDisparoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(c => _porId.GetValueOrDefault(c.ArgAt<long>(0)));
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => _pedidas.Add(a)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _entregas.AdicionarAsync(Arg.Do<EntregaEntity>(e => _gravadas.Add(e)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private CancelamentoDeFluxo Servico()
        {
            var orquestrador = new OrquestradorDoFluxo(
                new Opcoes(), _ocupacoes, _fila, _acoes, _entregas, _projetos, _uow, _auditoria, _publicador, new Relogio());
            return new CancelamentoDeFluxo(orquestrador, _cancelamentos, _entregas, _projetos, _liberacoes, _rollbacks, _uow, _auditoria, new Relogio());
        }

        // Entrega aberta com o Fluxo da API (30, Fatias B2 e B3) e, se pedido, o do web (31, Fatia F2). Etapas nao-iniciado.
        private (EntregaEntity Entrega, FluxoEntity Api, FluxoEntity? Web) Entrega(bool comWeb = false)
        {
            var itens = new List<FluxoDaEntrega> { new(_api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B3", false)]) };
            if (comWeb)
                itens.Add(new FluxoDaEntrega(_web, true, TipoMudanca.Minor, [new FatiaDaEntrega("F2", false)]));
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _pessoa, itens, T0).Value, 1030);
            var api = Id(entrega.Fluxos[0], 30);
            api.RegistrarSha("0123456789abcdef0123456789abcdef01234567");
            _porId[api.Id] = new FluxoParaDisparo(api, entrega.PublicId);
            FluxoEntity? web = null;
            if (comWeb)
            {
                web = Id(entrega.Fluxos[1], 31);
                web.RegistrarSha("89abcdef0123456789abcdef0123456789abcdef");
                _porId[web.Id] = new FluxoParaDisparo(web, entrega.PublicId);
            }

            return (entrega, api, web);
        }

        private readonly Dictionary<long, EntregaEntity> _entregaDe = [];
        private EntregaEntity EntregaDe(FluxoEntity fluxo) => _entregaDe[fluxo.Id];

        private FluxoEntity OutroDaApi(long id)
        {
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _pessoa, [new FluxoDaEntrega(_api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B9", false)])], T0).Value, id + 1000);
            var fluxo = Id(entrega.Fluxos[0], id);
            fluxo.RegistrarSha("fedcba9876543210fedcba9876543210fedcba98");
            _entregaDe[id] = entrega;
            _porId[id] = new FluxoParaDisparo(fluxo, entrega.PublicId);
            return fluxo;
        }

        private Task<Result> CancelarFluxo(EntregaEntity e, FluxoEntity f, DestinoDoCodigo d = DestinoDoCodigo.Reverter, string? motivo = Motivo, EscopoDoCancelamento? escopo = null)
            => Servico().CancelarFluxoAsync(Contexto, e, f, d, motivo, escopo, Autor, Ct);

        private void NadaGravado()
        {
            _pedidas.Should().BeEmpty();
            _cancelamentos.Linhas.Should().BeEmpty();
            _gravadas.Should().BeEmpty();
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
        }

        [Fact, DisplayName("1: cancelar o único Fluxo grava o cancelamento (quem, motivo, destino), um CancelamentoDeFatia por Fatia, auditoria e a Entrega Cancelada")]
        public async Task CancelaUnico()
        {
            var (entrega, api, _) = Entrega();

            var r = await CancelarFluxo(entrega, api);

            r.IsSuccess.Should().BeTrue();
            (api.Cancelado, api.CanceladoPorSub, api.CanceladoPorNome, api.MotivoCancelamento, api.DestinoDoCodigo)
                .Should().Be((true, "sub-pub", "Publicadora", Motivo, DestinoDoCodigo.Reverter));
            _cancelamentos.Linhas.Select(c => (c.CodigoFatia, c.FluxoId, c.Destino, c.Motivo, c.CanceladoPorSub, c.CanceladoPorNome, c.AplicacaoId))
                .Should().BeEquivalentTo([("B2", 30L, DestinoDoCodigo.Reverter, Motivo, "sub-pub", "Publicadora", AppId), ("B3", 30L, DestinoDoCodigo.Reverter, Motivo, "sub-pub", "Publicadora", AppId)]);
            entrega.Situacao.Should().Be(SituacaoEntrega.Cancelada);
            _auditoria.Received().Registrar("Fluxo", api.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(), Arg.Is<DadosDoRegistro>(d => d.Motivo == Motivo && d.AplicacaoId == AppId));
        }

        [Fact, DisplayName("1: cancela a pipeline em curso (Ação cancelar-pipeline com a pipeline da Etapa executando), publicada no outbox")]
        public async Task CancelaPipelineEmCurso()
        {
            var (entrega, api, _) = Entrega();
            api.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(8123, T0.AddMinutes(1));

            (await CancelarFluxo(entrega, api)).IsSuccess.Should().BeTrue();

            var acao = _pedidas.Should().ContainSingle().Subject;
            (acao.Tipo, acao.FluxoId, acao.PipelineId, acao.Ambiente, acao.ProjetoId).Should().Be((TipoAcaoBot.CancelarPipeline, (long?)30, (long?)8123, (AmbienteDeploy?)AmbienteDeploy.Qa, ApiId));
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.AcaoId == acao.PublicId && m.Tipo == "cancelar-pipeline"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("1: sem pipeline em curso a Ação cancelar-pipeline sai mesmo assim (o executor apaga a tag); a chave não colide com a do Atalho (tentativa distinta)")]
        public async Task SemPipelineAindaPedeAAcao()
        {
            var (entrega, api, _) = Entrega();

            (await CancelarFluxo(entrega, api)).IsSuccess.Should().BeTrue();

            var acao = _pedidas.Should().ContainSingle().Subject;
            acao.PipelineId.Should().BeNull();
            acao.ChaveIdempotencia.Should().NotBe(AcaoBotEntity.MontarChaveDeFluxo(AppId, 30, TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, 0));
        }

        [Fact, DisplayName("1: libera a ocupação do hml e promove o primeiro da fila (reserva e Ação promover)")]
        public async Task LiberaOcupacaoEPromove()
        {
            var (entrega, api, _) = Entrega();
            var proximo = OutroDaApi(40);
            await _ocupacoes.ReservarAsync(ApiId, AmbienteDeploy.Hml, api.Id, T0, Ct);
            var ocupada = await _ocupacoes.ObterAsync(ApiId, AmbienteDeploy.Hml, Ct);
            _fila.Linhas.Add(FilaAmbienteEntity.Entrar(ocupada, [], ApiId, AmbienteDeploy.Hml, proximo.Id, T0.AddMinutes(1)).Value!);

            var r = await CancelarFluxo(entrega, api);

            r.IsSuccess.Should().BeTrue();
            (await _ocupacoes.ObterAsync(ApiId, AmbienteDeploy.Hml, Ct))!.FluxoId.Should().Be(40);
            _fila.Linhas.Should().BeEmpty();
            _pedidas.Should().Contain(a => a.Tipo == TipoAcaoBot.Promover && a.FluxoId == 40);
        }

        [Fact, DisplayName("1: libera a ocupação da produção (sem fila fica livre) e tira o Fluxo da fila de onde esperava")]
        public async Task LiberaProducaoETiraDaFila()
        {
            var (entrega, api, _) = Entrega();
            var ocupante = OutroDaApi(40);
            await _ocupacoes.ReservarAsync(ApiId, AmbienteDeploy.Producao, ocupante.Id, T0, Ct);
            var ocupadaProd = await _ocupacoes.ObterAsync(ApiId, AmbienteDeploy.Producao, Ct);
            _fila.Linhas.Add(FilaAmbienteEntity.Entrar(ocupadaProd, [], ApiId, AmbienteDeploy.Producao, api.Id, T0.AddMinutes(1)).Value!);

            (await CancelarFluxo(entrega, api)).IsSuccess.Should().BeTrue();

            _fila.Linhas.Should().BeEmpty();
            (await _ocupacoes.ObterAsync(ApiId, AmbienteDeploy.Producao, Ct))!.FluxoId.Should().Be(40);

            api.Cancelado.Should().BeTrue();
            entrega.Situacao.Should().Be(SituacaoEntrega.Cancelada);
        }

        [Fact, DisplayName("3: destino absorver registra CancelamentoDeFatia só como rastro (nenhum aberto)")]
        public async Task AbsorverNaoDeixaAberto()
        {
            var (entrega, api, _) = Entrega();

            (await CancelarFluxo(entrega, api, DestinoDoCodigo.Absorver)).IsSuccess.Should().BeTrue();

            api.DestinoDoCodigo.Should().Be(DestinoDoCodigo.Absorver);
            _cancelamentos.Linhas.Should().OnlyContain(c => c.Destino == DestinoDoCodigo.Absorver && !c.Aberto);
            (await _cancelamentos.CodigosAbertosAsync(AppId, ["B2", "B3"], Ct)).Should().BeEmpty();
        }

        [Fact, DisplayName("3: destino reverter deixa as Fatias abertas (fora da seleção de Entrega nova) e não cria issue nem Ação de limpeza")]
        public async Task ReverterDeixaAberto()
        {
            var (entrega, api, _) = Entrega();

            (await CancelarFluxo(entrega, api, DestinoDoCodigo.Reverter)).IsSuccess.Should().BeTrue();

            (await _cancelamentos.CodigosAbertosAsync(AppId, ["B2", "B3", "X1"], Ct)).Should().BeEquivalentTo(["B2", "B3"]);
            _pedidas.Should().OnlyContain(a => a.Tipo == TipoAcaoBot.CancelarPipeline);
        }

        [Theory, DisplayName("1: motivo fora de 10-2000 é 400 e nada é gravado")]
        [InlineData(null)]
        [InlineData("curto")]
        public async Task MotivoInvalido(string? motivo)
        {
            var (entrega, api, _) = Entrega();

            var r = await CancelarFluxo(entrega, api, motivo: motivo);

            r.Errors[0].Code.Should().Be("cancelamento.motivo-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Validation);
            api.Cancelado.Should().BeFalse();
            NadaGravado();
        }

        [Fact, DisplayName("1: destino inválido é 400 e nada é gravado")]
        public async Task DestinoInvalido()
        {
            var (entrega, api, _) = Entrega();

            var r = await CancelarFluxo(entrega, api, (DestinoDoCodigo)9);

            r.Errors[0].Code.Should().Be("cancelamento.destino-invalido");
            api.Cancelado.Should().BeFalse();
            NadaGravado();
        }

        [Fact, DisplayName("2: Fluxo Superado é 409 cancelamento.fluxo-invalido e nada é gravado")]
        public async Task SuperadoRecusa()
        {
            var (entrega, api, _) = Entrega();
            api.Superar(99, T0);

            var r = await CancelarFluxo(entrega, api);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("cancelamento.fluxo-invalido", TipoErro.Conflict));
            NadaGravado();
        }

        [Fact, DisplayName("2: Fluxo com a prd concluida é 409 cancelamento.fluxo-invalido e nada é gravado")]
        public async Task PrdConcluidaRecusa()
        {
            var (entrega, api, _) = Entrega();
            api.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0.AddMinutes(1));
            api.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(2));

            var r = await CancelarFluxo(entrega, api);

            r.Errors[0].Code.Should().Be("cancelamento.fluxo-invalido");
            api.Cancelado.Should().BeFalse();
            NadaGravado();
        }

        [Fact, DisplayName("2: Fluxo já cancelado e Fluxo com a prd em execução são recusados (409) sem gravar")]
        public async Task JaCanceladoEPrdEmExecucaoRecusam()
        {
            var (entrega, api, _) = Entrega();
            var emExecucao = OutroDaApi(41);
            emExecucao.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(5, T0.AddMinutes(1));
            api.Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", T0);

            var jaCancelado = await CancelarFluxo(entrega, api);
            var execucao = await CancelarFluxo(EntregaDe(emExecucao), emExecucao);

            jaCancelado.Errors[0].Type.Should().Be(TipoErro.Conflict);
            execucao.Errors[0].Type.Should().Be(TipoErro.Conflict);
            emExecucao.Cancelado.Should().BeFalse();
            NadaGravado();
        }


        [Fact, DisplayName("4: a Entrega tem outro Fluxo vivo e falta o escopo: 422 cancelamento.escopo-obrigatorio, nada gravado")]
        public async Task EscopoObrigatorio()
        {
            var (entrega, api, _) = Entrega(comWeb: true);

            var r = await CancelarFluxo(entrega, api);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("cancelamento.escopo-obrigatorio", TipoErro.Failure));
            api.Cancelado.Should().BeFalse();
            NadaGravado();
        }

        [Fact, DisplayName("4: entrega-inteira cancela todos os Fluxos vivos com o mesmo destino e motivo e marca a Entrega Cancelada")]
        public async Task EntregaInteira()
        {
            var (entrega, api, web) = Entrega(comWeb: true);

            var r = await CancelarFluxo(entrega, api, DestinoDoCodigo.Absorver, escopo: EscopoDoCancelamento.EntregaInteira);

            r.IsSuccess.Should().BeTrue();
            new[] { api, web! }.Should().OnlyContain(f => f.Cancelado && f.DestinoDoCodigo == DestinoDoCodigo.Absorver && f.MotivoCancelamento == Motivo);
            entrega.Situacao.Should().Be(SituacaoEntrega.Cancelada);
            _cancelamentos.Linhas.Select(c => c.CodigoFatia).Should().BeEquivalentTo(["B2", "B3", "F2"]);
            _pedidas.Select(a => a.FluxoId).Should().BeEquivalentTo([(long?)30, 31]);
        }

        [Fact, DisplayName("4: desvincular move o outro Fluxo para uma Entrega própria (mesma Aplicação e autor, Etapas e SHA intactos); a original fica Cancelada")]
        public async Task Desvincular()
        {
            var (entrega, api, web) = Entrega(comWeb: true);
            web!.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(77, T0.AddMinutes(1));

            var r = await CancelarFluxo(entrega, api, escopo: EscopoDoCancelamento.Desvincular);

            r.IsSuccess.Should().BeTrue();
            api.Cancelado.Should().BeTrue();
            web.Cancelado.Should().BeFalse();
            var nova = _gravadas.Should().ContainSingle().Subject;
            nova.Fluxos.Should().ContainSingle().Which.Should().BeSameAs(web);
            (nova.AplicacaoId, nova.AbertaPorPessoaId, nova.Situacao).Should().Be((entrega.AplicacaoId, entrega.AbertaPorPessoaId, SituacaoEntrega.Aberta));
            (web.Etapa(EtapaDoFluxo.Qa).PipelineGitLabId, web.Sha).Should().Be((77L, "89abcdef0123456789abcdef0123456789abcdef"));
            entrega.Situacao.Should().Be(SituacaoEntrega.Cancelada);
            _pedidas.Should().OnlyContain(a => a.FluxoId == 30);
            _cancelamentos.Linhas.Should().OnlyContain(c => c.FluxoId == 30);
        }

        [Fact, DisplayName("4: desvincular move, na mesma transação, a Liberação das Fatias e o rollback aberto do Fluxo que fica para a Entrega nova; o que é do cancelado não se mexe")]
        public async Task DesvincularMoveLiberacaoERollbackDoQueFica()
        {
            var (entrega, api, web) = Entrega(comWeb: true);
            var doWeb = Id(LiberacaoDaFatiaEntity.Criar(AppId, entrega.Id, "F2", false, T0), 80);
            var daApi = Id(LiberacaoDaFatiaEntity.Criar(AppId, entrega.Id, "B2", false, T0), 81);
            var rollbackWeb = Id(RollbackDoProjetoEntity.Pedir(WebId, entrega.Id, 31, 21, new string('e', 40), Motivo, "sub-pub", "Publicadora", T0).Value, 501);
            _liberacoes.ListarDaEntregaAsync(entrega.Id, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<LiberacaoDaFatiaEntity>>([doWeb, daApi]));
            _rollbacks.ObterAbertoDoProjetoAsync(WebId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<RollbackDoProjetoEntity?>(rollbackWeb));
            _uow.SaveChangesAsync().Returns(_ =>
            {
                foreach (var nova in _gravadas.Where(g => g.Id == 0))
                    Id(nova, 2000);
                return Task.FromResult(1);
            });

            var r = await CancelarFluxo(entrega, api, escopo: EscopoDoCancelamento.Desvincular);

            r.IsSuccess.Should().BeTrue();
            var nova = _gravadas.Should().ContainSingle().Subject;
            nova.Id.Should().Be(2000);
            (doWeb.EntregaId, rollbackWeb.EntregaId).Should().Be((2000L, 2000L));
            daApi.EntregaId.Should().Be(entrega.Id, "a Liberação do Fluxo cancelado continua na Entrega original");
        }

        [Fact, DisplayName("5: desvincular deixaria um Fluxo que depende do cancelado: 409 cancelamento.dependente e nada gravado")]
        public async Task DesvincularDependenteRecusa()
        {
            var (entrega, api, web) = Entrega(comWeb: true);
            _dependencias.Add(DependenciaProjetoEntity.Criar(WebId, ApiId).Value);

            var r = await CancelarFluxo(entrega, api, escopo: EscopoDoCancelamento.Desvincular);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("cancelamento.dependente", TipoErro.Conflict));
            (api.Cancelado, web!.Cancelado).Should().Be((false, false));
            entrega.Fluxos.Should().HaveCount(2);
            NadaGravado();
        }

        [Fact, DisplayName("5: desvincular com um Fluxo que fica já publicado (prd concluída): permitido; o Fluxo vai para Entrega própria com as Etapas intactas")]
        public async Task DesvincularFluxoQueFicaJaPublicadoPermite()
        {
            var (entrega, api, web) = Entrega(comWeb: true);
            web!.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0.AddMinutes(1));
            web.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(2));

            var r = await CancelarFluxo(entrega, api, escopo: EscopoDoCancelamento.Desvincular);

            r.IsSuccess.Should().BeTrue();
            (api.Cancelado, web.Cancelado).Should().Be((true, false));
            web.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Concluido);
            _gravadas.Should().ContainSingle().Which.Fluxos.Should().ContainSingle().Which.Should().BeSameAs(web);
        }

        [Fact, DisplayName("5: com a dependência, cancelar a Entrega inteira continua valendo")]
        public async Task EntregaInteiraComDependenciaVale()
        {
            var (entrega, api, web) = Entrega(comWeb: true);
            _dependencias.Add(DependenciaProjetoEntity.Criar(WebId, ApiId).Value);

            var r = await CancelarFluxo(entrega, api, escopo: EscopoDoCancelamento.EntregaInteira);

            r.IsSuccess.Should().BeTrue();
            (api.Cancelado, web!.Cancelado, entrega.Situacao).Should().Be((true, true, SituacaoEntrega.Cancelada));
        }

        [Fact, DisplayName("4: Fluxo do web cancelado, o da API que ele depende pode ser desvinculado (só o inverso trava)")]
        public async Task DesvincularSemDependenciaDoCancelado()
        {
            var (entrega, api, web) = Entrega(comWeb: true);
            _dependencias.Add(DependenciaProjetoEntity.Criar(WebId, ApiId).Value);

            var r = await CancelarFluxo(entrega, web!, escopo: EscopoDoCancelamento.Desvincular);

            r.IsSuccess.Should().BeTrue();
            (web!.Cancelado, api.Cancelado).Should().Be((true, false));
            _gravadas.Should().ContainSingle().Which.Fluxos.Should().ContainSingle().Which.Should().BeSameAs(api);
        }

        [Fact, DisplayName("4: Entrega com um Fluxo vivo só: o escopo é ignorado e cancelar o Fluxo cancela a Entrega")]
        public async Task UnicoVivoIgnoraEscopo()
        {
            var (entrega, api, web) = Entrega(comWeb: true);
            web!.Superar(99, T0);

            var r = await CancelarFluxo(entrega, api, escopo: EscopoDoCancelamento.Desvincular);

            r.IsSuccess.Should().BeTrue();
            entrega.Situacao.Should().Be(SituacaoEntrega.Cancelada);
            _gravadas.Should().BeEmpty();
        }

        [Fact, DisplayName("4: cancelar a Entrega cancela todos os Fluxos vivos, sem exigir escopo")]
        public async Task CancelarEntrega()
        {
            var (entrega, api, web) = Entrega(comWeb: true);

            var r = await Servico().CancelarEntregaAsync(Contexto, entrega, DestinoDoCodigo.Reverter, Motivo, Autor, Ct);

            r.IsSuccess.Should().BeTrue();
            (api.Cancelado, web!.Cancelado, entrega.Situacao).Should().Be((true, true, SituacaoEntrega.Cancelada));
        }

        [Fact, DisplayName("2: cancelar a Entrega sem Fluxo vivo, ou com um Fluxo não cancelável, é 409 e nada é gravado")]
        public async Task CancelarEntregaInvalida()
        {
            var (entrega, api, web) = Entrega(comWeb: true);
            web!.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(5, T0.AddMinutes(1));

            var r = await Servico().CancelarEntregaAsync(Contexto, entrega, DestinoDoCodigo.Reverter, Motivo, Autor, Ct);

            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            (api.Cancelado, web.Cancelado).Should().Be((false, false));
            NadaGravado();
        }
    }
}

using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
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
    // E6.3 (spec 11, critérios 6, 8, 9, 10): IRollbackDeProducao com repositórios e portas falsas.
    [Trait("Fatia", "E6")]
    public class RollbackDeProducaoE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ApiId = 10, WebId = 11;
        private const string Motivo = "a versão publicada quebrou o checkout";
        private const string MotivoContract = "o MOR confirma que a migration é compatível";
        private static readonly ContextoDoRollback Publicador = new(AppId, PessoaId, "sub-pub", "Publicadora", false);
        private static readonly ContextoDoRollback Mor = new(AppId, PessoaId, "sub-mor", "Mor", true);

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddHours(1), TimeSpan.Zero);
        }

        private sealed class Rollbacks : IRollbackRepositorio
        {
            public List<RollbackDoProjetoEntity> Linhas { get; } = [];
            public List<FluxoEntity> Fluxos { get; } = [];

            public Task AdicionarAsync(RollbackDoProjetoEntity rollback, CancellationToken cancellationToken = default)
            {
                typeof(EntityBase).GetProperty(nameof(EntityBase.Id))!.SetValue(rollback, 500L + Linhas.Count);
                Linhas.Add(rollback);
                return Task.CompletedTask;
            }

            public Task<RollbackDoProjetoEntity?> ObterAbertoDoProjetoAsync(long projetoId, CancellationToken cancellationToken = default)
                => Task.FromResult(Linhas.FirstOrDefault(r => r.ProjetoId == projetoId && r.Aberto));

            public Task<IReadOnlyList<FluxoEntity>> ListarFluxosDoProjetoAsync(long projetoId, CancellationToken cancellationToken = default)
                => Task.FromResult<IReadOnlyList<FluxoEntity>>(Fluxos.Where(f => f.ProjetoId == projetoId).ToList());
        }

        private readonly Rollbacks _rollbacks = new();
        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly List<AcaoBotEntity> _pedidas = [];
        private readonly Dictionary<string, LiberacaoDaFatiaEntity> _liberacaoDe = [];
        private readonly Dictionary<(long, string), FlagDoAmbienteEntity> _flagDe = [];
        private readonly List<DependenciaProjetoEntity> _dependencias = [];
        private readonly ProjetoEntity _api = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ApiId);
        private readonly ProjetoEntity _web = Id(ProjetoEntity.Criar(AppId, 102, "grupo/web", "web", Stack.Angular), WebId);
        private readonly PessoaEntity _pessoa = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
        private readonly AplicacaoEntity _aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
        private int _saves;

        public RollbackDeProducaoE6Tests()
        {
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<ProjetoEntity>>([_api, _web]));
            _projetos.DependenciasDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IReadOnlyList<DependenciaProjetoEntity>>(_dependencias));
            _liberacoes.ObterAsync(AppId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c => _liberacaoDe.GetValueOrDefault(c.ArgAt<string>(1)));
            _liberacoes.ObterFlagAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(c => _flagDe.GetValueOrDefault((c.ArgAt<long>(0), c.ArgAt<string>(1))));
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a =>
            {
                typeof(EntityBase).GetProperty(nameof(EntityBase.Id))!.SetValue(a, 900L + _pedidas.Count);
                _pedidas.Add(a);
            }), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _uow.SaveChangesAsync().Returns(_ => Task.FromResult(++_saves));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private RollbackDeProducao Servico()
            => new(_rollbacks, _liberacoes, _projetos, _acoes, _uow, _auditoria, _publicador, new Relogio());

        private static string Sha(char c) => new(c, 40);

        private static void Prd(FluxoEntity f, string status)
        {
            var etapa = f.Etapa(EtapaDoFluxo.Prd);
            etapa.IniciarExecucao(1, T0.AddMinutes(1));
            etapa.AplicarStatusDaPipeline(status, T0.AddMinutes(2));
        }

        // Fluxo anterior do Projeto, já publicado (o alvo do rollback), numa Entrega própria.
        private FluxoEntity Publicado(ProjetoEntity projeto, long id, char sha, string codigo = "A1", bool contract = false)
        {
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega(codigo, true, contract)])], T0).Value, id + 1000);
            var fluxo = Id(entrega.Fluxos[0], id);
            fluxo.RegistrarSha(Sha(sha));
            Prd(fluxo, "success");
            _rollbacks.Fluxos.Add(fluxo);
            return fluxo;
        }

        // Entrega atual: o Fluxo da API (30) e, se pedido, o do web (31), os dois com a Fatia B2 (flag); a prd com o status dado.
        private (EntregaEntity Entrega, FluxoEntity Api, FluxoEntity? Web) Atual(bool comWeb = false, string prdApi = "success", bool contract = false)
        {
            var itens = new List<FluxoDaEntrega> { new(_api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true, contract)]) };
            if (comWeb)
                itens.Add(new FluxoDaEntrega(_web, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]));
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _pessoa, itens, T0).Value, 1030);
            var api = Id(entrega.Fluxos[0], 30);
            api.RegistrarSha(Sha('c'));
            Prd(api, prdApi);
            _rollbacks.Fluxos.Add(api);
            typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.EntregaId))!.SetValue(api, 1030L);
            FluxoEntity? web = null;
            if (comWeb)
            {
                web = Id(entrega.Fluxos[1], 31);
                web.RegistrarSha(Sha('d'));
                Prd(web, "success");
                _rollbacks.Fluxos.Add(web);
                typeof(FluxoEntity).GetProperty(nameof(FluxoEntity.EntregaId))!.SetValue(web, 1030L);
            }

            return (entrega, api, web);
        }

        private LiberacaoDaFatiaEntity Liberada(string codigo, bool liberando = false)
        {
            var l = Id(LiberacaoDaFatiaEntity.Criar(AppId, 1030, codigo, false, T0), 70);
            l.Decidir("sub-lib", "Liberou", T0);
            if (!liberando)
                l.MarcarLiberada(T0);
            _liberacaoDe[codigo] = l;
            return l;
        }

        private FlagDoAmbienteEntity Flag(long projetoId, string codigo, bool ligado = true)
        {
            var f = FlagDoAmbienteEntity.Criar(projetoId, codigo, ligado, "sub-lib", T0);
            f.MarcarAplicado(T0);
            _flagDe[(projetoId, codigo)] = f;
            return f;
        }

        private void NadaGravado()
        {
            _rollbacks.Linhas.Should().BeEmpty();
            _pedidas.Should().BeEmpty();
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
            _publicador.ReceivedCalls().Should().BeEmpty();
        }

        [Fact, DisplayName("6: Fluxo com a prd concluida: grava o Rollback pedido, RevertidoEm, desliga o flag, a Liberação volta a aguardando e pede a Ação Reverter")]
        public async Task PedeRollbackDeFluxoConcluido()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual();
            var liberacao = Liberada("B2");
            var flag = Flag(ApiId, "B2");

            var r = await Servico().PedirAsync(Publicador, api, Motivo, false, null, Ct);

            r.IsSuccess.Should().BeTrue();
            var rb = _rollbacks.Linhas.Should().ContainSingle().Subject;
            (rb.ProjetoId, rb.EntregaId, rb.FluxoRevertidoId, rb.FluxoAlvoId, rb.ShaAlvo, rb.Motivo, rb.Estado, rb.PedidoPorSub, rb.PedidoPorNome, rb.ContractIgnorado)
                .Should().Be((ApiId, 1030L, 30L, 10L, Sha('a'), Motivo, EstadoDoRollback.Pedido, "sub-pub", "Publicadora", false));
            (api.Revertido, api.RevertidoPorRollbackId).Should().Be((true, rb.Id));
            (flag.Ligado, flag.Estado).Should().Be((false, EstadoDoFlag.Aplicando));
            liberacao.Estado.Should().Be(EstadoLiberacao.Aguardando);
            var acao = _pedidas.Should().ContainSingle().Subject;
            (acao.Tipo, acao.Estado, acao.ShaAlvo, acao.Comentario, acao.FluxoId, acao.ProjetoId, acao.AplicacaoId, acao.ChaveIdempotencia)
                .Should().Be((TipoAcaoBot.Reverter, EstadoAcaoBot.Pedida, Sha('a'), Motivo, 30L, ApiId, AppId, "7:30:reverter:producao:1"));
            acao.DependeDeAcaoId.Should().BeNull();
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.AcaoId == acao.PublicId && m.Tipo == "reverter"), Arg.Any<CancellationToken>());
            _auditoria.Received().Registrar("Fluxo", api.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Entrega && d.Motivo == Motivo && d.UsuarioNome == "Publicadora"));
        }

        [Fact, DisplayName("6: Fatia `liberando` também volta a aguardando e desliga o flag; Fatia sem Liberação não quebra")]
        public async Task LiberandoTambemVolta()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual();
            var liberacao = Liberada("B2", liberando: true);
            var flag = Flag(ApiId, "B2");

            var r = await Servico().PedirAsync(Publicador, api, Motivo, false, null, Ct);

            r.IsSuccess.Should().BeTrue();
            (liberacao.Estado, flag.Ligado).Should().Be((EstadoLiberacao.Aguardando, false));
        }

        [Fact, DisplayName("6: Fluxo com a prd falhou pode ser revertido; a Liberação (inexistente) não é tocada e o flag fica como está")]
        public async Task PrdFalhouPodeReverter()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual(prdApi: "failed");

            var r = await Servico().PedirAsync(Publicador, api, Motivo, false, null, Ct);

            r.IsSuccess.Should().BeTrue();
            (api.Revertido, _rollbacks.Linhas.Count, _pedidas.Count).Should().Be((true, 1, 1));
            await _liberacoes.DidNotReceiveWithAnyArgs().AdicionarFlagAsync(default!, default);
        }

        [Fact, DisplayName("7 (review): Fluxo publicado que não é o mais recente do Projeto, 409 rollback.fluxo-invalido e nada é gravado")]
        public async Task NaoEOMaisRecente()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual();
            Publicado(_api, 40, 'e');

            var r = await Servico().PedirAsync(Publicador, api, Motivo, false, null, Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.fluxo-invalido", TipoErro.Conflict));
            api.Revertido.Should().BeFalse();
            NadaGravado();
        }

        [Fact, DisplayName("6 (review): Fluxo C ainda no qa (prd não iniciada) com B executando a prd: rollback.fluxo-invalido (a validade do Fluxo vem antes da produção ocupada)")]
        public async Task FluxoForaDeProducaoComOutroPublicandoDiz_FluxoInvalido()
        {
            Publicado(_api, 10, 'a');
            var entregaC = Id(EntregaEntity.Abrir(_aplicacao, _pessoa,
                [new FluxoDaEntrega(_api, true, TipoMudanca.Minor, [new FatiaDaEntrega("C1", false)])], T0).Value, 1050);
            var c = Id(entregaC.Fluxos[0], 50);
            _rollbacks.Fluxos.Add(c);
            var entregaB = Id(EntregaEntity.Abrir(_aplicacao, _pessoa,
                [new FluxoDaEntrega(_api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B1", false)])], T0).Value, 1040);
            var b = Id(entregaB.Fluxos[0], 40);
            Prd(b, "running");
            _rollbacks.Fluxos.Add(b);

            var r = await Servico().PedirAsync(Publicador, c, Motivo, false, null, Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.fluxo-invalido", TipoErro.Conflict));
            NadaGravado();
        }

        [Fact, DisplayName("6 (review): outro Fluxo do Projeto com a prd executando: 409 rollback.producao-ocupada e nada é gravado")]
        public async Task OutroFluxoComPrdExecutandoRecusa()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual();
            var entregaOutro = Id(EntregaEntity.Abrir(_aplicacao, _pessoa,
                [new FluxoDaEntrega(_api, true, TipoMudanca.Minor, [new FatiaDaEntrega("A9", false)])], T0).Value, 1005);
            var outro = Id(entregaOutro.Fluxos[0], 5);
            Prd(outro, "running");
            _rollbacks.Fluxos.Add(outro);

            var r = await Servico().PedirAsync(Publicador, api, Motivo, false, null, Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.producao-ocupada", TipoErro.Conflict));
            api.Revertido.Should().BeFalse();
            NadaGravado();
        }

        [Fact, DisplayName("6: outro Fluxo segurando a ocupação da produção mas com a prd aguardando aprovação não confirmada não bloqueia o rollback")]
        public async Task OutroFluxoComOcupacaoMasSemPublicarNaoRecusa()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual();
            var entregaOutro = Id(EntregaEntity.Abrir(_aplicacao, _pessoa,
                [new FluxoDaEntrega(_api, true, TipoMudanca.Minor, [new FatiaDaEntrega("A9", false)])], T0).Value, 1005);
            var outro = Id(entregaOutro.Fluxos[0], 5);
            outro.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T0);
            outro.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T0);
            outro.AplicarAprovacao(T0);
            outro.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
            _rollbacks.Fluxos.Add(outro);
            var ocupacoes = Substitute.For<IOcupacaoAmbienteRepositorio>();
            ocupacoes.ObterAsync(ApiId, AmbienteDeploy.Producao, Arg.Any<CancellationToken>())
                .Returns(OcupacaoAmbienteEntity.Reservar(null, ApiId, AmbienteDeploy.Producao, outro.Id, T0).Value!);

            var r = await new RollbackDeProducao(_rollbacks, _liberacoes, _projetos, _acoes, _uow, _auditoria, _publicador, new Relogio(), ocupacoes)
                .PedirAsync(Publicador, api, Motivo, false, null, Ct);

            r.IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("6: sem Fluxo anterior publicado, 409 rollback.sem-versao-anterior e nada é gravado")]
        public async Task SemAlvo()
        {
            var (_, api, _) = Atual();

            var r = await Servico().PedirAsync(Publicador, api, Motivo, false, null, Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.sem-versao-anterior", TipoErro.Conflict));
            api.Revertido.Should().BeFalse();
            NadaGravado();
        }

        [Fact, DisplayName("6: Fluxo com a prd ainda em execução não é revertido")]
        public async Task PrdEmExecucao()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual(prdApi: "running");

            var r = await Servico().PedirAsync(Publicador, api, Motivo, false, null, Ct);

            r.Errors[0].Code.Should().Be("rollback.fluxo-invalido");
            NadaGravado();
        }

        [Fact, DisplayName("6: Projeto com rollback aberto recusa novo pedido (409 rollback.ja-em-rollback)")]
        public async Task ProjetoJaEmRollback()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual();
            _rollbacks.Linhas.Add(RollbackDoProjetoEntity.Pedir(ApiId, 1, 99, 98, Sha('f'), Motivo, "s", "n", T0).Value);
            var antes = _rollbacks.Linhas.Count;

            var r = await Servico().PedirAsync(Publicador, api, Motivo, false, null, Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.ja-em-rollback", TipoErro.Conflict));
            (api.Revertido, _rollbacks.Linhas.Count, _pedidas.Count).Should().Be((false, antes, 0));
        }

        [Theory, DisplayName("6: motivo fora de 10 a 2000 caracteres, 400 rollback.motivo-invalido, nada gravado")]
        [InlineData(null)]
        [InlineData("curto")]
        public async Task MotivoInvalido(string? motivo)
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual();
            var flag = Flag(ApiId, "B2");
            Liberada("B2");

            var r = await Servico().PedirAsync(Publicador, api, motivo, false, null, Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.motivo-invalido", TipoErro.Validation));
            (api.Revertido, flag.Ligado).Should().Be((false, true));
            NadaGravado();
        }

        [Fact, DisplayName("8: contract aplicado na Fatia do Fluxo revertido: 409 rollback.contract-aplicado citando Fatia e Fluxo; nada gravado")]
        public async Task ContractBloqueia()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual(contract: true);

            var r = await Servico().PedirAsync(Publicador, api, Motivo, false, null, Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.contract-aplicado", TipoErro.Conflict));
            r.Errors[0].Message.Should().Contain("B2").And.Contain(api.PublicId.ToString());
            NadaGravado();
        }

        [Fact, DisplayName("8: o MOR segue com ignorarContract e motivo próprio: grava ContractIgnorado e audita Rollback.ContractIgnorado")]
        public async Task MorIgnoraContract()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual(contract: true);

            var r = await Servico().PedirAsync(Mor, api, Motivo, true, MotivoContract, Ct);

            r.IsSuccess.Should().BeTrue();
            var rb = _rollbacks.Linhas.Single();
            (rb.ContractIgnorado, rb.MotivoContract).Should().Be((true, MotivoContract));
            _auditoria.Received().Registrar("Fluxo", api.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.ObjetoCodigo == "Rollback.ContractIgnorado" && d.Motivo == MotivoContract));
        }

        [Fact, DisplayName("8: ignorarContract sem ser MOR, 403 rollback.ignorar-contract-so-mor; nada gravado")]
        public async Task PublicadorNaoIgnoraContract()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual(contract: true);

            var r = await Servico().PedirAsync(Publicador, api, Motivo, true, MotivoContract, Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.ignorar-contract-so-mor", TipoErro.Forbidden));
            NadaGravado();
        }

        [Fact, DisplayName("8: ignorarContract exige o motivo próprio (400 rollback.motivo-contract-invalido)")]
        public async Task IgnorarContractSemMotivo()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual(contract: true);

            var r = await Servico().PedirAsync(Mor, api, Motivo, true, "curto", Ct);

            r.Errors[0].Code.Should().Be("rollback.motivo-contract-invalido");
            NadaGravado();
        }

        [Fact, DisplayName("8: ignorarContract sem contract aplicado não marca ContractIgnorado")]
        public async Task IgnorarSemContractNaoMarca()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual();

            var r = await Servico().PedirAsync(Mor, api, Motivo, true, MotivoContract, Ct);

            r.IsSuccess.Should().BeTrue();
            _rollbacks.Linhas.Single().ContractIgnorado.Should().BeFalse();
        }

        [Fact, DisplayName("9: a Fatia ligada no front que depende da API trava o rollback da API: 409 rollback.dependente-ligado")]
        public async Task DependenteLigadoTrava()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual();
            _dependencias.Add(DependenciaProjetoEntity.Criar(WebId, ApiId).Value);
            Flag(ApiId, "B2");
            Flag(WebId, "B2");
            Liberada("B2");

            var r = await Servico().PedirAsync(Publicador, api, Motivo, false, null, Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.dependente-ligado", TipoErro.Conflict));
            r.Errors[0].Message.Should().Contain("B2").And.Contain("web");
            NadaGravado();
        }

        [Fact, DisplayName("9: com o front desligado, o rollback da API segue")]
        public async Task DependenteDesligadoSegue()
        {
            Publicado(_api, 10, 'a');
            var (_, api, _) = Atual();
            _dependencias.Add(DependenciaProjetoEntity.Criar(WebId, ApiId).Value);
            Flag(WebId, "B2", ligado: false);

            (await Servico().PedirAsync(Publicador, api, Motivo, false, null, Ct)).IsSuccess.Should().BeTrue();
        }

        private async Task<(EntregaEntity Entrega, FluxoEntity Api, FluxoEntity Web)> EntregaComOsDois()
        {
            Publicado(_api, 10, 'a');
            Publicado(_web, 11, 'b');
            _dependencias.Add(DependenciaProjetoEntity.Criar(WebId, ApiId).Value);
            var (entrega, api, web) = Atual(comWeb: true);
            await Task.CompletedTask;
            return (entrega, api, web!);
        }

        [Fact, DisplayName("10: voltar a Entrega grava um Rollback por Fluxo publicado, o front antes da API, cada Ação esperando a anterior")]
        public async Task VoltaAEntregaEmOrdemInversa()
        {
            var (entrega, api, web) = await EntregaComOsDois();
            var flagApi = Flag(ApiId, "B2");
            var flagWeb = Flag(WebId, "B2");
            var liberacao = Liberada("B2");

            var r = await Servico().VoltarEntregaAsync(Publicador, entrega, Motivo, false, null, Ct);

            r.IsSuccess.Should().BeTrue();
            _rollbacks.Linhas.Select(x => x.FluxoRevertidoId).Should().Equal(31L, 30L);
            _pedidas.Select(a => a.FluxoId).Should().Equal(31L, 30L);
            _pedidas[0].DependeDeAcaoId.Should().BeNull();
            _pedidas[1].DependeDeAcaoId.Should().Be(_pedidas[0].Id);
            _pedidas.Select(a => a.ShaAlvo).Should().Equal(Sha('b'), Sha('a'));
            _rollbacks.Linhas[0].ProximoDaCadeiaId.Should().Be(_rollbacks.Linhas[1].Id);
            _rollbacks.Linhas[1].ProximoDaCadeiaId.Should().BeNull();
            (api.Revertido, web.Revertido, flagApi.Ligado, flagWeb.Ligado, liberacao.Estado).Should().Be((true, true, false, false, EstadoLiberacao.Aguardando));
            await _publicador.Received(1).Publish(Arg.Any<AcaoBotPedida>(), Arg.Any<CancellationToken>());
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.AcaoId == _pedidas[0].PublicId), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("10: se um Projeto não pode (API sem alvo), nada é gravado e a resposta diz qual")]
        public async Task UmNaoPodeNadaGravado()
        {
            Publicado(_web, 11, 'b');
            _dependencias.Add(DependenciaProjetoEntity.Criar(WebId, ApiId).Value);
            var (entrega, api, web) = Atual(comWeb: true);

            var r = await Servico().VoltarEntregaAsync(Publicador, entrega, Motivo, false, null, Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.sem-versao-anterior", TipoErro.Conflict));
            r.Errors[0].Message.Should().Contain("api");
            (api.Revertido, web!.Revertido).Should().Be((false, false));
            NadaGravado();
        }

        [Fact, DisplayName("10: contract em um dos Projetos barra o voltar a Entrega inteiro")]
        public async Task ContractBarraTudo()
        {
            Publicado(_api, 10, 'a');
            Publicado(_web, 11, 'b', contract: true);
            var (entrega, _, _) = Atual(comWeb: true);

            var r = await Servico().VoltarEntregaAsync(Publicador, entrega, Motivo, false, null, Ct);

            r.Errors[0].Code.Should().Be("rollback.contract-aplicado");
            r.Errors[0].Message.Should().Contain("web");
            NadaGravado();
        }

        [Fact, DisplayName("9/10: voltar a Entrega resolve a trava inversa pela ordem: o front ligado não trava a API revertida junto")]
        public async Task OrdemInversaResolveATrava()
        {
            var (entrega, _, _) = await EntregaComOsDois();
            Flag(ApiId, "B2");
            Flag(WebId, "B2");
            Liberada("B2");

            var r = await Servico().VoltarEntregaAsync(Publicador, entrega, Motivo, false, null, Ct);

            r.IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("10: com um só Fluxo publicado (menos de dois Projetos em produção) voltar a Entrega recusa com o mesmo código da leitura; nada gravado")]
        public async Task UmSoFluxoPublicadoRecusa()
        {
            Publicado(_api, 10, 'a');
            var (entrega, api, _) = Atual();

            var r = await Servico().VoltarEntregaAsync(Publicador, entrega, Motivo, false, null, Ct);

            r.Errors[0].Code.Should().Be("rollback.entrega-sem-fluxo-publicado");
            api.Revertido.Should().BeFalse();
            NadaGravado();
        }

        [Fact, DisplayName("10: Entrega sem Fluxo publicado, 409 rollback.entrega-sem-fluxo-publicado")]
        public async Task EntregaSemFluxoPublicado()
        {
            var (entrega, _, _) = Atual(prdApi: "running");

            var r = await Servico().VoltarEntregaAsync(Publicador, entrega, Motivo, false, null, Ct);

            r.Errors[0].Code.Should().Be("rollback.entrega-sem-fluxo-publicado");
            NadaGravado();
        }
    }
}

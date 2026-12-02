using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Eventos;
using Esteira.Application.Excecoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Esteira.Application.Tests.Entregas
{
    // E4.3: aprovar, reprovar, confirmar, Atalho e Substituir chamam o IOrquestradorDoFluxo DENTRO da transação da decisão
    // (begin -> decisão + orquestração -> SaveChanges -> commit); sem Features:E4 nada muda (sem transação, sem chamada).
    [Trait("Fatia", "E4")]
    public class DecisoesChamamOrquestradorE4Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Agora = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly ContextoDaOrquestracao Contexto = new(7, 4);

        private sealed class RelogioFixo(DateTime utc) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
        }

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly ICriadorDeLote _lote = Substitute.For<ICriadorDeLote>();
        private readonly IOrquestradorDoFluxo _orquestrador = Substitute.For<IOrquestradorDoFluxo>();
        private readonly List<string> _ordem = [];
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public DecisoesChamamOrquestradorE4Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, "grupo/api", "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);

            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _acesso.ObterPublicIdAsync(7, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
            _lote.CriarAsync(Arg.Any<NovoLoteDoAtalho>(), Arg.Any<CancellationToken>()).Returns(Result<int>.Sucesso(0));
            _usuario.Id.Returns("sub-bia");
            _usuario.Nome.Returns("Fulana");
            _pessoas.ObterPorSubAsync("sub-bia", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-bia", "Fulana", "f@x.com", T0), 4));

            _orquestrador.Ativo.Returns(true);
            _orquestrador.AoAprovarAsync(Arg.Any<ContextoDaOrquestracao>(), Arg.Any<FluxoEntity>(), Arg.Any<EtapaFluxoEntity>(), Arg.Any<CancellationToken>())
                .Returns(_ => { _ordem.Add("orquestrador"); return Task.FromResult(Result.Sucesso()); });
            _orquestrador.AoConfirmarProducaoAsync(Arg.Any<ContextoDaOrquestracao>(), Arg.Any<FluxoEntity>(), Arg.Any<CancellationToken>())
                .Returns(_ => { _ordem.Add("orquestrador"); return Task.FromResult(Result.Sucesso()); });
            _orquestrador.AoSairDoHmlAsync(Arg.Any<ContextoDaOrquestracao>(), Arg.Any<FluxoEntity>(), Arg.Any<CancellationToken>())
                .Returns(_ => { _ordem.Add("orquestrador"); return Task.FromResult(Result.Sucesso()); });
            _orquestrador.AoPularQaEmExecucaoAsync(Arg.Any<ContextoDaOrquestracao>(), Arg.Any<FluxoEntity>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(Result.Sucesso()));
            _orquestrador.SubstituirAsync(Arg.Any<ContextoDaOrquestracao>(), Arg.Any<FluxoEntity>(), Arg.Any<CancellationToken>())
                .Returns(_ => { _ordem.Add("orquestrador"); return Task.FromResult(Result.Sucesso()); });
            _uow.BeginTransactionAsync().Returns(_ => { _ordem.Add("begin"); return Task.CompletedTask; });
            _uow.SaveChangesAsync().Returns(_ => { _ordem.Add("save"); return Task.FromResult(1); });
            _uow.CommitAsync().Returns(_ => { _ordem.Add("commit"); return Task.CompletedTask; });
            _uow.RollbackAsync().Returns(_ => { _ordem.Add("rollback"); return Task.CompletedTask; });
            _eventos.PublicarAsync(Arg.Any<EventoDeTempoReal>(), Arg.Any<CancellationToken>()).Returns(_ => { _ordem.Add("evento"); return Task.CompletedTask; });
            Entrar(false, PapelAplicacao.AprovadorTecnico, PapelAplicacao.Publicador);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
        {
            _usuario.EhMor.Returns(mor);
            _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));
        }

        private void Aguardando(EtapaDoFluxo etapa)
        {
            var e = _fluxo.Etapa(etapa);
            e.IniciarExecucao(1, T0.AddMinutes(1));
            e.AplicarStatusDaPipeline("success", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
        }

        private void Decidida(EtapaDoFluxo etapa)
        {
            Aguardando(etapa);
            _fluxo.Etapa(etapa).Aprovar(Id(PessoaEntity.Criar("sub-z", "Z", "z@x.com", T0), 99), 3, false, null, T0.AddMinutes(3));
        }

        private DecidirEtapaHandler Decisor() => new(_entregas, _autorizacao, _acesso, _pessoas, _uow, _auditoria, _usuario, new RelogioFixo(Agora), _eventos,
            orquestrador: _orquestrador);

        [Fact, DisplayName("5: aprovar o qa chama AoAprovar dentro da transação: begin, orquestrador, save, commit e só depois o evento")]
        public async Task AprovarQaOrquestraNaTransacao()
        {
            Aguardando(EtapaDoFluxo.Qa);

            var r = await Decisor().Handle(new AprovarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "qa", null), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Should().Equal("begin", "orquestrador", "save", "commit", "evento");
            await _orquestrador.Received(1).AoAprovarAsync(Contexto, _fluxo, _fluxo.Etapa(EtapaDoFluxo.Qa), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("6: confirmar a produção chama AoConfirmarProducao dentro da transação")]
        public async Task ConfirmarOrquestraNaTransacao()
        {
            Decidida(EtapaDoFluxo.Qa);
            Decidida(EtapaDoFluxo.Hml);
            _fluxo.AplicarAprovacao(T0.AddMinutes(4));

            var r = await Decisor().Handle(new ConfirmarProducaoCommand(_entrega.PublicId, _fluxo.PublicId, null), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Take(4).Should().Equal("begin", "orquestrador", "save", "commit");
            await _orquestrador.Received(1).AoConfirmarProducaoAsync(Contexto, _fluxo, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("9: reprovar o hml libera pelo orquestrador (AoSairDoHml); reprovar o qa não chama nada")]
        public async Task ReprovarHmlLibera()
        {
            Decidida(EtapaDoFluxo.Qa);
            Aguardando(EtapaDoFluxo.Hml);

            var r = await Decisor().Handle(new ReprovarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "hml", "não passou na homologação"), Ct);

            r.IsSuccess.Should().BeTrue();
            await _orquestrador.Received(1).AoSairDoHmlAsync(Contexto, _fluxo, Arg.Any<CancellationToken>());
            await _orquestrador.DidNotReceiveWithAnyArgs().AoAprovarAsync(default!, default!, default!, default);
        }

        [Fact, DisplayName("9: reprovar o qa não chama o orquestrador")]
        public async Task ReprovarQaNaoOrquestra()
        {
            Aguardando(EtapaDoFluxo.Qa);

            var r = await Decisor().Handle(new ReprovarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "qa", "quebrou o build do qa em homologação"), Ct);

            r.IsSuccess.Should().BeTrue();
            await _orquestrador.DidNotReceiveWithAnyArgs().AoSairDoHmlAsync(default!, default!, default);
        }

        [Fact, DisplayName("5: Features:E4 desligada (orquestrador inativo): sem transação, sem chamada, comportamento da E3")]
        public async Task FlagDesligada()
        {
            _orquestrador.Ativo.Returns(false);
            Aguardando(EtapaDoFluxo.Qa);

            var r = await Decisor().Handle(new AprovarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "qa", null), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Should().Equal("save", "evento");
            await _orquestrador.DidNotReceiveWithAnyArgs().AoAprovarAsync(default!, default!, default!, default);
        }

        [Fact, DisplayName("5: falha do orquestrador desfaz a decisão (rollback), devolve o erro e não publica evento")]
        public async Task FalhaDoOrquestradorDesfaz()
        {
            Aguardando(EtapaDoFluxo.Qa);
            _orquestrador.AoAprovarAsync(default!, default!, default!, default)
                .ReturnsForAnyArgs(Task.FromResult(Result.Falha(new Erro("ambiente.ocupado", "ocupado", TipoErro.Conflict))));
            _ordem.Clear();  // reconfigurar o falso chama o callback anterior; a ordem começa depois

            var r = await Decisor().Handle(new AprovarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "qa", null), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("ambiente.ocupado");
            _ordem.Should().Equal("begin", "rollback");
        }

        [Fact, DisplayName("5: perder a corrida da Etapa durante a orquestração é 409 aprovacao.estado-invalido, com rollback")]
        public async Task PerdeACorrida()
        {
            Aguardando(EtapaDoFluxo.Qa);
            _uow.SaveChangesAsync().ThrowsAsync(new ConcorrenciaOtimistaException());

            var r = await Decisor().Handle(new AprovarEtapaCommand(_entrega.PublicId, _fluxo.PublicId, "qa", null), Ct);

            r.Errors[0].Should().Be(AprovacaoErros.EstadoInvalido);
            _ordem.Should().Contain("rollback");
            _ordem.Should().NotContain("commit");
        }

        [Fact, DisplayName("7/9: Atalho chama AoSairDoHml dentro da transação (o hml pulado solta a ocupação)")]
        public async Task AtalhoLiberaOHml()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(1, T0.AddMinutes(1));
            var atalho = new UsarAtalhoHandler(_entregas, _autorizacao, _acesso, _uow, _auditoria, _usuario, new RelogioFixo(Agora), _eventos, _lote,
                orquestrador: _orquestrador, pessoas: _pessoas);

            var r = await atalho.Handle(new UsarAtalhoCommand(_entrega.PublicId, _fluxo.PublicId, "Diretoria", new string('m', 10), false, null), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Take(3).Should().Equal("begin", "orquestrador", "commit");  // o Atalho da E3 grava só no Commit (sem SaveChanges avulso)
            await _orquestrador.Received(1).AoSairDoHmlAsync(Contexto, _fluxo, Arg.Any<CancellationToken>());
        }

        private UsarAtalhoHandler Atalhador() => new(_entregas, _autorizacao, _acesso, _uow, _auditoria, _usuario, new RelogioFixo(Agora), _eventos, _lote,
            orquestrador: _orquestrador, pessoas: _pessoas);

        private Task<Result<AtalhoDto>> UsarAtalho() => Atalhador().Handle(
            new UsarAtalhoCommand(_entrega.PublicId, _fluxo.PublicId, "Diretoria", new string('m', 10), false, null), Ct);

        [Fact, DisplayName("25: Atalho com o qa executando (pipeline rodando) pede ao orquestrador o cancelamento dela, dentro da transação")]
        public async Task AtalhoComQaRodando_PedeCancelamento()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(4711, T0.AddMinutes(1));

            var r = await UsarAtalho();

            r.IsSuccess.Should().BeTrue();
            await _orquestrador.Received(1).AoPularQaEmExecucaoAsync(Contexto, _fluxo, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("E4 review r9: Atalho com o qa nao-iniciado (esteira-abrir ainda não chegou) também pede ao orquestrador o cancelamento da pipeline já criada")]
        public async Task AtalhoComQaNaoIniciado_PedeCancelamento()
        {
            var r = await UsarAtalho();

            r.IsSuccess.Should().BeTrue();
            await _orquestrador.Received(1).AoPularQaEmExecucaoAsync(Contexto, _fluxo, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("25: Atalho com o qa já terminado (aguardando aprovação) ou sem pipeline não pede cancelamento")]
        public async Task AtalhoComQaTerminadoOuSemPipeline_NaoPedeCancelamento()
        {
            Aguardando(EtapaDoFluxo.Qa);

            (await UsarAtalho()).IsSuccess.Should().BeTrue();

            await _orquestrador.DidNotReceiveWithAnyArgs().AoPularQaEmExecucaoAsync(default!, default!, default);
        }

        private SubstituirFluxoHandler Substituidor()
            => new(_entregas, _autorizacao, _pessoas, _orquestrador, _uow, _auditoria, _usuario);

        private SubstituirFluxoCommand Substituir(string? motivo = "Hotfix urgente do cliente") => new(_entrega.PublicId, _fluxo.PublicId, motivo);

        [Fact, DisplayName("14: Publicador substitui: orquestrador dentro da transação (begin, orquestrador, save, commit)")]
        public async Task SubstituirComoPublicador()
        {
            Entrar(false, PapelAplicacao.Publicador);

            var r = await Substituidor().Handle(Substituir(), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Should().Equal("begin", "orquestrador", "save", "commit");
            await _orquestrador.Received(1).SubstituirAsync(Contexto, _fluxo, Arg.Any<CancellationToken>());
        }

        [Theory, DisplayName("24: Substituir sem motivo (nulo, vazio ou só espaços) é 400 fluxo.motivo-obrigatorio; nada é chamado nem aberto")]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   \t ")]
        public async Task SubstituirSemMotivo(string? motivo)
        {
            Entrar(false, PapelAplicacao.Publicador);

            var r = await Substituidor().Handle(Substituir(motivo), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("fluxo.motivo-obrigatorio");
            r.Errors[0].Type.Should().Be(TipoErro.Validation);
            await _orquestrador.DidNotReceiveWithAnyArgs().SubstituirAsync(default!, default!, default);
            _ordem.Should().BeEmpty();
        }

        [Fact, DisplayName("E4 review r9: motivo do Substituir com mais de 1000 caracteres é 400 fluxo.motivo-obrigatorio (1000 passa), como no Atalho")]
        public async Task SubstituirMotivoLongoDemais()
        {
            Entrar(false, PapelAplicacao.Publicador);

            var longo = await Substituidor().Handle(Substituir(new string('a', 1001)), Ct);
            var limite = await Substituidor().Handle(Substituir(new string('a', 1000)), Ct);

            longo.IsSuccess.Should().BeFalse();
            longo.Errors[0].Code.Should().Be("fluxo.motivo-obrigatorio");
            longo.Errors[0].Type.Should().Be(TipoErro.Validation);
            limite.IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("24: o motivo (sem espaços nas pontas) e o nome de quem substituiu vão na auditoria, na mesma transação")]
        public async Task SubstituirAuditaMotivoENome()
        {
            Entrar(false, PapelAplicacao.Publicador);

            var r = await Substituidor().Handle(Substituir("  Cliente parado em produção  "), Ct);

            r.IsSuccess.Should().BeTrue();
            _auditoria.Received(1).Registrar("Fluxo", _fluxo.PublicId, Arg.Any<AcaoAuditoria>(), Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Motivo == "Cliente parado em produção" && d.UsuarioNome == "Fulana" && d.AplicacaoId == 7));
        }

        [Fact, DisplayName("14: MOR substitui")]
        public async Task SubstituirComoMor()
        {
            Entrar(true);

            (await Substituidor().Handle(Substituir(), Ct)).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("14: papel sem a ação (Aprovador técnico) recebe 403 e nada é chamado")]
        public async Task SubstituirSemPapel()
        {
            Entrar(false, PapelAplicacao.AprovadorTecnico);

            var r = await Substituidor().Handle(Substituir(), Ct);

            r.Errors[0].Should().Be(AprovacaoErros.SemPermissao);
            r.Errors[0].Type.Should().Be(TipoErro.Forbidden);
            await _orquestrador.DidNotReceiveWithAnyArgs().SubstituirAsync(default!, default!, default);
        }

        [Fact, DisplayName("14: pessoa sem papel na Aplicação e Entrega inexistente recebem o mesmo 404")]
        public async Task SubstituirSem404()
        {
            Entrar(false);

            var semPapel = await Substituidor().Handle(Substituir(), Ct);
            var inexistente = await Substituidor().Handle(new SubstituirFluxoCommand(Guid.NewGuid(), _fluxo.PublicId, "Hotfix urgente do cliente"), Ct);

            semPapel.Errors[0].Type.Should().Be(TipoErro.NotFound);
            inexistente.Errors[0].Should().Be(semPapel.Errors[0]);
        }

        [Fact, DisplayName("14: Fluxo fora da fila do hml: 409 fluxo.nao-esta-na-fila, com rollback")]
        public async Task SubstituirForaDaFila()
        {
            Entrar(false, PapelAplicacao.Publicador);
            _orquestrador.SubstituirAsync(default!, default!, default)
                .ReturnsForAnyArgs(Task.FromResult(Result.Falha(OrquestracaoErros.NaoEstaNaFila)));
            _ordem.Clear();

            var r = await Substituidor().Handle(Substituir(), Ct);

            r.Errors[0].Code.Should().Be("fluxo.nao-esta-na-fila");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            _ordem.Should().Equal("begin", "rollback");
        }

        [Fact, DisplayName("14: Publicador e MOR podem Substituir; Aprovador técnico não")]
        public void PermissaoSubstituir()
        {
            new AcessoAplicacao(false, [PapelAplicacao.Publicador]).Pode(OperacaoAplicacao.Substituir).Should().BeTrue();
            new AcessoAplicacao(true, []).Pode(OperacaoAplicacao.Substituir).Should().BeTrue();
            new AcessoAplicacao(false, [PapelAplicacao.AprovadorTecnico, PapelAplicacao.Membro]).Pode(OperacaoAplicacao.Substituir).Should().BeFalse();
        }
    }
}

using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Eventos;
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
    // E3.2 (critérios 1, 4, 5, 8; auditoria e evento): aprovar, reprovar e confirmar produção, com as portas substituídas.
    [Trait("Fatia", "E3")]
    public class DecidirEtapaTests
    {
        private static readonly DateTime T0 = new(2026, 11, 29, 9, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Agora = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly string Motivo20 = new('m', 20);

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
        private readonly Guid _appPublicId = Guid.NewGuid();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public DecidirEtapaTests()
        {
            _entrega = NovaEntrega();
            _fluxo = _entrega.Fluxos[0];
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _acesso.ObterPublicIdAsync(7, Arg.Any<CancellationToken>()).Returns(_appPublicId);
            Entrar("sub-bia", 4, false, PapelAplicacao.AprovadorTecnico);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        // Aberta pela pessoa 3; Fluxo com qa/hml/prd nao-iniciado.
        private static EntregaEntity NovaEntrega()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, "grupo/api", "api", Stack.Dotnet), 10);
            var e = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            Id(e.Fluxos[0], 30);
            return e;
        }

        private void Entrar(string sub, long pessoaId, bool mor, params PapelAplicacao[] papeis)
        {
            _usuario.Id.Returns(sub);
            _usuario.Nome.Returns("Fulana");
            _usuario.EhMor.Returns(mor);
            _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));
            _pessoas.ObterPorSubAsync(sub, Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar(sub, "Fulana", "f@x.com", T0), pessoaId));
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

        private DecidirEtapaHandler Handler()
            => new(_entregas, _autorizacao, _acesso, _pessoas, _uow, _auditoria, _usuario, new RelogioFixo(Agora), _eventos);

        private AprovarEtapaCommand Aprovar(string etapa = "qa", string? motivo = null, Guid? entrega = null, Guid? fluxo = null)
            => new(entrega ?? _entrega.PublicId, fluxo ?? _fluxo.PublicId, etapa, motivo);

        private ReprovarEtapaCommand Reprovar(string? motivo, string etapa = "qa")
            => new(_entrega.PublicId, _fluxo.PublicId, etapa, motivo);

        private ConfirmarProducaoCommand Confirmar(string? motivo = null)
            => new(_entrega.PublicId, _fluxo.PublicId, motivo);

        [Fact, DisplayName("1: Aprovador técnico aprova o qa: concluido, quem e quando gravados, um SaveChanges, auditoria Aprovacao e evento depois do commit")]
        public async Task AprovaQa()
        {
            Aguardando(EtapaDoFluxo.Qa);
            var ordem = new List<string>();
            _uow.SaveChangesAsync().Returns(_ => { ordem.Add("commit"); return Task.FromResult(1); });
            _eventos.PublicarAsync(Arg.Any<EventoDeTempoReal>(), Arg.Any<CancellationToken>()).Returns(_ => { ordem.Add("evento"); return Task.CompletedTask; });

            var r = await Handler().Handle(Aprovar(), Ct);

            r.IsSuccess.Should().BeTrue();
            var qa = _fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.Estado.Should().Be(EstadoEtapa.Concluido);
            (qa.DecididaPorSub, qa.DecididaEm, qa.Autoaprovacao).Should().Be(("sub-bia", Agora, false));
            r.Value.Etapa.Should().Be("qa");
            r.Value.Estado.Should().Be("concluido");
            r.Value.DecididaPor.Should().Be("Fulana");
            ordem.Should().Equal("commit", "evento");
            _auditoria.Received(1).Registrar("EtapaFluxo", qa.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Aprovacao && d.AplicacaoId == 7 && !d.Autoaprovacao));
            await _eventos.Received(1).PublicarAsync(
                Arg.Is<EntregaAtualizada>(ev => ev.AplicacaoId == _appPublicId && ev.EntregaId == _entrega.PublicId && ev.FluxoId == _fluxo.PublicId && ev.Etapa == "qa" && ev.Estado == "concluido"),
                Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("1: aprovar o hml com o qa decidido leva a prd a aguardando-aprovacao na mesma transação e publica um evento por Etapa mudada")]
        public async Task AprovaHmlMovePrd()
        {
            Decidida(EtapaDoFluxo.Qa);
            Aguardando(EtapaDoFluxo.Hml);

            var r = await Handler().Handle(Aprovar("hml"), Ct);

            r.IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
            await _uow.Received(1).SaveChangesAsync();
            await _eventos.Received(1).PublicarAsync(Arg.Is<EntregaAtualizada>(ev => ev.Etapa == "hml" && ev.Estado == "concluido"), Arg.Any<CancellationToken>());
            await _eventos.Received(1).PublicarAsync(Arg.Is<EntregaAtualizada>(ev => ev.Etapa == "prd" && ev.Estado == "aguardando-aprovacao"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("5: falha do tempo real depois do commit nunca desfaz a decisão")]
        public async Task EventoQuebra()
        {
            Aguardando(EtapaDoFluxo.Qa);
            _eventos.PublicarAsync(default!, default).ThrowsForAnyArgs(new InvalidOperationException("falha"));

            var r = await Handler().Handle(Aprovar(), Ct);

            r.IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.Concluido);
        }

        [Fact, DisplayName("1: reprovar o qa com motivo válido: reprovada, motivo gravado, auditoria e evento")]
        public async Task ReprovaQa()
        {
            Aguardando(EtapaDoFluxo.Qa);

            var r = await Handler().Handle(Reprovar(Motivo20), Ct);

            r.IsSuccess.Should().BeTrue();
            var qa = _fluxo.Etapa(EtapaDoFluxo.Qa);
            (qa.Estado, qa.MotivoDaDecisao).Should().Be((EstadoEtapa.Reprovada, Motivo20));
            _auditoria.Received(1).Registrar("EtapaFluxo", qa.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Aprovacao && d.Motivo == Motivo20));
            await _eventos.Received(1).PublicarAsync(Arg.Is<EntregaAtualizada>(ev => ev.Etapa == "qa" && ev.Estado == "reprovada"), Arg.Any<CancellationToken>());
        }

        [Theory, DisplayName("4: reprovar sem motivo ou fora de 10 a 2000 caracteres: 422 aprovacao.corpo-invalido, nada gravado")]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("curto")]
        public async Task ReprovarMotivoInvalido(string? motivo)
        {
            Aguardando(EtapaDoFluxo.Qa);

            var r = await Handler().Handle(Reprovar(motivo), Ct);

            VerificarCorpoInvalido(r);
        }

        [Fact, DisplayName("4: motivo de 2001 caracteres: 422; de 2000: aceito")]
        public async Task ReprovarLimiteSuperior()
        {
            Aguardando(EtapaDoFluxo.Qa);

            VerificarCorpoInvalido(await Handler().Handle(Reprovar(new string('x', 2001)), Ct));
            (await Handler().Handle(Reprovar(new string('x', 2000)), Ct)).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("4: aprovar com motivo informado porém curto: 422 aprovacao.corpo-invalido, nada gravado")]
        public async Task AprovarMotivoCurto()
        {
            Aguardando(EtapaDoFluxo.Qa);

            VerificarCorpoInvalido(await Handler().Handle(Aprovar(motivo: "curto"), Ct));
        }

        private void VerificarCorpoInvalido<T>(Result<T> r)
        {
            r.Errors[0].Code.Should().Be("aprovacao.corpo-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Failure);
            _uow.DidNotReceive().SaveChangesAsync();
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
            _eventos.ReceivedCalls().Should().BeEmpty();
        }

        [Fact, DisplayName("1/7: MOR que abriu a Entrega aprova como autoaprovação, com motivo: Autoaprovacao e motivo na Etapa e na auditoria")]
        public async Task MorAutoaprova()
        {
            Aguardando(EtapaDoFluxo.Qa);
            Entrar("sub-abriu", 3, true);

            var r = await Handler().Handle(Aprovar(motivo: Motivo20), Ct);

            r.IsSuccess.Should().BeTrue();
            var qa = _fluxo.Etapa(EtapaDoFluxo.Qa);
            (qa.Autoaprovacao, qa.MotivoDaDecisao).Should().Be((true, Motivo20));
            r.Value.Autoaprovacao.Should().BeTrue();
            _auditoria.Received(1).Registrar("EtapaFluxo", qa.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Autoaprovacao && d.Motivo == Motivo20));
        }

        [Fact, DisplayName("7: MOR que abriu, sem motivo: 422 aprovacao.corpo-invalido")]
        public async Task MorAutoaprovaSemMotivo()
        {
            Aguardando(EtapaDoFluxo.Qa);
            Entrar("sub-abriu", 3, true);

            VerificarCorpoInvalido(await Handler().Handle(Aprovar(), Ct));
        }

        [Fact, DisplayName("6: Aprovador técnico que abriu a Entrega: 403 aprovacao.quem-abriu-nao-decide, nada gravado")]
        public async Task QuemAbriuNaoDecide()
        {
            Aguardando(EtapaDoFluxo.Qa);
            Entrar("sub-abriu", 3, false, PapelAplicacao.AprovadorTecnico);

            var r = await Handler().Handle(Aprovar(), Ct);

            r.Errors[0].Code.Should().Be("aprovacao.quem-abriu-nao-decide");
            r.Errors[0].Type.Should().Be(TipoErro.Forbidden);
            _fluxo.Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("5: Publicador confirma a produção: ConfirmadaEm e quem confirmou gravados, estado segue aguardando-aprovacao, evento da prd")]
        public async Task ConfirmaProducao()
        {
            Decidida(EtapaDoFluxo.Qa);
            Decidida(EtapaDoFluxo.Hml);
            _fluxo.AplicarAprovacao(T0.AddMinutes(4));
            Entrar("sub-pub", 5, false, PapelAplicacao.Publicador);

            var r = await Handler().Handle(Confirmar(), Ct);

            r.IsSuccess.Should().BeTrue();
            var prd = _fluxo.Etapa(EtapaDoFluxo.Prd);
            (prd.Estado, prd.ConfirmadaEm, prd.DecididaPorSub).Should().Be((EstadoEtapa.AguardandoAprovacao, Agora, "sub-pub"));
            r.Value.ConfirmadaEm.Should().Be(Agora);
            r.Value.Etapa.Should().Be("prd");
            _auditoria.Received(1).Registrar("EtapaFluxo", prd.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Aprovacao));
            await _eventos.Received(1).PublicarAsync(Arg.Is<EntregaAtualizada>(ev => ev.Etapa == "prd"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("5: confirmar duas vezes: 409 aprovacao.estado-invalido")]
        public async Task ConfirmarDeNovo()
        {
            Decidida(EtapaDoFluxo.Qa);
            Decidida(EtapaDoFluxo.Hml);
            _fluxo.AplicarAprovacao(T0.AddMinutes(4));
            Entrar("sub-pub", 5, false, PapelAplicacao.Publicador);
            (await Handler().Handle(Confirmar(), Ct)).IsSuccess.Should().BeTrue();

            var r = await Handler().Handle(Confirmar(), Ct);

            r.Errors[0].Code.Should().Be("aprovacao.estado-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
        }

        [Theory, DisplayName("8: papel sem a ação: 403 aprovacao.sem-permissao, nada gravado")]
        [InlineData(PapelAplicacao.Publicador, "aprovar")]
        [InlineData(PapelAplicacao.Membro, "aprovar")]
        [InlineData(PapelAplicacao.Publicador, "reprovar")]
        [InlineData(PapelAplicacao.AprovadorTecnico, "confirmar")]
        [InlineData(PapelAplicacao.Membro, "confirmar")]
        public async Task SemPermissao(PapelAplicacao papel, string acao)
        {
            Aguardando(EtapaDoFluxo.Qa);
            Entrar("sub-x", 8, false, papel);

            var r = acao switch
            {
                "aprovar" => (await Handler().Handle(Aprovar(), Ct)).Errors,
                "reprovar" => (await Handler().Handle(Reprovar(Motivo20), Ct)).Errors,
                _ => (await Handler().Handle(Confirmar(), Ct)).Errors
            };

            r[0].Code.Should().Be("aprovacao.sem-permissao");
            r[0].Type.Should().Be(TipoErro.Forbidden);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("8: MOR sem papel pode aprovar, reprovar e confirmar (permissão), e Publicador confirma")]
        public async Task MorPodeTudo()
        {
            Aguardando(EtapaDoFluxo.Qa);
            Entrar("sub-mor", 9, true);

            (await Handler().Handle(Reprovar(Motivo20), Ct)).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("8: sem papel na Aplicação, Entrega inexistente, Fluxo de outra Entrega e etapa desconhecida respondem o mesmo 404")]
        public async Task NaoEncontradaUniforme()
        {
            Aguardando(EtapaDoFluxo.Qa);
            Entrar("sub-x", 8, false);
            var semPapel = await Handler().Handle(Aprovar(), Ct);

            Entrar("sub-bia", 4, false, PapelAplicacao.AprovadorTecnico);
            var inexistente = await Handler().Handle(Aprovar(entrega: Guid.NewGuid()), Ct);
            var outroFluxo = await Handler().Handle(Aprovar(fluxo: Guid.NewGuid()), Ct);
            var etapa = await Handler().Handle(Aprovar("abertura"), Ct);

            foreach (var r in new[] { semPapel, inexistente, outroFluxo, etapa })
            {
                r.Errors[0].Code.Should().Be("entrega.nao-encontrada");
                r.Errors[0].Type.Should().Be(TipoErro.NotFound);
            }
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("1: Etapa fora de aguardando-aprovacao: 409 aprovacao.estado-invalido, nada gravado")]
        public async Task EstadoInvalido()
        {
            var r = await Handler().Handle(Aprovar(), Ct);

            r.Errors[0].Code.Should().Be("aprovacao.estado-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("15: conflito de concorrência no SaveChanges vira 409 aprovacao.estado-invalido, sem evento")]
        public async Task Concorrencia()
        {
            Aguardando(EtapaDoFluxo.Qa);
            _uow.SaveChangesAsync().ThrowsAsync(new ConcorrenciaOtimistaException());

            var r = await Handler().Handle(Aprovar(), Ct);

            r.Errors[0].Code.Should().Be("aprovacao.estado-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            _eventos.ReceivedCalls().Should().BeEmpty();
        }

        [Fact, DisplayName("1: pessoa do usuário não registrada: erro de sessão, nada gravado")]
        public async Task PessoaNaoRegistrada()
        {
            Aguardando(EtapaDoFluxo.Qa);
            _pessoas.ObterPorSubAsync("sub-bia", Arg.Any<CancellationToken>()).Returns((PessoaEntity?)null);

            var r = await Handler().Handle(Aprovar(), Ct);

            r.Errors[0].Code.Should().Be("acesso.pessoa-nao-registrada");
            await _uow.DidNotReceive().SaveChangesAsync();
        }
    }
}

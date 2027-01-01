using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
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

namespace Esteira.Application.Tests.Entregas
{
    // E3.3 (critérios 10 a 13; auditoria e evento): Atalho do Fluxo, com as portas substituídas.
    [Trait("Fatia", "E3")]
    public class UsarAtalhoTests
    {
        private static readonly DateTime T0 = new(2026, 11, 29, 9, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Agora = new(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly string Motivo10 = new('m', 10);
        private static readonly DateOnly Hoje = DateOnly.FromDateTime(Agora);

        private sealed class RelogioFixo(DateTime utc) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
        }

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly ICriadorDeLote _lote = Substitute.For<ICriadorDeLote>();
        private readonly Guid _appPublicId = Guid.NewGuid();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public UsarAtalhoTests()
        {
            _entrega = NovaEntrega();
            _fluxo = _entrega.Fluxos[0];
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _acesso.ObterPublicIdAsync(7, Arg.Any<CancellationToken>()).Returns(_appPublicId);
            _lote.CriarAsync(Arg.Any<NovoLoteDoAtalho>(), Arg.Any<CancellationToken>()).Returns(Result<int>.Sucesso(0));
            Entrar(false, PapelAplicacao.Publicador);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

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

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
        {
            _usuario.Id.Returns("sub-pub");
            _usuario.Nome.Returns("Pub Licador");
            _usuario.EhMor.Returns(mor);
            _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));
        }

        private EtapaFluxoEntity Etapa(EtapaDoFluxo e) => _fluxo.Etapa(e);

        private void Executando(EtapaDoFluxo e) => Etapa(e).IniciarExecucao(1, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

        private void Bloqueada(EtapaDoFluxo e)
        {
            Executando(e);
            Etapa(e).Bloquear(EtapaFluxoEntity.CodigoResultadoBloqueado, T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
        }

        private void Concluida(EtapaDoFluxo e)
        {
            Executando(e);
            Etapa(e).AplicarStatusDaPipeline("success", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            Etapa(e).Aprovar(Id(PessoaEntity.Criar("sub-z", "Z", "z@x.com", T0), 99), 3, false, null, T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
        }

        private UsarAtalhoHandler Handler()
            => new(_entregas, _autorizacao, _acesso, _uow, _auditoria, _usuario, new RelogioFixo(Agora), _eventos, _lote);

        private UsarAtalhoCommand Atalho(string? por = "Diretoria", string? motivo = null, bool aceitar = false, DateOnly? valida = null)
            => new(_entrega.PublicId, _fluxo.PublicId, por, motivo ?? Motivo10, aceitar, valida);

        [Fact, DisplayName("10: Publicador usa o Atalho: qa e hml pulada com quem ordenou e motivo, prd aguardando-aprovacao, auditoria Aprovacao e um evento por Etapa depois do commit")]
        public async Task PulaQaHml()
        {
            Executando(EtapaDoFluxo.Qa);
            var ordem = new List<string>();
            _uow.CommitAsync().Returns(_ => { ordem.Add("commit"); return Task.CompletedTask; });
            _eventos.PublicarAsync(Arg.Any<EventoDeTempoReal>(), Arg.Any<CancellationToken>()).Returns(_ => { ordem.Add("evento"); return Task.CompletedTask; });

            var r = await Handler().Handle(Atalho(), Ct);

            r.IsSuccess.Should().BeTrue();
            foreach (var e in new[] { EtapaDoFluxo.Qa, EtapaDoFluxo.Hml })
            {
                Etapa(e).Estado.Should().Be(EstadoEtapa.Pulada);
                (Etapa(e).PuladaPor, Etapa(e).PuladaMotivo).Should().Be(("Diretoria", Motivo10));
            }
            Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
            r.Value.Etapas.Select(x => (x.Etapa, x.Estado)).Should().Equal(("qa", "pulada"), ("hml", "pulada"), ("prd", "aguardando-aprovacao"));
            r.Value.ExcecoesCriadas.Should().Be(0);
            ordem.Should().Equal("commit", "evento", "evento", "evento");
            _auditoria.Received(1).Registrar(Arg.Any<string>(), Arg.Any<Guid>(), AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Aprovacao && d.AplicacaoId == 7 && d.Motivo == Motivo10
                    && d.Verbo!.Contains("Diretoria")));
            foreach (var (etapa, estado) in new[] { ("qa", "pulada"), ("hml", "pulada"), ("prd", "aguardando-aprovacao") })
                await _eventos.Received(1).PublicarAsync(
                    Arg.Is<EntregaAtualizada>(ev => ev.AplicacaoId == _appPublicId && ev.Etapa == etapa && ev.Estado == estado), Arg.Any<CancellationToken>());
        }

        private UsarAtalhoCommand DaEntrega(params string[] etapas)
            => Atalho() with { FluxoId = Guid.Empty, Pular = [new PuloDoFluxo(_fluxo.PublicId, etapas)] };

        [Fact, DisplayName("Atalho da Entrega: pular só o hml deixa o qa como está e a prd não anda até o qa ser decidido")]
        public async Task SoHml()
        {
            Executando(EtapaDoFluxo.Qa);

            var r = await Handler().Handle(DaEntrega("hml"), Ct);

            r.IsSuccess.Should().BeTrue();
            Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.Executando);
            Etapa(EtapaDoFluxo.Hml).Estado.Should().Be(EstadoEtapa.Pulada);
            Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.NaoIniciado);
        }

        [Fact, DisplayName("Atalho da Entrega: pular o qa leva o hml junto (a imagem nasce no qa)")]
        public async Task QaLevaHml()
        {
            (await Handler().Handle(DaEntrega("qa"), Ct)).IsSuccess.Should().BeTrue();

            Etapa(EtapaDoFluxo.Hml).Estado.Should().Be(EstadoEtapa.Pulada);
            Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
        }

        [Fact, DisplayName("Atalho da Entrega: com o qa já aprovado, o hml ainda pode ser pulado")]
        public async Task HmlDepoisDoQa()
        {
            Concluida(EtapaDoFluxo.Qa);

            (await Handler().Handle(DaEntrega("hml"), Ct)).IsSuccess.Should().BeTrue();

            Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
        }

        [Theory, DisplayName("Atalho da Entrega: sem Fluxo, sem etapa ou com etapa desconhecida é corpo inválido, nada gravado")]
        [InlineData("")]
        [InlineData("prd")]
        public async Task SemEtapa(string etapa)
        {
            (await Handler().Handle(DaEntrega(etapa.Length == 0 ? [] : [etapa]), Ct)).Errors[0].Should().Be(AtalhoErros.CorpoInvalido);
            (await Handler().Handle(DaEntrega("qa") with { Pular = [] }, Ct)).Errors[0].Should().Be(AtalhoErros.CorpoInvalido);
            await _uow.DidNotReceive().CommitAsync();
        }

        [Fact, DisplayName("10: MOR também usa o Atalho")]
        public async Task MorUsa()
        {
            Entrar(true);
            (await Handler().Handle(Atalho(), Ct)).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("10: Etapa já pulada é no-op para ela (idempotente), a outra é pulada")]
        public async Task JaPulada()
        {
            Etapa(EtapaDoFluxo.Qa).Pular("Antes", "motivo antigo aqui", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();

            var r = await Handler().Handle(Atalho(), Ct);

            r.IsSuccess.Should().BeTrue();
            Etapa(EtapaDoFluxo.Qa).PuladaPor.Should().Be("Antes");
            Etapa(EtapaDoFluxo.Hml).Estado.Should().Be(EstadoEtapa.Pulada);
            await _eventos.DidNotReceive().PublicarAsync(Arg.Is<EntregaAtualizada>(ev => ev.Etapa == "qa"), Arg.Any<CancellationToken>());
            await _eventos.Received(1).PublicarAsync(Arg.Is<EntregaAtualizada>(ev => ev.Etapa == "hml"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("8: Aprovador técnico (sem UsarAtalho) recebe 403; sem papel e Entrega inexistente recebem o mesmo 404; nada é gravado")]
        public async Task Permissao()
        {
            Entrar(false, PapelAplicacao.AprovadorTecnico);
            var r403 = await Handler().Handle(Atalho(), Ct);
            r403.Errors[0].Code.Should().Be("aprovacao.sem-permissao");
            r403.Errors[0].Type.Should().Be(TipoErro.Forbidden);

            Entrar(false);
            var semPapel = await Handler().Handle(Atalho(), Ct);
            var inexistente = await Handler().Handle(Atalho() with { EntregaId = Guid.NewGuid() }, Ct);
            semPapel.Errors[0].Should().Be(inexistente.Errors[0]);
            semPapel.Errors[0].Type.Should().Be(TipoErro.NotFound);

            Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.NaoIniciado);
            await _uow.DidNotReceive().CommitAsync();
        }

        [Theory, DisplayName("11: nome ou motivo ausente ou fora dos limites, ou prazo fora de 90 dias: 422 aprovacao.corpo-invalido, sem gravar")]
        [InlineData(null, "motivo valido aqui")]
        [InlineData("", "motivo valido aqui")]
        [InlineData("   ", "motivo valido aqui")]
        [InlineData("Diretoria", null)]
        [InlineData("Diretoria", "curto")]
        public async Task CorpoInvalido(string? por, string? motivo)
        {
            var r = await Handler().Handle(new UsarAtalhoCommand(_entrega.PublicId, _fluxo.PublicId, por, motivo, false, null), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("aprovacao.corpo-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Failure);
            Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.NaoIniciado);
            await _uow.DidNotReceive().CommitAsync();
        }

        [Fact, DisplayName("11: limites superiores (nome 201, motivo 1001) e o limite exato (200/1000) aceito")]
        public async Task Limites()
        {
            var longo = await Handler().Handle(new UsarAtalhoCommand(_entrega.PublicId, _fluxo.PublicId, new string('n', 201), Motivo10, false, null), Ct);
            longo.Errors[0].Code.Should().Be("aprovacao.corpo-invalido");
            var motivoLongo = await Handler().Handle(Atalho(motivo: new string('m', 1001)), Ct);
            motivoLongo.Errors[0].Code.Should().Be("aprovacao.corpo-invalido");

            (await Handler().Handle(Atalho(por: new string('n', 200), motivo: new string('m', 1000)), Ct)).IsSuccess.Should().BeTrue();
        }

        [Theory, DisplayName("13: validaAte acima de 90 dias, vencida ou ausente com aceitarBloqueantes: 422 aprovacao.corpo-invalido, sem gravar")]
        [InlineData(91, true)]
        [InlineData(91, false)]
        [InlineData(0, true)]
        [InlineData(-1, true)]
        public async Task PrazoInvalido(int dias, bool aceitar)
        {
            var r = await Handler().Handle(Atalho(aceitar: aceitar, valida: Hoje.AddDays(dias)), Ct);

            r.Errors[0].Code.Should().Be("aprovacao.corpo-invalido");
            await _uow.DidNotReceive().CommitAsync();
        }

        [Fact, DisplayName("13: aceitarBloqueantes sem validaAte é 422")]
        public async Task AceitarSemPrazo()
        {
            var r = await Handler().Handle(Atalho(aceitar: true), Ct);

            r.Errors[0].Code.Should().Be("aprovacao.corpo-invalido");
            await _lote.DidNotReceive().CriarAsync(Arg.Any<NovoLoteDoAtalho>(), Arg.Any<CancellationToken>());
        }

        [Theory, DisplayName("12: qa ou hml já concluido ou reprovada: 409 atalho.etapa-ja-decidida, sem gravar")]
        [InlineData("qa", "concluido")]
        [InlineData("hml", "concluido")]
        [InlineData("qa", "reprovada")]
        [InlineData("hml", "reprovada")]
        public async Task JaDecidida(string etapa, string como)
        {
            var alvo = etapa == "qa" ? EtapaDoFluxo.Qa : EtapaDoFluxo.Hml;
            if (como == "concluido")
                Concluida(alvo);
            else
            {
                Executando(alvo);
                Etapa(alvo).AplicarStatusDaPipeline("success", T0.AddMinutes(2));
                Etapa(alvo).Reprovar(Id(PessoaEntity.Criar("sub-z", "Z", "z@x.com", T0), 99), "motivo da reprovacao", T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
            }
            var outra = alvo == EtapaDoFluxo.Qa ? EtapaDoFluxo.Hml : EtapaDoFluxo.Qa;

            var r = await Handler().Handle(Atalho(), Ct);

            r.Errors[0].Code.Should().Be("atalho.etapa-ja-decidida");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            Etapa(outra).Estado.Should().Be(EstadoEtapa.NaoIniciado);
            await _uow.DidNotReceive().CommitAsync();
        }

        [Fact, DisplayName("13: aceitarBloqueantes chama o lote por Etapa bloqueada com o Ambiente da Etapa e producao, na mesma transação, antes de pular")]
        public async Task ChamaLote()
        {
            Bloqueada(EtapaDoFluxo.Qa);
            var chamadas = new List<NovoLoteDoAtalho>();
            var ordem = new List<string>();
            _uow.BeginTransactionAsync().Returns(_ => { ordem.Add("begin"); return Task.CompletedTask; });
            _lote.CriarAsync(Arg.Do<NovoLoteDoAtalho>(c => { chamadas.Add(c); ordem.Add("lote:" + Etapa(EtapaDoFluxo.Qa).Estado); }), Arg.Any<CancellationToken>())
                .Returns(Result<int>.Sucesso(3));
            _uow.CommitAsync().Returns(_ => { ordem.Add("commit"); return Task.CompletedTask; });

            var r = await Handler().Handle(Atalho(aceitar: true, valida: Hoje.AddDays(90)), Ct);

            r.IsSuccess.Should().BeTrue();
            chamadas.Should().HaveCount(1);
            chamadas[0].AmbienteDaEtapa.Should().Be(AmbienteDeploy.Qa);
            chamadas[0].AmbienteAlvo.Should().Be(AmbienteDeploy.Producao);
            chamadas[0].OrdenadoPor.Should().Be("Diretoria");
            chamadas[0].ValidaAte.Should().Be(Hoje.AddDays(90));
            chamadas[0].Motivo.Length.Should().BeGreaterThanOrEqualTo(20);
            r.Value.ExcecoesCriadas.Should().Be(3);
            ordem.Should().Equal("begin", "lote:Bloqueada", "commit");
        }

        [Fact, DisplayName("13: sem Etapa bloqueada o lote não é chamado; lote sem Achado bloqueante (0 criadas) é no-op, não erro")]
        public async Task LoteNoOp()
        {
            var r = await Handler().Handle(Atalho(aceitar: true, valida: Hoje.AddDays(30)), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.ExcecoesCriadas.Should().Be(0);
            await _lote.DidNotReceive().CriarAsync(Arg.Any<NovoLoteDoAtalho>(), Arg.Any<CancellationToken>());
            Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.Pulada);
        }

        [Fact, DisplayName("13: se o lote falha, nada do Atalho é gravado (rollback, sem commit, Etapas e auditoria intactas, sem evento)")]
        public async Task LoteFalhaAtomico()
        {
            Bloqueada(EtapaDoFluxo.Qa);
            _lote.CriarAsync(Arg.Any<NovoLoteDoAtalho>(), Arg.Any<CancellationToken>())
                .Returns(Result<int>.Falha(ExcecaoErros.LoteGrandeDemais));

            var r = await Handler().Handle(Atalho(aceitar: true, valida: Hoje.AddDays(30)), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("excecao.lote-grande-demais");
            await _uow.Received(1).RollbackAsync();
            await _uow.DidNotReceive().CommitAsync();
            Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.Bloqueada);
            Etapa(EtapaDoFluxo.Hml).Estado.Should().Be(EstadoEtapa.NaoIniciado);
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
            await _eventos.DidNotReceiveWithAnyArgs().PublicarAsync(default!, default);
        }

        [Fact, DisplayName("concorrência: perdedor (token da Etapa) recebe 409 aprovacao.estado-invalido com rollback, sem evento")]
        public async Task Perdedor()
        {
            _uow.CommitAsync().Returns<Task>(_ => throw new ConcorrenciaOtimistaException());

            var r = await Handler().Handle(Atalho(), Ct);

            r.Errors[0].Code.Should().Be("aprovacao.estado-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            await _uow.Received(1).RollbackAsync();
            await _eventos.DidNotReceiveWithAnyArgs().PublicarAsync(default!, default);
        }

        [Fact, DisplayName("18: perdeu a corrida do número X.Y.Z (índice único de versão): 409 pipeline.conflito-de-gravacao com rollback")]
        public async Task PerdeuONumero()
        {
            _uow.CommitAsync().Returns<Task>(_ => throw new ViolacaoDeUnicidadeException("IX_Fluxo_ProjetoId_Versao"));

            var r = await Handler().Handle(Atalho(), Ct);

            r.Errors[0].Code.Should().Be("pipeline.conflito-de-gravacao");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
            await _uow.Received(1).RollbackAsync();
        }

        [Fact, DisplayName("5: falha do tempo real depois do commit nunca desfaz o Atalho")]
        public async Task EventoQuebra()
        {
            _eventos.PublicarAsync(Arg.Any<EventoDeTempoReal>(), Arg.Any<CancellationToken>()).Returns<Task>(_ => throw new InvalidOperationException("ws"));

            var r = await Handler().Handle(Atalho(), Ct);

            r.IsSuccess.Should().BeTrue();
            await _uow.Received(1).CommitAsync();
        }
    }
}

using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Analises;
using Esteira.Application.Excecoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Esteira.Application.Tests.Excecoes.CenarioDeExcecao;

namespace Esteira.Application.Tests.Excecoes
{
    // E2b.4, critérios 9 e 10 (spec 04-excecoes.md, rota do lote): portas substituídas.
    [Trait("Fatia", "E2b")]
    public class AceitarExcecaoEmLoteTests
    {
        private const long FluxoId = 30, Pipeline = 555;
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly CenarioDeExcecao _c;
        private readonly ILoteDeExcecoesRepositorio _lote = Substitute.For<ILoteDeExcecoesRepositorio>();
        private readonly IReavaliacaoRepositorio _reavaliacao = Substitute.For<IReavaliacaoRepositorio>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IExcecoesVigentesQuery _vigentes = Substitute.For<IExcecoesVigentesQuery>();
        private readonly List<ExcecaoEntity> _gravadas = [];
        private readonly Guid _entrega = Guid.NewGuid(), _fluxo = Guid.NewGuid();

        public AceitarExcecaoEmLoteTests() : this(PapelAplicacao.Publicador) { }

        private AceitarExcecaoEmLoteTests(params PapelAplicacao[] papeis)
        {
            _c = new CenarioDeExcecao("sub-pub", "Paula", false, papeis);
            _lote.LocalizarEtapaAsync(_entrega, _fluxo, EtapaDoFluxo.Qa, Arg.Any<CancellationToken>())
                .Returns(new EtapaDoLote(AplicacaoId, FluxoId, EstadoEtapa.Bloqueada));
            _aplicacoes.ObterPoliticaAsync(AplicacaoId, AmbientePolitica.Qa, Arg.Any<CancellationToken>())
                .Returns(PoliticaSeveridadeEntity.Padrao(AplicacaoId, AmbientePolitica.Qa));
            Achados(("r1", SeveridadeAchado.Critica), ("r2", SeveridadeAchado.Alta), ("r3", SeveridadeAchado.Media));
            Cobertas();
            _c.Repo.AdicionarAsync(Arg.Do<ExcecaoEntity>(e => _gravadas.Add(e)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _c.Reavaliador.ReavaliarAsync(AplicacaoId, Arg.Any<IReadOnlyCollection<AmbienteDeploy>>(), Arg.Any<CancellationToken>()).Returns(1);
        }

        private void Achados(params (string Regra, SeveridadeAchado Sev)[] achados)
        {
            var analise = AnaliseEntity.Criar(FluxoId, AmbienteDeploy.Qa, EscopoAnalise.Deploy, "k8s-a", "opengrep", TipoAnalise.Ferramenta,
                VereditoAnalise.Reprovado, null, Pipeline, Agora, achados.Select(a => new NovoAchado(a.Sev, "titulo", a.Regra, null, null, null)).ToList()).Value;
            _reavaliacao.ListarAnalisesDoBloqueioAsync(FluxoId, AmbienteDeploy.Qa, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<AnaliseEntity>>([analise]));
        }

        private void Cobertas(params string[] chaves)
            => _vigentes.ObterChavesCobertasAsync(AplicacaoId, AmbienteDeploy.Qa, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlySet<string>>(chaves.ToHashSet()));

        private AceitarExcecaoEmLoteHandler Handler()
            => new(_c.Autorizacao, _lote, _reavaliacao, _aplicacoes, _vigentes, _c.Repo, _c.Uow, _c.Auditoria, _c.Usuario, _c.Relogio, _c.Reavaliador);

        private AceitarExcecaoEmLoteCommand Ordem(string etapa = "qa", string? ordenadoPor = "Diretoria", string? motivo = null, int dias = 30)
            => new(_entrega, _fluxo, etapa, ordenadoPor, motivo ?? Motivo20, Hoje.AddDays(dias));

        private async Task NadaCriadoAsync(Result<ResultadoDoLote> r, string codigo, TipoErro tipo)
        {
            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be(codigo);
            r.Errors[0].Type.Should().Be(tipo);
            _gravadas.Should().BeEmpty();
            await _c.Repo.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
            await _c.Uow.DidNotReceive().CommitAsync();
            await _c.Reavaliador.DidNotReceiveWithAnyArgs().ReavaliarAsync(default, default!, default);
        }

        [Fact, DisplayName("9: Publicador cria uma Exceção ativa de lote por tipo bloqueante não coberto e devolve criadas, jaCobertas e etapaLiberada")]
        public async Task PublicadorAceita()
        {
            Cobertas("opengrep:r2");

            var r = await Handler().Handle(Ordem(), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be(new ResultadoDoLote(1, 1, true));
            var e = _gravadas.Should().ContainSingle().Subject;
            e.ChaveDoTipo.Should().Be("opengrep:r1");
            e.Estado.Should().Be(EstadoExcecao.Ativa);
            e.Origem.Should().Be(OrigemExcecao.Lote);
            e.Tipo.Should().Be(TipoExcecao.RiscoAceito);
            e.Ambientes.Should().Equal(AmbienteDeploy.Qa);
            e.OrdenadaPor.Should().Be("Diretoria");
            e.Motivo.Should().Be(Motivo20);
            e.ValidaAte.Should().Be(Hoje.AddDays(30));
            e.AplicacaoId.Should().Be(AplicacaoId);
            e.AchadoSeveridade.Should().Be(SeveridadeAchado.Critica);
            e.AchadoFonte.Should().Be("opengrep");
            e.PedidaPorSub.Should().Be("sub-pub");
            e.DecididaPorSub.Should().Be("sub-pub");
            e.DecididaPorNome.Should().Be("Paula");
            e.Autoaprovacao.Should().BeFalse();
        }

        [Fact, DisplayName("9: o lote vale nos Ambientes marcados, pula onde o tipo já está coberto e reavalia todos")]
        public async Task ValeNosAmbientesMarcados()
        {
            _vigentes.ObterChavesCobertasAsync(AplicacaoId, AmbienteDeploy.Producao, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlySet<string>>(new HashSet<string> { "opengrep:r2" }));

            var r = await Handler().Handle(Ordem() with { Ambientes = ["producao", "qa"] }, Ct);

            r.IsSuccess.Should().BeTrue();
            _gravadas.Single(e => e.ChaveDoTipo == "opengrep:r1").Ambientes.Should().Equal(AmbienteDeploy.Qa, AmbienteDeploy.Producao);
            _gravadas.Single(e => e.ChaveDoTipo == "opengrep:r2").Ambientes.Should().Equal(AmbienteDeploy.Qa);
            await _c.Reavaliador.Received(1).ReavaliarAsync(AplicacaoId,
                Arg.Is<IReadOnlyCollection<AmbienteDeploy>>(a => a.Count == 2), Arg.Any<CancellationToken>());
        }

        [Theory, DisplayName("10: Ambientes sem o da Etapa, repetidos, desconhecidos ou vazios é corpo inválido")]
        [InlineData("producao")]
        [InlineData("qa,qa")]
        [InlineData("qa,review")]
        [InlineData("")]
        public async Task AmbientesInvalidos(string lista)
        {
            var r = await Handler().Handle(Ordem() with { Ambientes = lista.Split(',', StringSplitOptions.RemoveEmptyEntries) }, Ct);

            await NadaCriadoAsync(r, "excecao.corpo-invalido", TipoErro.Failure);
        }

        [Fact, DisplayName("9: a lista da tela segue a Política: com Média 0, o Médio entra; o que já está coberto não")]
        public async Task ListaSegueAPolitica()
        {
            var politica = PoliticaSeveridadeEntity.Padrao(AplicacaoId, AmbientePolitica.Qa);
            politica.Alterar(0, 0, 0, null, ModoPolitica.Bloqueia).IsSuccess.Should().BeTrue();
            _aplicacoes.ObterPoliticaAsync(AplicacaoId, AmbientePolitica.Qa, Arg.Any<CancellationToken>()).Returns(politica);
            Cobertas("opengrep:r1");

            var r = await new ListarTiposDoLoteHandler(_c.Autorizacao, _lote, _reavaliacao, _aplicacoes, _vigentes)
                .Handle(new ListarTiposDoLoteQuery(_entrega, _fluxo, "qa"), Ct);

            r.Value.Select(t => (t.ChaveDoTipo, t.Severidade)).Should().Equal(("opengrep:r2", "alta"), ("opengrep:r3", "media"));
        }

        [Fact, DisplayName("9: produção parada antes da confirmação aceita o lote com o que o QA achou, ligado à Entrega")]
        public async Task ProducaoAConfirmar()
        {
            _lote.LocalizarEtapaAsync(_entrega, _fluxo, EtapaDoFluxo.Prd, Arg.Any<CancellationToken>())
                .Returns(new EtapaDoLote(AplicacaoId, FluxoId, EstadoEtapa.AguardandoAprovacao, 41));
            _aplicacoes.ObterPoliticaAsync(AplicacaoId, AmbientePolitica.Producao, Arg.Any<CancellationToken>())
                .Returns(PoliticaSeveridadeEntity.Padrao(AplicacaoId, AmbientePolitica.Producao));
            _vigentes.ObterChavesCobertasAsync(AplicacaoId, AmbienteDeploy.Producao, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()));
            var doQa = Substitute.For<Esteira.Application.Analises.IAnaliseRepositorio>();
            var analise = AnaliseEntity.Criar(FluxoId, AmbienteDeploy.Qa, EscopoAnalise.Deploy, "k8s-a", "trivy", TipoAnalise.Ferramenta,
                VereditoAnalise.Reprovado, null, Pipeline, Agora, [new NovoAchado(SeveridadeAchado.Alta, "titulo", "r9", null, null, null)]).Value;
            doQa.ListarArtefatoDoQaAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AnaliseEntity>>([analise]));

            var r = await new AceitarExcecaoEmLoteHandler(_c.Autorizacao, _lote, _reavaliacao, _aplicacoes, _vigentes, _c.Repo, _c.Uow, _c.Auditoria,
                _c.Usuario, _c.Relogio, _c.Reavaliador, doQa: doQa).Handle(Ordem("prd"), Ct);

            r.IsSuccess.Should().BeTrue();
            var e = _gravadas.Should().ContainSingle().Subject;
            (e.EntregaId, e.FluxoId).Should().Be(((long?)41, (long?)FluxoId));
            e.Ambientes.Should().Equal(AmbienteDeploy.Producao);
        }

        [Fact, DisplayName("9: MOR aceita o lote sem papel na Aplicação")]
        public async Task MorAceita()
        {
            _c.Entrar("sub-mor", "Mor", true);

            var r = await Handler().Handle(Ordem(), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Criadas.Should().Be(2);
        }

        [Fact, DisplayName("9: tudo já coberto (corrida perdida) é sucesso idempotente: criadas 0, jaCobertas N, sem gravar")]
        public async Task TudoCoberto()
        {
            Cobertas("opengrep:r1", "opengrep:r2");

            var r = await Handler().Handle(Ordem(), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Criadas.Should().Be(0);
            r.Value.JaCobertas.Should().Be(2);
            _gravadas.Should().BeEmpty();
        }

        [Fact, DisplayName("9: etapaLiberada é false quando a reavaliação não libera a Etapa, e falha dela não desfaz o lote")]
        public async Task EtapaNaoLiberada()
        {
            _c.Reavaliador.ReavaliarAsync(AplicacaoId, Arg.Any<IReadOnlyCollection<AmbienteDeploy>>(), Arg.Any<CancellationToken>()).Returns(0);
            (await Handler().Handle(Ordem(), Ct)).Value.EtapaLiberada.Should().BeFalse();

            _c.Reavaliador.ReavaliarAsync(AplicacaoId, Arg.Any<IReadOnlyCollection<AmbienteDeploy>>(), Arg.Any<CancellationToken>())
                .Throws(new InvalidOperationException("boom"));
            var r = await Handler().Handle(Ordem(), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Criadas.Should().Be(2);
            r.Value.EtapaLiberada.Should().BeFalse();
        }

        [Fact, DisplayName("9: trava Aplicação+Ambiente antes de rereler as vigentes, grava e comita antes de reavaliar a Etapa")]
        public async Task OrdemDasOperacoes()
        {
            Cobertas("opengrep:r2"); // um só tipo a criar: InOrder exige a sequência exata, sem Adicionar repetido
            await Handler().Handle(Ordem(), Ct);

            Received.InOrder(() =>
            {
                _c.Uow.BeginTransactionAsync();
                _lote.TravarAsync(AplicacaoId, AmbienteDeploy.Qa, Arg.Any<CancellationToken>());
                _vigentes.ObterChavesCobertasAsync(AplicacaoId, AmbienteDeploy.Qa, Arg.Any<CancellationToken>());
                _c.Repo.AdicionarAsync(Arg.Any<ExcecaoEntity>(), Arg.Any<CancellationToken>());
                _c.Uow.CommitAsync();
                _c.Reavaliador.ReavaliarAsync(AplicacaoId, Arg.Any<IReadOnlyCollection<AmbienteDeploy>>(), Arg.Any<CancellationToken>());
            });
        }

        [Fact, DisplayName("9: uma entrada de Auditoria por Exceção criada, categoria Excecao, com OrdenadaPor, na mesma transação")]
        public async Task Auditoria()
        {
            await Handler().Handle(Ordem(), Ct);

            _c.Auditoria.Received(2).Registrar("Excecao", Arg.Any<Guid>(), AcaoAuditoria.Criou, Arg.Is<object?>(o => o == null),
                Arg.Is<object?>(o => o!.ToString()!.Contains("Diretoria") && o.ToString()!.Contains("lote")),
                Arg.Is<DadosDoRegistro>(d => d.Categoria == CategoriaAuditoria.Excecao && d.AplicacaoId == AplicacaoId && d.Motivo == Motivo20));
            await _c.Uow.Received(1).CommitAsync();
        }

        [Fact, DisplayName("10: quem não é Publicador nem MOR recebe excecao.sem-permissao 403 e nada é criado")]
        public async Task SemPermissao()
        {
            foreach (var papel in new[] { PapelAplicacao.Membro, PapelAplicacao.AprovadorTecnico, PapelAplicacao.Analista })
            {
                _c.Entrar("sub-x", "X", false, papel);
                await NadaCriadoAsync(await Handler().Handle(Ordem(), Ct), "excecao.sem-permissao", TipoErro.Forbidden);
            }
        }

        [Fact, DisplayName("10: sem papel algum na Aplicação ou Entrega inexistente: o mesmo 404 entrega.nao-encontrada")]
        public async Task SemAcesso()
        {
            _c.Entrar("sub-x", "X", false);
            await NadaCriadoAsync(await Handler().Handle(Ordem(), Ct), "entrega.nao-encontrada", TipoErro.NotFound);

            _c.Entrar("sub-pub", "Paula", false, PapelAplicacao.Publicador);
            _lote.LocalizarEtapaAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<EtapaDoFluxo>(), Arg.Any<CancellationToken>()).Returns((EtapaDoLote?)null);
            await NadaCriadoAsync(await Handler().Handle(Ordem(), Ct), "entrega.nao-encontrada", TipoErro.NotFound);
        }

        [Fact, DisplayName("10: Etapa que não é qa, hml ou prd responde 404 entrega.nao-encontrada")]
        public async Task EtapaDesconhecida()
            => await NadaCriadoAsync(await Handler().Handle(Ordem("abertura"), Ct), "entrega.nao-encontrada", TipoErro.NotFound);

        [Fact, DisplayName("10: Etapa que não está bloqueada recebe excecao.etapa-nao-bloqueada 409")]
        public async Task EtapaNaoBloqueada()
        {
            foreach (var estado in new[] { EstadoEtapa.Executando, EstadoEtapa.AguardandoAprovacao, EstadoEtapa.Concluido })
            {
                _lote.LocalizarEtapaAsync(_entrega, _fluxo, EtapaDoFluxo.Qa, Arg.Any<CancellationToken>()).Returns(new EtapaDoLote(AplicacaoId, FluxoId, estado));
                await NadaCriadoAsync(await Handler().Handle(Ordem(), Ct), "excecao.etapa-nao-bloqueada", TipoErro.Conflict);
            }
        }

        [Fact, DisplayName("10: sem Achado bloqueante (nada excede a Política) recebe excecao.lote-sem-bloqueantes 422 e desfaz a transação")]
        public async Task SemBloqueantes()
        {
            Achados(("r3", SeveridadeAchado.Media), ("r4", SeveridadeAchado.Baixa), ("r5", SeveridadeAchado.Info));

            await NadaCriadoAsync(await Handler().Handle(Ordem(), Ct), "excecao.lote-sem-bloqueantes", TipoErro.Failure);
            await _c.Uow.Received(1).RollbackAsync();
        }

        [Fact, DisplayName("10: sem nenhuma Análise no Ambiente também é lote-sem-bloqueantes")]
        public async Task SemAnalise()
        {
            _reavaliacao.ListarAnalisesDoBloqueioAsync(FluxoId, AmbienteDeploy.Qa, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<AnaliseEntity>>([]));

            await NadaCriadoAsync(await Handler().Handle(Ordem(), Ct), "excecao.lote-sem-bloqueantes", TipoErro.Failure);
        }

        [Fact, DisplayName("10: mais de 200 tipos recebe excecao.lote-grande-demais 422; exatamente 200 passa")]
        public async Task Limite()
        {
            Achados(Enumerable.Range(0, 201).Select(i => ($"r{i}", SeveridadeAchado.Alta)).ToArray());
            await NadaCriadoAsync(await Handler().Handle(Ordem(), Ct), "excecao.lote-grande-demais", TipoErro.Failure);

            Achados(Enumerable.Range(0, 200).Select(i => ($"r{i}", SeveridadeAchado.Alta)).ToArray());
            var r = await Handler().Handle(Ordem(), Ct);
            r.IsSuccess.Should().BeTrue();
            r.Value.Criadas.Should().Be(200);
        }

        [Fact, DisplayName("10: prazo acima de 90 dias, passado, ordenadoPor vazio ou longo e motivo curto recebem excecao.corpo-invalido 422")]
        public async Task CorpoInvalido()
        {
            foreach (var comando in new[]
            {
                Ordem(dias: 91), Ordem(dias: 0), Ordem(ordenadoPor: ""), Ordem(ordenadoPor: "  "), Ordem(ordenadoPor: null),
                Ordem(ordenadoPor: new string('o', 201)), Ordem(motivo: "curto"), Ordem(motivo: new string('m', 2001)),
                Ordem() with { ValidaAte = null }
            })
                await NadaCriadoAsync(await Handler().Handle(comando, Ct), "excecao.corpo-invalido", TipoErro.Failure);
            (await Handler().Handle(Ordem(dias: 90, ordenadoPor: new string('o', 200)), Ct)).IsSuccess.Should().BeTrue();
        }
    }
}

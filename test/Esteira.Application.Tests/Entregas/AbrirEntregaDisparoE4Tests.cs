using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Commands.Abrir;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Transaction;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E4.2 (critérios 1, 2 e 22): abrir a Entrega com Features:E4 escolhe o último SHA verde da `main`, recusa `main` vermelha
    // e grava uma Ação `disparar-fluxo` por Fluxo na mesma transação da Entrega (outbox).
    [Trait("Fatia", "E4")]
    public class AbrirEntregaDisparoE4Tests
    {
        private const long AplicacaoId = 7;
        private const string Grupo = "valuto";
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private const string OutroSha = "fedcba9876543210fedcba9876543210fedcba98";
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly IConsultasDaOrquestracao _consultas = Substitute.For<IConsultasDaOrquestracao>();
        private readonly Guid _aplicacaoPublicId = Guid.NewGuid();
        private readonly ProjetoEntity _api = NovoProjeto(10, "valuto/api");
        private readonly ProjetoEntity _front = NovoProjeto(11, "valuto/front");
        private readonly List<AcaoBotEntity> _gravadas = [];
        private EntregaEntity? _entrega;
        private bool _entregaSalvaAntesDasAcoes;

        public AbrirEntregaDisparoE4Tests()
        {
            var aplicacao = Definir(AplicacaoEntity.Criar("App", "APP", 1, Grupo).Value, AplicacaoId);
            var pessoa = Definir(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            _usuario.Id.Returns("sub-1");
            _acesso.ResolverIdAsync(_aplicacaoPublicId, Arg.Any<CancellationToken>()).Returns(AplicacaoId);
            _aplicacoes.ObterAsync(AplicacaoId, Arg.Any<CancellationToken>()).Returns(aplicacao);
            _pessoas.ObterPorSubAsync("sub-1", Arg.Any<CancellationToken>()).Returns(pessoa);
            _autorizacao.ObterAcessoAsync(AplicacaoId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            foreach (var p in new[] { _api, _front })
                Registrar(p);

            _opcoes.E4Ligada.Returns(true);
            _entregas.AdicionarAsync(Arg.Do<EntregaEntity>(e => _entrega = e), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            // O SaveChanges dentro da transação dá os Ids dos Fluxos (a Ação precisa do FluxoId).
            _uow.SaveChangesAsync().Returns(_ =>
            {
                if (_entrega is not null && _gravadas.Count == 0)
                {
                    _entregaSalvaAntesDasAcoes = true;
                    var id = 100;
                    foreach (var f in _entrega.Fluxos)
                        Definir(f, id++);
                }

                return 1;
            });
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => _gravadas.Add(a)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Verde(_api, Sha);
            Verde(_front, Sha);
        }

        private void Registrar(ProjetoEntity p)
        {
            _projetos.ObterPorPublicIdAsync(p.PublicId, Arg.Any<CancellationToken>()).Returns(p);
            _projetos.ObterAmbienteAsync(p.Id, AmbienteDeploy.Qa, Arg.Any<CancellationToken>())
                .Returns(AmbienteProjetoEntity.Criar(p.Id, AmbienteDeploy.Qa, true).Value);
        }

        private static ProjetoEntity NovoProjeto(long id, string caminho)
            => Definir(ProjetoEntity.Criar(AplicacaoId, 100 + id, caminho, caminho, Stack.Dotnet), id);

        private static T Definir<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Verde(ProjetoEntity p, string sha)
            => _gitlab.ObterUltimoShaVerdeAsync(Grupo, p.ProjetoGitLabId, "main", Arg.Any<CancellationToken>()).Returns(Result<string>.Sucesso(sha));

        private void Vermelha(ProjetoEntity p)
            => _gitlab.ObterUltimoShaVerdeAsync(Grupo, p.ProjetoGitLabId, "main", Arg.Any<CancellationToken>())
                .Returns(Result<string>.Falha(new Erro("gitlab.sem-pipeline-verde", "sem verde", TipoErro.NotFound)));

        private AbrirEntregaHandler Handler()
            => new(_acesso, _autorizacao, _aplicacoes, _projetos, _pessoas, _entregas, _usuario, _auditoria, new RelogioFixo(),
                _gitlab, _acoes, _uow, _publicador, _opcoes, _consultas);

        private sealed class RelogioFixo : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0);
        }

        private AbrirEntregaCommand Comando(params ProjetoEntity[] projetos) => new(_aplicacaoPublicId,
            [.. projetos.Select(p => new FluxoParaAbrir(p.PublicId, TipoMudanca.Minor, [new FatiaParaAbrir("B2", true)]))]);

        [Fact, DisplayName("1: com Features:E4 e a main verde, grava uma Ação disparar-fluxo (qa) por Fluxo, depois de salvar a Entrega, com o SHA no Fluxo")]
        public async Task GravaUmaAcaoPorFluxo()
        {
            var r = await Handler().Handle(Comando(_api, _front), Ct);

            r.IsSuccess.Should().BeTrue();
            _entregaSalvaAntesDasAcoes.Should().BeTrue("a Ação precisa do Id do Fluxo, que vem do banco dentro da transação");
            _gravadas.Should().HaveCount(2);
            _gravadas.Should().OnlyContain(a => a.Tipo == TipoAcaoBot.DispararFluxo && a.Ambiente == AmbienteDeploy.Qa
                && a.Estado == EstadoAcaoBot.Pedida && a.AplicacaoId == AplicacaoId && a.PedidaPorPessoaId == 3);
            _gravadas.Select(a => a.FluxoId).Should().BeEquivalentTo([100L, 101L]);
            _gravadas.Select(a => a.ProjetoId).Should().BeEquivalentTo([_api.Id, _front.Id]);
            _gravadas.Select(a => a.ChaveIdempotencia).Should().BeEquivalentTo(
                [$"{AplicacaoId}:100:disparar-fluxo:qa:0", $"{AplicacaoId}:101:disparar-fluxo:qa:0"]);
            _entrega!.Fluxos.Should().OnlyContain(f => f.Sha == Sha);
            await _publicador.Received(2).Publish(Arg.Is<AcaoBotPedida>(m => m.Tipo == "disparar-fluxo"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("1: o último SHA verde é lido por Projeto, da main, e cada Fluxo guarda o do seu Projeto")]
        public async Task LeOShaDeCadaProjeto()
        {
            Verde(_front, OutroSha);

            await Handler().Handle(Comando(_api, _front), Ct);

            _entrega!.Fluxos.Single(f => f.ProjetoId == _api.Id).Sha.Should().Be(Sha);
            _entrega.Fluxos.Single(f => f.ProjetoId == _front.Id).Sha.Should().Be(OutroSha);
        }

        [Fact, DisplayName("1: a abertura roda em transação explícita (a Entrega e as Ações vão juntas, ou nenhuma)")]
        public void ComandoEhTransacional()
            => typeof(ITransactionRequest).IsAssignableFrom(typeof(AbrirEntregaCommand)).Should().BeTrue();

        [Fact, DisplayName("E4 review r9: a mensagem do GitLab (rodando vs falhou) segue na recusa entrega.main-vermelha")]
        public async Task MainVermelhaLevaAMensagemDoGitLab()
        {
            _gitlab.ObterUltimoShaVerdeAsync(Grupo, _front.ProjetoGitLabId, "main", Arg.Any<CancellationToken>())
                .Returns(Result<string>.Falha(new Erro("gitlab.sem-pipeline-verde", "A pipeline mais recente da main ainda está rodando. Aguarde a pipeline terminar e abra a Entrega de novo.", TipoErro.NotFound)));

            var r = await Handler().Handle(Comando(_api, _front), Ct);

            r.Errors.Single().Code.Should().Be("entrega.main-vermelha");
            r.Errors.Single().Message.Should().Be("A pipeline mais recente da main ainda está rodando. Aguarde a pipeline terminar e abra a Entrega de novo.");
        }

        [Fact, DisplayName("2: main sem pipeline verde recusa com 409 entrega.main-vermelha e não grava Entrega, Fluxo nem Ação")]
        public async Task MainVermelha()
        {
            Vermelha(_front);

            var r = await Handler().Handle(Comando(_api, _front), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors.Single().Code.Should().Be("entrega.main-vermelha");
            r.Errors.Single().Type.Should().Be(TipoErro.Conflict);
            await _entregas.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
            await _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        private void Parado(ProjetoEntity p, AmbienteDeploy ambiente, EstadoEtapa estado, Guid entrega, Guid fluxo)
            => _consultas.ObterFluxoParadoAsync(Arg.Is<IReadOnlyCollection<long>>(ids => ids.Contains(p.Id)), Arg.Any<CancellationToken>())
                .Returns(new FluxoParado(entrega, fluxo, p.Id, ambiente, estado));

        [Theory, DisplayName("E4 review r9: a recusa por Fluxo parado diz quem destrava por Ambiente (hml: Aprovador técnico; produção: Publicador; MOR em ambos)")]
        [InlineData(AmbienteDeploy.Hml, "Aprovador técnico")]
        [InlineData(AmbienteDeploy.Producao, "Publicador")]
        public async Task FluxoParadoDizQuemDestrava(AmbienteDeploy ambiente, string papel)
        {
            Parado(_front, ambiente, EstadoEtapa.Falhou, Guid.NewGuid(), Guid.NewGuid());

            var r = await Handler().Handle(Comando(_api, _front), Ct);

            r.Errors.Single().Message.Should().Contain(papel).And.Contain("MOR");
        }

        [Theory, DisplayName("23: Projeto tocado com Fluxo parado (falhou/bloqueada no hml ou na produção) recusa com 409 entrega.projeto-com-fluxo-parado e não grava nada")]
        [InlineData(AmbienteDeploy.Hml, EstadoEtapa.Falhou)]
        [InlineData(AmbienteDeploy.Hml, EstadoEtapa.Bloqueada)]
        [InlineData(AmbienteDeploy.Producao, EstadoEtapa.Falhou)]
        [InlineData(AmbienteDeploy.Producao, EstadoEtapa.Bloqueada)]
        public async Task ProjetoComFluxoParado(AmbienteDeploy ambiente, EstadoEtapa estado)
        {
            var entregaParada = Guid.NewGuid();
            var fluxoParado = Guid.NewGuid();
            Parado(_front, ambiente, estado, entregaParada, fluxoParado);

            var r = await Handler().Handle(Comando(_api, _front), Ct);

            r.IsSuccess.Should().BeFalse();
            var erro = r.Errors.Single();
            erro.Code.Should().Be("entrega.projeto-com-fluxo-parado");
            erro.Type.Should().Be(TipoErro.Conflict);
            erro.Message.Should().Contain(fluxoParado.ToString()).And.Contain(entregaParada.ToString())
                .And.Contain(ambiente == AmbienteDeploy.Hml ? "hml" : "produção")
                .And.Contain("Reexecutar").And.Contain("Atalho");
            await _entregas.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
            await _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
            await _uow.DidNotReceive().SaveChangesAsync();
            await _gitlab.DidNotReceiveWithAnyArgs().ObterUltimoShaVerdeAsync(default!, default, default!, default);
        }

        [Fact, DisplayName("23: sem Fluxo parado nos Projetos tocados a abertura segue; a consulta recebe só os Projetos do esquema (sem o da própria Esteira)")]
        public async Task SemFluxoParado_Abre()
        {
            var propria = NovoProjeto(12, "valuto/esteira/esteira-api");
            Registrar(propria);

            var r = await Handler().Handle(Comando(_api, propria), Ct);

            r.IsSuccess.Should().BeTrue();
            await _consultas.Received(1).ObterFluxoParadoAsync(
                Arg.Is<IReadOnlyCollection<long>>(ids => ids.Count == 1 && ids.Contains(_api.Id)), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("23: com Features:E4 desligada a abertura não consulta Fluxo parado (comportamento da E3)")]
        public async Task FluxoParado_FlagDesligada()
        {
            _opcoes.E4Ligada.Returns(false);
            Parado(_api, AmbienteDeploy.Hml, EstadoEtapa.Falhou, Guid.NewGuid(), Guid.NewGuid());

            var r = await Handler().Handle(Comando(_api), Ct);

            r.IsSuccess.Should().BeTrue();
            await _consultas.DidNotReceiveWithAnyArgs().ObterFluxoParadoAsync(default!, default);
        }

        [Fact, DisplayName("2: GitLab fora ao ler a main devolve o erro dele (não vira main-vermelha) e não grava nada")]
        public async Task GitLabForaNaoViraMainVermelha()
        {
            _gitlab.ObterUltimoShaVerdeAsync(Grupo, _api.ProjetoGitLabId, "main", Arg.Any<CancellationToken>())
                .Returns(Result<string>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure)));

            var r = await Handler().Handle(Comando(_api), Ct);

            r.Errors.Single().Code.Should().Be("gitlab.indisponivel");
            await _entregas.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("1: com Features:E4 desligado a abertura é a da E1: sem leitura do GitLab, sem Ação, sem SHA")]
        public async Task FlagDesligada()
        {
            _opcoes.E4Ligada.Returns(false);

            var r = await Handler().Handle(Comando(_api, _front), Ct);

            r.IsSuccess.Should().BeTrue();
            await _gitlab.DidNotReceiveWithAnyArgs().ObterUltimoShaVerdeAsync(default!, default, default!, default);
            await _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
            _entrega!.Fluxos.Should().OnlyContain(f => f.Sha == null);
        }

        [Fact, DisplayName("22: Projeto da própria Esteira (ESTEIRA_FALLBACK) não tem SHA lido nem Ação; o outro Projeto da Entrega tem")]
        public async Task ProjetoFallbackNaoGeraAcao()
        {
            var propria = NovoProjeto(12, "valuto/esteira/esteira-api");
            Registrar(propria);

            var r = await Handler().Handle(Comando(_api, propria), Ct);

            r.IsSuccess.Should().BeTrue();
            await _gitlab.DidNotReceive().ObterUltimoShaVerdeAsync(Grupo, propria.ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>());
            _gravadas.Should().ContainSingle().Which.ProjetoId.Should().Be(_api.Id);
            _entrega!.Fluxos.Single(f => f.ProjetoId == propria.Id).Sha.Should().BeNull();
        }

        [Fact, DisplayName("22: Entrega só com Projeto da própria Esteira abre sem nenhuma Ação e sem consultar a main")]
        public async Task SoFallback()
        {
            var propria = NovoProjeto(12, "valuto/esteira/esteira-frontend");
            Registrar(propria);

            var r = await Handler().Handle(Comando(propria), Ct);

            r.IsSuccess.Should().BeTrue();
            _gravadas.Should().BeEmpty();
            await _gitlab.DidNotReceiveWithAnyArgs().ObterUltimoShaVerdeAsync(default!, default, default!, default);
        }
    }
}

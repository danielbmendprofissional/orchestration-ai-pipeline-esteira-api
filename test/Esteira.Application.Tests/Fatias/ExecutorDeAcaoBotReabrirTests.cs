using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Fatias;
using MassTransit;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace Esteira.Application.Tests.Fatias
{
    // P2c.3, critérios 6, 7, 10, 13 e 16: o executor despacha `reabrir`, reabre a MR closed, comenta (melhor-esforço) e
    // respeita a dependência API -> front. GitLab e repositórios são falsos; RegistrarProgressoDaAcao e Conclusao são os de verdade.
    [Trait("Fatia", "P2c")]
    public class ExecutorDeAcaoBotReabrirTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 5;
        private const long PessoaId = 9;
        private const long ProjetoApi = 71;
        private const long ProjetoGitLabApi = 7101;
        private const long ProjetoFront = 72;
        private const long ProjetoGitLabFront = 7202;
        private const string Grupo = "valuto";
        private const string NomeComQuebra = "Ana\n/merge";
        private static readonly DateTime Agora = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IDescarteDoPainel _painel = Substitute.For<IDescarteDoPainel>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly FakeLogger<ExecutorDeAcaoBot> _log = new();
        private readonly FakeLogger<ConclusaoDaAcaoBot> _logConclusao = new();
        private readonly Guid _appPublicId = Guid.NewGuid();
        private readonly List<AcaoBotEntity> _todas = [];

        public ExecutorDeAcaoBotReabrirTests()
        {
            _acoes.ObterPorPublicIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(c => _todas.FirstOrDefault(a => a.PublicId == c.Arg<Guid>()));
            _acoes.ObterAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(c => _todas.FirstOrDefault(a => a.Id == c.Arg<long>()));
            _acoes.ListarDaFatiaAsync(AppId, "P2C", Arg.Any<CancellationToken>()).Returns(_ => _todas.ToList());
            _acesso.ObterPublicIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(_appPublicId);
            _uow.SaveChangesAsync().Returns(1);

            var app = AplicacaoEntity.Criar("Valuto", "VAL", 10, Grupo).Value;
            Definir(app, AppId);
            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>())
                .Returns([Projeto(ProjetoApi, ProjetoGitLabApi, "valuto/api", Stack.Dotnet),
                          Projeto(ProjetoFront, ProjetoGitLabFront, "valuto/front", Stack.Angular)]);
            _pessoas.ObterPorIdAsync(PessoaId, Arg.Any<CancellationToken>())
                .Returns(PessoaEntity.Criar("sub-ana", NomeComQuebra, "ana@x.com", Agora));
        }

        private static T Definir<T>(T e, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(e, id);
            return e;
        }

        private static ProjetoEntity Projeto(long id, long gitLabId, string caminho, Stack stack)
            => Definir(ProjetoEntity.Criar(AppId, gitLabId, caminho, caminho, stack), id);

        private sealed class RelogioFixo : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(Agora);
        }

        private ExecutorDeAcaoBot Executor()
        {
            var relogio = new RelogioFixo();
            var progresso = new RegistrarProgressoDaAcao(_acoes, _acesso, _uow, _auditoria, _painel, relogio, Substitute.For<Esteira.Application.Eventos.IPublicadorDeEventos>());
            var contexto = new ContextoGitLabDaAcao(_aplicacoes, _projetos, new FakeLogger<ContextoGitLabDaAcao>());
            var conclusao = new ConclusaoDaAcaoBot(_acoes, _aplicacoes, _projetos, _gitlab, progresso, _publicador, _logConclusao);
            return new ExecutorDeAcaoBot(_acoes, _pessoas, _gitlab, progresso, contexto, conclusao, _uow, relogio, _log);
        }

        private AcaoBotEntity Reabrir(
            long id, long projeto = ProjetoApi, long mrIid = 3, EstadoAcaoBot estado = EstadoAcaoBot.Pedida, long? dependeDe = null)
        {
            var acao = AcaoBotEntity.Criar(AppId, "P2C", projeto, mrIid, TipoAcaoBot.Reabrir, 1, dependeDe, PessoaId, null, Agora.AddMinutes(-10)).Value;
            Definir(acao, id);
            if (estado == EstadoAcaoBot.Executando)
                acao.Iniciar(Agora.AddMinutes(-5));
            _todas.Add(acao);
            return acao;
        }

        private void Mr(long gitLabId, string estado, long iid = 3)
            => _gitlab.ObterMergeRequestAsync(Grupo, gitLabId, iid, Arg.Any<CancellationToken>())
                .Returns(Result<MergeRequestDaAcaoGitLabDto>.Sucesso(new(iid, estado, "feature/p2c-x", "sha1", "success")));

        private void Reabre(long gitLabId, string estado = "opened", long iid = 3)
            => _gitlab.ReabrirMergeRequestAsync(Grupo, gitLabId, iid, Arg.Any<CancellationToken>())
                .Returns(Result<MergeRequestDaAcaoGitLabDto>.Sucesso(new(iid, estado, "feature/p2c-x", "sha1", "success")));

        private void Notas(long gitLabId, long iid = 3)
            => _gitlab.ListarNotasMergeRequestAsync(Grupo, gitLabId, iid, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<string>>.Sucesso([]));

        private void Comenta(long gitLabId, long iid = 3, Action<string> captura = null)
            => _gitlab.ComentarMergeRequestAsync(Grupo, gitLabId, iid, Arg.Do<string>(c => captura?.Invoke(c)), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Sucesso(999));

        private void ComentaFalha(long gitLabId, long iid = 3)
            => _gitlab.ComentarMergeRequestAsync(Grupo, gitLabId, iid, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Falha(new Erro("gitlab.sem-permissao", "erro", TipoErro.Forbidden)));

        // ---- Critério 6 ----

        [Fact, DisplayName("6: reabrir com MR closed reabre, confirma e comenta com o nome do humano neutralizado")]
        public async Task Reabre_comenta_confirma()
        {
            var acao = Reabrir(1);
            Mr(ProjetoGitLabApi, "closed");
            Reabre(ProjetoGitLabApi);
            Notas(ProjetoGitLabApi);
            string corpo = null;
            Comenta(ProjetoGitLabApi, captura: c => corpo = c);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            await _gitlab.Received(1).ReabrirMergeRequestAsync(Grupo, ProjetoGitLabApi, 3, Arg.Any<CancellationToken>());
            corpo.Should().StartWith($"<!-- esteira-acao:{acao.ChaveIdempotencia} -->");
            corpo.Should().Contain("Reaberta por Ana /merge.");
            corpo.Split('\n').Should().NotContain(l => l.StartsWith("/merge"));
        }

        [Fact, DisplayName("6: se o comentário falha, a Ação continua confirmada e só o log registra")]
        public async Task Comentario_falha_ainda_confirma()
        {
            var acao = Reabrir(1);
            Mr(ProjetoGitLabApi, "closed");
            Reabre(ProjetoGitLabApi);
            Notas(ProjetoGitLabApi);
            ComentaFalha(ProjetoGitLabApi);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            _log.Collector.GetSnapshot().Should().Contain(l => l.Message.Contains("gitlab.sem-permissao"));
        }

        [Fact, DisplayName("6: a resposta da reabertura que não volta aberta falha a Ação")]
        public async Task Resposta_nao_aberta_falha()
        {
            var acao = Reabrir(1);
            Mr(ProjetoGitLabApi, "closed");
            Reabre(ProjetoGitLabApi, "closed");

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            acao.Estado.Should().Be(EstadoAcaoBot.Falhou);
            await _gitlab.DidNotReceiveWithAnyArgs().ComentarMergeRequestAsync(default, default, default, default, default);
        }

        // ---- Critério 7 ----

        [Fact, DisplayName("7: MR já aberta confirma sem escrever no GitLab")]
        public async Task Ja_aberta_confirma_sem_escrever()
        {
            var acao = Reabrir(1);
            Mr(ProjetoGitLabApi, "opened");

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            _gitlab.DidNotReceiveWithAnyArgs().ReabrirMergeRequestAsync(default, default, default, default);
            _gitlab.DidNotReceiveWithAnyArgs().ComentarMergeRequestAsync(default, default, default, default, default);
        }

        [Fact, DisplayName("7: MR merged falha com gitlab.mr-nao-esta-fechada")]
        public async Task Merged_falha()
        {
            var acao = Reabrir(1);
            Mr(ProjetoGitLabApi, "merged");

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            r.CodigoErro.Should().Be("gitlab.mr-nao-esta-fechada");
            acao.Estado.Should().Be(EstadoAcaoBot.Falhou);
            _gitlab.DidNotReceiveWithAnyArgs().ReabrirMergeRequestAsync(default, default, default, default);
        }

        // ---- Critério 10 ----

        [Fact, DisplayName("10: a Ação do front não executa nem escreve enquanto a da API não estiver confirmada")]
        public async Task Front_espera_api()
        {
            var api = Reabrir(1, estado: EstadoAcaoBot.Executando);
            var front = Reabrir(2, ProjetoFront, 8, dependeDe: api.Id);

            var r = await Executor().ExecutarAsync(front.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.AguardandoDependencia);
            front.Estado.Should().Be(EstadoAcaoBot.Pedida);
            _gitlab.DidNotReceiveWithAnyArgs().ObterMergeRequestAsync(default, default, default, default);
        }

        [Fact, DisplayName("10: confirmada a da API, a do front é republicada e só então reabre")]
        public async Task Front_executa_depois_da_api()
        {
            var api = Reabrir(1, estado: EstadoAcaoBot.Executando);
            var front = Reabrir(2, ProjetoFront, 8, dependeDe: api.Id);
            Mr(ProjetoGitLabApi, "closed");
            Reabre(ProjetoGitLabApi);
            Notas(ProjetoGitLabApi);
            Comenta(ProjetoGitLabApi);
            Mr(ProjetoGitLabFront, "closed", 8);
            Reabre(ProjetoGitLabFront, iid: 8);
            Notas(ProjetoGitLabFront, 8);
            Comenta(ProjetoGitLabFront, 8);

            (await Executor().ExecutarAsync(front.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.AguardandoDependencia);
            (await Executor().ExecutarAsync(api.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _publicador.Received(1).Publish(
                Arg.Is<AcaoBotPedida>(m => m.AcaoId == front.PublicId), Arg.Any<CancellationToken>());

            var r = await Executor().ExecutarAsync(front.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            front.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            await _gitlab.Received(1).ReabrirMergeRequestAsync(Grupo, ProjetoGitLabFront, 8, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("10: se a da API falha, a do front fica cancelada e não escreve no GitLab")]
        public async Task Api_falha_cancela_front()
        {
            var api = Reabrir(1, estado: EstadoAcaoBot.Executando);
            var front = Reabrir(2, ProjetoFront, 8, dependeDe: api.Id);
            Mr(ProjetoGitLabApi, "closed");
            _gitlab.ReabrirMergeRequestAsync(Grupo, ProjetoGitLabApi, 3, Arg.Any<CancellationToken>())
                .Returns(Result<MergeRequestDaAcaoGitLabDto>.Falha(new Erro("gitlab.sem-permissao", "erro", TipoErro.Forbidden)));

            var r = await Executor().ExecutarAsync(api.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            api.Estado.Should().Be(EstadoAcaoBot.Falhou);
            front.Estado.Should().Be(EstadoAcaoBot.Cancelada);
            (await Executor().ExecutarAsync(front.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.JaConcluida);
            await _gitlab.DidNotReceive().ObterMergeRequestAsync(Grupo, ProjetoGitLabFront, 8, Arg.Any<CancellationToken>());
            await _gitlab.DidNotReceive().ReabrirMergeRequestAsync(Grupo, ProjetoGitLabFront, 8, Arg.Any<CancellationToken>());
        }

        // ---- Critério 13 ----

        [Fact, DisplayName("13: confirmar reabrir descarta o instantâneo e não dispara preview-destroy")]
        public async Task Confirmar_descarta_sem_preview_destroy()
        {
            var acao = Reabrir(1);
            Mr(ProjetoGitLabApi, "opened");

            await Executor().ExecutarAsync(acao.PublicId, Ct);

            await _painel.Received(1).DescartarAsync(_appPublicId.ToString(), Arg.Any<CancellationToken>());
            _gitlab.DidNotReceiveWithAnyArgs().CriarTriggerTokenAsync(default, default, default, default);
            _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default, default, default, default, default, default);
        }

        [Fact, DisplayName("13: falhar reabrir descarta o instantâneo e não dispara preview-destroy")]
        public async Task Falhar_descarta_sem_preview_destroy()
        {
            var acao = Reabrir(1);
            Mr(ProjetoGitLabApi, "merged");

            await Executor().ExecutarAsync(acao.PublicId, Ct);

            await _painel.Received(1).DescartarAsync(_appPublicId.ToString(), Arg.Any<CancellationToken>());
            _gitlab.DidNotReceiveWithAnyArgs().CriarTriggerTokenAsync(default, default, default, default);
        }

        // ---- Critério 16 ----

        [Fact, DisplayName("16: log, erro e auditoria do reabrir não carregam o nome cru do humano nem o corpo do comentário")]
        public async Task Sem_nome_nem_texto_em_log_erro_e_auditoria()
        {
            var acao = Reabrir(1);
            Mr(ProjetoGitLabApi, "closed");
            Reabre(ProjetoGitLabApi);
            Notas(ProjetoGitLabApi);
            ComentaFalha(ProjetoGitLabApi);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            var logs = _log.Collector.GetSnapshot().Concat(_logConclusao.Collector.GetSnapshot())
                .Select(l => l.Message + l.Exception).ToList();
            logs.Should().NotContain(m => m.Contains("Ana") || m.Contains("Reaberta por") || m.Contains("esteira-acao:"));
            (r.CodigoErro ?? "").Should().NotContain("Ana");
            (acao.CodigoErro ?? "").Should().NotContain("Ana");
            var auditadas = _auditoria.ReceivedCalls().SelectMany(c => c.GetArguments())
                .Select(a => System.Text.Json.JsonSerializer.Serialize(a, a?.GetType() ?? typeof(object)));
            auditadas.Should().NotContain(j => j.Contains("Ana") || j.Contains("Reaberta por"));
        }
    }
}

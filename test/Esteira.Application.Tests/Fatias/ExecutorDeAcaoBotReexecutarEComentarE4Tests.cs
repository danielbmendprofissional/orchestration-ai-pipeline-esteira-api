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
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace Esteira.Application.Tests.Fatias
{
    // E4.5 (critérios 15 e 18): o executor das Ações `reexecutar` (dispara de novo a pipeline da Etapa) e `comentar-atalho`
    // (comenta na MR da Fatia). GitLab falso; RegistrarProgressoDaAcao e ConclusaoDaAcaoBot são os de verdade.
    [Trait("Fatia", "E4")]
    public class ExecutorDeAcaoBotReexecutarEComentarE4Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 5;
        private const long PessoaId = 9;
        private const long ProjetoId = 71;
        private const long ProjetoGitLabId = 7101;
        private const long FluxoId = 100;
        private const string Grupo = "valuto";
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private static readonly DateTime Agora = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IDescarteDoPainel _painel = Substitute.For<IDescarteDoPainel>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly Guid _entregaPublicId = Guid.NewGuid();
        private readonly FluxoEntity _fluxo;
        private IReadOnlyDictionary<string, string>? _variaveis;
        private string? _refDaPipeline;

        public ExecutorDeAcaoBotReexecutarEComentarE4Tests()
        {
            var app = Definir(AplicacaoEntity.Criar("Valuto", "VAL", 10, Grupo).Value, AppId);
            var projeto = Definir(ProjetoEntity.Criar(AppId, ProjetoGitLabId, "valuto/api", "api", Stack.Dotnet), ProjetoId);
            var pessoa = Definir(PessoaEntity.Criar("sub-ana", "Ana", "ana@x.com", Agora), PessoaId);
            var entrega = EntregaEntity.Abrir(app, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], Agora.AddMinutes(-10)).Value;
            _fluxo = Definir(entrega.Fluxos[0], FluxoId);
            _fluxo.RegistrarSha(Sha);

            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([projeto]);
            _pessoas.ObterPorIdAsync(PessoaId, Arg.Any<CancellationToken>()).Returns(pessoa);
            _acesso.ObterPublicIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, _entregaPublicId));
            _uow.SaveChangesAsync().Returns(1);

            _gitlab.CriarTagAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            _gitlab.CriarTriggerTokenAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Result<TriggerTokenGitLabDto>.Sucesso(new TriggerTokenGitLabDto(55, "trg-NOVO")));
            _gitlab.ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            _gitlab.CriarPipelinePorTriggerAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(c =>
                {
                    _refDaPipeline = c.ArgAt<string>(3);
                    _variaveis = c.ArgAt<IReadOnlyDictionary<string, string>>(4);
                    return Result<long>.Sucesso(9001);
                });
        }

        private static T Definir<T>(T e, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(e, id);
            return e;
        }

        private sealed class RelogioFixo : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(Agora);
        }

        private ExecutorDeAcaoBot Executor()
        {
            var relogio = new RelogioFixo();
            var progresso = new RegistrarProgressoDaAcao(_acoes, _acesso, _uow, _auditoria, _painel, relogio, Substitute.For<Esteira.Application.Eventos.IPublicadorDeEventos>());
            var contexto = new ContextoGitLabDaAcao(_aplicacoes, _projetos, new FakeLogger<ContextoGitLabDaAcao>());
            var conclusao = new ConclusaoDaAcaoBot(_acoes, _aplicacoes, _projetos, _gitlab, progresso, _publicador,
                new FakeLogger<ConclusaoDaAcaoBot>(), _entregas, _uow, relogio);
            return new ExecutorDeAcaoBot(_acoes, _pessoas, _gitlab, progresso, contexto, conclusao, _uow, relogio,
                new FakeLogger<ExecutorDeAcaoBot>(), _entregas);
        }

        private string Tag => $"fluxo/{_fluxo.PublicId}";

        private AcaoBotEntity Reexecutar(AmbienteDeploy ambiente)
        {
            var acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.Reexecutar, ambiente, 1, PessoaId, Agora.AddMinutes(-9)).Value, 1);
            _acoes.ObterPorPublicIdAsync(acao.PublicId, Arg.Any<CancellationToken>()).Returns(acao);
            return acao;
        }

        private AcaoBotEntity Comentar(string comentario = "Atalho usado por Bia Publicadora, por ordem de Diretoria Executiva.\nMotivo: ordem da diretoria")
        {
            var acao = Definir(AcaoBotEntity.Criar(AppId, "B2", ProjetoId, 0, TipoAcaoBot.ComentarAtalho, (int)FluxoId, null, PessoaId, comentario, Agora.AddMinutes(-9)).Value, 2);
            _acoes.ObterPorPublicIdAsync(acao.PublicId, Arg.Any<CancellationToken>()).Returns(acao);
            return acao;
        }

        [Fact, DisplayName("15: reexecutar do qa dispara de novo o fluxo no qa (tag idempotente no SHA do Fluxo)")]
        public async Task ReexecutaOQa()
        {
            var acao = Reexecutar(AmbienteDeploy.Qa);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.Received(1).CriarTagAsync(Grupo, ProjetoGitLabId, Tag, Sha, Arg.Any<CancellationToken>());
            _refDaPipeline.Should().Be(Tag);
            _variaveis.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["PIPELINE_PROCESS"] = "fluxo",
                ["PIPELINE_TITULO"] = _variaveis!["PIPELINE_TITULO"],
                ["PIPELINE_ENV"] = "qa",
                ["ENTREGA_ID"] = _entregaPublicId.ToString(),
                ["FLUXO_ID"] = _fluxo.PublicId.ToString(),
                ["FLUXO_SHA"] = Sha,
            });
            acao.PipelineId.Should().Be(9001);
            acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }

        [Theory, DisplayName("15: reexecutar do hml e da prd promove de novo a tag do Fluxo (promocao, ARTEFATO_SHA)")]
        [InlineData(AmbienteDeploy.Hml, "hml")]
        [InlineData(AmbienteDeploy.Producao, "production")]
        public async Task ReexecutaAPromocao(AmbienteDeploy ambiente, string env)
        {
            var acao = Reexecutar(ambiente);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            _refDaPipeline.Should().Be(Tag);
            _variaveis.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["PIPELINE_PROCESS"] = "promocao",
                ["PIPELINE_TITULO"] = _variaveis!["PIPELINE_TITULO"],
                ["PIPELINE_ENV"] = env,
                ["ENTREGA_ID"] = _entregaPublicId.ToString(),
                ["FLUXO_ID"] = _fluxo.PublicId.ToString(),
                ["ARTEFATO_SHA"] = Sha,
            });
            await _gitlab.DidNotReceiveWithAnyArgs().CriarTagAsync(default!, default, default!, default!, default);
        }

        [Fact, DisplayName("15: reexecutar a produção depois do Atalho (qa e hml puladas) dispara o fluxo em production com os campos do Atalho")]
        public async Task ReexecutaAProducaoDoAtalho()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("Chefe da Silva", "incidente em produção", Agora.AddMinutes(-8)).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Hml).Pular("Chefe da Silva", "incidente em produção", Agora.AddMinutes(-8)).IsSuccess.Should().BeTrue();
            var acao = Reexecutar(AmbienteDeploy.Producao);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            _variaveis.Should().ContainKey("FLUXO_SHA").And.ContainKey("ATALHO_POR").And.ContainKey("ATALHO_MOTIVO");
            _variaveis!["PIPELINE_PROCESS"].Should().Be("fluxo");
            _variaveis["PIPELINE_ENV"].Should().Be("production");
            _variaveis["ATALHO_POR"].Should().Be("Chefe da Silva");
        }

        [Fact, DisplayName("15: reentrega do reexecutar que já tem a pipeline confirma sem disparar de novo")]
        public async Task ReentregaDoReexecutar()
        {
            var acao = Reexecutar(AmbienteDeploy.Hml);
            acao.Iniciar(Agora.AddMinutes(-5));
            acao.RegistrarPipeline(9001);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);
        }

        [Fact, DisplayName("15: falha definitiva do reexecutar falha a Ação e mantém a Etapa falhou com acao-bot.falhou")]
        public async Task FalhaDoReexecutar()
        {
            var hml = _fluxo.Etapa(EtapaDoFluxo.Hml);
            hml.IniciarExecucao(1, Agora.AddMinutes(-20));
            hml.AplicarStatusDaPipeline("failed", Agora.AddMinutes(-19));
            var acao = Reexecutar(AmbienteDeploy.Hml);
            _gitlab.CriarPipelinePorTriggerAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Falha(new Erro("gitlab.sem-permissao", "sem permissão", TipoErro.Forbidden)));

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            acao.Estado.Should().Be(EstadoAcaoBot.Falhou);
            hml.Estado.Should().Be(EstadoEtapa.Falhou);
            hml.CodigoFalha.Should().Be("acao-bot.falhou");
        }

        [Fact, DisplayName("18: comentar-atalho posta na MR da Fatia (casada pelo título) o texto citado, com o marcador de idempotência")]
        public async Task ComentaNaMrDaFatia()
        {
            var acao = Comentar();
            _gitlab.ListarMergeRequestsAsync(Grupo, ProjetoGitLabId, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso([
                new MergeRequestGitLabDto(11, "B3 — outra fatia", "merged", "feature/b3-x", null, "success"),
                new MergeRequestGitLabDto(12, "B2 — a fatia certa", "merged", "feature/b2-x", null, "success"),
                new MergeRequestGitLabDto(13, "B2.1 — task da fatia", "merged", "feature/b2-x", null, "success")]));
            _gitlab.ListarNotasMergeRequestAsync(Grupo, ProjetoGitLabId, 12, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<string>>.Sucesso([]));
            string? corpo = null;
            _gitlab.ComentarMergeRequestAsync(Grupo, ProjetoGitLabId, 12, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(c => { corpo = c.ArgAt<string>(3); return Result<long>.Sucesso(1); });

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            corpo.Should().StartWith($"<!-- esteira-acao:{acao.ChaveIdempotencia} -->");
            corpo.Should().Contain("Bia Publicadora").And.Contain("Diretoria Executiva").And.Contain("ordem da diretoria");
            corpo!.Split('\n').Skip(1).Should().OnlyContain(l => l.StartsWith('>'));  // citado: nenhuma linha vira ação rápida do GitLab
        }

        [Fact, DisplayName("18: reentrega do comentar-atalho com o marcador já na MR não comenta de novo")]
        public async Task ReentregaDoComentario()
        {
            var acao = Comentar();
            _gitlab.ListarMergeRequestsAsync(Grupo, ProjetoGitLabId, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso([
                new MergeRequestGitLabDto(12, "B2 — a fatia certa", "merged", "feature/b2-x", null, "success")]));
            _gitlab.ListarNotasMergeRequestAsync(Grupo, ProjetoGitLabId, 12, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<string>>.Sucesso([$"<!-- esteira-acao:{acao.ChaveIdempotencia} -->\n> já postado"]));

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.DidNotReceiveWithAnyArgs().ComentarMergeRequestAsync(default!, default, default, default!, default);
        }

        [Fact, DisplayName("18: sem MR da Fatia a Ação falha com acao-bot.mr-nao-encontrada, sem comentar")]
        public async Task SemMr()
        {
            var acao = Comentar();
            _gitlab.ListarMergeRequestsAsync(Grupo, ProjetoGitLabId, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso([
                new MergeRequestGitLabDto(11, "B3 — outra fatia", "merged", "feature/b3-x", null, "success")]));

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            r.CodigoErro.Should().Be("acao-bot.mr-nao-encontrada");
            acao.Estado.Should().Be(EstadoAcaoBot.Falhou);
            await _gitlab.DidNotReceiveWithAnyArgs().ComentarMergeRequestAsync(default!, default, default, default!, default);
        }

        [Fact, DisplayName("18: GitLab indisponível ao listar as MRs é transitório (retry do consumer), sem falhar a Ação")]
        public async Task GitLabIndisponivel()
        {
            var acao = Comentar();
            _gitlab.ListarMergeRequestsAsync(Grupo, ProjetoGitLabId, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<MergeRequestGitLabDto>>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Unavailable)));

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Transitoria);
            acao.Estado.Should().Be(EstadoAcaoBot.Executando);
        }
    }
}

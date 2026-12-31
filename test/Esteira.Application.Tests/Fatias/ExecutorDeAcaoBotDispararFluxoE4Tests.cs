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
    // E4.2 (critérios 3 e 4): o executor da Ação `disparar-fluxo`: tag `fluxo/<id>`, pipeline por trigger, reentrega
    // idempotente e falha que leva a Etapa qa a `falhou`. GitLab falso; RegistrarProgressoDaAcao e ConclusaoDaAcaoBot são os de verdade.
    [Trait("Fatia", "E4")]
    public class ExecutorDeAcaoBotDispararFluxoE4Tests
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
        private readonly Guid _appPublicId = Guid.NewGuid();
        private readonly Guid _entregaPublicId = Guid.NewGuid();
        private readonly FluxoEntity _fluxo;
        private readonly AcaoBotEntity _acao;
        private IReadOnlyDictionary<string, string>? _variaveis;
        private string? _refDaPipeline;

        public ExecutorDeAcaoBotDispararFluxoE4Tests()
        {
            var app = Definir(AplicacaoEntity.Criar("Valuto", "VAL", 10, Grupo).Value, AppId);
            var projeto = Definir(ProjetoEntity.Criar(AppId, ProjetoGitLabId, "valuto/api", "api", Stack.Dotnet), ProjetoId);
            var pessoa = Definir(PessoaEntity.Criar("sub-ana", "Ana", "ana@x.com", Agora), PessoaId);
            var entrega = EntregaEntity.Abrir(app, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], Agora.AddMinutes(-10)).Value;
            _fluxo = Definir(entrega.Fluxos[0], FluxoId);
            _fluxo.RegistrarSha(Sha);

            _acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 0, PessoaId, Agora.AddMinutes(-9)).Value, 1);

            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([projeto]);
            _acoes.ObterPorPublicIdAsync(_acao.PublicId, Arg.Any<CancellationToken>()).Returns(_acao);
            _acesso.ObterPublicIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(_appPublicId);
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

        [Fact, DisplayName("3: disparar-fluxo cria a tag fluxo/<id> no SHA do Fluxo e dispara a pipeline da tag com as variáveis do contrato")]
        public async Task CriaATagEDisparaAPipeline()
        {
            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.Received(1).CriarTagAsync(Grupo, ProjetoGitLabId, Tag, Sha, Arg.Any<CancellationToken>());
            _refDaPipeline.Should().Be(Tag);
            _variaveis.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["PIPELINE_PROCESS"] = "fluxo",
                ["PIPELINE_TITULO"] = "Publicar no QA — B2",
                ["PIPELINE_ENV"] = "qa",
                ["ENTREGA_ID"] = _entregaPublicId.ToString(),
                ["FLUXO_ID"] = _fluxo.PublicId.ToString(),
                ["FLUXO_SHA"] = Sha,
            });
            _acao.PipelineId.Should().Be(9001);
            _acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            await _gitlab.Received(1).ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>());
            _fluxo.Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.NaoIniciado, "quem leva a Etapa a executando é o esteira-abrir");
        }

        [Fact, DisplayName("25: Atalho (disparar-fluxo em production) publica o SHA gravado no Fluxo na abertura, nunca recalculado pelo último verde da main")]
        public async Task Atalho_UsaOShaGravadoNaAbertura()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("Diretoria", "incidente", Agora.AddMinutes(-3)).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Hml).Pular("Diretoria", "incidente", Agora.AddMinutes(-3)).IsSuccess.Should().BeTrue();
            var atalho = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Producao, 0, PessoaId, Agora.AddMinutes(-2)).Value, 2);
            _acoes.ObterPorPublicIdAsync(atalho.PublicId, Arg.Any<CancellationToken>()).Returns(atalho);
            // A main andou depois da abertura: um recálculo pegaria este SHA.
            _gitlab.ObterUltimoShaVerdeAsync(Grupo, ProjetoGitLabId, "main", Arg.Any<CancellationToken>())
                .Returns(Result<string>.Sucesso("ffffffffffffffffffffffffffffffffffffffff"));

            var r = await Executor().ExecutarAsync(atalho.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.DidNotReceiveWithAnyArgs().ObterUltimoShaVerdeAsync(default!, default, default!, default);
            await _gitlab.Received(1).CriarTagAsync(Grupo, ProjetoGitLabId, Tag, Sha, Arg.Any<CancellationToken>());
            _variaveis!["FLUXO_SHA"].Should().Be(Sha);
            _variaveis["PIPELINE_ENV"].Should().Be("production");
            _variaveis["ATALHO_POR"].Should().Be("Diretoria");
        }

        [Fact, DisplayName("E4 review: disparar-fluxo de Fluxo já Superado confirma a Ação sem criar tag nem pipeline")]
        public async Task FluxoSuperado_NaoDispara()
        {
            _fluxo.Superar(FluxoId + 1, Agora.AddMinutes(-1)).IsSuccess.Should().BeTrue();

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            _acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarTagAsync(default!, default, default!, default!, default);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);
        }

        [Fact, DisplayName("E4 review: Fluxo Superado enquanto o trigger token é criado: não dispara a pipeline, apaga o token e confirma")]
        public async Task SuperadoDuranteOTrigger_NaoDispara()
        {
            _gitlab.CriarTriggerTokenAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    // O Superado chega por outra transação: o entity em memória não muda, só o banco.
                    _entregas.FluxoSuperadoNoBancoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(true);
                    return Result<TriggerTokenGitLabDto>.Sucesso(new TriggerTokenGitLabDto(55, "trg-NOVO"));
                });

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);
            await _gitlab.Received(1).ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>());
            _acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }

        [Fact, DisplayName("3: reentrega da Ação que já tem a pipeline confirma sem criar tag nem segunda pipeline")]
        public async Task ReentregaNaoCriaSegundaPipeline()
        {
            _acao.Iniciar(Agora.AddMinutes(-5));
            _acao.RegistrarPipeline(9001);

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            _acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarTagAsync(default!, default, default!, default!, default);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);
        }

        [Fact, DisplayName("3: reentrega da Ação já confirmada não escreve nada no GitLab")]
        public async Task ReentregaDeConfirmada()
        {
            _acao.Iniciar(Agora.AddMinutes(-5));
            _acao.Confirmar(Agora.AddMinutes(-4));

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.JaConcluida);
            _gitlab.ReceivedCalls().Should().BeEmpty();
        }

        [Fact, DisplayName("4: tag existente em outro SHA falha a Ação com o código e leva a Etapa qa a falhou com acao-bot.falhou, sem pipeline")]
        public async Task TagEmOutroSha()
        {
            _gitlab.CriarTagAsync(Grupo, ProjetoGitLabId, Tag, Sha, Arg.Any<CancellationToken>())
                .Returns(Result.Falha(new Erro("gitlab.tag-ja-existe", "outro sha", TipoErro.Conflict)));

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            _acao.Estado.Should().Be(EstadoAcaoBot.Falhou);
            _acao.CodigoErro.Should().Be("gitlab.tag-ja-existe");
            var qa = _fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.Estado.Should().Be(EstadoEtapa.Falhou);
            qa.CodigoFalha.Should().Be("acao-bot.falhou");
            await _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);
        }

        [Fact, DisplayName("4: sem trigger token (o bot não consegue criar um) falha com acao-bot.sem-trigger-token e a Etapa vai a falhou")]
        public async Task SemTriggerToken()
        {
            _gitlab.CriarTriggerTokenAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Result<TriggerTokenGitLabDto>.Falha(new Erro("gitlab.sem-permissao", "sem permissão", TipoErro.Forbidden)));

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            _acao.CodigoErro.Should().Be("acao-bot.sem-trigger-token");
            _fluxo.Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.Falhou);
            _fluxo.Etapa(EtapaDoFluxo.Qa).CodigoFalha.Should().Be("acao-bot.falhou");
        }

        [Fact, DisplayName("4: pipeline recusada pelo GitLab falha a Ação, apaga o trigger token e leva a Etapa a falhou")]
        public async Task PipelineRecusada()
        {
            _gitlab.CriarPipelinePorTriggerAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Falha(new Erro("gitlab.sem-permissao", "sem permissão", TipoErro.Forbidden)));

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            _acao.CodigoErro.Should().Be("gitlab.sem-permissao");
            _fluxo.Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.Falhou);
            await _gitlab.Received(1).ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("4: GitLab fora antes da última tentativa é transitório: a Ação segue executando e a Etapa não muda")]
        public async Task ForaAntesDaUltimaTentativa()
        {
            _gitlab.CriarTagAsync(Grupo, ProjetoGitLabId, Tag, Sha, Arg.Any<CancellationToken>())
                .Returns(Result.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure)));

            var r = await Executor().ExecutarAsync(_acao.PublicId, 1, 3, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Transitoria);
            _acao.Estado.Should().Be(EstadoAcaoBot.Executando);
            _fluxo.Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.NaoIniciado);
        }

        [Fact, DisplayName("4: GitLab fora na última tentativa falha a Ação com gitlab.indisponivel e leva a Etapa a falhou")]
        public async Task ForaNaUltimaTentativa()
        {
            _gitlab.CriarTagAsync(Grupo, ProjetoGitLabId, Tag, Sha, Arg.Any<CancellationToken>())
                .Returns(Result.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure)));

            var r = await Executor().ExecutarAsync(_acao.PublicId, 3, 3, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            _acao.CodigoErro.Should().Be("gitlab.indisponivel");
            _fluxo.Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(EstadoEtapa.Falhou);
            _fluxo.Etapa(EtapaDoFluxo.Qa).CodigoFalha.Should().Be("acao-bot.falhou");
        }
    }
}

using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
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

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E7.5 (critérios 18 e 19): o leitor de divergência. Repositórios e GitLab falsos. Projeto api (71, no GitLab 7101) com B2 ligado e B3
    // desligado no banco; leitura `ler-flags` executando com a pipeline 9700, cujo job `flag` publica o flags-real.json.
    [Trait("Fatia", "E7")]
    public class LeitorDeDivergenciaDeFlagE7Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 5, PessoaId = 9, ProjetoId = 71, ProjetoGitLabId = 7101, FluxoId = 100, PipelineId = 9700, JobId = 8800;
        private const string Grupo = "valuto";
        private static readonly DateTime Agora = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly List<DivergenciaDeFlagEntity> _adicionadas = [];
        private readonly List<AcaoBotEntity> _acoesAdicionadas = [];
        private readonly Dictionary<string, DivergenciaDeFlagEntity> _abertas = [];
        private readonly Dictionary<string, AcaoBotEntity> _porChave = [];
        private readonly List<FlagParaLeitura> _banco = [new("B2", true, EstadoDoFlag.Aplicado), new("B3", false, EstadoDoFlag.Aplicado)];
        private readonly AcaoBotEntity _leitura;
        private readonly FakeLogger<LeitorDeDivergenciaDeFlag> _log = new();

        public LeitorDeDivergenciaDeFlagE7Tests()
        {
            _opcoes.E7Ligada.Returns(true);
            var app = Definir(AplicacaoEntity.Criar("Valuto", "VAL", 10, Grupo).Value, AppId);
            var projeto = Definir(ProjetoEntity.Criar(AppId, ProjetoGitLabId, "valuto/api", "api", Stack.Dotnet), ProjetoId);
            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([projeto]);

            _leitura = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, 0, PessoaId, Agora.AddMinutes(-5)).Value, 600);
            _leitura.Iniciar(Agora.AddMinutes(-4));
            _leitura.RegistrarPipeline(PipelineId);
            _acoes.ListarEmExecucaoPorTipoAsync(TipoAcaoBot.LerFlags, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<AcaoBotEntity>)[_leitura]);
            _acoes.ObterPorChaveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c => _porChave.GetValueOrDefault(c.ArgAt<string>(0)));
            _acoes.When(a => a.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>())).Do(c =>
            {
                _acoesAdicionadas.Add(c.ArgAt<AcaoBotEntity>(0));
                _porChave[c.ArgAt<AcaoBotEntity>(0).ChaveIdempotencia] = c.ArgAt<AcaoBotEntity>(0);
            });

            _liberacoes.ListarFlagsParaLeituraAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<FlagParaLeitura>)[.. _banco]);
            _liberacoes.ListarProjetosComFlagAsync(Arg.Any<CancellationToken>()).Returns([ProjetoId]);
            _liberacoes.ObterFluxoVigenteEmProducaoAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(new FluxoVigenteDeProducao(AppId, FluxoId, PessoaId));
            _liberacoes.ObterDivergenciaAbertaAsync(ProjetoId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c => _abertas.GetValueOrDefault(c.ArgAt<string>(1)));
            _liberacoes.When(l => l.AdicionarDivergenciaAsync(Arg.Any<DivergenciaDeFlagEntity>(), Arg.Any<CancellationToken>()))
                .Do(c => _adicionadas.Add(c.ArgAt<DivergenciaDeFlagEntity>(0)));
            _uow.SaveChangesAsync().Returns(1);

            PipelineEm("success");
            Job("flag", "success");
            Artefato("""{"Features__B2":"true","Features__B3":"false"}""");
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

        private LeitorDeDivergenciaDeFlag Leitor()
            => new(_opcoes, _liberacoes, _acoes, new ContextoGitLabDaAcao(_aplicacoes, _projetos, new FakeLogger<ContextoGitLabDaAcao>()), _gitlab,
                _uow, _auditoria, _publicador, new RelogioFixo(), _log);

        private void PipelineEm(string status)
            => _gitlab.ObterPipelineAsync(Grupo, ProjetoGitLabId, PipelineId, Arg.Any<CancellationToken>()).Returns(Result<PipelineGitLabDto>.Sucesso(new(PipelineId, status)));

        private void Job(string nome, string status)
            => _gitlab.ListarJobsDaPipelineAsync(Grupo, ProjetoGitLabId, PipelineId, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<JobGitLabDto>>.Sucesso([new JobGitLabDto(JobId, nome, status)]));

        private void Artefato(string json)
            => _gitlab.ObterArtefatoDoJobAsync(Grupo, ProjetoGitLabId, JobId, "flags-real.json", Arg.Any<CancellationToken>()).Returns(Result<string>.Sucesso(json));

        private void ArtefatoAusente()
            => _gitlab.ObterArtefatoDoJobAsync(Grupo, ProjetoGitLabId, JobId, "flags-real.json", Arg.Any<CancellationToken>())
                .Returns(Result<string>.Falha(new Erro("gitlab.artefato-ausente", "sem artefato", TipoErro.NotFound)));

        private DivergenciaDeFlagEntity Aberta(string codigo, ValorDoFlag esperado, ValorDoFlag real)
        {
            var d = DivergenciaDeFlagEntity.Criar(ProjetoId, codigo, esperado, real, Agora.AddHours(-1));
            _abertas[codigo] = d;
            return d;
        }

        private void NadaEscritoNoGitLab()
        {
            _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);
            _gitlab.DidNotReceiveWithAnyArgs().CriarTagAsync(default!, default, default!, default!, default);
        }

        [Fact, DisplayName("18: o cluster tem B2 desligado e o banco ligado: abre uma DivergenciaDeFlag (esperado ligado, real desligado), audita e confirma a leitura")]
        public async Task AbreDivergencia()
        {
            Artefato("""{"Features__B2":"false","Features__B3":"false"}""");

            await Leitor().ConcluirLeiturasAsync(Ct);

            var d = _adicionadas.Should().ContainSingle().Subject;
            (d.ProjetoId, d.CodigoFatia, d.Esperado, d.Real, d.ResolvidaEm).Should().Be((ProjetoId, "B2", ValorDoFlag.Ligado, ValorDoFlag.Desligado, (DateTime?)null));
            d.DetectadaEm.Should().Be(Agora);
            _leitura.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            _auditoria.Received(1).Registrar("DivergenciaDeFlag", d.PublicId, AcaoAuditoria.Criou, Arg.Is<object?>(o => o == null), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(x => x.AplicacaoId == AppId && x.Categoria == CategoriaAuditoria.Liberacao));
            await _uow.Received(1).SaveChangesAsync();
            NadaEscritoNoGitLab();
        }

        [Fact, DisplayName("18: flag ligado no banco e ausente no cluster também diverge; ausente com desligado no banco bate")]
        public async Task AusenteContaComoDesligado()
        {
            Artefato("{}");

            await Leitor().ConcluirLeiturasAsync(Ct);

            var d = _adicionadas.Should().ContainSingle().Subject;
            (d.CodigoFatia, d.Real).Should().Be(("B2", ValorDoFlag.Ausente));
        }

        [Fact, DisplayName("18: divergência já aberta da Fatia e o cluster continua diferente: não abre outra (uma só aberta por Fatia)")]
        public async Task NaoAbreSegunda()
        {
            var aberta = Aberta("B2", ValorDoFlag.Ligado, ValorDoFlag.Desligado);
            Artefato("""{"Features__B2":"false","Features__B3":"false"}""");

            await Leitor().ConcluirLeiturasAsync(Ct);

            _adicionadas.Should().BeEmpty();
            aberta.ResolvidaEm.Should().BeNull();
        }

        [Fact, DisplayName("18: a divergência aberta e o cluster voltou a bater: resolve e audita")]
        public async Task ResolveQuandoVoltaABater()
        {
            var aberta = Aberta("B2", ValorDoFlag.Ligado, ValorDoFlag.Desligado);

            await Leitor().ConcluirLeiturasAsync(Ct);

            aberta.ResolvidaEm.Should().Be(Agora);
            _adicionadas.Should().BeEmpty();
            _auditoria.Received(1).Registrar("DivergenciaDeFlag", aberta.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>());
            _leitura.Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }

        [Fact, DisplayName("18: tudo bate e nada aberto: não grava divergência, só confirma a leitura")]
        public async Task TudoBate()
        {
            await Leitor().ConcluirLeiturasAsync(Ct);

            _adicionadas.Should().BeEmpty();
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
            _leitura.Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }

        [Fact, DisplayName("18: nunca altera o banco de flags: a linha do flag (e os repositórios de flag) ficam como estavam")]
        public async Task NuncaAlteraOBancoDeFlags()
        {
            Artefato("""{"Features__B2":"false","Features__B3":"true"}""");

            await Leitor().ConcluirLeiturasAsync(Ct);

            _adicionadas.Should().HaveCount(2);
            await _liberacoes.DidNotReceiveWithAnyArgs().AdicionarFlagAsync(default!, default);
            await _liberacoes.DidNotReceiveWithAnyArgs().ObterFlagAsync(default, default!, default);
            NadaEscritoNoGitLab();
        }

        [Fact, DisplayName("18: linha do banco ainda aplicando (pipeline em curso) não é comparada")]
        public async Task IgnoraAplicando()
        {
            _banco[0] = new FlagParaLeitura("B2", true, EstadoDoFlag.Aplicando);
            Artefato("""{"Features__B2":"false","Features__B3":"false"}""");

            await Leitor().ConcluirLeiturasAsync(Ct);

            _adicionadas.Should().BeEmpty();
        }

        [Fact, DisplayName("19: o artefato flags-real.json não existe: leitura incompleta (Ação falhou), sem abrir nem resolver divergência")]
        public async Task ArtefatoAusenteEIncompleta()
        {
            var aberta = Aberta("B2", ValorDoFlag.Ligado, ValorDoFlag.Desligado);
            ArtefatoAusente();

            await Leitor().ConcluirLeiturasAsync(Ct);

            (_leitura.Estado, _leitura.CodigoErro).Should().Be((EstadoAcaoBot.Falhou, "flag.leitura-incompleta"));
            _adicionadas.Should().BeEmpty();
            aberta.ResolvidaEm.Should().BeNull();
        }

        [Fact, DisplayName("19: o GitLab está fora ao listar os jobs: leitura incompleta, sem abrir nem resolver divergência")]
        public async Task GitLabForaEIncompleta()
        {
            _gitlab.ListarJobsDaPipelineAsync(Grupo, ProjetoGitLabId, PipelineId, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<JobGitLabDto>>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure)));
            var aberta = Aberta("B2", ValorDoFlag.Ligado, ValorDoFlag.Desligado);
            Artefato("""{"Features__B2":"false"}""");

            await Leitor().ConcluirLeiturasAsync(Ct);

            (_leitura.Estado, _leitura.CodigoErro).Should().Be((EstadoAcaoBot.Falhou, "flag.leitura-incompleta"));
            _adicionadas.Should().BeEmpty();
            aberta.ResolvidaEm.Should().BeNull();
        }

        [Fact, DisplayName("19: o GitLab está fora ao ler o status da pipeline: a leitura segue executando e é tentada de novo na próxima passada")]
        public async Task GitLabForaNoStatusTentaDeNovo()
        {
            _gitlab.ObterPipelineAsync(Grupo, ProjetoGitLabId, PipelineId, Arg.Any<CancellationToken>())
                .Returns(Result<PipelineGitLabDto>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure)));

            await Leitor().ConcluirLeiturasAsync(Ct);

            _leitura.Estado.Should().Be(EstadoAcaoBot.Executando);
            _adicionadas.Should().BeEmpty();
        }

        [Theory, DisplayName("19: pipeline que falhou/cancelou, job sem sucesso ou conteúdo que não é JSON dos flags: leitura incompleta, divergência intacta")]
        [InlineData("failed", "success", "{}")]
        [InlineData("canceled", "success", "{}")]
        [InlineData("success", "failed", "{}")]
        [InlineData("success", "success", "isto não é json")]
        public async Task OutrasFormasDeIncompleta(string pipeline, string job, string conteudo)
        {
            PipelineEm(pipeline);
            Job("flag", job);
            Artefato(conteudo);
            var aberta = Aberta("B2", ValorDoFlag.Ligado, ValorDoFlag.Desligado);

            await Leitor().ConcluirLeiturasAsync(Ct);

            (_leitura.Estado, _leitura.CodigoErro).Should().Be((EstadoAcaoBot.Falhou, "flag.leitura-incompleta"));
            _adicionadas.Should().BeEmpty();
            aberta.ResolvidaEm.Should().BeNull();
        }

        [Fact, DisplayName("19: pipeline ainda rodando dentro do prazo: nada muda; passado o prazo a leitura vira incompleta")]
        public async Task PipelineRodando()
        {
            PipelineEm("running");

            await Leitor().ConcluirLeiturasAsync(Ct);
            _leitura.Estado.Should().Be(EstadoAcaoBot.Executando);

            var velha = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, 1, PessoaId, Agora.AddHours(-3)).Value, 601);
            velha.Iniciar(Agora.AddHours(-3));
            velha.RegistrarPipeline(PipelineId);
            _acoes.ListarEmExecucaoPorTipoAsync(TipoAcaoBot.LerFlags, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<AcaoBotEntity>)[velha]);

            await Leitor().ConcluirLeiturasAsync(Ct);

            (velha.Estado, velha.CodigoErro).Should().Be((EstadoAcaoBot.Falhou, "flag.leitura-incompleta"));
        }

        [Fact, DisplayName("18: perder a corrida (índice único da divergência aberta) descarta o que ia gravar e segue sem erro")]
        public async Task PerdeACorrida()
        {
            Artefato("""{"Features__B2":"false"}""");
            _uow.SaveChangesAsync().Returns<int>(_ => throw new ViolacaoDeUnicidadeException("ix_divergencia"));

            var act = () => Leitor().ConcluirLeiturasAsync(Ct);

            await act.Should().NotThrowAsync();
            _uow.Received().DescartarRastreamento();
        }

        [Fact, DisplayName("18: Projeto com flag e sem leitura em curso ganha uma Ação ler-flags (Fluxo vigente em produção, tentativa 0) e a mensagem no outbox")]
        public async Task PedeALeitura()
        {
            await Leitor().PedirLeiturasAsync(Ct);

            var a = _acoesAdicionadas.Should().ContainSingle().Subject;
            (a.Tipo, a.ProjetoId, a.FluxoId, a.AplicacaoId, a.PedidaPorPessoaId, a.Estado).Should()
                .Be((TipoAcaoBot.LerFlags, ProjetoId, (long?)FluxoId, AppId, PessoaId, EstadoAcaoBot.Pedida));
            a.ChaveIdempotencia.Should().Be($"{AppId}:{FluxoId}:ler-flags:producao:0");
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.AcaoId == a.PublicId && m.Tipo == "ler-flags"), Arg.Any<CancellationToken>());
            await _uow.Received(1).SaveChangesAsync();
        }

        [Fact, DisplayName("18: leitura já pedida/executando do Projeto: não pede outra")]
        public async Task NaoPedeComLeituraEmCurso()
        {
            _acoes.ExisteEmCursoDoProjetoAsync(ProjetoId, TipoAcaoBot.LerFlags, Arg.Any<CancellationToken>()).Returns(true);

            await Leitor().PedirLeiturasAsync(Ct);

            _acoesAdicionadas.Should().BeEmpty();
            await _publicador.DidNotReceiveWithAnyArgs().Publish(default(AcaoBotPedida)!, default);
        }

        [Fact, DisplayName("19: a leitura que ficou incompleta é pedida de novo na passada seguinte (tentativa +1)")]
        public async Task PedeDeNovoAposIncompleta()
        {
            var anterior = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, 0, PessoaId, Agora.AddHours(-1)).Value, 590);
            _porChave[anterior.ChaveIdempotencia] = anterior;

            await Leitor().PedirLeiturasAsync(Ct);

            _acoesAdicionadas.Should().ContainSingle().Which.ChaveIdempotencia.Should().Be($"{AppId}:{FluxoId}:ler-flags:producao:1");
        }

        [Fact, DisplayName("E7.5 review A1: a tentativa da chave parte da contagem de leituras do Fluxo: custo constante, sem testar uma chave por leitura antiga")]
        public async Task TentativaDeCustoConstante()
        {
            _acoes.ContarDoFluxoAsync(FluxoId, TipoAcaoBot.LerFlags, Arg.Any<CancellationToken>()).Returns(500);

            await Leitor().PedirLeiturasAsync(Ct);

            _acoesAdicionadas.Should().ContainSingle().Which.ChaveIdempotencia.Should().Be($"{AppId}:{FluxoId}:ler-flags:producao:500");
            await _acoes.Received(1).ObterPorChaveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("18: Projeto sem Fluxo vigente em produção não é lido")]
        public async Task SemFluxoVigente()
        {
            _liberacoes.ObterFluxoVigenteEmProducaoAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns((FluxoVigenteDeProducao?)null);

            await Leitor().PedirLeiturasAsync(Ct);

            _acoesAdicionadas.Should().BeEmpty();
        }

        [Fact, DisplayName("22: Features:E7 desligada: o leitor não conclui nem pede nada")]
        public async Task DesligadoNaoFazNada()
        {
            _opcoes.E7Ligada.Returns(false);

            await Leitor().ExecutarAsync(Ct);

            _acoesAdicionadas.Should().BeEmpty();
            await _gitlab.DidNotReceiveWithAnyArgs().ObterPipelineAsync(default!, default, default, default);
            _leitura.Estado.Should().Be(EstadoAcaoBot.Executando);
        }

        [Fact, DisplayName("18: flag atualizado depois do início da leitura (aplicação terminou no meio) não é comparado: sem divergência falsa")]
        public async Task IgnoraFlagAtualizadoDepoisDoInicioDaLeitura()
        {
            _banco[0] = new FlagParaLeitura("B2", true, EstadoDoFlag.Aplicado, Agora.AddMinutes(-1));
            Artefato("""{"Features__B2":"false","Features__B3":"false"}""");

            await Leitor().ConcluirLeiturasAsync(Ct);

            _adicionadas.Should().BeEmpty();
            _leitura.Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }

        [Fact, DisplayName("18: flag atualizado antes do início da leitura continua sendo comparado")]
        public async Task ComparaFlagAtualizadoAntesDaLeitura()
        {
            _banco[0] = new FlagParaLeitura("B2", true, EstadoDoFlag.Aplicado, Agora.AddMinutes(-30));
            Artefato("""{"Features__B2":"false","Features__B3":"false"}""");

            await Leitor().ConcluirLeiturasAsync(Ct);

            _adicionadas.Should().ContainSingle().Which.CodigoFatia.Should().Be("B2");
        }

        [Fact, DisplayName("19: leitura executando sem pipeline registrada além do prazo vira incompleta (Projeto volta a receber leituras)")]
        public async Task SemPipelineAlemDoPrazoFalha()
        {
            var velha = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, 1, PessoaId, Agora.AddHours(-3)).Value, 602);
            velha.Iniciar(Agora.AddHours(-3));
            _acoes.ListarEmExecucaoPorTipoAsync(TipoAcaoBot.LerFlags, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<AcaoBotEntity>)[velha]);

            await Leitor().ConcluirLeiturasAsync(Ct);

            (velha.Estado, velha.CodigoErro).Should().Be((EstadoAcaoBot.Falhou, "flag.leitura-incompleta"));
        }

        [Fact, DisplayName("19: leitura executando sem pipeline registrada ainda dentro do prazo segue executando")]
        public async Task SemPipelineDentroDoPrazoEspera()
        {
            var recente = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, 1, PessoaId, Agora.AddMinutes(-2)).Value, 603);
            recente.Iniciar(Agora.AddMinutes(-2));
            _acoes.ListarEmExecucaoPorTipoAsync(TipoAcaoBot.LerFlags, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<AcaoBotEntity>)[recente]);

            await Leitor().ConcluirLeiturasAsync(Ct);

            recente.Estado.Should().Be(EstadoAcaoBot.Executando);
        }

        [Fact, DisplayName("19: leitura pedida (mensagem perdida) além do prazo vira incompleta; dentro do prazo segue pedida")]
        public async Task PedidaAlemDoPrazoFalha()
        {
            var velha = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, 1, PessoaId, Agora.AddHours(-3)).Value, 604);
            var recente = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, 2, PessoaId, Agora.AddMinutes(-2)).Value, 605);
            _acoes.ListarPedidasPorTipoAsync(TipoAcaoBot.LerFlags, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<AcaoBotEntity>)[velha, recente]);

            await Leitor().ConcluirLeiturasAsync(Ct);

            (velha.Estado, velha.CodigoErro).Should().Be((EstadoAcaoBot.Falhou, "flag.leitura-incompleta"));
            recente.Estado.Should().Be(EstadoAcaoBot.Pedida);
        }

        [Fact, DisplayName("19: contexto do GitLab não resolve (Projeto/Aplicação sumiu): a leitura vira incompleta, não fica executando para sempre")]
        public async Task SemContextoFalha()
        {
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([]);

            await Leitor().ConcluirLeiturasAsync(Ct);

            (_leitura.Estado, _leitura.CodigoErro).Should().Be((EstadoAcaoBot.Falhou, "flag.leitura-incompleta"));
            _adicionadas.Should().BeEmpty();
        }

        // Simula o rastreamento do EF: o que a lista devolve fica anexado; DescartarRastreamento desanexa tudo; ObterAsync(id) recarrega (anexa);
        // SaveChanges só persiste o que está anexado.
        [Fact, DisplayName("E7 review: a falha de uma leitura não faz perder a conclusão das outras (descartar o rastreamento não desanexa as demais)")]
        public async Task FalhaDeUmaLeituraNaoAfetaAsOutras()
        {
            var primeira = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, 1, PessoaId, Agora.AddMinutes(-5)).Value, 700);
            primeira.Iniciar(Agora.AddMinutes(-4));
            primeira.RegistrarPipeline(9701);
            _gitlab.ObterPipelineAsync(Grupo, ProjetoGitLabId, 9701, Arg.Any<CancellationToken>()).Returns<Result<PipelineGitLabDto>>(_ => throw new InvalidOperationException("boom"));

            var anexadas = new HashSet<AcaoBotEntity>();
            var persistidas = new Dictionary<long, EstadoAcaoBot>();
            _acoes.ListarEmExecucaoPorTipoAsync(TipoAcaoBot.LerFlags, Arg.Any<CancellationToken>()).Returns(_ =>
            {
                anexadas.Add(primeira);
                anexadas.Add(_leitura);
                return (IReadOnlyList<AcaoBotEntity>)[primeira, _leitura];
            });
            _acoes.ObterAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(c =>
            {
                var a = c.ArgAt<long>(0) == primeira.Id ? primeira : c.ArgAt<long>(0) == _leitura.Id ? _leitura : null;
                if (a is not null)
                    anexadas.Add(a);
                return a;
            });
            _uow.When(u => u.DescartarRastreamento()).Do(_ => anexadas.Clear());
            _uow.SaveChangesAsync().Returns(_ =>
            {
                foreach (var a in anexadas)
                    persistidas[a.Id] = a.Estado;
                return 1;
            });

            await Leitor().ConcluirLeiturasAsync(Ct);

            persistidas.Should().ContainKey(_leitura.Id).WhoseValue.Should().Be(EstadoAcaoBot.Confirmada);
        }

        [Fact, DisplayName("E7 review: transição recusada ao vencer o prazo da Ação pedida é registrada (warning) e nada é gravado")]
        public async Task TransicaoRecusadaEhRegistrada()
        {
            var cancelada = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, 1, PessoaId, Agora.AddHours(-3)).Value, 710);
            cancelada.Cancelar(Agora.AddHours(-2)).IsSuccess.Should().BeTrue();
            _acoes.ListarEmExecucaoPorTipoAsync(TipoAcaoBot.LerFlags, Arg.Any<CancellationToken>()).Returns([]);
            _acoes.ListarPedidasPorTipoAsync(TipoAcaoBot.LerFlags, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<AcaoBotEntity>)[cancelada]);

            await Leitor().ConcluirLeiturasAsync(Ct);

            _log.Collector.GetSnapshot().Should().Contain(r => r.Level == Microsoft.Extensions.Logging.LogLevel.Warning && r.Message.Contains("recusad"));
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("18: uma passada conclui a leitura em curso e depois pede a próxima")]
        public async Task PassadaConcluiEPede()
        {
            await Leitor().ExecutarAsync(Ct);

            _leitura.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            _acoesAdicionadas.Should().ContainSingle();
        }
    }
}

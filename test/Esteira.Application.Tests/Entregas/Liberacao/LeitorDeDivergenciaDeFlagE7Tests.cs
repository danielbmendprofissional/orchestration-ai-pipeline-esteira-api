using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Entregas.Pipeline;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E7.5 (critérios 18 e 19): o leitor de divergência. Repositórios e GitLab falsos. Projeto "loja-api" do domínio "loja", com B2 ligado e B3
    // desligado no banco; o features.env vem do overlay de produção no repositório de deploy.
    [Trait("Fatia", "E7")]
    public class LeitorDeDivergenciaDeFlagE7Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 5, PessoaId = 9, ProjetoId = 71, FluxoId = 100;
        private const string Grupo = "valuto", Repositorio = "grupo/deploy-apps";
        private const string Overlay = "apps/loja/api/overlays/production";
        private static readonly DateTime Agora = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IDestinosDaPipelineQuery _destinos = Substitute.For<IDestinosDaPipelineQuery>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly List<DivergenciaDeFlagEntity> _adicionadas = [];
        private readonly Dictionary<string, DivergenciaDeFlagEntity> _abertas = [];
        private readonly List<FlagParaLeitura> _banco = [new("B2", true, EstadoDoFlag.Aplicado), new("B3", false, EstadoDoFlag.Aplicado)];

        public LeitorDeDivergenciaDeFlagE7Tests()
        {
            _opcoes.E7Ligada.Returns(true);
            _opcoes.RepositorioDeDeploy.Returns(Repositorio);
            _opcoes.BranchDeDeploy.Returns("main");
            var app = Definir(AplicacaoEntity.Criar("Valuto", "VAL", 10, Grupo).Value, AppId);
            var projeto = Definir(ProjetoEntity.Criar(AppId, 7101, "valuto/loja/loja-api", "api", Stack.Dotnet), ProjetoId);
            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([projeto]);
            Destinos(new Dictionary<string, string>());

            _liberacoes.ListarFlagsParaLeituraAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<FlagParaLeitura>)[.. _banco]);
            _liberacoes.ListarProjetosComFlagAsync(Arg.Any<CancellationToken>()).Returns([ProjetoId]);
            _liberacoes.ObterFluxoVigenteEmProducaoAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(new FluxoVigenteDeProducao(AppId, FluxoId, PessoaId));
            _liberacoes.ObterDivergenciaAbertaAsync(ProjetoId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(c => _abertas.GetValueOrDefault(c.ArgAt<string>(1)));
            _liberacoes.When(l => l.AdicionarDivergenciaAsync(Arg.Any<DivergenciaDeFlagEntity>(), Arg.Any<CancellationToken>()))
                .Do(c => _adicionadas.Add(c.ArgAt<DivergenciaDeFlagEntity>(0)));
            _uow.SaveChangesAsync().Returns(1);

            Arquivo($"{Overlay}/features.env", "Features__B2=true\nFeatures__B3=false\n");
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
            => new(_opcoes, _liberacoes, _aplicacoes, _projetos, _destinos, _gitlab, _uow, _auditoria, new RelogioFixo(),
                new FakeLogger<LeitorDeDivergenciaDeFlag>());

        private void Destinos(params Dictionary<string, string>[] configuracoes)
            => _destinos.ListarAsync(ProjetoId, AmbienteDeploy.Producao, Arg.Any<CancellationToken>())
                .Returns([.. configuracoes.Select((c, i) => new DestinoNaResposta($"d{i}", i, c))]);

        private void Arquivo(string caminho, string? conteudo, string repositorio = Repositorio)
            => _gitlab.ObterArquivoDoRepositorioAsync(Grupo, repositorio, caminho, "main", Arg.Any<CancellationToken>())
                .Returns(Result<string?>.Sucesso(conteudo));

        private DivergenciaDeFlagEntity Aberta()
        {
            var d = DivergenciaDeFlagEntity.Criar(ProjetoId, "B2", ValorDoFlag.Ligado, ValorDoFlag.Desligado, Agora.AddHours(-1));
            _abertas["B2"] = d;
            return d;
        }

        [Fact, DisplayName("18: B2 desligado no repositório de deploy e ligado no banco: abre a divergência e audita, sem criar pipeline nem tag")]
        public async Task AbreDivergencia()
        {
            Arquivo($"{Overlay}/features.env", "Features__B2=false\nFeatures__B3=false\n");

            await Leitor().ExecutarAsync(Ct);

            var d = _adicionadas.Should().ContainSingle().Subject;
            (d.ProjetoId, d.CodigoFatia, d.Esperado, d.Real, d.DetectadaEm).Should().Be((ProjetoId, "B2", ValorDoFlag.Ligado, ValorDoFlag.Desligado, Agora));
            _auditoria.Received(1).Registrar("DivergenciaDeFlag", d.PublicId, AcaoAuditoria.Criou, Arg.Is<object?>(o => o == null), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(x => x.AplicacaoId == AppId && x.Categoria == CategoriaAuditoria.Liberacao));
            await _uow.Received(1).SaveChangesAsync();
            await _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarTagAsync(default!, default, default!, default!, default);
        }

        [Fact, DisplayName("18: overlay sem features.env: flag ligado no banco conta como ausente; desligado bate")]
        public async Task SemFeaturesEnv()
        {
            Arquivo($"{Overlay}/features.env", null);
            Arquivo($"{Overlay}/kustomization.yaml", "resources: []");

            await Leitor().ExecutarAsync(Ct);

            var d = _adicionadas.Should().ContainSingle().Subject;
            (d.CodigoFatia, d.Real).Should().Be(("B2", ValorDoFlag.Ausente));
        }

        [Fact, DisplayName("18: divergência aberta e o repositório voltou a bater: resolve; continuando diferente, não abre outra")]
        public async Task ResolveEMantem()
        {
            var aberta = Aberta();
            Arquivo($"{Overlay}/features.env", "Features__B2=false\n");
            await Leitor().ExecutarAsync(Ct);
            _adicionadas.Should().BeEmpty();
            aberta.ResolvidaEm.Should().BeNull();

            Arquivo($"{Overlay}/features.env", "Features__B2=true\n");
            await Leitor().ExecutarAsync(Ct);
            aberta.ResolvidaEm.Should().Be(Agora);
        }

        [Fact, DisplayName("18: linha aplicando ou atualizada depois do início da leitura não é comparada")]
        public async Task IgnoraLinhaEmMovimento()
        {
            _banco[0] = new FlagParaLeitura("B2", true, EstadoDoFlag.Aplicando);
            _banco.Add(new FlagParaLeitura("B4", true, EstadoDoFlag.Aplicado, Agora.AddSeconds(1)));

            await Leitor().ExecutarAsync(Ct);

            _adicionadas.Should().BeEmpty();
        }

        [Fact, DisplayName("18: o Destino sobrepõe repositório e pasta; com vários, basta um diferente para divergir")]
        public async Task VariosDestinos()
        {
            Destinos([], new() { ["DEPLOY_REPO"] = "outro/repo", ["DEPLOY_OVERLAY_DIR"] = "k8s/overlays/" });
            Arquivo("k8s/overlays/production/features.env", "Features__B2=false\n", "outro/repo");

            await Leitor().ExecutarAsync(Ct);

            _adicionadas.Should().ContainSingle().Which.CodigoFatia.Should().Be("B2");
        }

        [Theory, DisplayName("19: leitura que não consegue o estado (GitLab fora, overlay inexistente, valor inválido) não abre nem resolve divergência")]
        [InlineData("fora")]
        [InlineData("sem-overlay")]
        [InlineData("invalido")]
        public async Task Incompleta(string caso)
        {
            var aberta = Aberta();
            if (caso == "fora")
                _gitlab.ObterArquivoDoRepositorioAsync(Grupo, Repositorio, $"{Overlay}/features.env", "main", Arg.Any<CancellationToken>())
                    .Returns(Result<string?>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Unavailable)));
            else
                Arquivo($"{Overlay}/features.env", caso == "invalido" ? "Features__B2=talvez" : null);

            await Leitor().ExecutarAsync(Ct);

            _adicionadas.Should().BeEmpty();
            aberta.ResolvidaEm.Should().BeNull();
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("18: Projeto sem Destino em produção não é comparado")]
        public async Task SemDestino()
        {
            Destinos();

            await Leitor().ExecutarAsync(Ct);

            _adicionadas.Should().BeEmpty();
            await _gitlab.DidNotReceiveWithAnyArgs().ObterArquivoDoRepositorioAsync(default!, default!, default!, default!, default);
        }

        [Fact, DisplayName("18: perder a corrida ao gravar descarta e segue sem erro")]
        public async Task PerdeACorrida()
        {
            Arquivo($"{Overlay}/features.env", "Features__B2=false\n");
            _uow.SaveChangesAsync().Returns<int>(_ => throw new ViolacaoDeUnicidadeException("ix_divergencia"));

            var act = () => Leitor().ExecutarAsync(Ct);

            await act.Should().NotThrowAsync();
            _uow.Received().DescartarRastreamento();
        }

        [Fact, DisplayName("22: Features:E7 desligada: o leitor não lê nada")]
        public async Task DesligadoNaoFazNada()
        {
            _opcoes.E7Ligada.Returns(false);

            await Leitor().ExecutarAsync(Ct);

            await _liberacoes.DidNotReceiveWithAnyArgs().ListarProjetosComFlagAsync(default);
        }
    }
}

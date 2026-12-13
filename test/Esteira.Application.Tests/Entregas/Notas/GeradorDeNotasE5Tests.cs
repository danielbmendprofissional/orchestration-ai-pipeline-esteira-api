using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas.Notas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Notas
{
    // E5.2 (critérios 1 a 3): GeradorDeNotas com o GitLab falso. Título do mapa, texto = primeiro parágrafo da Ideia (ou o título).
    [Trait("Fatia", "E5")]
    public class GeradorDeNotasE5Tests
    {
        private const long AppId = 7, WorkspaceId = 77, FluxoIdBanco = 30;
        private const string Grupo = "grupo";
        private static readonly DateTime T0 = new(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private const string Mapa = """
            ## Mapa de fatias

            | Status | # | Fatia | Repositório | Quem executa | Depende de | Toca em |
            |---|---|---|---|---|---|---|
            | — | B2 | Result pattern — [spec](feature/base/02-result.md) · #2 | api | x | — | y |
            | — | B3 | Sessão BFF — [spec](feature/base/04-sessao.md) · #12 | api | x | — | y |
            | — | B4 | Sem spec ainda | api | x | — | y |
            """;

        private const string SpecB2 = "# B2 — Result\n\n## Ideia\nErros viram Result.\nSem exceções de negócio.\n\nResto fora.\n\n## Dados\nx\n";
        private const string SpecB3SemIdeia = "# B3 — Sessão\n\n## Dados\nx\n";

        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly INotasRepositorio _notas = Substitute.For<INotasRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly List<NotaDeEntregaEntity> _adicionadas = [];
        private FluxoEntity _fluxo;

        public GeradorDeNotasE5Tests()
        {
            var app = Id(AplicacaoEntity.Criar("App", "APP", 1, Grupo).Value, AppId);
            app.DefinirWorkspace(WorkspaceId, "grupo/workspace").IsSuccess.Should().BeTrue();
            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _fluxo = NovoFluxo("B2", "B3");

            _notas.ListarDoFluxoAsync(FluxoIdBanco, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<NotaDeEntregaEntity>>([]));
            _notas.AdicionarAsync(Arg.Do<NotaDeEntregaEntity>(n => _adicionadas.Add(n)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Arquivo("specs/README.md", Mapa);
            Arquivo("specs/feature/base/02-result.md", SpecB2);
            Arquivo("specs/feature/base/04-sessao.md", SpecB3SemIdeia);
        }

        private FluxoEntity NovoFluxo(params string[] fatias)
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, Grupo).Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), 10);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, fatias.Select(f => new FatiaDaEntrega(f, true)).ToList())], T0).Value, 20);
            return Id(entrega.Fluxos[0], FluxoIdBanco);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Arquivo(string caminho, string? texto)
            => _gitlab.ObterArquivoAsync(Grupo, WorkspaceId, caminho, "main", Arg.Any<CancellationToken>()).Returns(Result<string?>.Sucesso(texto));

        private GeradorDeNotas Gerador() => new(_gitlab, _aplicacoes, _notas, _uow, new Relogio());

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0);
        }

        [Fact, DisplayName("1: grava uma Nota por Fatia com o título do mapa e o primeiro parágrafo da Ideia; marca o Fluxo")]
        public async Task GeraPorFatia()
        {
            var r = await Gerador().GerarAsync(AppId, _fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _adicionadas.Select(n => n.CodigoFatia).Should().Equal("B2", "B3");
            var b2 = _adicionadas.Single(n => n.CodigoFatia == "B2");
            b2.Titulo.Should().Be("Result pattern");
            b2.Texto.Should().Be("Erros viram Result. Sem exceções de negócio.");
            b2.Origem.Should().Be(OrigemDaNota.Gerada);
            b2.FluxoId.Should().Be(FluxoIdBanco);
            _fluxo.NotasGeradasEm.Should().Be(T0);
            await _uow.Received(1).SaveChangesAsync();
        }

        [Fact, DisplayName("1: spec sem seção Ideia, spec que não existe e Fatia sem link no mapa ficam com o título como texto")]
        public async Task SemIdeiaOuSemSpec()
        {
            _fluxo = NovoFluxo("B3", "B4", "B5");
            _notas.ListarDoFluxoAsync(FluxoIdBanco, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<NotaDeEntregaEntity>>([]));

            var r = await Gerador().GerarAsync(AppId, _fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _adicionadas.Single(n => n.CodigoFatia == "B3").Texto.Should().Be("Sessão BFF");
            _adicionadas.Single(n => n.CodigoFatia == "B4").Texto.Should().Be("Sem spec ainda");
            // B5 nem está no mapa: o código é o título (a Nota precisa de um).
            _adicionadas.Single(n => n.CodigoFatia == "B5").Titulo.Should().Be("B5");
        }

        [Fact, DisplayName("1: spec linkada que o GitLab devolve vazia (arquivo ausente) usa o título")]
        public async Task SpecAusente()
        {
            Arquivo("specs/feature/base/02-result.md", null);

            await Gerador().GerarAsync(AppId, _fluxo, Ct);

            _adicionadas.Single(n => n.CodigoFatia == "B2").Texto.Should().Be("Result pattern");
        }

        [Fact, DisplayName("2: GitLab fora ao ler o mapa: nada gravado, Fluxo intacto e o chamador recebe erro, não exceção")]
        public async Task MapaForaDoAr()
        {
            _gitlab.ObterArquivoAsync(Grupo, WorkspaceId, "specs/README.md", "main", Arg.Any<CancellationToken>())
                .Returns(Result<string?>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure)));

            var r = await Gerador().GerarAsync(AppId, _fluxo, Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors.Should().ContainSingle().Which.Code.Should().Be("notas.leitura-indisponivel");
            await Nada();
        }

        [Fact, DisplayName("2: GitLab fora ao ler uma spec: nenhuma Nota é gravada (nem a das specs que leram)")]
        public async Task SpecForaDoAr()
        {
            _gitlab.ObterArquivoAsync(Grupo, WorkspaceId, "specs/feature/base/04-sessao.md", "main", Arg.Any<CancellationToken>())
                .Returns(Result<string?>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure)));

            var r = await Gerador().GerarAsync(AppId, _fluxo, Ct);

            r.IsSuccess.Should().BeFalse();
            await Nada();
        }

        [Fact, DisplayName("2: exceção do cliente do GitLab não escapa para o chamador")]
        public async Task ExcecaoNaoEscapa()
        {
            _gitlab.ObterArquivoAsync(default!, default, default!, default!, default).ReturnsForAnyArgs<Task<Result<string?>>>(_ => throw new HttpRequestException("caiu"));

            var r = await Gerador().GerarAsync(AppId, _fluxo, Ct);

            r.IsSuccess.Should().BeFalse();
            await Nada();
        }

        [Fact, DisplayName("2: Aplicação sem workspace: nada a ler, nada gravado")]
        public async Task SemWorkspace()
        {
            var semWorkspace = Id(AplicacaoEntity.Criar("App", "APP", 1, Grupo).Value, AppId);
            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(semWorkspace);

            var r = await Gerador().GerarAsync(AppId, _fluxo, Ct);

            r.IsSuccess.Should().BeFalse();
            await Nada();
        }

        [Fact, DisplayName("3: só cria as Notas que faltam e nunca sobrescreve a existente (editada ou não)")]
        public async Task SoOQueFalta()
        {
            var editada = NotaDeEntregaEntity.Criar(FluxoIdBanco, "B2", "Result pattern", "texto original", T0.AddHours(-2)).Value;
            editada.Editar("texto do humano", "sub-1", "Fulano", T0.AddHours(-1)).IsSuccess.Should().BeTrue();
            _notas.ListarDoFluxoAsync(FluxoIdBanco, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<NotaDeEntregaEntity>>([editada]));

            var r = await Gerador().GerarAsync(AppId, _fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _adicionadas.Select(n => n.CodigoFatia).Should().Equal("B3");
            editada.Texto.Should().Be("texto do humano");
            editada.Origem.Should().Be(OrigemDaNota.Editada);
            _fluxo.NotasGeradasEm.Should().Be(T0);
        }

        [Fact, DisplayName("3: todas as Notas já existem: não lê o GitLab, não grava Nota e marca o Fluxo")]
        public async Task TudoJaExiste()
        {
            var existentes = new[] { "B2", "B3" }.Select(c => NotaDeEntregaEntity.Criar(FluxoIdBanco, c, "t", "x", T0).Value).ToList();
            _notas.ListarDoFluxoAsync(FluxoIdBanco, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<NotaDeEntregaEntity>>(existentes));

            var r = await Gerador().GerarAsync(AppId, _fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _adicionadas.Should().BeEmpty();
            await _gitlab.DidNotReceiveWithAnyArgs().ObterArquivoAsync(default!, default, default!, default!, default);
            _fluxo.NotasGeradasEm.Should().Be(T0);
        }

        [Fact, DisplayName("3: segunda geração simultânea perde no índice único: vira no-op, sem erro e sem rastrear as Notas descartadas")]
        public async Task ViolacaoDeUnicidadeEhNoOp()
        {
            _uow.SaveChangesAsync().Returns<int>(_ => throw new ViolacaoDeUnicidadeException("IX_NotaDeEntrega_FluxoId_CodigoFatia", new Exception("23505")));

            var r = await Gerador().GerarAsync(AppId, _fluxo, Ct);

            r.IsSuccess.Should().BeTrue();
            _uow.Received(1).Descartar(Arg.Is<object[]>(o => o.Length == 2 && o.All(x => x is NotaDeEntregaEntity)));
        }

        [Fact, DisplayName("3: outra gravação do Fluxo passou na frente (token): nada gravado, 409 notas.conflito-de-geracao, nunca exceção")]
        public async Task ConcorrenciaNoFluxo()
        {
            _uow.SaveChangesAsync().Returns<int>(_ => throw new ConcorrenciaOtimistaException(new Exception("xmin")));

            var r = await Gerador().GerarAsync(AppId, _fluxo, Ct);

            r.Errors.Should().ContainSingle().Which.Should().Match<Erro>(e => e.Code == "notas.conflito-de-geracao" && e.Type == TipoErro.Conflict);
            _uow.Received(1).Descartar(Arg.Is<object[]>(o => o.Length == 2));
        }

        private async Task Nada()
        {
            _adicionadas.Should().BeEmpty();
            await _uow.DidNotReceive().SaveChangesAsync();
            _fluxo.NotasGeradasEm.Should().BeNull();
        }
    }
}

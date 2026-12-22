using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Hotfixes;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Integracoes;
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
    // E3c.2 (spec 16, critérios 1, 2, 4-7): pedir o hotfix.
    [Trait("Fatia", "E3c")]
    public class PedirHotfixHandlerE3cTests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, ProjetoId = 10;
        private static readonly Guid AppPublica = Guid.NewGuid();

        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IPedidoDeHotfixRepositorio _pedidos = Substitute.For<IPedidoDeHotfixRepositorio>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly ITravaDaLimpeza _trava = Substitute.For<ITravaDaLimpeza>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly AplicacaoEntity _aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
        private readonly ProjetoEntity _projeto = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), ProjetoId);
        private readonly List<PedidoDeHotfixEntity> _gravados = [];
        private string? _descricao, _titulo;

        public PedirHotfixHandlerE3cTests()
        {
            _aplicacao.DefinirWorkspace(10, "g/ws");
            _acesso.ResolverIdAsync(AppPublica, Arg.Any<CancellationToken>()).Returns(AppId);
            Papeis(PapelAplicacao.Membro);
            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(_aplicacao);
            _projetos.ObterPorPublicIdAsync(_projeto.PublicId, Arg.Any<CancellationToken>()).Returns(_projeto);
            _usuario.Id.Returns("sub-1");
            _usuario.Nome.Returns("Ana");
            _pessoas.ObterPorSubAsync("sub-1", Arg.Any<CancellationToken>())
                .Returns(Id(PessoaEntity.Criar("sub-1", "Ana", "a@x.com", T0), 4));
            _gitlab.ListarIssuesAsync("g", 10, Arg.Any<CancellationToken>()).Returns(Issues());
            _gitlab.CriarIssueAsync("g", 10, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    _titulo = ci.ArgAt<string>(2);
                    _descricao = ci.ArgAt<string>(3);
                    return Result<long>.Sucesso(42);
                });
            _pedidos.AdicionarAsync(Arg.Do<PedidoDeHotfixEntity>(_gravados.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static Result<IReadOnlyList<IssueGitLabDto>> Issues(params IssueGitLabDto[] issues)
            => Result<IReadOnlyList<IssueGitLabDto>>.Sucesso(issues);

        private void Papeis(params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, papeis));

        private Task<Result<HotfixPedidoDto>> Pedir(string? motivo = "Login quebrado", string? executor = "agente", Guid? projeto = null)
            => new PedirHotfixHandler(_autorizacao, _acesso, _aplicacoes, _projetos, _pessoas, _pedidos, _gitlab, _trava, _usuario, _uow,
                    _auditoria, TimeProvider.System, new LinksDoGitLab("https://gitlab.exemplo.com"))
                .Handle(new PedirHotfixCommand(AppPublica, projeto ?? _projeto.PublicId, motivo, executor), Ct);

        private async Task NadaFeitoAsync()
        {
            await _gitlab.DidNotReceiveWithAnyArgs().CriarIssueAsync(default!, default, default!, default!, default!, default);
            _gravados.Should().BeEmpty();
        }

        [Fact, DisplayName("1: cria a issue Hotfix com ready-for-human no workspace e grava Projeto, motivo, executor e quem pediu")]
        public async Task Pede()
        {
            var r = await Pedir(" Login quebrado ", "humano");

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be(new HotfixPedidoDto(42, "https://gitlab.exemplo.com/g/ws/-/issues/42", _projeto.PublicId, "Login quebrado", "humano"));
            await _gitlab.Received(1).CriarIssueAsync("g", 10, "Hotfix: Login quebrado", Arg.Any<string>(),
                Arg.Is<IReadOnlyList<string>>(l => l.Single() == "ready-for-human"), Arg.Any<CancellationToken>());
            var pedido = _gravados.Should().ContainSingle().Subject;
            (pedido.AplicacaoId, pedido.ProjetoId, pedido.IssueNumero, pedido.Motivo, pedido.Executor, pedido.PedidoPorPessoaId)
                .Should().Be((AppId, ProjetoId, 42L, "Login quebrado", ExecutorDoHotfix.Humano, 4L));
            await _uow.Received(1).CommitAsync();
            await _trava.Received(1).TravarAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
            _auditoria.Received(1).Registrar("PedidoDeHotfix", pedido.PublicId, AcaoAuditoria.Criou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Verbo!.Contains("hotfix") && d.Categoria == CategoriaAuditoria.Entrega));
        }

        [Theory, DisplayName("2: motivo vazio, longo ou com quebra de linha: hotfix.motivo-invalido (400), sem issue")]
        [InlineData(null)]
        [InlineData("   ")]
        [InlineData("linha um\nlinha dois")]
        [InlineData("linha um\u2028linha dois")]
        [InlineData("201")]
        public async Task MotivoInvalido(string? motivo)
        {
            var r = await Pedir(motivo == "201" ? new string('a', 201) : motivo);

            r.Errors.Single().Code.Should().Be("hotfix.motivo-invalido");
            r.Errors.Single().Type.Should().Be(TipoErro.Validation);
            await NadaFeitoAsync();
        }

        [Theory, DisplayName("2: executor inválido: hotfix.executor-invalido (400), sem issue")]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("robo")]
        [InlineData("1")]
        [InlineData("agente,humano")]
        public async Task ExecutorInvalido(string? executor)
        {
            var r = await Pedir(executor: executor);

            r.Errors.Single().Code.Should().Be("hotfix.executor-invalido");
            r.Errors.Single().Type.Should().Be(TipoErro.Validation);
            await NadaFeitoAsync();
        }

        [Theory, DisplayName("4: Projeto inexistente, de outra Aplicação, inativo ou da própria Esteira: hotfix.projeto-invalido, sem issue")]
        [InlineData("inexistente")]
        [InlineData("outra")]
        [InlineData("inativo")]
        [InlineData("esteira")]
        public async Task ProjetoInvalido(string caso)
        {
            var projeto = Id(ProjetoEntity.Criar(caso == "outra" ? 99 : AppId, 102, caso == "esteira" ? "g/esteira-api" : "g/x", "x", Stack.Dotnet), 11);
            if (caso == "inativo")
                projeto.Alterar(Stack.Dotnet, false);
            if (caso != "inexistente")
                _projetos.ObterPorPublicIdAsync(projeto.PublicId, Arg.Any<CancellationToken>()).Returns(projeto);

            var r = await Pedir(projeto: projeto.PublicId);

            r.Errors.Single().Code.Should().Be("hotfix.projeto-invalido");
            await NadaFeitoAsync();
        }

        [Fact, DisplayName("1: MOR sem papel pede; papel sem ser Membro: 403; sem papel: 404")]
        public async Task Permissao()
        {
            Papeis(PapelAplicacao.AprovadorTecnico);
            (await Pedir()).Errors.Single().Code.Should().Be("acesso.papel-insuficiente");
            Papeis();
            (await Pedir()).Errors.Single().Code.Should().Be("aplicacao.nao-encontrada");
            await NadaFeitoAsync();

            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));
            (await Pedir()).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("5: GitLab falha ao criar a issue: devolve o erro e não grava o pedido")]
        public async Task GitLabFalhaAoCriar()
        {
            var erro = new Erro("gitlab.indisponivel", "x", TipoErro.Failure);
            _gitlab.CriarIssueAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<CancellationToken>()).Returns(Result<long>.Falha(erro));

            var r = await Pedir();

            r.Errors.Single().Should().Be(erro);
            _gravados.Should().BeEmpty();
            await _uow.DidNotReceive().CommitAsync();
        }

        [Fact, DisplayName("6: issue aberta do mesmo Projeto e motivo: devolve o pedido existente, sem criar outra")]
        public async Task Repetido()
        {
            var existente = PedidoDeHotfixEntity.Criar(_aplicacao, _projeto, 41, "Login quebrado", ExecutorDoHotfix.Humano,
                Id(PessoaEntity.Criar("s", "Bia", "b@x.com", T0), 5), T0).Value;
            _gitlab.ListarIssuesAsync("g", 10, Arg.Any<CancellationToken>())
                .Returns(Issues(new IssueGitLabDto(41, "Hotfix: Login quebrado", "opened", ["ready-for-human"])));
            _pedidos.ObterAsync(AppId, 41, Arg.Any<CancellationToken>()).Returns(existente);

            var r = await Pedir();

            (r.Value.Issue, r.Value.Executor).Should().Be((41L, "humano"));
            await NadaFeitoAsync();
        }

        [Fact, DisplayName("6: pedido do mesmo motivo cuja Entrega já concluiu não é repetição: cria issue e pedido novos")]
        public async Task RepetidoJaConcluido()
        {
            var existente = Id(PedidoDeHotfixEntity.Criar(_aplicacao, _projeto, 41, "Login quebrado", ExecutorDoHotfix.Humano,
                Id(PessoaEntity.Criar("s", "Bia", "b@x.com", T0), 5), T0).Value, 77);
            _gitlab.ListarIssuesAsync("g", 10, Arg.Any<CancellationToken>())
                .Returns(Issues(new IssueGitLabDto(41, "Hotfix: Login quebrado", "opened", ["ready-for-human"])));
            _pedidos.ObterAsync(AppId, 41, Arg.Any<CancellationToken>()).Returns(existente);
            _pedidos.EntregaConcluidaDoPedidoAsync(77, Arg.Any<CancellationToken>()).Returns(true);

            var r = await Pedir(" Login quebrado ", "humano");

            r.Value.Issue.Should().Be(42);
            await _gitlab.Received(1).CriarIssueAsync("g", 10, "Hotfix: Login quebrado", Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
            _gravados.Should().ContainSingle().Which.IssueNumero.Should().Be(42);
        }

        [Fact, DisplayName("6: issue aberta sem pedido (a gravação anterior falhou): reaproveita a issue e grava o pedido")]
        public async Task IssueSemPedido()
        {
            _gitlab.ListarIssuesAsync("g", 10, Arg.Any<CancellationToken>())
                .Returns(Issues(new IssueGitLabDto(41, "Hotfix: Login quebrado", "opened", ["ready-for-human"])));

            var r = await Pedir();

            r.Value.Issue.Should().Be(41);
            _gravados.Should().ContainSingle().Which.IssueNumero.Should().Be(41);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarIssueAsync(default!, default, default!, default!, default!, default);
        }

        [Fact, DisplayName("6: violação do índice único na gravação: devolve o pedido do vencedor, nunca exceção")]
        public async Task PerdeuACorridaDoIndice()
        {
            var vencedor = PedidoDeHotfixEntity.Criar(_aplicacao, _projeto, 42, "Login quebrado", ExecutorDoHotfix.Agente,
                Id(PessoaEntity.Criar("s", "Bia", "b@x.com", T0), 5), T0).Value;
            _uow.SaveChangesAsync().ThrowsAsync(new ViolacaoDeUnicidadeException("IX_PedidoDeHotfix_AplicacaoId_IssueNumero"));
            _pedidos.ObterAsync(AppId, 42, Arg.Any<CancellationToken>()).Returns(vencedor);

            var r = await Pedir();

            r.Value.Issue.Should().Be(42);
            await _uow.Received(1).RollbackAsync();
            _uow.Received(1).DescartarRastreamento();
        }

        [Fact, DisplayName("6: o índice único pertence a outro pedido: 409 hotfix.conflito")]
        public async Task IndiceDeOutroPedido()
        {
            var outro = PedidoDeHotfixEntity.Criar(_aplicacao, _projeto, 42, "Outro motivo", ExecutorDoHotfix.Agente,
                Id(PessoaEntity.Criar("s", "Bia", "b@x.com", T0), 5), T0).Value;
            _uow.SaveChangesAsync().ThrowsAsync(new ViolacaoDeUnicidadeException("IX_PedidoDeHotfix_AplicacaoId_IssueNumero"));
            _pedidos.ObterAsync(AppId, 42, Arg.Any<CancellationToken>()).Returns(outro);

            var r = await Pedir();

            r.Errors.Single().Code.Should().Be("hotfix.conflito");
            r.Errors.Single().Type.Should().Be(TipoErro.Conflict);
        }

        [Fact, DisplayName("7: menção, quick action e marcação não notificam nem executam: título sem '@' e texto só dentro de bloco de código")]
        public async Task TextoEscapado()
        {
            const string motivo = "```` /close @all <b>x</b> [a](http://x)";

            (await Pedir(motivo)).IsSuccess.Should().BeTrue();

            _titulo.Should().Be("Hotfix: ```` /close ＠all <b>x</b> [a](http://x)");
            // A cerca é maior que a maior sequência de crases do motivo, então ele não fecha o bloco.
            _descricao.Should().Contain($"`````text\n{motivo}\n`````\n");
            _descricao!.Replace(motivo, string.Empty).Should().NotContain("@").And.NotContain("/close");
            _gravados.Single().Motivo.Should().Be(motivo);
        }

        [Fact, DisplayName("7: nome de quem pediu não abre linha nem menção")]
        public async Task NomeEscapado()
        {
            _usuario.Nome.Returns("Ana`\n/close\n@all");

            await Pedir();

            _descricao.Should().Contain("`Ana /close @all`");
            _descricao!.Split('\n').Should().NotContain(l => l.StartsWith('/') || l.StartsWith('@'));
        }
    }
}

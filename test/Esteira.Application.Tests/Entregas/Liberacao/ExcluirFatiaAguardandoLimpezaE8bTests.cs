using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Eventos;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E8b.2 (critério 5, 11): depois do commit da exclusão da Fatia aguardando, a Esteira pede a issue de limpeza; falha do GitLab não desfaz a exclusão.
    [Trait("Fatia", "E8b")]
    public class ExcluirFatiaAguardandoLimpezaE8bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7;
        private const string Motivo = "Fatia substituída por outra abordagem";
        private static readonly Guid AppPublica = Guid.NewGuid();

        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IControleDeFlags _controle = Substitute.For<IControleDeFlags>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();
        private readonly IPedidoDeLimpeza _limpeza = Substitute.For<IPedidoDeLimpeza>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly LiberacaoDaFatiaEntity _lib;
        private readonly AplicacaoNoPainel _app = new(AppPublica, "Valuto", "VAL", "g/valuto", 10, "g/valuto/ws", [new ProjetoNoPainel(RepositorioFatia.Api, 20, "g/valuto/api", 71)]);

        public ExcluirFatiaAguardandoLimpezaE8bTests()
        {
            var pessoa = PessoaEntity.Criar("sub-9", "Beto", "b@x.com", T0);
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(pessoa, 3L);
            _acesso.ResolverIdAsync(AppPublica, Arg.Any<CancellationToken>()).Returns(AppId);
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.AprovadorNegocio]));
            _pessoas.ObterPorSubAsync("sub-9", Arg.Any<CancellationToken>()).Returns(pessoa);
            _usuario.Id.Returns("sub-9");
            _usuario.Nome.Returns("Beto");
            _opcoes.E8Ligada.Returns(true);
            _opcoes.E8bLigada.Returns(true);
            _controle.ExcluirAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            _lib = LiberacaoDaFatiaEntity.Criar(AppId, 20, "B3", false, T0);
            _lib.Excluir("sub-9", "Beto", Motivo, T0).IsSuccess.Should().BeTrue();
            // Liberação inexistente antes do commit (cai no ramo da E7b); depois, a linha excluída.
            _liberacoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(_lib);
            _apps.ListarVisiveisAsync("sub-9", Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(_ => new[] { _app });
            _painel.ObterAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>())
                .Returns(new ResultadoDoPainel("k", SituacaoDoPainel.Falha, [], null, false, new Erro("gitlab.indisponivel", "x", TipoErro.Failure)));
            _limpeza.PedirAsync(Arg.Any<DestinoDaLimpeza>(), "B3", Motivo, "Beto", Arg.Any<CancellationToken>()).Returns(Result<long>.Sucesso(55));
        }

        private Task<Result<FatiaExcluidaDto>> Excluir()
            => new ExcluirFatiaHandler(_autorizacao, _pessoas, _controle, _uow, _usuario, _acesso, _eventos, _liberacoes, NullLogger<ExcluirFatiaHandler>.Instance,
                    _opcoes, null, null, _limpeza, _auditoria, _apps, _painel)
                .Handle(new ExcluirFatiaCommand(AppPublica, "b3", Motivo), Ct);

        [Fact, DisplayName("5: depois do commit cria a issue, grava o número na Liberação, audita e devolve (com o link) na resposta")]
        public async Task CriaDepoisDoCommit()
        {
            var r = await Excluir();

            r.IsSuccess.Should().BeTrue();
            (r.Value.CodigoFatia, r.Value.Estado).Should().Be(("B3", "excluida"));
            r.Value.IssueDeLimpeza.Should().Be(new IssueDeLimpezaDto(55, "/g/valuto/ws/-/issues/55"));
            _lib.IssueDeLimpezaNumero.Should().Be(55);
            await _uow.Received(2).CommitAsync();
            _auditoria.Received(1).Registrar("LiberacaoDaFatia", _lib.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Verbo!.Contains("limpeza") && d.ObjetoCodigo == "B3" && d.Categoria == CategoriaAuditoria.Liberacao));
            Received.InOrder(() =>
            {
                _uow.CommitAsync();
                _limpeza.PedirAsync(Arg.Any<DestinoDaLimpeza>(), "B3", Motivo, "Beto", Arg.Any<CancellationToken>());
                _uow.CommitAsync();
            });
        }

        [Fact, DisplayName("5: GitLab falha ao criar: a exclusão fica, 200 com issueDeLimpeza nulo e o número não é gravado")]
        public async Task GitLabFalha()
        {
            _limpeza.PedirAsync(Arg.Any<DestinoDaLimpeza>(), "B3", Motivo, "Beto", Arg.Any<CancellationToken>())
                .Returns(Result<long>.Falha(new Erro("gitlab.indisponivel", "x", TipoErro.Failure)));

            var r = await Excluir();

            r.IsSuccess.Should().BeTrue();
            (r.Value.CodigoFatia, r.Value.Estado, r.Value.IssueDeLimpeza).Should().Be(("B3", "excluida", null));
            _lib.IssueDeLimpezaNumero.Should().BeNull();
            await _uow.Received(1).CommitAsync();
        }

        [Fact, DisplayName("5: Aplicação sem workspace: exclui e devolve issueDeLimpeza nulo, sem chamar o GitLab")]
        public async Task SemWorkspace()
        {
            _apps.ListarVisiveisAsync("sub-9", Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(_ => new[] { _app with { WorkspaceId = null, WorkspaceCaminho = null } });

            var r = await Excluir();

            r.IsSuccess.Should().BeTrue();
            r.Value.IssueDeLimpeza.Should().BeNull();
            await _limpeza.DidNotReceiveWithAnyArgs().PedirAsync(default!, default!, default!, default!, default);
        }

        [Fact, DisplayName("5: a issue foi criada mas gravar o número falhou: a exclusão e a issue ficam, 200 com o número")]
        public async Task GravarNumeroFalha()
        {
            var chamadas = 0;
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => ++chamadas == 2 ? throw new ConcorrenciaOtimistaException() : Task.FromResult(1));

            var r = await Excluir();

            r.IsSuccess.Should().BeTrue();
            r.Value.IssueDeLimpeza!.Numero.Should().Be(55);
            await _uow.Received(1).RollbackAsync();
        }

        [Fact, DisplayName("5: recusa da exclusão não pede issue nenhuma")]
        public async Task RecusaNaoPede()
        {
            _controle.ExcluirAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>())
                .Returns(Result.Falha(new Erro("exclusao.motivo-invalido", "x", TipoErro.Validation)));

            var r = await Excluir();

            r.IsSuccess.Should().BeFalse();
            await _limpeza.DidNotReceiveWithAnyArgs().PedirAsync(default!, default!, default!, default!, default);
        }

        [Fact, DisplayName("11: com E8b desligada a resposta é a da E7b: sem issue, sem chamar o GitLab")]
        public async Task E8bDesligada()
        {
            _opcoes.E8bLigada.Returns(false);

            var r = await Excluir();

            r.IsSuccess.Should().BeTrue();
            r.Value.IssueDeLimpeza.Should().BeNull();
            await _limpeza.DidNotReceiveWithAnyArgs().PedirAsync(default!, default!, default!, default!, default);
            await _uow.Received(1).CommitAsync();
        }
    }
}

using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Eventos;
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
    // E8.3 (critérios 2 e 3): depois do commit da exclusão da Pronta, a Esteira pede a issue de limpeza; falha do GitLab não desfaz a exclusão.
    [Trait("Fatia", "E8")]
    public class ExcluirFatiaLimpezaE8Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7;
        private const string Motivo = "Fatia substituída por outra abordagem";
        private static readonly Guid AppPublica = Guid.NewGuid();
        private static readonly DestinoDaLimpeza Destino = new("g/valuto", 10, "g/valuto/ws", ["Spec: x"]);

        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IControleDeFlags _controle = Substitute.For<IControleDeFlags>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IFatiaProntaParaExcluir _pronta = Substitute.For<IFatiaProntaParaExcluir>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();
        private readonly IFatiaExcluidaRepositorio _exclusoes = Substitute.For<IFatiaExcluidaRepositorio>();
        private readonly IPedidoDeLimpeza _limpeza = Substitute.For<IPedidoDeLimpeza>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly FatiaExcluidaEntity _linha;

        public ExcluirFatiaLimpezaE8Tests()
        {
            var pessoa = PessoaEntity.Criar("sub-9", "Beto", "b@x.com", T0);
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(pessoa, 3L);
            _acesso.ResolverIdAsync(AppPublica, Arg.Any<CancellationToken>()).Returns(AppId);
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.AprovadorNegocio]));
            _pessoas.ObterPorSubAsync("sub-9", Arg.Any<CancellationToken>()).Returns(pessoa);
            _usuario.Id.Returns("sub-9");
            _usuario.Nome.Returns("Beto");
            _opcoes.E8Ligada.Returns(true);
            _pronta.LerAsync(AppPublica, "B3", Arg.Any<CancellationToken>())
                .Returns(Result<FatiaProntaLida>.Sucesso(new FatiaProntaLida("B3", true, Destino)));
            _controle.ExcluirProntaAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>())
                .Returns(Result.Sucesso());
            _linha = FatiaExcluidaEntity.Excluir(AppId, "B3", true, "sub-9", "Beto", Motivo, T0).Value;
            _exclusoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(_linha);
            _limpeza.PedirAsync(Destino, "B3", Motivo, "Beto", Arg.Any<CancellationToken>()).Returns(Result<long>.Sucesso(55));
        }

        private Task<Result<FatiaExcluidaDto>> Excluir()
            => new ExcluirFatiaHandler(_autorizacao, _pessoas, _controle, _uow, _usuario, _acesso, _eventos, _liberacoes, NullLogger<ExcluirFatiaHandler>.Instance,
                    _opcoes, _pronta, _exclusoes, _limpeza, _auditoria)
                .Handle(new ExcluirFatiaCommand(AppPublica, "b3", Motivo), Ct);

        [Fact, DisplayName("2: depois do commit da exclusão cria a issue, grava o número na linha e o devolve (com o link) na resposta")]
        public async Task CriaDepoisDoCommit()
        {
            var r = await Excluir();

            r.IsSuccess.Should().BeTrue();
            r.Value.IssueDeLimpeza.Should().Be(new IssueDeLimpezaDto(55, "/g/valuto/ws/-/issues/55"));
            _linha.IssueDeLimpezaNumero.Should().Be(55);
            await _uow.Received(2).CommitAsync();
            _auditoria.Received(1).Registrar("FatiaExcluida", _linha.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.Verbo!.Contains("limpeza") && d.ObjetoCodigo == "B3" && d.Categoria == CategoriaAuditoria.Liberacao));
            Received.InOrder(() =>
            {
                _uow.CommitAsync();
                _limpeza.PedirAsync(Destino, "B3", Motivo, "Beto", Arg.Any<CancellationToken>());
                _uow.CommitAsync();
            });
        }

        [Fact, DisplayName("3: GitLab falha ao criar: a exclusão fica, 200 com issueDeLimpeza nulo e o número não é gravado")]
        public async Task GitLabFalha()
        {
            _limpeza.PedirAsync(Destino, "B3", Motivo, "Beto", Arg.Any<CancellationToken>())
                .Returns(Result<long>.Falha(new Erro("gitlab.indisponivel", "x", TipoErro.Failure)));

            var r = await Excluir();

            r.IsSuccess.Should().BeTrue();
            (r.Value.CodigoFatia, r.Value.Estado, r.Value.SemFlag, r.Value.IssueDeLimpeza).Should().Be(("B3", "excluida", true, null));
            _linha.IssueDeLimpezaNumero.Should().BeNull();
            await _uow.Received(1).CommitAsync();
        }

        [Fact, DisplayName("3: Aplicação sem destino para a issue (sem workspace): exclui e devolve issueDeLimpeza nulo, sem chamar o GitLab")]
        public async Task SemDestino()
        {
            _pronta.LerAsync(AppPublica, "B3", Arg.Any<CancellationToken>()).Returns(Result<FatiaProntaLida>.Sucesso(new FatiaProntaLida("B3", true)));

            var r = await Excluir();

            r.IsSuccess.Should().BeTrue();
            r.Value.IssueDeLimpeza.Should().BeNull();
            await _limpeza.DidNotReceiveWithAnyArgs().PedirAsync(default!, default!, default!, default!, default);
        }

        [Fact, DisplayName("3: a issue foi criada mas gravar o número falhou: a exclusão e a issue ficam, 200 com o número (o reenvio acharia a issue pelo título)")]
        public async Task GravarNumeroFalha()
        {
            var chamadas = 0;
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => ++chamadas == 2 ? throw new ConcorrenciaOtimistaException() : Task.FromResult(1));

            var r = await Excluir();

            r.IsSuccess.Should().BeTrue();
            r.Value.IssueDeLimpeza!.Numero.Should().Be(55);
            await _uow.Received(1).RollbackAsync();
        }

        [Fact, DisplayName("2: recusa da exclusão não pede issue nenhuma")]
        public async Task RecusaNaoPede()
        {
            _controle.ExcluirProntaAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>())
                .Returns(Result.Falha(new Erro("exclusao.motivo-invalido", "x", TipoErro.Validation)));

            var r = await Excluir();

            r.IsSuccess.Should().BeFalse();
            await _limpeza.DidNotReceiveWithAnyArgs().PedirAsync(default!, default!, default!, default!, default);
        }
    }
}

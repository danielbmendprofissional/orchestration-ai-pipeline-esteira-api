using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Excecoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using NSubstitute;
using static Esteira.Application.Tests.Excecoes.CenarioDeExcecao;

namespace Esteira.Application.Tests.Excecoes
{
    // E2b.3, critério 13: consultas por grupo, escopo por papel, contagens e detalhe com 404 uniforme.
    [Trait("Fatia", "E2b")]
    public class ConsultarExcecoesTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly CenarioDeExcecao _c = new("sub-bia", "Bia", false, PapelAplicacao.Membro);

        private ConsultarExcecoesHandler Handler() => new(_c.Query, _c.Autorizacao, _c.Usuario, _c.Relogio);

        private static PaginaDto<ExcecaoDto> Pagina(params ExcecaoDto[] itens)
            => new() { Itens = itens, Pagina = 1, TamanhoPagina = 20, Total = itens.Length };

        [Fact, DisplayName("Listar passa quem pergunta (sub e MOR), o grupo, o filtro e o dia de hoje (UTC) à consulta")]
        public async Task ListaComEscopoDoUsuario()
        {
            var aplicacao = Guid.NewGuid();
            var paginacao = new PaginacaoDto { Pagina = 1, TamanhoPagina = 20 };
            _c.Query.ListarAsync(paginacao, Arg.Any<FiltroDeExcecoes>(), "sub-bia", false, Hoje, Arg.Any<CancellationToken>())
                .Returns(Result<PaginaDto<ExcecaoDto>>.Sucesso(Pagina(new ExcecaoDto { Id = Guid.NewGuid() })));

            var r = await Handler().Handle(new ListarExcecoesQuery(paginacao, "vencendo", aplicacao, "sql"), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Itens.Should().HaveCount(1);
            await _c.Query.Received(1).ListarAsync(paginacao, new FiltroDeExcecoes("vencendo", aplicacao, "sql"), "sub-bia", false, Hoje, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("Sem grupo informado o padrão é todas")]
        public async Task GrupoPadrao()
        {
            var paginacao = new PaginacaoDto { Pagina = 1, TamanhoPagina = 20 };
            _c.Query.ListarAsync(default!, default!, default!, default, default, default).ReturnsForAnyArgs(Result<PaginaDto<ExcecaoDto>>.Sucesso(Pagina()));

            await Handler().Handle(new ListarExcecoesQuery(paginacao, null, null, null), Ct);

            await _c.Query.Received(1).ListarAsync(paginacao, new FiltroDeExcecoes("todas", null, null), "sub-bia", false, Hoje, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("MOR lista como MOR (todas as Aplicações)")]
        public async Task MorLista()
        {
            _c.Entrar("sub-mor", "Mor", true);
            _c.Query.ListarAsync(default!, default!, default!, default, default, default).ReturnsForAnyArgs(Result<PaginaDto<ExcecaoDto>>.Sucesso(Pagina()));

            await Handler().Handle(new ListarExcecoesQuery(new PaginacaoDto { Pagina = 1, TamanhoPagina = 20 }, "ativas", null, null), Ct);

            await _c.Query.Received(1).ListarAsync(Arg.Any<PaginacaoDto>(), Arg.Any<FiltroDeExcecoes>(), "sub-mor", true, Hoje, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("Grupo desconhecido: 400 excecao.grupo-invalido, sem consultar")]
        public async Task GrupoInvalido()
        {
            var r = await Handler().Handle(new ListarExcecoesQuery(new PaginacaoDto { Pagina = 1, TamanhoPagina = 20 }, "abertas", null, null), Ct);
            var c = await Handler().Handle(new ContarExcecoesQuery("abertas", null, null), Ct);

            r.Errors[0].Code.Should().Be("excecao.grupo-invalido");
            r.Errors[0].Type.Should().Be(TipoErro.Validation);
            c.Errors[0].Code.Should().Be("excecao.grupo-invalido");
            await _c.Query.DidNotReceiveWithAnyArgs().ListarAsync(default!, default!, default!, default, default, default);
        }

        [Fact, DisplayName("Contagens por aba para a pessoa (escopo por papel) com o filtro de Aplicação e a busca")]
        public async Task Contagens()
        {
            var aplicacao = Guid.NewGuid();
            _c.Query.ContarAsync(new FiltroDeExcecoes("todas", aplicacao, "x"), "sub-bia", false, Hoje, Arg.Any<CancellationToken>())
                .Returns(new ContagensDeExcecaoDto(1, 2, 3, 4, 5, 15));

            var r = await Handler().Handle(new ContarExcecoesQuery(null, aplicacao, "x"), Ct);

            r.Value.Should().Be(new ContagensDeExcecaoDto(1, 2, 3, 4, 5, 15));
        }

        [Fact, DisplayName("Detalhe com papel na Aplicação do registro devolve a Exceção")]
        public async Task Detalhe()
        {
            var id = Guid.NewGuid();
            _c.Query.AplicacaoDaExcecaoAsync(id, Arg.Any<CancellationToken>()).Returns(AplicacaoId);
            _c.Query.ObterAsync(id, Hoje, Arg.Any<CancellationToken>()).Returns(new ExcecaoDetalheDto { Id = id, Estado = "ativa" });

            var r = await Handler().Handle(new ObterExcecaoQuery(id), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Id.Should().Be(id);
        }

        [Fact, DisplayName("Detalhe inexistente e sem acesso respondem o mesmo 404 excecao.nao-encontrada")]
        public async Task DetalheUniforme()
        {
            var deOutraAplicacao = Guid.NewGuid();
            _c.Query.AplicacaoDaExcecaoAsync(deOutraAplicacao, Arg.Any<CancellationToken>()).Returns(99L);
            _c.Autorizacao.ObterAcessoAsync(99, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, []));

            var semAcesso = await Handler().Handle(new ObterExcecaoQuery(deOutraAplicacao), Ct);
            var inexistente = await Handler().Handle(new ObterExcecaoQuery(Guid.NewGuid()), Ct);

            foreach (var r in new[] { semAcesso, inexistente })
            {
                r.IsSuccess.Should().BeFalse();
                r.Errors[0].Code.Should().Be("excecao.nao-encontrada");
                r.Errors[0].Type.Should().Be(TipoErro.NotFound);
            }
            await _c.Query.DidNotReceiveWithAnyArgs().ObterAsync(default, default, default);
        }
    }

    // E2b.3: /permissoes ganha as três permissões de Exceção, pelas MESMAS regras das rotas (AcessoAplicacao.Pode).
    [Trait("Fatia", "E2b")]
    public class PermissoesDeExcecaoTests
    {
        private const long AplicacaoId = 7;

        private static async Task<PermissoesAplicacao> PermissoesAsync(bool mor, params PapelAplicacao[] papeis)
        {
            var usuario = Substitute.For<IUsuarioAtual>();
            usuario.Id.Returns("sub-1");
            usuario.EhMor.Returns(mor);
            var query = Substitute.For<IAcessoAplicacaoQuery>();
            query.PapeisAsync(AplicacaoId, "sub-1", Arg.Any<CancellationToken>()).Returns(papeis);
            return (await new AutorizacaoAplicacao(usuario, query).PermissoesAsync(AplicacaoId)).Value;
        }

        [Theory, DisplayName("Pedir = qualquer papel; decidir = Aprovador técnico; lote = Publicador")]
        [InlineData(PapelAplicacao.Analista, true, false, false)]
        [InlineData(PapelAplicacao.Membro, true, false, false)]
        [InlineData(PapelAplicacao.AprovadorTecnico, true, true, false)]
        [InlineData(PapelAplicacao.AprovadorNegocio, true, false, false)]
        [InlineData(PapelAplicacao.Publicador, true, false, true)]
        public async Task PorPapel(PapelAplicacao papel, bool pedir, bool decidir, bool lote)
        {
            var p = await PermissoesAsync(false, papel);

            p.PodePedirExcecao.Should().Be(pedir);
            p.PodeDecidirExcecao.Should().Be(decidir);
            p.PodeAceitarExcecaoEmLote.Should().Be(lote);
        }

        [Fact, DisplayName("MOR pode pedir, decidir e aceitar em lote, mesmo sem papel")]
        public async Task Mor()
        {
            var p = await PermissoesAsync(true);

            (p.PodePedirExcecao, p.PodeDecidirExcecao, p.PodeAceitarExcecaoEmLote).Should().Be((true, true, true));
        }
    }
}

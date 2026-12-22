using AwesomeAssertions;
using Esteira.Application.Aguardando;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using NSubstitute;

namespace Esteira.Application.Tests.Aguardando
{
    // E3b.2, critérios 1, 2, 3, 4, 5 e 7: a montagem da caixa (seções, papéis, MOR, quem abriu/pediu, ordem).
    [Trait("Fatia", "E3b")]
    public class CaixaDeAguardandoE3bTests
    {
        private static readonly DateTime Agora = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        private static readonly Guid AppA = Guid.NewGuid(), AppB = Guid.NewGuid();

        private static AplicacaoNoPainel App(Guid id) => new(id, "App", "AP", "g", 1, "g/ws", []);

        private sealed class RelogioFixo(DateTimeOffset agora) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => agora;
        }

        private sealed class Cenario
        {
            public readonly Dictionary<Guid, PapelAplicacao[]> Papeis = new();
            public readonly List<CandidatoDeItem> Candidatos = [];
            public readonly List<Guid> Visiveis = [AppA, AppB];

            public MontadorDaCaixa Montador()
            {
                var apps = Substitute.For<IPainelAplicacaoQuery>();
                apps.ListarVisiveisAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                    .Returns(_ => Visiveis.Select(App).ToList());

                var acesso = Substitute.For<IAcessoAplicacaoQuery>();
                acesso.ResolverIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ci => (long?)Math.Abs(ci.Arg<Guid>().GetHashCode()) + 1);
                acesso.PapeisAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(ci =>
                {
                    var id = ci.Arg<long>();
                    var app = Papeis.Keys.FirstOrDefault(k => Math.Abs(k.GetHashCode()) + 1 == id);
                    return (IReadOnlyList<PapelAplicacao>)(app == Guid.Empty ? [] : Papeis[app]);
                });

                var fonte = Substitute.For<IFonteDeItens>();
                fonte.ListarAsync(Arg.Any<ContextoDaCaixa>(), Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<CandidatoDeItem>)Candidatos);

                return new MontadorDaCaixa(apps, acesso, [fonte], new RelogioFixo(new DateTimeOffset(Agora)));
            }
        }

        private static CandidatoDeItem Qa(Guid app, DateTime desde, string? autor = null, SecaoDaCaixa secao = SecaoDaCaixa.Decisoes, string entrega = "e1")
            => new(secao, "aprovar-etapa", entrega, "qa", app, "Aprovar QA", "Entrega X", "contexto", ["ev"], desde,
                PapelAplicacao.AprovadorTecnico, OperacaoAplicacao.AprovarEtapa, ["aprovar", "reprovar"], autor);

        private static Task<IReadOnlyList<ItemDaCaixaDto>> Montar(Cenario c, string sub = "sub-1", bool mor = false, Guid? app = null)
            => c.Montador().MontarAsync(sub, mor, app, CancellationToken.None);

        [Fact]
        public async Task Criterio1_devolve_so_as_aplicacoes_com_papel_e_o_mor_de_todas()
        {
            var c = new Cenario();
            c.Papeis[AppA] = [PapelAplicacao.AprovadorTecnico];
            c.Candidatos.AddRange([Qa(AppA, Agora.AddHours(-1), entrega: "a"), Qa(AppB, Agora.AddHours(-1), entrega: "b")]);

            (await Montar(c)).Select(i => i.Id).Should().Equal("aprovar-etapa:a:qa");
            (await Montar(c, mor: true)).Select(i => i.Id).Should().BeEquivalentTo("aprovar-etapa:a:qa", "aprovar-etapa:b:qa");
        }

        [Fact]
        public async Task Criterio1_ordena_por_secao_e_depois_do_mais_antigo()
        {
            var c = new Cenario();
            c.Papeis[AppA] = [PapelAplicacao.AprovadorTecnico];
            c.Candidatos.AddRange([
                Qa(AppA, Agora.AddHours(-1), entrega: "nova"),
                Qa(AppA, Agora.AddDays(-3), entrega: "acompanhar", secao: SecaoDaCaixa.ParaAcompanhar),
                Qa(AppA, Agora.AddHours(-5), entrega: "velha"),
                Qa(AppA, Agora.AddHours(-2), entrega: "corrigir", secao: SecaoDaCaixa.ParaCorrigir)]);

            (await Montar(c)).Select(i => i.Id).Should().Equal(
                "aprovar-etapa:velha:qa", "aprovar-etapa:nova:qa", "aprovar-etapa:corrigir:qa", "aprovar-etapa:acompanhar:qa");
        }

        [Fact]
        public async Task Criterio1_o_filtro_de_aplicacao_so_restringe()
        {
            var c = new Cenario();
            c.Papeis[AppA] = [PapelAplicacao.AprovadorTecnico];
            c.Papeis[AppB] = [PapelAplicacao.AprovadorTecnico];
            c.Candidatos.AddRange([Qa(AppA, Agora.AddHours(-1), entrega: "a"), Qa(AppB, Agora.AddHours(-1), entrega: "b")]);

            (await Montar(c, app: AppB)).Select(i => i.Id).Should().Equal("aprovar-etapa:b:qa");
        }

        [Fact]
        public async Task Criterio2_qa_e_hml_so_para_aprovador_tecnico_e_mor()
        {
            var c = new Cenario();
            c.Papeis[AppA] = [PapelAplicacao.Publicador, PapelAplicacao.Membro, PapelAplicacao.AprovadorNegocio];
            c.Candidatos.Add(Qa(AppA, Agora.AddHours(-1)));

            (await Montar(c)).Should().BeEmpty();

            c.Papeis[AppA] = [PapelAplicacao.AprovadorTecnico];
            (await Montar(c)).Should().ContainSingle();

            c.Papeis[AppA] = [];
            (await Montar(c, mor: true)).Should().ContainSingle();
        }

        [Fact]
        public async Task Criterio3_producao_so_para_publicador_e_mor()
        {
            var c = new Cenario();
            c.Candidatos.Add(new CandidatoDeItem(SecaoDaCaixa.Decisoes, "confirmar-producao", "e1", "prd", AppA, "Confirmar produção", "E", "c", [],
                Agora.AddHours(-1), PapelAplicacao.Publicador, OperacaoAplicacao.ConfirmarProducao, ["confirmar"], null));

            c.Papeis[AppA] = [PapelAplicacao.AprovadorTecnico];
            (await Montar(c)).Should().BeEmpty();

            c.Papeis[AppA] = [PapelAplicacao.Publicador];
            var itens = await Montar(c);
            itens.Should().ContainSingle().Which.Papel.Should().Be("publicador");

            c.Papeis[AppA] = [];
            (await Montar(c, mor: true)).Should().ContainSingle();
        }

        [Fact]
        public async Task Criterio4_liberar_fatias_so_para_aprovador_de_negocio_e_mor()
        {
            var c = new Cenario();
            c.Candidatos.Add(new CandidatoDeItem(SecaoDaCaixa.Decisoes, "liberar-fatias", "e1", null, AppA, "Liberar Fatias", "E", "c", [],
                Agora.AddHours(-1), PapelAplicacao.AprovadorNegocio, OperacaoAplicacao.LiberarFatia, ["liberar"], null));

            c.Papeis[AppA] = [PapelAplicacao.AprovadorTecnico, PapelAplicacao.Publicador];
            (await Montar(c)).Should().BeEmpty();

            c.Papeis[AppA] = [PapelAplicacao.AprovadorNegocio];
            (await Montar(c)).Should().ContainSingle().Which.Id.Should().Be("liberar-fatias:e1");

            (await Montar(new Cenario { Candidatos = { c.Candidatos[0] } }, mor: true)).Should().ContainSingle();
        }

        [Fact]
        public async Task Criterio5_mr_de_fatia_e_excecao_so_para_aprovador_tecnico_e_mor()
        {
            var c = new Cenario();
            c.Candidatos.AddRange([
                new CandidatoDeItem(SecaoDaCaixa.Decisoes, "aprovar-fatia", "app:B2", null, AppA, "Aprovar Fatia B2", "B2", "c", [],
                    Agora.AddHours(-1), PapelAplicacao.AprovadorTecnico, OperacaoAplicacao.DecidirFatia, ["aprovar", "reprovar"], null),
                new CandidatoDeItem(SecaoDaCaixa.Decisoes, "aprovar-excecao", "x1", null, AppA, "Aprovar Exceção", "EXC", "c", [],
                    Agora.AddHours(-2), PapelAplicacao.AprovadorTecnico, OperacaoAplicacao.DecidirExcecao, ["aprovar", "reprovar"], null)]);

            c.Papeis[AppA] = [PapelAplicacao.Membro, PapelAplicacao.Publicador];
            (await Montar(c)).Should().BeEmpty();

            c.Papeis[AppA] = [PapelAplicacao.AprovadorTecnico];
            (await Montar(c)).Select(i => i.Tipo).Should().Equal("aprovar-excecao", "aprovar-fatia");

            c.Papeis[AppA] = [];
            (await Montar(c, mor: true)).Should().HaveCount(2);
        }

        [Fact]
        public async Task Criterio7_quem_abriu_ou_pediu_nao_ve_a_propria_decisao()
        {
            var c = new Cenario();
            c.Papeis[AppA] = [PapelAplicacao.AprovadorTecnico];
            c.Candidatos.Add(Qa(AppA, Agora.AddHours(-1), autor: "sub-1"));

            (await Montar(c, sub: "sub-1")).Should().BeEmpty();
            (await Montar(c, sub: "sub-2")).Should().ContainSingle().Which.Aviso.Should().BeNull();
        }

        [Fact]
        public async Task Criterio7_o_mor_que_abriu_ve_com_aviso_de_autoaprovacao()
        {
            var c = new Cenario();
            c.Candidatos.Add(Qa(AppA, Agora.AddHours(-1), autor: "sub-mor"));

            var item = (await Montar(c, sub: "sub-mor", mor: true)).Should().ContainSingle().Subject;

            item.Aviso.Should().NotBeNullOrWhiteSpace();
            item.Aviso!.ToLowerInvariant().Should().Contain("autoaprova");
        }

        [Fact]
        public async Task Criterio7_a_regra_propria_do_candidato_vale_no_lugar_da_padrao()
        {
            var c = new Cenario();
            c.Papeis[AppA] = [PapelAplicacao.AprovadorTecnico];
            var qa = Qa(AppA, Agora.AddHours(-1), autor: "sub-1") with { Regra = (_, _) => new VereditoDoLeitor(true, true) };
            c.Candidatos.Add(qa);

            (await Montar(c, sub: "sub-1")).Should().ContainSingle().Which.Aviso.Should().NotBeNull();

            c.Candidatos[0] = qa with { Regra = (_, _) => new VereditoDoLeitor(false, false) };
            (await Montar(c, sub: "sub-1", mor: true)).Should().BeEmpty();
        }

        [Fact]
        public async Task Item_traz_o_contrato_completo()
        {
            var c = new Cenario();
            c.Papeis[AppA] = [PapelAplicacao.AprovadorTecnico];
            c.Candidatos.Add(Qa(AppA, Agora.AddMinutes(-90)));

            var item = (await Montar(c)).Should().ContainSingle().Subject;

            item.Id.Should().Be("aprovar-etapa:e1:qa");
            item.Secao.Should().Be("decisoes");
            item.Tipo.Should().Be("aprovar-etapa");
            item.Titulo.Should().Be("Aprovar QA");
            item.Referencia.Should().Be("Entrega X");
            item.Evidencias.Should().Equal("ev");
            item.Aplicacao.Id.Should().Be(AppA);
            item.Papel.Should().Be("aprovador-tecnico");
            item.HaMinutos.Should().Be(90);
            item.Link.Should().Be("/aguardando#item=aprovar-etapa:e1:qa");
            item.Acoes.Should().Equal("aprovar", "reprovar");
        }

        [Fact]
        public async Task Listagem_pagina_a_caixa_e_devolve_o_total()
        {
            var c = new Cenario();
            c.Papeis[AppA] = [PapelAplicacao.AprovadorTecnico];
            for (var i = 0; i < 5; i++)
                c.Candidatos.Add(Qa(AppA, Agora.AddHours(-10 + i), entrega: $"e{i}"));
            var usuario = Substitute.For<IUsuarioAtual>();
            usuario.Id.Returns("sub-1");
            var handler = new ListarAguardandoHandler(c.Montador(), usuario);

            var r = await handler.Handle(new ListarAguardandoQuery(new PaginacaoDto { Pagina = 2, TamanhoPagina = 2 }, null), CancellationToken.None);

            r.IsSuccess.Should().BeTrue();
            r.Value.Total.Should().Be(5);
            r.Value.Itens.Select(i => i.Id).Should().Equal("aprovar-etapa:e2:qa", "aprovar-etapa:e3:qa");
        }

        [Fact]
        public async Task Criterio5_fonte_de_mr_em_revisao_lista_so_as_fatias_em_revisao()
        {
            var painel = Substitute.For<IPainelDeFatias>();
            FatiaLida Fatia(string codigo, EstadoDaFatia estado) => new(codigo, $"Título {codigo}", "x", true, [RepositorioFatia.Api], null, true, null, null,
                new ResultadoDeEstado(estado, "CI verde, aguardando você", false, false), false);
            painel.ObterAsync(Arg.Any<IReadOnlyList<AplicacaoDoPainel>>(), Arg.Any<CancellationToken>()).Returns(ci => (IReadOnlyList<ResultadoDoPainel>)
            [
                new ResultadoDoPainel(AppA.ToString(), SituacaoDoPainel.Ok, [Fatia("B2", EstadoDaFatia.EmRevisao), Fatia("B3", EstadoDaFatia.EmExecucao)], Agora.AddHours(-1), false, null),
                new ResultadoDoPainel(AppB.ToString(), SituacaoDoPainel.Falha, [], null, false, null)
            ]);
            var fonte = new FonteDeFatiaEmRevisao(painel);

            var itens = await fonte.ListarAsync(new ContextoDaCaixa([App(AppA), App(AppB)], "sub-1", false), CancellationToken.None);

            var item = itens.Should().ContainSingle().Subject;
            item.Tipo.Should().Be("aprovar-fatia");
            item.Id.Should().Be($"aprovar-fatia:{AppA}:B2");
            item.Operacao.Should().Be(OperacaoAplicacao.DecidirFatia);
            item.Papel.Should().Be(PapelAplicacao.AprovadorTecnico);
            item.Referencia.Should().Be("B2");
        }
    }
}

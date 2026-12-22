using AwesomeAssertions;
using Esteira.Application.Aguardando;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Hotfixes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Domain.Entregas;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Cache;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using MediatR;
using NSubstitute;

namespace Esteira.Application.Tests.Aguardando
{
    // E3b.3, critérios 6, 10 e a contagem: o item "Hotfix pronto para abrir a Entrega", o pedido que espera outra pessoa e o contador.
    [Trait("Fatia", "E3b")]
    public class FontesDaCaixaE3bTests
    {
        private static readonly DateTime Agora = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        private static readonly Guid App = Guid.NewGuid();

        private sealed class RelogioFixo : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(Agora);
        }

        // Cache de teste: guarda o que a regra mandar e conta quantas vezes a fábrica rodou.
        private sealed class CacheDeTeste : ICacheService
        {
            private readonly Dictionary<string, object?> _itens = [];

            public async Task<T> ObterOuCriarAsync<T>(string chave, Func<Task<T>> fabrica, TimeSpan duracao, Func<T, bool>? deveGuardar = null)
            {
                if (_itens.TryGetValue(chave, out var v))
                    return (T)v!;
                var novo = await fabrica();
                if (deveGuardar?.Invoke(novo) ?? true)
                    _itens[chave] = novo;
                return novo;
            }

            public void Remover(string chave) => _itens.Remove(chave);

            public void RemoverPorPrefixo(string prefixo) { }
        }

        private static HotfixNaListaDto Hotfix(long issue, string estado, Guid? entrega = null)
            => new(new IdNomeDto(App, "App"), issue, $"Motivo {issue}", null, null, null, null, null, estado,
                new MrDaListaDeHotfixDto("api", 9, "Corrige", "merged", "hotfix/x", null, "success"), entrega,
                new PermissoesDoHotfixDto(false, false, false, false, false));

        private static PedidoDaLista Pedido(long issue, string pediu, Guid? entrega = null)
            => new(App, issue, $"Motivo {issue}", ExecutorDoHotfix.Humano, pediu, "Ana", Agora.AddHours(-3), Guid.NewGuid(), "P", "g/p", 7, Stack.Dotnet, entrega);

        private sealed class Cenario
        {
            public readonly List<HotfixNaListaDto> Lidos = [];
            public readonly List<PedidoDaLista> Pedidos = [];
            public readonly List<AvisoDaListaDeHotfixDto> Avisos = [];
            public readonly List<CandidatoDeItem> Outros = [];
            public readonly Dictionary<Guid, PapelAplicacao[]> Papeis = new() { [App] = [PapelAplicacao.Membro] };
            public bool GitLabLanca;
            public int Leituras;
            public readonly ISender Mediator = Substitute.For<ISender>();

            public Cenario()
            {
                Mediator.Send(Arg.Any<ListarHotfixesQuery>(), Arg.Any<CancellationToken>()).Returns(_ =>
                {
                    Leituras++;
                    if (GitLabLanca)
                        throw new InvalidOperationException("gitlab fora");
                    return Task.FromResult(Result<ListaDeHotfixesDto>.Sucesso(new ListaDeHotfixesDto([.. Lidos], [.. Avisos])));
                });
            }

            public FonteDeHotfixPronto Fonte(ICacheService? cache = null)
            {
                var pedidos = Substitute.For<IPedidosDeHotfixQuery>();
                pedidos.ListarAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<PedidoDaLista>)Pedidos);
                return new FonteDeHotfixPronto(Mediator, pedidos, cache ?? new CacheDeTeste(), new RelogioFixo());
            }

            public MontadorDaCaixa Montador(ICacheService? cache = null)
            {
                var apps = Substitute.For<IPainelAplicacaoQuery>();
                apps.ListarVisiveisAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                    .Returns(_ => (IReadOnlyList<AplicacaoNoPainel>)[new AplicacaoNoPainel(App, "App", "AP", "g", 1, "g/ws", [])]);
                var acesso = Substitute.For<IAcessoAplicacaoQuery>();
                acesso.ResolverIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(1L);
                acesso.PapeisAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<PapelAplicacao>)Papeis[App]);
                var outra = Substitute.For<IFonteDeItens>();
                outra.ListarAsync(Arg.Any<ContextoDaCaixa>(), Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<CandidatoDeItem>)Outros);
                return new MontadorDaCaixa(apps, acesso, [outra, Fonte(cache)], new RelogioFixo());
            }
        }

        private static CandidatoDeItem Qa()
            => new(SecaoDaCaixa.Decisoes, "aprovar-etapa", "e1", "qa", App, "Aprovar QA", "Entrega X", "ctx", [], Agora.AddHours(-1),
                PapelAplicacao.Membro, OperacaoAplicacao.Ver, ["aprovar"], null);

        private static Task<IReadOnlyList<ItemDaCaixaDto>> Montar(Cenario c, string sub = "sub-1", bool mor = false)
            => c.Montador().MontarAsync(sub, mor, null, CancellationToken.None);

        [Fact]
        public async Task Criterio6_hotfix_pronto_sem_Entrega_aparece_a_quem_pode_abrir_Entrega()
        {
            var c = new Cenario();
            c.Lidos.Add(Hotfix(41, "pronto-para-entrega"));
            c.Pedidos.Add(Pedido(41, "sub-outro"));

            var item = (await Montar(c)).Single();

            item.Id.Should().Be($"hotfix-pronto:{App}:41");
            item.Secao.Should().Be("decisoes");
            item.Titulo.Should().Be("Hotfix pronto para abrir a Entrega");
            item.Referencia.Should().Be("#41");
            item.Papel.Should().Be("membro");
            item.Acoes.Should().Equal("abrir-entrega");
            item.Link.Should().Be($"/aguardando#item=hotfix-pronto:{App}:41");

            c.Papeis[App] = [PapelAplicacao.Analista];
            (await Montar(c)).Should().BeEmpty();
            c.Papeis[App] = [];
            (await Montar(c, mor: true)).Should().ContainSingle();
        }

        [Fact]
        public async Task Criterio6_hotfix_que_ja_tem_Entrega_ou_nao_esta_pronto_nao_aparece()
        {
            var c = new Cenario();
            c.Lidos.AddRange([Hotfix(41, "pronto-para-entrega", Guid.NewGuid()), Hotfix(42, "mr-aberta"), Hotfix(43, "aguardando-a-correcao")]);
            c.Pedidos.AddRange([Pedido(41, "sub-outro", Guid.NewGuid()), Pedido(42, "sub-outro"), Pedido(43, "sub-outro")]);

            (await Montar(c)).Should().BeEmpty();
        }

        [Fact]
        public async Task Criterio6_Entrega_aberta_depois_de_lido_o_cache_some_com_o_item()
        {
            var c = new Cenario();
            c.Lidos.Add(Hotfix(41, "pronto-para-entrega"));
            c.Pedidos.Add(Pedido(41, "sub-outro"));
            var cache = new CacheDeTeste();
            var montador = c.Montador(cache);
            (await montador.MontarAsync("sub-1", false, null)).Should().ContainSingle();

            c.Pedidos[0] = Pedido(41, "sub-outro", Guid.NewGuid());

            (await montador.MontarAsync("sub-1", false, null)).Should().BeEmpty();
            c.Leituras.Should().Be(1);
        }

        [Fact]
        public async Task Criterio7_quem_pediu_o_hotfix_nao_o_ve_e_o_MOR_que_pediu_ve_com_aviso()
        {
            var c = new Cenario();
            c.Lidos.Add(Hotfix(41, "pronto-para-entrega"));
            c.Pedidos.Add(Pedido(41, "sub-1"));

            (await Montar(c, "sub-1")).Should().BeEmpty();

            var mor = (await Montar(c, "sub-1", mor: true)).Single();
            mor.Aviso.Should().Be(MontadorDaCaixa.AvisoDeAutoaprovacao);
        }

        [Fact]
        public async Task Criterio10_GitLab_que_lanca_tira_so_o_item_de_hotfix_e_o_resto_da_caixa_vem()
        {
            var c = new Cenario { GitLabLanca = true };
            c.Outros.Add(Qa());

            (await Montar(c)).Select(i => i.Id).Should().Equal("aprovar-etapa:e1:qa");
        }

        [Fact]
        public async Task Criterio10_aviso_do_GitLab_na_lista_tira_o_item_e_nao_vai_para_o_cache()
        {
            var c = new Cenario();
            c.Lidos.Add(Hotfix(41, "pronto-para-entrega"));
            c.Pedidos.Add(Pedido(41, "sub-outro"));
            c.Avisos.Add(new AvisoDaListaDeHotfixDto(new IdNomeDto(App, "App"), "gitlab.indisponivel", "fora"));
            c.Outros.Add(Qa());
            var cache = new CacheDeTeste();
            var montador = c.Montador(cache);

            (await montador.MontarAsync("sub-1", false, null)).Select(i => i.Tipo).Should().Equal("aprovar-etapa");

            c.Avisos.Clear();
            (await montador.MontarAsync("sub-1", false, null)).Select(i => i.Tipo).Should().Contain("hotfix-pronto");
            c.Leituras.Should().Be(2);
        }

        [Fact]
        public async Task Criterio10_o_GitLab_e_lido_uma_vez_por_Aplicacao_mesmo_para_pessoas_diferentes()
        {
            var c = new Cenario();
            c.Lidos.Add(Hotfix(41, "pronto-para-entrega"));
            c.Pedidos.Add(Pedido(41, "sub-outro"));
            var montador = c.Montador(new CacheDeTeste());

            await montador.MontarAsync("sub-1", false, null);
            await montador.MontarAsync("sub-2", false, null);

            c.Leituras.Should().Be(1);
        }

        [Fact]
        public async Task Criterio9_pedido_da_propria_pessoa_com_MR_aberta_aparece_em_Para_acompanhar_so_a_ela()
        {
            var c = new Cenario();
            c.Lidos.Add(Hotfix(42, "mr-aberta"));
            c.Pedidos.Add(Pedido(42, "sub-1"));

            var item = (await Montar(c, "sub-1")).Single();
            item.Secao.Should().Be("para-acompanhar");
            item.Id.Should().Be($"pedido-hotfix:{App}:42");

            (await Montar(c, "sub-2")).Should().BeEmpty();
        }

        [Fact]
        public async Task Contagem_devolve_total_e_so_as_decisoes()
        {
            var c = new Cenario();
            c.Lidos.AddRange([Hotfix(41, "pronto-para-entrega"), Hotfix(42, "mr-aberta")]);
            c.Pedidos.AddRange([Pedido(41, "sub-outro"), Pedido(42, "sub-1")]);
            c.Outros.Add(Qa());
            var usuario = Substitute.For<IUsuarioAtual>();
            usuario.Id.Returns("sub-1");

            var r = await new ContarAguardandoHandler(c.Montador(), usuario).Handle(new ContarAguardandoQuery(), CancellationToken.None);

            r.IsSuccess.Should().BeTrue();
            r.Value.Total.Should().Be(3);
            r.Value.Decisoes.Should().Be(2);
        }
    }
}

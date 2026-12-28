using AwesomeAssertions;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using NSubstitute;

namespace Esteira.Application.Tests.Fatias
{
    // E1a.1, critério 3: o Painel expõe `flag`, `dependeDe[]` e `entregaId?`; a aba prontas não lista Fatia com `entregaId`.
    [Trait("Fatia", "E1a")]
    public class PainelAmpliadoE1aTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTimeOffset Agora = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IEntregasDasFatiasQuery _entregas = Substitute.For<IEntregasDasFatiasQuery>();
        private readonly AplicacaoNoPainel _app = new(
            Guid.NewGuid(), "Alfa", "ALF", "g/alfa", 10, "g/alfa/alfa-workspace",
            [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/alfa/alfa-api")]);
        private readonly Guid _entrega = Guid.NewGuid();

        public PainelAmpliadoE1aTests()
        {
            _usuario.Id.Returns("sub-1");
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns([_app]);
            _painel.ObterAsync(Arg.Any<IReadOnlyList<AplicacaoDoPainel>>(), Arg.Any<CancellationToken>()).Returns(ci =>
                (IReadOnlyList<ResultadoDoPainel>)
                [
                    new ResultadoDoPainel(_app.Id.ToString(), SituacaoDoPainel.Ok,
                    [
                        Fatia("V6", flag: true, dependeDe: ["B2", "E7b"]),
                        Fatia("V7", flag: false),
                        Fatia("V8"),
                    ], Agora, false, null),
                ]);
            _entregas.ListarAsync(_app.Id, Arg.Any<CancellationToken>())
                .Returns(new Dictionary<string, Guid> { ["V8"] = _entrega });
        }

        private static FatiaLida Fatia(string codigo, bool flag = true, IReadOnlyList<string>? dependeDe = null) => new(
            codigo, $"Título {codigo}", "—", true, [RepositorioFatia.Api], "baixo", true, $"specs/{codigo}.md", 7,
            new ResultadoDeEstado(EstadoDaFatia.ProntaParaEntrega, null, false, false), false, null, flag, dependeDe);

        private sealed class Opcoes(bool e1a) : Esteira.Application.Entregas.IOpcoesDaEntrega
        {
            public bool E1bLigada => false;
            public bool E1aLigada => e1a;
        }

        [Fact]
        public async Task Com_Features_E1a_desligada_o_painel_nao_consulta_as_entregas_nem_esconde_da_aba_prontas()
        {
            var r = await Listar("prontas", e1a: false);

            r.Value.Itens.Select(i => i.Codigo).Should().BeEquivalentTo(["V6", "V7", "V8"]);
            r.Value.Itens.Should().OnlyContain(i => i.EntregaId == null);
            await _entregas.DidNotReceiveWithAnyArgs().ListarAsync(default, default);
        }

        private Task<Result<PainelListaDto>> Listar(string aba, bool e1a = true) =>
            new ListarFatiasHandler(_apps, _painel, _usuario, null, null, _entregas, new Opcoes(e1a))
                .Handle(new ListarFatiasQuery(new PaginacaoDto { TamanhoPagina = 100 }, aba, null, null, null), Ct);

        [Fact]
        public async Task A_linha_do_painel_traz_flag_e_depende_de_da_spec_e_do_mapa()
        {
            var r = await Listar("todas");

            var v6 = r.Value.Itens.Single(i => i.Codigo == "V6");
            v6.Flag.Should().BeTrue();
            v6.DependeDe.Should().Equal("B2", "E7b");
            var v7 = r.Value.Itens.Single(i => i.Codigo == "V7");
            v7.Flag.Should().BeFalse();
            v7.DependeDe.Should().BeEmpty();
        }

        [Fact]
        public async Task Fatia_numa_entrega_aberta_traz_entregaId_e_as_outras_vem_sem()
        {
            var r = await Listar("todas");

            r.Value.Itens.Single(i => i.Codigo == "V8").EntregaId.Should().Be(_entrega);
            r.Value.Itens.Single(i => i.Codigo == "V6").EntregaId.Should().BeNull();
        }

        [Fact]
        public async Task A_aba_em_entrega_lista_so_a_fatia_com_entregaId_e_as_abas_vem_contadas()
        {
            var r = await Listar("em-entrega");

            r.Value.Itens.Select(i => i.Codigo).Should().Equal("V8");
            r.Value.Contagem.Should().Be(new ContagemDasAbasDto(Andamento: 0, Prontas: 2, EmEntrega: 1, Aguardando: 0, Liberadas: 0, Todas: 3));
        }

        [Fact]
        public async Task A_aba_prontas_nao_lista_fatia_com_entregaId()
        {
            var r = await Listar("prontas");

            r.Value.Itens.Select(i => i.Codigo).Should().BeEquivalentTo(["V6", "V7"]);
            r.Value.Total.Should().Be(2);
        }

        [Fact]
        public async Task Sem_a_consulta_de_entregas_o_painel_continua_igual_e_sem_entregaId()
        {
            var r = await new ListarFatiasHandler(_apps, _painel, _usuario)
                .Handle(new ListarFatiasQuery(new PaginacaoDto { TamanhoPagina = 100 }, "prontas", null, null, null), Ct);

            r.Value.Itens.Should().HaveCount(3).And.OnlyContain(i => i.EntregaId == null);
        }

        [Fact]
        public void O_json_do_painel_com_os_campos_novos_continua_lendo_o_instantaneo_antigo()
        {
            // Cópia guardada no Redis antes da E1a: sem Flag/DependeDe/LimpezaDe.
            var antigo = """{"Codigo":"B2","Titulo":"t","Status":"—","StatusReconhecido":true,"Repositorios":[0],"Risco":null,"SpecDisponivel":true,"CaminhoSpec":null,"IssueMae":null,"Estado":{"Estado":4,"Progresso":null,"EmCorrecao":false,"FormatoAnterior":false},"FormatoAnterior":false,"Detalhe":null}""";

            var fatia = System.Text.Json.JsonSerializer.Deserialize<FatiaLida>(antigo)!;

            fatia.Flag.Should().BeTrue();
            (fatia.DependeDe ?? []).Should().BeEmpty();
        }
    }
}

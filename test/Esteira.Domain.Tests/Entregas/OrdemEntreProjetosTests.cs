using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // ADR-0028: a API sempre anda antes do front.
    [Trait("Fatia", "E6")]
    public class OrdemEntreProjetosTests
    {
        private static readonly DateTime T0 = new(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);

        private static ProjetoEntity Projeto(long id, Stack stack)
        {
            var p = ProjetoEntity.Criar(0, 100 + id, $"g/p{id}", $"p{id}", stack);
            p.Id = id;
            return p;
        }

        private static readonly ProjetoEntity Api = Projeto(10, Stack.Dotnet);
        private static readonly ProjetoEntity Front = Projeto(11, Stack.Angular);

        private static EntregaEntity Entrega() => EntregaEntity.Abrir(
            AplicacaoEntity.Criar("App", "APP", 1, "g").Value, PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0),
            [
                new FluxoDaEntrega(Api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]),
                new FluxoDaEntrega(Front, true, TipoMudanca.Minor, [new FatiaDaEntrega("F2", false)])
            ], T0).Value;

        [Fact, DisplayName("O front depende da API só pela Stack, sem cadastro")]
        public void ArestaPelaStack()
            => OrdemDosProjetos.Arestas([Api, Front], []).Should().Equal((11L, 10L));

        [Fact, DisplayName("Cadastro que manda a API esperar o front é ignorado")]
        public void CadastroContrario()
            => OrdemDosProjetos.Arestas([Api, Front], [(10L, 11L)]).Should().Equal((11L, 10L));

        [Fact, DisplayName("O qa do front espera o deploy no qa da API; o da API não espera ninguém")]
        public void Disparo()
        {
            var e = Entrega();
            var arestas = OrdemDosProjetos.Arestas([Api, Front], []);
            var api = e.Fluxos.Single(f => f.ProjetoId == Api.Id);
            var front = e.Fluxos.Single(f => f.ProjetoId == Front.Id);

            OrdemDaEntrega.EsperaParaDisparar(front, e.Fluxos, arestas).Should().Be(Api.Id);
            OrdemDaEntrega.EsperaParaDisparar(api, e.Fluxos, arestas).Should().BeNull();
        }

        [Theory, DisplayName("Aprovar ou confirmar o front espera a API na mesma Etapa")]
        [InlineData(EtapaDoFluxo.Qa)]
        [InlineData(EtapaDoFluxo.Prd)]
        public void Decisao(EtapaDoFluxo etapa)
        {
            var e = Entrega();
            var front = e.Fluxos.Single(f => f.ProjetoId == Front.Id);

            OrdemDaEntrega.EsperaParaDecidir(front, etapa, e.Fluxos, OrdemDosProjetos.Arestas([Api, Front], [])).Should().Be(Api.Id);
        }
    }
}

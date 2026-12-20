using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Domain.Tests.Entregas
{
    // E6.2 (spec 11, critérios 4 e 5): desvincular um Fluxo para uma Entrega própria e a trava de dependência entre Projetos.
    [Trait("Fatia", "E6")]
    public class DesvincularFluxoE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        private static readonly AplicacaoEntity App = AplicacaoEntity.Criar("App", "APP", 1, "g").Value;
        private static readonly PessoaEntity Quem = PessoaEntity.Criar("sub", "Fulano", "f@x.com", T0);

        private static ProjetoEntity Projeto(long id, string nome)
        {
            var p = ProjetoEntity.Criar(0, 100 + id, $"g/{nome}", nome, Stack.Dotnet);
            p.Id = id;
            return p;
        }

        private static EntregaEntity Entrega()
        {
            var itens = new[]
            {
                new FluxoDaEntrega(Projeto(10, "api"), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]),
                new FluxoDaEntrega(Projeto(11, "web"), true, TipoMudanca.Minor, [new FatiaDaEntrega("F2", false)])
            };
            var e = EntregaEntity.Abrir(App, Quem, itens, T0).Value;
            e.Id = 50;
            e.Fluxos[0].Id = 1;
            e.Fluxos[1].Id = 2;
            return e;
        }

        [Fact, DisplayName("4: Desvincular tira o Fluxo da Entrega e o põe numa Entrega nova aberta, mesma Aplicação e mesmo autor, guardando de onde saiu")]
        public void DesvincularMoveOFluxo()
        {
            var entrega = Entrega();
            var web = entrega.Fluxos[1];

            var nova = entrega.Desvincular([web]);

            nova.Fluxos.Should().ContainSingle().Which.Should().BeSameAs(web);
            entrega.Fluxos.Should().NotContain(web);
            (nova.AplicacaoId, nova.AbertaPorPessoaId, nova.AbertaEm, nova.Situacao).Should().Be((entrega.AplicacaoId, entrega.AbertaPorPessoaId, entrega.AbertaEm, SituacaoEntrega.Aberta));
            web.DesvinculadaDeEntregaId.Should().Be(50);
        }

        [Fact, DisplayName("4: Desvincular não mexe nas Etapas nem na versão do Fluxo que fica")]
        public void DesvincularMantemEtapas()
        {
            var entrega = Entrega();
            var web = entrega.Fluxos[1];
            web.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(77, T0.AddMinutes(1));
            var antes = web.Etapa(EtapaDoFluxo.Qa).Estado;

            entrega.Desvincular([web]);

            web.Etapa(EtapaDoFluxo.Qa).Estado.Should().Be(antes);
            web.Etapa(EtapaDoFluxo.Qa).PipelineGitLabId.Should().Be(77);
        }

        [Fact, DisplayName("5: o Fluxo que depende do cancelado (o front depende da API) não pode ficar sozinho")]
        public void DependenteTrava()
        {
            // web (11) depende de api (10).
            RegrasDoCancelamento.AlgumDependeDoCancelado(10, [11], [(11, 10)]).Should().BeTrue();
        }

        [Fact, DisplayName("5: dependência transitiva também conta")]
        public void DependenteTransitivo()
        {
            RegrasDoCancelamento.AlgumDependeDoCancelado(10, [12], [(12, 11), (11, 10)]).Should().BeTrue();
        }

        [Fact, DisplayName("5: sem dependência do cancelado, ou só do cancelado depender do que fica, desvincular vale")]
        public void SemDependencia()
        {
            RegrasDoCancelamento.AlgumDependeDoCancelado(11, [10], [(11, 10)]).Should().BeFalse();
            RegrasDoCancelamento.AlgumDependeDoCancelado(10, [11], []).Should().BeFalse();
        }
    }
}

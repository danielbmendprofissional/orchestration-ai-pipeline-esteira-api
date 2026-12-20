using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Domain.Aplicacoes;

namespace Esteira.Application.Tests.Aplicacoes
{
    // E6.5, critério 17: Cancelar e Reverter são só do Publicador ou MOR (operações próprias, não o Substituir).
    [Trait("Fatia", "E6")]
    public class PermissoesDoCancelamentoE6Tests
    {
        [Theory, DisplayName("Cancelar e Reverter: só Publicador (e MOR)")]
        [InlineData(PapelAplicacao.Publicador, true)]
        [InlineData(PapelAplicacao.Membro, false)]
        [InlineData(PapelAplicacao.AprovadorTecnico, false)]
        [InlineData(PapelAplicacao.AprovadorNegocio, false)]
        [InlineData(PapelAplicacao.Analista, false)]
        public void SoPublicador(PapelAplicacao papel, bool pode)
        {
            var acesso = new AcessoAplicacao(false, [papel]);

            acesso.Pode(OperacaoAplicacao.CancelarFluxo).Should().Be(pode);
            acesso.Pode(OperacaoAplicacao.ReverterProducao).Should().Be(pode);
        }

        [Fact, DisplayName("MOR pode Cancelar e Reverter sem papel")]
        public void MorPode()
        {
            var acesso = new AcessoAplicacao(true, []);

            acesso.Pode(OperacaoAplicacao.CancelarFluxo).Should().BeTrue();
            acesso.Pode(OperacaoAplicacao.ReverterProducao).Should().BeTrue();
        }
    }
}

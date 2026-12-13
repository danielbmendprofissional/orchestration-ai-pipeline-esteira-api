using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Domain.Aplicacoes;

namespace Esteira.Application.Tests.Aplicacoes
{
    // E5.1: operação EditarNotas = Membro, Aprovador técnico ou MOR. Ver (já existe) = papel qualquer ou MOR.
    [Trait("Fatia", "E5")]
    public class EditarNotasE5Tests
    {
        private static AcessoAplicacao Com(params PapelAplicacao[] papeis) => new(false, papeis);

        [Theory, DisplayName("EditarNotas: Membro e Aprovador técnico podem; Analista e Publicador sozinhos, não")]
        [InlineData(PapelAplicacao.Membro, true)]
        [InlineData(PapelAplicacao.AprovadorTecnico, true)]
        [InlineData(PapelAplicacao.Analista, false)]
        [InlineData(PapelAplicacao.Publicador, false)]
        public void PorPapel(PapelAplicacao papel, bool pode)
            => Com(papel).Pode(OperacaoAplicacao.EditarNotas).Should().Be(pode);

        [Fact, DisplayName("EditarNotas: MOR pode sem papel; sem papel nenhum não pode")]
        public void MorESemPapel()
        {
            new AcessoAplicacao(true, []).Pode(OperacaoAplicacao.EditarNotas).Should().BeTrue();
            Com().Pode(OperacaoAplicacao.EditarNotas).Should().BeFalse();
        }
    }
}

using Esteira.Application.Fatias.Decisoes;

namespace Esteira.Application.Tests.Fatias
{
    public class ProrrogarPreviewTests
    {
        [Theory]
        [InlineData(0)]
        [InlineData(366)]
        public async Task Validade_fora_de_1_a_365_dias_e_recusada_antes_de_qualquer_leitura(int dias)
        {
            var handler = new ProrrogarPreviewHandler(null!, null!, null!, null!, null!, null!);

            var resultado = await handler.Handle(
                new ProrrogarPreviewCommand(Guid.NewGuid(), "B1", dias), TestContext.Current.CancellationToken);

            Assert.Equal("preview.dias-invalidos", Assert.Single(resultado.Errors).Code);
        }
    }
}
